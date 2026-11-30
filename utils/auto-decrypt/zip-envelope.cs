#!/usr/bin/env -S dotnet --
#nullable enable

using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// ZIP 容器（含「宿主文件 + ZIP 信封」这种拼接布局）的结构解析与成员解密。
/// </summary>
/// <remarks>
/// 支持三种常见布局，条目偏移的修正量按「中央目录的实际物理位置 - EOCD 记录的中央目录偏移」
/// 统一推出，因此绝对偏移、相对偏移都能落到正确位置；两者都对不上时再按签名 + 文件名物理扫描。
/// 加密只支持 WinZip AES（AE-1 / AE-2，AES-128/192/256）；传统 ZipCrypto 会明确报不支持。
/// </remarks>
public sealed class ZipEnvelope
{
	/// <summary>AE-x 在 ZIP 里占用的压缩方法号。</summary>
	public const int AesMethod = 99;

	/// <summary>EOCD 在文件里的位置。</summary>
	public long EocdOffset { get; init; }
	/// <summary>EOCD 里记录的中央目录偏移（可能是文件绝对偏移）。</summary>
	public long RecordedCdOffset { get; init; }
	/// <summary>中央目录的实际物理位置。</summary>
	public long CdOffset { get; init; }
	/// <summary>成员列表。</summary>
	public IReadOnlyList<ZipMember> Members { get; init; } = [];

	/// <summary>条目偏移修正量：真实位置 = 存储偏移 + <see cref="Shift"/>。</summary>
	public long Shift => CdOffset - RecordedCdOffset;

	/// <summary>是否存在加密成员。</summary>
	public bool HasEncryption => Members.Any(m => m.IsEncrypted && !m.IsDirectory);
	/// <summary>是否为 WinZip AES。</summary>
	public bool HasAes => Members.Any(m => m.IsAes);
	/// <summary>AES 强度对应的位数，未加密时为 0。</summary>
	public int AesBits => Members.Where(m => m.IsAes).Select(m => m.AesBits).DefaultIfEmpty(0).Max();

	/// <summary>给报告用的简短描述。</summary>
	public string Describe()
	{
		string name = Members.FirstOrDefault(m => !m.IsDirectory)?.Name ?? "";
		if (!HasEncryption)
		{
			return $"ZIP（未加密，{Members.Count} 个成员，首个 {name}）";
		}
		return HasAes
			? $"ZIP 信封（WinZip AES-{AesBits}，{Members.Count} 个成员，首个 {name}）"
			: $"ZIP 信封（ZipCrypto，{Members.Count} 个成员，首个 {name}）";
	}
}

/// <summary>
/// ZIP 里的一个成员。
/// </summary>
public sealed class ZipMember
{
	/// <summary>成员名（用于落盘）。</summary>
	public required string Name { get; init; }
	/// <summary>成员名的原始字节（物理扫描时按字节比对，避免编码差异）。</summary>
	public required byte[] RawName { get; init; }
	/// <summary>通用标志位。</summary>
	public int Flags { get; init; }
	/// <summary>压缩方法。</summary>
	public int Method { get; init; }
	/// <summary>AES 扩展字段里记录的真实压缩方法。</summary>
	public int RealMethod { get; init; }
	/// <summary>AES 强度：1 = AES-128，2 = AES-192，3 = AES-256，0 = 未加密。</summary>
	public int AesStrength { get; init; }
	/// <summary>CRC32（AE-2 为 0）。</summary>
	public uint Crc { get; init; }
	/// <summary>压缩后大小（AES 时含盐、校验值和 MAC）。</summary>
	public long CompressedSize { get; init; }
	/// <summary>未压缩大小。</summary>
	public long UncompressedSize { get; init; }
	/// <summary>中央目录里记录的局部头偏移。</summary>
	public long StoredOffset { get; init; }
	/// <summary>定位后的局部头物理位置，-1 表示没找到。</summary>
	public long LocalHeaderOffset { get; set; } = -1;
	/// <summary>定位后的数据区物理位置。</summary>
	public long DataOffset { get; set; } = -1;
	/// <summary>偏移定位方式：abs / rel / scan。</summary>
	public string Layout { get; set; } = "";

	/// <summary>是否加密。</summary>
	public bool IsEncrypted => (Flags & 1) != 0;
	/// <summary>是否为 WinZip AES。</summary>
	public bool IsAes => IsEncrypted && Method == ZipEnvelope.AesMethod;
	/// <summary>是否为目录条目。</summary>
	public bool IsDirectory => Name.EndsWith('/') || Name.EndsWith('\\');
	/// <summary>AES 盐长度。</summary>
	public int AesSaltSize => AesStrength switch { 1 => 8, 2 => 12, 3 => 16, _ => 0 };
	/// <summary>AES 密钥长度（AES-128/192/256 的盐分别是 8/12/16 字节，密钥长度是盐的两倍）。</summary>
	public int AesKeySize => AesSaltSize * 2;
	/// <summary>AES 的位数。</summary>
	public int AesBits => AesKeySize * 8;
	/// <summary>AES 数据的固定额外开销：盐 + 2 字节口令校验 + 10 字节 MAC。</summary>
	public int AesOverhead => AesSaltSize + 2 + 10;
}

