#!/usr/bin/env -S dotnet --
#:include ../code-pages.cs
#nullable enable

using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// ZIP 容器（含「宿主文件 + ZIP 信封」这种拼接布局）的结构解析与成员解密。
/// </summary>
/// <remarks>
/// 支持三种常见布局，条目偏移的修正量按「中央目录的实际物理位置 - EOCD 记录的中央目录偏移」
/// 统一推出，因此绝对偏移、相对偏移都能落到正确位置；两者都对不上时再按签名 + 文件名物理扫描。
/// 加密支持 WinZip AES（AE-1 / AE-2，AES-128/192/256）和传统 ZipCrypto（PKZIP 加密）。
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
	/// <summary>MS-DOS 格式的最后修改时间（ZipCrypto 在「有数据描述符」时拿它当口令校验字节）。</summary>
	public int DosTime { get; init; }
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
	/// <summary>
	/// 中央目录里记录的起始卷号（从 0 开始）。普通 ZIP 恒为 0；PKZIP 老式分卷里局部头偏移是
	/// 「相对这一卷」的，换算物理位置要加上该卷在拼接流里的起点。
	/// </summary>
	public int DiskStart { get; init; }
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
	/// <summary>是否为传统 ZipCrypto。</summary>
	public bool IsZipCrypto => IsEncrypted && Method != ZipEnvelope.AesMethod;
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

	/// <summary>ZIP64 的 EOCD 记录（56 字节）+ 定位器（20 字节），夹在中央目录和 EOCD 之间。</summary>
	private const long Zip64TrailerSize = 56 + 20;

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

	/// <summary>
	/// 在候选的 EOCD 位置尝试解析整个 ZIP 结构。
	/// </summary>
	/// <remarks>
	/// 中央目录的物理位置有三种可能：EOCD 记的是文件绝对偏移；记的是 ZIP 内部相对偏移，中央目录
	/// 紧接着 EOCD 往前（中间没有 ZIP64 尾巴）；或者 ZIP64 的 76 字节「记录 + 定位器」夹在中央目录
	/// 和 EOCD 之间。三种都试一遍，谁能解析出完整中央目录就用谁。
	/// </remarks>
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
		// 候选：(中央目录物理位置, 该布局里记录的中央目录偏移, 中央目录大小, 条目数)。
		List<(long CdOffset, long RecordedCdOffset, long CdSize, long TotalEntries)> candidates = [];
		void Add(long cdOffset, long recordedOffset, long size, long entries)
		{
			if (size <= 0 || size > MaxCdSize || cdOffset < 0 || cdOffset + size > eocdOffset)
			{
				return;
			}
			if (!candidates.Any(c => c.CdOffset == cdOffset && c.CdSize == size))
			{
				candidates.Add((cdOffset, recordedOffset, size, entries));
			}
		}
		bool needsZip64 = totalEntries == 0xFFFF || cdSize == 0xFFFFFFFF || recordedCdOffset == 0xFFFFFFFF;
		if (!needsZip64)
		{
			Add(recordedCdOffset, recordedCdOffset, cdSize, totalEntries);
			Add(eocdOffset - cdSize, recordedCdOffset, cdSize, totalEntries);
			Add(eocdOffset - Zip64TrailerSize - cdSize, recordedCdOffset, cdSize, totalEntries);
			// PKZIP 老式分卷：EOCD 记的中央目录偏移是相对「中央目录起始卷」的。
			if (stream is ConcatenatedStream volumes)
			{
				int cdDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(index + 4, 2));
				if (volumes.TryGetVolumeStart(cdDisk, out long cdDiskStart))
				{
					Add(cdDiskStart + recordedCdOffset, recordedCdOffset, cdSize, totalEntries);
				}
			}
		}
		if (TryReadZip64(stream, eocdOffset, out Zip64Record record))
		{
			// ZIP64 记录里的大小/偏移可能也是相对 ZIP 起点的，所以物理位置优先按「中央目录紧贴记录」来认。
			Add(record.RecordOffset - record.CdSize, record.CdOffset, record.CdSize, record.TotalEntries);
			Add(eocdOffset - Zip64TrailerSize - record.CdSize, record.CdOffset, record.CdSize, record.TotalEntries);
			Add(record.CdOffset, record.CdOffset, record.CdSize, record.TotalEntries);
		}
		if (candidates.Count == 0)
		{
			return null;
		}
		foreach ((long cdOffset, long recordedOffset, long size, long entries) in candidates)
		{
			// 一条目录项至少 46 字节：条目数多到装不下就说明这个 EOCD 是数据里碰巧凑出来的，
			// 直接否掉，否则后面会按几万条假条目去解压、去物理扫描。
			if (entries <= 0 || entries * 46 > size)
			{
				continue;
			}
			List<ZipMember>? members = TryParseCentralDirectory(stream, cdOffset, size, (int)entries);
			if (members == null || members.Count == 0)
			{
				continue;
			}
			ZipEnvelope envelope = new()
			{
				EocdOffset = eocdOffset,
				RecordedCdOffset = recordedOffset,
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

	/// <summary>ZIP64 的 EOCD 记录。</summary>
	private readonly record struct Zip64Record(long RecordOffset, long TotalEntries, long CdSize, long CdOffset);

	/// <summary>
	/// 读 ZIP64 的 EOCD 记录。
	/// </summary>
	/// <remarks>
	/// 记录通常紧贴在「EOCD 前面 20 字节的定位器」之前，这个位置跟偏移有没有被打补丁无关，先试它；
	/// 再退回定位器里记的偏移（那种形态下记的是文件的绝对偏移）。
	/// </remarks>
	private static bool TryReadZip64(Stream stream, long eocdOffset, out Zip64Record record)
	{
		record = default;
		if (eocdOffset < 20 + 56)
		{
			return false;
		}
		long located = Zip64LocatedOffset(stream, eocdOffset);
		foreach (long candidate in new[] { eocdOffset - Zip64TrailerSize, located })
		{
			if (candidate < 0 || candidate + 56 > eocdOffset)
			{
				continue;
			}
			byte[] bytes = new byte[56];
			stream.Seek(candidate, SeekOrigin.Begin);
			if (!TryReadExactly(stream, bytes) || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 0x06064b50u)
			{
				continue;
			}
			record = new Zip64Record(
				candidate,
				(long)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(32, 8)),
				(long)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(40, 8)),
				(long)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(48, 8)));
			return true;
		}
		return false;
	}

	/// <summary>读 ZIP64 定位器里记的 EOCD 记录偏移，没有定位器时返回 -1。</summary>
	private static long Zip64LocatedOffset(Stream stream, long eocdOffset)
	{
		byte[] locator = new byte[20];
		stream.Seek(eocdOffset - 20, SeekOrigin.Begin);
		if (!TryReadExactly(stream, locator) || BinaryPrimitives.ReadUInt32LittleEndian(locator) != 0x07064b50u)
		{
			return -1;
		}
		return (long)BinaryPrimitives.ReadUInt64LittleEndian(locator.AsSpan(8, 8));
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
			int dosTime = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 12, 2));
			uint crc = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 16, 4));
			long compressedSize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 20, 4));
			long uncompressedSize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 24, 4));
			int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 28, 2));
			int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 30, 2));
			int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 32, 2));
			long storedOffset = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 42, 4));
			int diskStart = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 34, 2));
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
				DosTime = dosTime,
				RealMethod = realMethod,
				AesStrength = aesStrength,
				Crc = crc,
				CompressedSize = zip64Compressed ?? compressedSize,
				UncompressedSize = zip64Uncompressed ?? uncompressedSize,
				StoredOffset = zip64Offset ?? storedOffset,
				DiskStart = diskStart,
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

	/// <summary>解析成员名的编码（UTF-8 标志位优先，否则按 UTF-8 → GBK → GB18030 → Latin-1 退让）。</summary>
	/// <remarks>
	/// 没打 UTF-8 标志位（0x800）的包，名字是按打档机器的本地代码页写的：简体中文环境里是 GBK
	/// （「宝石之国」是 <c>b1 a6 ca af d6 ae b9 fa</c>）。.NET 默认不带 GBK 解码器，
	/// 必须先注册 <see cref="CodePagesEncodingProvider"/>，否则 <see cref="Encoding.GetEncoding(int)"/>
	/// 抛 <see cref="NotSupportedException"/> 直接掉到 Latin-1 兜底 —— 那串 GBK 字节就会被当成
	/// 单字节字符原样落成 <c>±¦Ê¯Ö®¹ú</c>，也就是下载站资源里常见的那种「解压后目录名乱码」。
	/// </remarks>
	private static string DecodeName(byte[] raw, int flags)
	{
		if ((flags & 0x800) != 0)
		{
			return Encoding.UTF8.GetString(raw);
		}
		if (TryDecode(raw, new UTF8Encoding(false, true), out string utf8))
		{
			return utf8;
		}
		// 国标编码的包（老工具 / 中文 Windows 打出来的 ZIP）只能靠代码页解。
		CodePages.RegisterGBK();
		// 936（GBK）之后再来一次 54936（GB18030，GBK 的超集）：生僻字只有 GB18030 认得。
		foreach (int codePage in (int[])[936, 54936])
		{
			try
			{
				if (TryDecode(raw, Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback,
					DecoderFallback.ExceptionFallback), out string national))
				{
					return national;
				}
			}
			catch (Exception e) when (e is ArgumentException or NotSupportedException)
			{
				// 运行时的代码页被裁掉了（AOT / 精简过的 .NET），继续往后退。
			}
		}
		return Encoding.Latin1.GetString(raw);
	}

	/// <summary>按指定编码解字节，解不出来（有非法序列）时返回 false。</summary>
	private static bool TryDecode(byte[] raw, Encoding encoding, out string text)
	{
		try
		{
			text = encoding.GetString(raw);
			return true;
		}
		catch (DecoderFallbackException)
		{
			text = "";
			return false;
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
		ConcatenatedStream? volumes = stream as ConcatenatedStream;
		foreach (ZipMember member in envelope.Members)
		{
			if (member.IsDirectory)
			{
				member.DataOffset = 0;
				continue;
			}
			// PKZIP 老式分卷：每个成员各记「起始卷号 + 相对该卷的局部头偏移」，不是整条流上的偏移。
			if (volumes != null && volumes.TryGetVolumeStart(member.DiskStart, out long volumeStart)
				&& TryMatchLocalHeader(stream, volumeStart + member.StoredOffset, member))
			{
				member.Layout = "volume";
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
/// ZIP 信封的成员解密（WinZip AES 与 ZipCrypto）。
/// </summary>
public static class ZipExtractor
{
	/// <summary>WinZip AES 的 PBKDF2 迭代次数。</summary>
	private const int AesIterations = 1000;
	/// <summary>ZipCrypto 每个成员开头的加密头长度。</summary>
	private const int ZipCryptoHeaderLength = 12;
	/// <summary>每块处理的大小（必须是 16 的倍数）。</summary>
	private const int ChunkSize = 64 * 1024;

	/// <summary>
	/// 用候选密码依次尝试解密并写出全部成员。
	/// </summary>
	public static ZipExtractResult Extract(ZipEnvelope envelope, string archivePath, IReadOnlyList<string> passwords,
		string outputDir, Action<string>? log = null)
	{
		using FileStream source = File.OpenRead(archivePath);
		return Extract(envelope, source, passwords, outputDir, log);
	}

	/// <summary>
	/// 在已经打开的流上解密并写出全部成员（分卷拼出来的流没有对应文件，直接从这里进）。
	/// </summary>
	public static ZipExtractResult Extract(ZipEnvelope envelope, Stream source, IReadOnlyList<string> passwords,
		string outputDir, Action<string>? log = null)
	{
		List<ZipMember> encrypted = [.. envelope.Members.Where(m => m.IsEncrypted && !m.IsDirectory)];
		string? password = null;
		if (encrypted.Count > 0)
		{
			if (passwords.Count == 0)
			{
				throw new ZipPasswordException("ZIP 是加密的，需要提供密码", needsPassword: true);
			}
			// 先用口令校验值（AES 是 2 字节，ZipCrypto 是加密头最后一个字节）筛掉错误密码：
			// 不需要解密整份数据，几毫秒一个候选。
			password = passwords.FirstOrDefault(p => encrypted.All(m => MatchesPassword(source, m, p)));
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

	/// <summary>用口令校验值判断密码对不对（不做完整解密）。</summary>
	private static bool MatchesPassword(Stream source, ZipMember member, string password)
	{
		return member.IsAes ? MatchesVerifier(source, member, password) : MatchesZipCryptoHeader(source, member, password);
	}

	/// <summary>用 2 字节口令校验值判断密码是否正确（WinZip AES）。</summary>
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

	/// <summary>
	/// 解密 12 字节加密头，看最后一个字节是否等于「口令校验字节」（ZipCrypto）。
	/// </summary>
	/// <remarks>
	/// 校验字节是 CRC32 的最高字节；用了数据描述符（标志位 3）时 ZIP 规范改成用最后修改时间的高字节。
	/// </remarks>
	private static bool MatchesZipCryptoHeader(Stream source, ZipMember member, string password)
	{
		if (member.CompressedSize < ZipCryptoHeaderLength)
		{
			return false;
		}
		byte[] header = new byte[ZipCryptoHeaderLength];
		source.Seek(member.DataOffset, SeekOrigin.Begin);
		if (!ZipProbe.TryReadExactly(source, header))
		{
			return false;
		}
		ZipCryptoKeys keys = ZipCryptoKeys.FromPassword(password);
		for (int i = 0; i < header.Length; i++)
		{
			header[i] = keys.Decrypt(header[i]);
		}
		return header[^1] == ZipCryptoCheckByte(member);
	}

	/// <summary>ZipCrypto 的口令校验字节。</summary>
	private static byte ZipCryptoCheckByte(ZipMember member)
	{
		return (member.Flags & 8) != 0 ? (byte)(member.DosTime >> 8) : (byte)(member.Crc >> 24);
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
		if (member.IsZipCrypto)
		{
			ExtractZipCryptoMember(source, member, password!, destination);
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

	/// <summary>解出一个 ZipCrypto 成员：先解 12 字节加密头，再按压缩方法解数据。</summary>
	/// <remarks>
	/// ZipCrypto 的密文 = 12 字节加密头 + 数据（+ 可选的 12 字节数据描述符，我们不读它）。
	/// 加密头不参与 CRC，解出来只是拿来校验口令。
	/// </remarks>
	private static void ExtractZipCryptoMember(Stream source, ZipMember member, string password, string destination)
	{
		byte[] header = new byte[ZipCryptoHeaderLength];
		source.Seek(member.DataOffset, SeekOrigin.Begin);
		if (!ZipProbe.TryReadExactly(source, header))
		{
			throw new ZipIntegrityException($"成员 {member.Name} 的加密数据不完整");
		}
		ZipCryptoKeys keys = ZipCryptoKeys.FromPassword(password);
		for (int i = 0; i < header.Length; i++)
		{
			header[i] = keys.Decrypt(header[i]);
		}
		if (header[^1] != ZipCryptoCheckByte(member))
		{
			throw new ZipPasswordException("候选密码都不匹配", needsPassword: false);
		}
		long cipherLength = member.CompressedSize - ZipCryptoHeaderLength;
		if (cipherLength < 0)
		{
			throw new ZipIntegrityException($"成员 {member.Name} 的大小字段不自洽");
		}
		using BoundedStream cipher = new(source, member.DataOffset + ZipCryptoHeaderLength, cipherLength);
		using ZipCryptoDecryptStream plain = new(cipher, keys, cipherLength);
		using FileStream output = File.Create(destination);
		uint crc;
		if (member.Method == 0)
		{
			// STORED：只解出未压缩大小那么多字节，后面可能跟一段数据描述符。
			crc = CopyWithCrc(plain, output, member.UncompressedSize);
		}
		else if (member.Method == 8)
		{
			using DeflateStream inflater = new(plain, CompressionMode.Decompress, leaveOpen: true);
			crc = CopyWithCrc(inflater, output, -1);
		}
		else
		{
			throw new NotSupportedException($"成员 {member.Name} 的压缩方法 {member.Method} 暂不支持（ZipCrypto）");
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

	/// <summary>
	/// ZipCrypto 的密钥更新：直接查表，不做 CRC32 的取反。
	/// </summary>
	/// <remarks>
	/// 传统 PKZIP 加密把 CRC32 表当混淆函数用（<c>key = table[(key ^ value) &amp; 0xFF] ^ (key &gt;&gt; 8)</c>），
	/// 跟算文件 CRC 的「先取反、算完再取反」不是一套。
	/// </remarks>
	public static uint UpdateKey(uint key, byte value)
	{
		return Table[(key ^ value) & 0xFF] ^ (key >> 8);
	}
}

/// <summary>
/// ZipCrypto（传统 PKZIP 加密）的密钥状态。
/// </summary>
/// <remarks>
/// 三个密钥从常量出发，每处理一个明文字节更新一次；解密字节由 key2 推出：
/// <c>temp = key2 | 2; plain = cipher ^ ((temp * (temp ^ 1)) &gt;&gt; 8)</c>。
/// 这套加密等价于 CRC32 表的自同步流，强度很低，但解老包必须支持。
/// </remarks>
internal sealed class ZipCryptoKeys
{
	private uint key0 = 0x12345678;
	private uint key1 = 0x23456789;
	private uint key2 = 0x34567890;

	/// <summary>用口令派生出初始密钥。</summary>
	public static ZipCryptoKeys FromPassword(string password)
	{
		ZipCryptoKeys keys = new();
		foreach (byte value in Encoding.UTF8.GetBytes(password))
		{
			keys.Update(value);
		}
		return keys;
	}

	/// <summary>解密一个字节的密文，同时更新密钥。</summary>
	public byte Decrypt(byte cipher)
	{
		uint temp = key2 | 2;
		byte plain = (byte)(cipher ^ (byte)((temp * (temp ^ 1)) >> 8));
		Update(plain);
		return plain;
	}

	/// <summary>按一个明文字节推进密钥。</summary>
	private void Update(byte value)
	{
		key0 = Crc32.UpdateKey(key0, value);
		key1 = unchecked(((key1 + (key0 & 0xFF)) * 134775813) + 1);
		key2 = Crc32.UpdateKey(key2, (byte)(key1 >> 24));
	}
}

/// <summary>ZipCrypto 解密的只读流（源是去掉 12 字节加密头之后的数据）。</summary>
internal sealed class ZipCryptoDecryptStream(Stream source, ZipCryptoKeys keys, long length) : Stream
{
	private readonly byte[] buffer = new byte[64 * 1024];
	private int available;
	private int position;
	private long consumed;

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
	public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

	/// <inheritdoc/>
	public override int Read(Span<byte> buffer)
	{
		if (buffer.Length == 0)
		{
			return 0;
		}
		if (position >= available && !Fill())
		{
			return 0;
		}
		int want = Math.Min(buffer.Length, available - position);
		this.buffer.AsSpan(position, want).CopyTo(buffer);
		position += want;
		consumed += want;
		return want;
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

	/// <summary>再读一块密文，原地解密。</summary>
	private bool Fill()
	{
		long remaining = length - consumed;
		if (remaining <= 0)
		{
			return false;
		}
		int want = (int)Math.Min(buffer.Length, remaining);
		int read = source.Read(buffer, 0, want);
		if (read <= 0)
		{
			return false;
		}
		for (int i = 0; i < read; i++)
		{
			buffer[i] = keys.Decrypt(buffer[i]);
		}
		available = read;
		position = 0;
		return true;
	}
}

/// <summary>
/// 把一组文件按顺序当成一条只读、可定位的流：ZIP 分卷拼起来就是一个完整的 ZIP，不用先落盘成一个文件。
/// </summary>
/// <remarks>
/// 真「spanned」压缩包会在每一卷末尾补 4 字节的分卷标记 <c>PK\x07\x08</c>，拼的时候要去掉，
/// 否则这 4 个字节会插进成员数据里。用 <see cref="RandomAccess"/> 按偏移读，多个卷同时打开也没问题。
/// </remarks>
internal sealed class ConcatenatedStream : Stream
{
	/// <summary>分卷标记。</summary>
	private static readonly byte[] SplitMarker = [0x50, 0x4B, 0x07, 0x08];

	private readonly string[] files;
	private readonly SafeFileHandle[] handles;
	private readonly long[] starts;
	private readonly long[] lengths;
	private readonly long total;
	private long position;

	/// <summary>打开一组分卷。</summary>
	public ConcatenatedStream(IReadOnlyList<string> parts)
	{
		files = [.. parts];
		handles = new SafeFileHandle[files.Length];
		starts = new long[files.Length];
		lengths = new long[files.Length];
		try
		{
			for (int i = 0; i < files.Length; i++)
			{
				handles[i] = File.OpenHandle(files[i], FileMode.Open, FileAccess.Read, FileShare.Read);
				long length = RandomAccess.GetLength(handles[i]);
				// 非最后一卷末尾的分卷标记不属于归档数据。
				if (i < files.Length - 1 && EndsWithMarker(handles[i], length))
				{
					length -= SplitMarker.Length;
				}
				starts[i] = total;
				lengths[i] = length;
				total += length;
			}
		}
		catch
		{
			DisposeHandles();
			throw;
		}
	}

	/// <inheritdoc/>
	public override bool CanRead => true;
	/// <inheritdoc/>
	public override bool CanSeek => true;
	/// <inheritdoc/>
	public override bool CanWrite => false;
	/// <inheritdoc/>
	public override long Length => total;
	/// <inheritdoc/>
	public override long Position
	{
		get => position;
		set => Seek(value, SeekOrigin.Begin);
	}

	/// <summary>组成这条流的卷数。</summary>
	public int VolumeCount => starts.Length;

	/// <summary>取某一卷在这条拼接流里的起始偏移（卷号从 0 开始）。</summary>
	public bool TryGetVolumeStart(int index, out long start)
	{
		if ((uint)index < (uint)starts.Length)
		{
			start = starts[index];
			return true;
		}
		start = 0;
		return false;
	}

	/// <inheritdoc/>
	public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

	/// <inheritdoc/>
	public override int Read(Span<byte> buffer)
	{
		int read = 0;
		while (read < buffer.Length && position < total)
		{
			int index = SegmentOf(position);
			if (index < 0)
			{
				break;
			}
			long offsetInSegment = position - starts[index];
			int want = (int)Math.Min(buffer.Length - read, lengths[index] - offsetInSegment);
			if (want <= 0)
			{
				// 这一卷读完了，跳到下一卷的开头。
				position = starts[index] + lengths[index];
				continue;
			}
			int n = RandomAccess.Read(handles[index], buffer.Slice(read, want), offsetInSegment);
			if (n <= 0)
			{
				break;
			}
			read += n;
			position += n;
		}
		return read;
	}

	/// <inheritdoc/>
	public override long Seek(long offset, SeekOrigin origin)
	{
		long target = origin switch
		{
			SeekOrigin.Begin => offset,
			SeekOrigin.Current => position + offset,
			SeekOrigin.End => total + offset,
			_ => throw new ArgumentOutOfRangeException(nameof(origin)),
		};
		position = Math.Clamp(target, 0, total);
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

	/// <inheritdoc/>
	protected override void Dispose(bool disposing)
	{
		if (disposing)
		{
			DisposeHandles();
		}
		base.Dispose(disposing);
	}

	/// <summary>定位偏移落在第几卷。</summary>
	private int SegmentOf(long offset)
	{
		for (int i = 0; i < starts.Length; i++)
		{
			if (offset < starts[i] + lengths[i])
			{
				return i;
			}
		}
		return -1;
	}

	/// <summary>这一卷末尾是不是分卷标记。</summary>
	private static bool EndsWithMarker(SafeFileHandle handle, long length)
	{
		if (length < SplitMarker.Length)
		{
			return false;
		}
		byte[] tail = new byte[SplitMarker.Length];
		return RandomAccess.Read(handle, tail, length - SplitMarker.Length) == tail.Length
			&& tail.AsSpan().SequenceEqual(SplitMarker);
	}

	/// <summary>关掉所有句柄。</summary>
	private void DisposeHandles()
	{
		foreach (SafeFileHandle handle in handles)
		{
			handle?.Dispose();
		}
	}
}