/// <summary>
/// 从文件里解析出 ZIP 结构，找不到时返回 null。
/// </summary>
public static class ZipProbe
{
	/// <summary>EOCD 只在文件尾部这个窗口里找（ZIP 注释上限 64 KB，留一倍余量）。</summary>
	private const int TailWindow = 128 * 1024;

	/// <summary>中央目录超过这个大小就不当作「信封」处理。</summary>
	private const long MaxCdSize = 32L * 1024 * 1024;

	/// <summary>按路径解析。</summary>
	public static ZipEnvelope? TryRead(string path)
	{
		try
		{
			using FileStream stream = File.OpenRead(path);
			return TryRead(stream, stream.Length);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	/// <summary>
	/// 按流解析：从尾部往前找 EOCD，能解析出非空中央目录的才算数。
	/// </summary>
	public static ZipEnvelope? TryRead(Stream stream, long length)
	{
		if (length < 22)
		{
			return null;
		}
		int window = (int)Math.Min(length, TailWindow);
		long windowStart = length - window;
		byte[] tail = new byte[window];
		stream.Seek(windowStart, SeekOrigin.Begin);
		if (!TryReadExactly(stream, tail))
		{
			return null;
		}
		// 从后往前找：文件里可能有多个 EOCD（例如信封里再套一个 ZIP），最靠后的那个才是外壳。
		for (int i = window - 22; i >= 0; i--)
		{
			if (tail[i] != 'P' || tail[i + 1] != 'K' || tail[i + 2] != 5 || tail[i + 3] != 6)
			{
				continue;
			}
			ZipEnvelope? envelope = TryReadAt(stream, length, tail, i, windowStart + i);
			if (envelope != null)
			{
				return envelope;
			}
		}
		return null;
	}

	/// <summary>在候选的 EOCD 位置尝试解析整个 ZIP 结构。</summary>
	private static ZipEnvelope? TryReadAt(Stream stream, long length, byte[] tail, int index, long eocdOffset)
	{
		int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(index + 20, 2));
		if (eocdOffset + 22 + commentLength > length)
		{
			return null;
		}
		long totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(index + 10, 2));
		long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(index + 12, 4));
		long recordedCdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(index + 16, 4));
		if (totalEntries == 0xFFFF || cdSize == 0xFFFFFFFF || recordedCdOffset == 0xFFFFFFFF)
		{
			if (!TryReadZip64(stream, eocdOffset, ref totalEntries, ref cdSize, ref recordedCdOffset))
			{
				return null;
			}
		}
		if (cdSize <= 0 || cdSize > MaxCdSize || totalEntries <= 0)
		{
			return null;
		}
		// 一条目录项至少 46 字节：条目数多到装不下就说明这个 EOCD 是数据里碰巧凑出来的，
		// 直接否掉，否则后面会按几万条假条目去解压、去物理扫描。
		if (totalEntries * 46 > cdSize)
		{
			return null;
		}
		// 两种候选：EOCD 记的是绝对偏移；或者记的是相对偏移（物理位置紧接着 EOCD 往前）。
		long[] candidates = [recordedCdOffset, eocdOffset - cdSize];
		foreach (long cdOffset in candidates)
		{
			if (cdOffset < 0 || cdOffset + cdSize > eocdOffset)
			{
				continue;
			}
			List<ZipMember>? members = TryParseCentralDirectory(stream, cdOffset, cdSize, (int)totalEntries);
			if (members == null || members.Count == 0)
			{
				continue;
			}
			ZipEnvelope envelope = new()
			{
				EocdOffset = eocdOffset,
				RecordedCdOffset = recordedCdOffset,
				CdOffset = cdOffset,
				Members = members,
			};
			ResolveDataOffsets(stream, envelope);
			if (envelope.Members.Any(m => !m.IsDirectory && m.DataOffset < 0))
			{
				continue;
			}
			return envelope;
		}
		return null;
	}

	/// <summary>读取 ZIP64 的 EOCD 记录，补全中央目录信息。</summary>
	private static bool TryReadZip64(Stream stream, long eocdOffset, ref long totalEntries, ref long cdSize, ref long cdOffset)
	{
		if (eocdOffset < 20)
		{
			return false;
		}
		byte[] locator = new byte[20];
		stream.Seek(eocdOffset - 20, SeekOrigin.Begin);
		if (!TryReadExactly(stream, locator) || BinaryPrimitives.ReadUInt32LittleEndian(locator) != 0x07064b50u)
		{
			return false;
		}
		long z64Offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(locator.AsSpan(8, 8));
		if (z64Offset < 0 || z64Offset + 56 > eocdOffset)
		{
			return false;
		}
		byte[] record = new byte[56];
		stream.Seek(z64Offset, SeekOrigin.Begin);
		if (!TryReadExactly(stream, record) || BinaryPrimitives.ReadUInt32LittleEndian(record) != 0x06064b50u)
		{
			return false;
		}
		totalEntries = (long)BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(32, 8));
		cdSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(40, 8));
		cdOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(48, 8));
		return true;
	}

	/// <summary>解析中央目录。</summary>
	private static List<ZipMember>? TryParseCentralDirectory(Stream stream, long cdOffset, long cdSize, int entryCount)
	{
		byte[] cd = new byte[cdSize];
		stream.Seek(cdOffset, SeekOrigin.Begin);
		if (!TryReadExactly(stream, cd))
		{
			return null;
		}
		List<ZipMember> members = [];
		int p = 0;
		while (p + 46 <= cd.Length && members.Count < entryCount)
		{
			if (BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p, 4)) != 0x02014b50u)
			{
				break;
			}
			int flags = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 8, 2));
			int method = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 10, 2));
			uint crc = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 16, 4));
			long compressedSize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 20, 4));
			long uncompressedSize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 24, 4));
			int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 28, 2));
			int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 30, 2));
			int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 32, 2));
			long storedOffset = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 42, 4));
			int nameStart = p + 46;
			if (nameStart + nameLength + extraLength > cd.Length)
			{
				return null;
			}
			byte[] rawName = cd[nameStart..(nameStart + nameLength)];
			int aesStrength = 0;
			int realMethod = 0;
			long? zip64Uncompressed = null, zip64Compressed = null, zip64Offset = null;
			int e = nameStart + nameLength;
			int extraEnd = e + extraLength;
			while (e + 4 <= extraEnd)
			{
				int id = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(e, 2));
				int size = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(e + 2, 2));
				int data = e + 4;
				if (data + size > extraEnd)
				{
					break;
				}
				if (id == 0x9901 && size >= 7)
				{
					// WinZip AES 扩展：版本(2) 厂商标识(2) 强度(1) 真实压缩方法(2)
					aesStrength = cd[data + 4];
					realMethod = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(data + 5, 2));
				}
				else if (id == 0x0001)
				{
					// ZIP64 扩展：未压缩大小、压缩大小、局部头偏移、起始磁盘号，只在对应 32 位字段为占位值时出现。
					int q = data;
					if (uncompressedSize == 0xFFFFFFFF && q + 8 <= data + size)
					{
						zip64Uncompressed = (long)BinaryPrimitives.ReadUInt64LittleEndian(cd.AsSpan(q, 8));
						q += 8;
					}
					if (compressedSize == 0xFFFFFFFF && q + 8 <= data + size)
					{
						zip64Compressed = (long)BinaryPrimitives.ReadUInt64LittleEndian(cd.AsSpan(q, 8));
						q += 8;
					}
					if (storedOffset == 0xFFFFFFFF && q + 8 <= data + size)
					{
						zip64Offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(cd.AsSpan(q, 8));
						q += 8;
					}
				}
				e = data + size;
			}
			members.Add(new ZipMember
			{
				Name = DecodeName(rawName, flags),
				RawName = rawName,
				Flags = flags,
				Method = method,
				RealMethod = realMethod,
				AesStrength = aesStrength,
				Crc = crc,
				CompressedSize = zip64Compressed ?? compressedSize,
				UncompressedSize = zip64Uncompressed ?? uncompressedSize,
				StoredOffset = zip64Offset ?? storedOffset,
			});
			p = nameStart + nameLength + extraLength + commentLength;
		}
		// 真的中央目录必须被正好读完、条目数也对得上；对不上说明这是数据里凑出来的假签名。
		if (members.Count == 0 || p != cd.Length || members.Count != entryCount)
		{
			return null;
		}
		return members;
	}

	/// <summary>解析成员名的编码（UTF-8 标志位优先，否则按 UTF-8 → GBK → Latin-1 退让）。</summary>
	private static string DecodeName(byte[] raw, int flags)
	{
		if ((flags & 0x800) != 0)
		{
			return Encoding.UTF8.GetString(raw);
		}
		try
		{
			return new UTF8Encoding(false, true).GetString(raw);
		}
		catch (DecoderFallbackException)
		{
			try
			{
				return Encoding.GetEncoding(936).GetString(raw);
			}
			catch (Exception e) when (e is ArgumentException or NotSupportedException)
			{
				return Encoding.Latin1.GetString(raw);
			}
		}
	}

	/// <summary>把每个成员的局部头偏移落到物理位置。</summary>
	/// <remarks>
	/// 修正量为 0 说明中央目录里记的就是文件绝对偏移；不为 0 说明记的是 ZIP 内部相对偏移，
	/// 加上修正量就行。两者都对不上（旧工具只给 EOCD 打了补丁的形态）时退回物理扫描。
	/// </remarks>
	private static void ResolveDataOffsets(Stream stream, ZipEnvelope envelope)
	{
		long shift = envelope.Shift;
		foreach (ZipMember member in envelope.Members)
		{
			if (member.IsDirectory)
			{
				member.DataOffset = 0;
				continue;
			}
			(long Offset, string Layout)[] candidates = shift == 0
				? [(member.StoredOffset, "abs")]
				: [(member.StoredOffset + shift, "rel"), (member.StoredOffset, "mix")];
			foreach ((long offset, string layout) in candidates)
			{
				if (TryMatchLocalHeader(stream, offset, member))
				{
					member.Layout = layout;
					break;
				}
			}
		}
		if (envelope.Members.Any(m => !m.IsDirectory && m.DataOffset < 0))
		{
			ScanLocalHeaders(stream, envelope);
		}
	}

	/// <summary>验证指定位置是否是该成员的局部头，是就记下数据区位置。</summary>
	private static bool TryMatchLocalHeader(Stream stream, long offset, ZipMember member)
	{
		if (offset < 0 || offset + 30 > stream.Length)
		{
			return false;
		}
		byte[] header = new byte[30];
		stream.Seek(offset, SeekOrigin.Begin);
		if (!TryReadExactly(stream, header) || BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x04034b50u)
		{
			return false;
		}
		int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26, 2));
		int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28, 2));
		if (offset + 30 + nameLength > stream.Length)
		{
			return false;
		}
		byte[] name = new byte[nameLength];
		if (!TryReadExactly(stream, name) || !name.AsSpan().SequenceEqual(member.RawName))
		{
			return false;
		}
		member.LocalHeaderOffset = offset;
		member.DataOffset = offset + 30 + nameLength + extraLength;
		return true;
	}

	/// <summary>按签名 + 文件名在文件里物理扫描局部头（兜底，不信任任何存储偏移）。</summary>
	private static void ScanLocalHeaders(Stream stream, ZipEnvelope envelope)
	{
		List<ZipMember> pending = [.. envelope.Members.Where(m => !m.IsDirectory && m.DataOffset < 0)];
		if (pending.Count == 0)
		{
			return;
		}
		// 按成员名字节建索引：成员多的时候逐个比会退化成平方级。
		Dictionary<string, ZipMember> byName = [];
		foreach (ZipMember member in pending)
		{
			byName.TryAdd(Convert.ToHexString(member.RawName), member);
		}
		const int ChunkSize = 1 << 20;
		byte[] buffer = new byte[ChunkSize];
		byte[] header = new byte[30];
		long position = 0;
		stream.Seek(0, SeekOrigin.Begin);
		while (byName.Count > 0)
		{
			int read = stream.Read(buffer, 0, ChunkSize);
			if (read <= 0)
			{
				break;
			}
			for (int i = 0; i + 4 <= read; i++)
			{
				if (buffer[i] != 'P' || buffer[i + 1] != 'K' || buffer[i + 2] != 3 || buffer[i + 3] != 4)
				{
					continue;
				}
				long offset = position + i;
				if (offset + 30 > stream.Length)
				{
					continue;
				}
				long back = stream.Position;
				stream.Seek(offset, SeekOrigin.Begin);
				bool ok = TryReadExactly(stream, header);
				stream.Seek(back, SeekOrigin.Begin);
				if (!ok)
				{
					continue;
				}
				int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26, 2));
				int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28, 2));
				if (offset + 30 + nameLength > stream.Length)
				{
					continue;
				}
				stream.Seek(offset + 30, SeekOrigin.Begin);
				byte[] name = new byte[nameLength];
				ok = TryReadExactly(stream, name);
				stream.Seek(back, SeekOrigin.Begin);
				if (!ok)
				{
					continue;
				}
				if (!byName.Remove(Convert.ToHexString(name), out ZipMember? member))
				{
					continue;
				}
				member.LocalHeaderOffset = offset;
				member.DataOffset = offset + 30 + nameLength + extraLength;
				member.Layout = "scan";
				if (byName.Count == 0)
				{
					break;
				}
			}
			// 保留 3 字节重叠（局部头签名 4 字节），剩下的不够就结束，避免 step 为 0 原地打转。
			int step = read - 3;
			if (step <= 0)
			{
				break;
			}
			position += step;
			stream.Seek(position, SeekOrigin.Begin);
		}
	}

	/// <summary>尽量读满缓冲区，读不满返回 false。</summary>
	internal static bool TryReadExactly(Stream stream, byte[] buffer)
	{
		int offset = 0;
		while (offset < buffer.Length)
		{
			int read = stream.Read(buffer, offset, buffer.Length - offset);
			if (read <= 0)
			{
				return false;
			}
			offset += read;
		}
		return true;
	}
}

/// <summary>需要密码或密码不对时抛出。</summary>
public sealed class ZipPasswordException(string message, bool needsPassword) : Exception(message)
{
	/// <summary>是否属于「一个候选密码都没有」的情况。</summary>
	public bool NeedsPassword { get; } = needsPassword;
}

/// <summary>成员解密后完整性校验失败（HMAC 或 CRC 不符）。</summary>
public sealed class ZipIntegrityException(string message) : Exception(message);

/// <summary>解压结果。</summary>
public sealed class ZipExtractResult
{
	/// <summary>实际用到的密码，未加密时为 null。</summary>
	public string? Password { get; init; }
	/// <summary>写出的文件。</summary>
	public List<string> Files { get; init; } = [];
}

/// <summary>
/// ZIP 信封的成员解密（含 WinZip AES）。
/// </summary>
public static class ZipExtractor
{
	/// <summary>WinZip AES 的 PBKDF2 迭代次数。</summary>
	private const int AesIterations = 1000;
	/// <summary>每块处理的大小（必须是 16 的倍数）。</summary>
	private const int ChunkSize = 64 * 1024;

	/// <summary>
	/// 用候选密码依次尝试解密并写出全部成员。
	/// </summary>
	public static ZipExtractResult Extract(ZipEnvelope envelope, string archivePath, IReadOnlyList<string> passwords,
		string outputDir, Action<string>? log = null)
	{
		using FileStream source = File.OpenRead(archivePath);
		List<ZipMember> encrypted = [.. envelope.Members.Where(m => m.IsEncrypted && !m.IsDirectory)];
		string? password = null;
		if (encrypted.Count > 0)
		{
			if (encrypted.Any(m => !m.IsAes))
			{
				throw new NotSupportedException("该 ZIP 用的是传统 ZipCrypto 加密，暂不支持");
			}
			if (passwords.Count == 0)
			{
				throw new ZipPasswordException("ZIP 信封是加密的，需要提供密码", needsPassword: true);
			}
			// 先用 2 字节口令校验值筛掉错误密码：不需要解密整份数据，几毫秒一个候选。
			password = passwords.FirstOrDefault(p => encrypted.All(m => MatchesVerifier(source, m, p)));
			if (password == null)
			{
				throw new ZipPasswordException("候选密码都不匹配", needsPassword: false);
			}
			log?.Invoke($"密码命中：{password}");
		}
		List<string> written = [];
		try
		{
			foreach (ZipMember member in envelope.Members)
			{
				if (member.IsDirectory)
				{
					continue;
				}
				string destination = Path.Combine(outputDir, SafeRelativePath(member.Name));
				string? folder = Path.GetDirectoryName(destination);
				if (!string.IsNullOrEmpty(folder))
				{
					Directory.CreateDirectory(folder);
				}
				log?.Invoke($"解出成员：{member.Name}");
				ExtractMember(source, member, password, destination);
				written.Add(destination);
			}
		}
		catch
		{
			// 半截产物会误导人，失败时清掉。
			foreach (string file in written)
			{
				try
				{
					File.Delete(file);
				}
				catch (Exception e) when (e is IOException or UnauthorizedAccessException)
				{
					// 清不掉就算了，不影响结论。
				}
			}
			throw;
		}
		return new ZipExtractResult { Password = password, Files = written };
	}

	/// <summary>用 2 字节口令校验值判断密码是否正确（不做完整解密）。</summary>
	private static bool MatchesVerifier(Stream source, ZipMember member, string password)
	{
		byte[] salt = new byte[member.AesSaltSize];
		source.Seek(member.DataOffset, SeekOrigin.Begin);
		if (!ZipProbe.TryReadExactly(source, salt))
		{
			return false;
		}
		byte[] verifier = new byte[2];
		if (!ZipProbe.TryReadExactly(source, verifier))
		{
			return false;
		}
		byte[] derived = DeriveKey(password, salt, member.AesKeySize);
		return derived[^2] == verifier[0] && derived[^1] == verifier[1];
	}

	/// <summary>PBKDF2-HMAC-SHA1 派生口令材料：密钥 + MAC 密钥 + 2 字节校验值。</summary>
	private static byte[] DeriveKey(string password, byte[] salt, int keySize)
	{
		return Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, AesIterations,
			HashAlgorithmName.SHA1, 2 * keySize + 2);
	}

	/// <summary>解出一个成员。</summary>
	private static void ExtractMember(Stream source, ZipMember member, string? password, string destination)
	{
		if (member.IsAes)
		{
			ExtractAesMember(source, member, password!, destination);
			return;
		}
		source.Seek(member.DataOffset, SeekOrigin.Begin);
		using BoundedStream data = new(source, member.DataOffset, member.CompressedSize);
		using FileStream output = File.Create(destination);
		uint crc;
		if (member.Method == 0)
		{
			crc = CopyWithCrc(data, output, member.CompressedSize);
		}
		else if (member.Method == 8)
		{
			using DeflateStream inflater = new(data, CompressionMode.Decompress, leaveOpen: true);
			crc = CopyWithCrc(inflater, output, -1);
		}
		else
		{
			throw new NotSupportedException($"成员 {member.Name} 的压缩方法 {member.Method} 暂不支持");
		}
		if (output.Length != member.UncompressedSize)
		{
			throw new ZipIntegrityException($"成员 {member.Name} 解出 {output.Length} 字节，应为 {member.UncompressedSize} 字节");
		}
		if (member.Crc != 0 && crc != member.Crc)
		{
			throw new ZipIntegrityException($"成员 {member.Name} 的 CRC32 不符（{crc:x8} != {member.Crc:x8}）");
		}
	}

	/// <summary>解出一个 WinZip AES 成员：CTR 解密 + HMAC 校验。</summary>
	private static void ExtractAesMember(Stream source, ZipMember member, string password, string destination)
	{
		byte[] salt = new byte[member.AesSaltSize];
		source.Seek(member.DataOffset, SeekOrigin.Begin);
		if (!ZipProbe.TryReadExactly(source, salt))
		{
			throw new ZipIntegrityException($"成员 {member.Name} 的加密数据不完整");
		}
		byte[] verifier = new byte[2];
		if (!ZipProbe.TryReadExactly(source, verifier))
		{
			throw new ZipIntegrityException($"成员 {member.Name} 的加密数据不完整");
		}
		byte[] material = DeriveKey(password, salt, member.AesKeySize);
		if (material[^2] != verifier[0] || material[^1] != verifier[1])
		{
			throw new ZipPasswordException("候选密码都不匹配", needsPassword: false);
		}
		byte[] key = material[..member.AesKeySize];
		byte[] macKey = material[member.AesKeySize..(2 * member.AesKeySize)];
		long cipherLength = member.CompressedSize - member.AesOverhead;
		if (cipherLength < 0)
		{
			throw new ZipIntegrityException($"成员 {member.Name} 的大小字段不自洽");
		}
		using Aes aes = Aes.Create();
		aes.Mode = CipherMode.ECB;
		aes.Padding = PaddingMode.None;
		aes.Key = key;
		using IncrementalHash mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA1, macKey);
		using BoundedStream cipher = new(source, member.DataOffset + member.AesSaltSize + 2, cipherLength);
		// 真正压缩过的成员（AE 里记的真实方法是 8）要先解密再解压；CTR 是流式的，包一层就能接着解压。
		using CtrDecryptStream plain = new(aes, cipher, cipherLength, mac);
		using FileStream output = File.Create(destination);
		if (member.RealMethod == 8)
		{
			using DeflateStream inflater = new(plain, CompressionMode.Decompress);
			CopyToEnd(inflater, output);
			// deflate 可能在密文末尾几个字节前就结束，剩下的要读干净，HMAC 才覆盖全部数据。
			CopyToEnd(plain, Stream.Null);
		}
		else if (member.RealMethod == 0)
		{
			CopyToEnd(plain, output);
		}
		else
		{
			throw new NotSupportedException($"成员 {member.Name} 的压缩方法 {member.RealMethod} 暂不支持");
		}
		byte[] stored = new byte[10];
		source.Seek(member.DataOffset + member.AesSaltSize + 2 + cipherLength, SeekOrigin.Begin);
		if (!ZipProbe.TryReadExactly(source, stored))
		{
			throw new ZipIntegrityException($"成员 {member.Name} 缺少 MAC");
		}
		byte[] computed = mac.GetHashAndReset();
		if (!computed.AsSpan(0, 10).SequenceEqual(stored))
		{
			throw new ZipIntegrityException($"成员 {member.Name} 的 HMAC 不符，数据可能被改动过");
		}
		if (output.Length != member.UncompressedSize)
		{
			throw new ZipIntegrityException($"成员 {member.Name} 解出 {output.Length} 字节，应为 {member.UncompressedSize} 字节");
		}
	}

	/// <summary>把流读到底写到目标流里。</summary>
	private static void CopyToEnd(Stream input, Stream output)
	{
		byte[] buffer = new byte[ChunkSize];
		int read;
		while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
		{
			output.Write(buffer, 0, read);
		}
	}

	/// <summary>AES-256-CTR（128 位小端计数器，从 1 开始）解密，同时对密文累计 HMAC。</summary>
	/// <remarks>
	/// 密文长度不要求是 16 的整数倍：最后一段不足一块时，照样生成一个完整的密钥流块，只异或前半截。
	/// </remarks>
	private static void CtrTransform(Aes aes, Stream input, Stream output, long length, IncrementalHash mac)
	{
		using CtrDecryptStream plain = new(aes, input, length, mac);
		CopyToEnd(plain, output);
	}

	/// <summary>拷贝并顺带算 CRC32，length 为负时读到流结束。</summary>
	private static uint CopyWithCrc(Stream input, Stream output, long length)
	{
		byte[] buffer = new byte[ChunkSize];
		uint crc = 0;
		long remaining = length;
		while (length < 0 || remaining > 0)
		{
			int want = length < 0 ? buffer.Length : (int)Math.Min(buffer.Length, remaining);
			int read = input.Read(buffer, 0, want);
			if (read <= 0)
			{
				break;
			}
			output.Write(buffer, 0, read);
			crc = Crc32.Update(crc, buffer.AsSpan(0, read));
			if (length >= 0)
			{
				remaining -= read;
			}
		}
		return crc;
	}

	/// <summary>把成员名转成安全的相对路径，挡住 .. 和绝对路径。</summary>
	/// <remarks>
	/// 要逐段清洗再拼：<see cref="Path.GetInvalidFileNameChars"/> 在 Windows 上也包含反斜杠和斜杠，
	/// 整串替换会把目录分隔符一起吃掉。
	/// </remarks>
	private static string SafeRelativePath(string name)
	{
		string normalized = name.Replace('\\', '/');
		List<string> parts = [];
		foreach (string part in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
		{
			string safe = SafePathPart(part);
			if (safe.Length > 0)
			{
				parts.Add(safe);
			}
		}
		return parts.Count == 0 ? "unnamed" : string.Join(Path.DirectorySeparatorChar, parts);
	}

	/// <summary>清洗路径里的一段：去掉 . / .. 、盘符和非法字符。</summary>
	private static string SafePathPart(string part)
	{
		if (part is "." or ".." || part.Contains(':'))
		{
			return "";
		}
		ReadOnlySpan<char> invalid = Path.GetInvalidFileNameChars();
		StringBuilder builder = new(part.Length);
		foreach (char c in part)
		{
			builder.Append(invalid.Contains(c) ? '_' : c);
		}
		return builder.ToString().Trim().TrimEnd('.');
	}
}

/// <summary>
/// AES-CTR（128 位小端计数器，从 1 开始）解密的只读流，同时把流过的密文喂给 HMAC。
/// </summary>
/// <remarks>
/// 做成流是为了让「真正压缩过的 AES 成员」可以在解密的同时解压，不用先落一份临时的中间文件。
/// 密钥流按块批量生成（一次 <c>EncryptEcb</c> 出 64 KB），块内的剩余字节留给下一次 Read，
/// 因此任意长度的密文和任意大小的 Read 都对得上。
/// </remarks>
internal sealed class CtrDecryptStream : Stream
{
	/// <summary>AES 分组长度。</summary>
	private const int BlockSize = 16;
	/// <summary>一次生成多少密钥流。</summary>
	private const int ChunkSize = 64 * 1024;

	private readonly Aes aes;
	private readonly Stream source;
	private readonly long length;
	private readonly IncrementalHash mac;
	private readonly byte[] counters = new byte[ChunkSize + BlockSize];
	private readonly byte[] keystream = new byte[ChunkSize + BlockSize];
	private int keystreamPosition;
	private int keystreamLength;
	private ulong counter = 1;
	private long consumed;

	public CtrDecryptStream(Aes aes, Stream source, long length, IncrementalHash mac)
	{
		this.aes = aes;
		this.source = source;
		this.length = length;
		this.mac = mac;
	}

	/// <inheritdoc/>
	public override bool CanRead => true;
	/// <inheritdoc/>
	public override bool CanSeek => false;
	/// <inheritdoc/>
	public override bool CanWrite => false;
	/// <inheritdoc/>
	public override long Length => length;
	/// <inheritdoc/>
	public override long Position
	{
		get => consumed;
		set => throw new NotSupportedException();
	}

	/// <inheritdoc/>
	public override int Read(byte[] buffer, int offset, int count)
	{
		if (count <= 0)
		{
			return 0;
		}
		if (keystreamPosition >= keystreamLength && !FillKeystream())
		{
			return 0;
		}
		int want = Math.Min(count, keystreamLength - keystreamPosition);
		int read = 0;
		while (read < want)
		{
			int n = source.Read(buffer, offset + read, want - read);
			if (n <= 0)
			{
				throw new ZipIntegrityException("加密数据提前结束");
			}
			read += n;
		}
		// MAC 覆盖的是密文，必须在异或之前算。
		mac.AppendData(buffer, offset, read);
		for (int i = 0; i < read; i++)
		{
			buffer[offset + i] ^= keystream[keystreamPosition + i];
		}
		keystreamPosition += read;
		consumed += read;
		return read;
	}

	/// <inheritdoc/>
	public override void Flush()
	{
	}

	/// <inheritdoc/>
	public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
	/// <inheritdoc/>
	public override void SetLength(long value) => throw new NotSupportedException();
	/// <inheritdoc/>
	public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

	/// <summary>生成下一段密钥流。</summary>
	private bool FillKeystream()
	{
		long remaining = length - consumed;
		if (remaining <= 0)
		{
			return false;
		}
		int want = (int)Math.Min(ChunkSize, remaining);
		int blocks = (want + BlockSize - 1) / BlockSize;
		for (int i = 0; i < blocks; i++)
		{
			BinaryPrimitives.WriteUInt64LittleEndian(counters.AsSpan(i * BlockSize, 8), counter + (ulong)i);
		}
		aes.EncryptEcb(counters.AsSpan(0, blocks * BlockSize), keystream.AsSpan(0, blocks * BlockSize),
			PaddingMode.None);
		counter += (ulong)blocks;
		keystreamPosition = 0;
		keystreamLength = want;
		return true;
	}
}

/// <summary>只读、限长的子流。</summary>
internal sealed class BoundedStream(Stream inner, long start, long length) : Stream
{
	private long position;

	/// <inheritdoc/>
	public override bool CanRead => true;
	/// <inheritdoc/>
	public override bool CanSeek => true;
	/// <inheritdoc/>
	public override bool CanWrite => false;
	/// <inheritdoc/>
	public override long Length => length;
	/// <inheritdoc/>
	public override long Position
	{
		get => position;
		set => Seek(value, SeekOrigin.Begin);
	}

	/// <inheritdoc/>
	public override int Read(byte[] buffer, int offset, int count)
	{
		int want = (int)Math.Min(count, length - position);
		if (want <= 0)
		{
			return 0;
		}
		if (inner.Position != start + position)
		{
			inner.Seek(start + position, SeekOrigin.Begin);
		}
		int read = inner.Read(buffer, offset, want);
		position += read;
		return read;
	}

	/// <inheritdoc/>
	public override int Read(Span<byte> buffer)
	{
		int want = (int)Math.Min(buffer.Length, length - position);
		if (want <= 0)
		{
			return 0;
		}
		if (inner.Position != start + position)
		{
			inner.Seek(start + position, SeekOrigin.Begin);
		}
		int read = inner.Read(buffer[..want]);
		position += read;
		return read;
	}

	/// <inheritdoc/>
	public override long Seek(long offset, SeekOrigin origin)
	{
		long target = origin switch
		{
			SeekOrigin.Begin => offset,
			SeekOrigin.Current => position + offset,
			SeekOrigin.End => length + offset,
			_ => throw new ArgumentOutOfRangeException(nameof(origin)),
		};
		position = Math.Clamp(target, 0, length);
		return position;
	}

	/// <inheritdoc/>
	public override void Flush()
	{
	}

	/// <inheritdoc/>
	public override void SetLength(long value) => throw new NotSupportedException();
	/// <inheritdoc/>
	public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>CRC32（IEEE 802.3，ZIP 用的那个）。</summary>
internal static class Crc32
{
	private static readonly uint[] Table = BuildTable();

	private static uint[] BuildTable()
	{
		uint[] table = new uint[256];
		for (uint i = 0; i < 256; i++)
		{
			uint value = i;
			for (int bit = 0; bit < 8; bit++)
			{
				value = (value & 1) != 0 ? (value >> 1) ^ 0xEDB88320u : value >> 1;
			}
			table[i] = value;
		}
		return table;
	}

	/// <summary>接着上次的结果继续算。</summary>
	public static uint Update(uint crc, ReadOnlySpan<byte> data)
	{
		uint value = crc ^ 0xFFFFFFFFu;
		foreach (byte b in data)
		{
			value = Table[(value ^ b) & 0xFF] ^ (value >> 8);
		}
		return value ^ 0xFFFFFFFFu;
	}
}
