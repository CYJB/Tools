#!/usr/bin/env -S dotnet --
#nullable enable

using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>容器类型。</summary>
public enum ContainerKind
{
	/// <summary>认不出来。</summary>
	Unknown = 0,
	/// <summary>ZIP（含「宿主 + ZIP 信封」的拼接布局）。</summary>
	Zip,
	/// <summary>一组 ZIP 分卷（按顺序拼起来才是一个完整的 ZIP）。</summary>
	SplitZip,
	/// <summary>7z（可能是分卷的首卷）。</summary>
	SevenZip,
	/// <summary>RAR（可能是尾部拼接的）。</summary>
	Rar,
	/// <summary>tar（本身不加密，只是把内层压缩包原样摊出来）。</summary>
	Tar,
	/// <summary>zstd 压缩流（<c>.zst</c>，本身不加密，摊开之后里层通常还是容器）。</summary>
	Zstd,
	/// <summary>LZ4 压缩流（<c>.lz4</c> / <c>.tar.lz4</c>，本身不加密）。</summary>
	Lz4,
	/// <summary>Apate 伪装文件（改写文件头、末尾补反转的原文件头和面具长度，还原后可能是任意文件）。</summary>
	Apate,
	/// <summary>PKZIP 的老式分卷：<c>名字.z01</c>、<c>名字.z02</c>…<c>名字.zip</c>，各卷偏移按卷算。</summary>
	SpannedZip,
}

/// <summary>
/// 一个解密单位：单文件，或者同一组分卷。
/// </summary>
public sealed class DecryptUnit
{
	/// <summary>输出用的基名（不含扩展名，也去掉了分卷序号）。</summary>
	public required string BaseName { get; init; }
	/// <summary>参与的文件，分卷时按序号升序。</summary>
	public required List<string> Files { get; init; }

	/// <summary>
	/// 是不是 PKZIP 老式分卷（<c>名字.z01</c>…<c>名字.zip</c>）。这种分卷的中央目录里每条记录都带
	/// 「起始卷号 + 相对该卷的偏移」，解析时要按卷的起点换算，和使用 <c>.001</c> 命名、偏移相对整条流的
	/// 分卷不是一回事。
	/// </summary>
	public bool IsSpannedZip { get; init; }

	/// <summary>是否为分卷。</summary>
	public bool IsVolumes => Files.Count > 1;
	/// <summary>代表文件，分卷时是首卷。</summary>
	public string FirstFile => Files[0];

	/// <summary>报告里显示的名字。</summary>
	public string DisplayName => IsVolumes
		? $"{Path.GetFileName(Files[0])} 等 {Files.Count} 个分卷"
		: Path.GetFileName(Files[0]);
}

/// <summary>
/// 把目录里的文件分成解密单位：连续编号的 7z 分卷合成一组，其余各自成组。
/// </summary>
public static class UnitScanner
{
	/// <summary>
	/// 分卷命名：<c>名字.001</c>、<c>名字.001.txt</c>、<c>名字.7z.001</c> 都能认出来。
	/// </summary>
	/// <remarks>
	/// 序号那一段允许夹杂别的字符（<c>名字.00山1</c>）：有些站点为了防止下载工具按扩展名把
	/// 分卷拼起来，会把 <c>001</c> 改成夹了汉字的写法。只要这一段里正好有三个数字就当作序号。
	/// 限定三个数字是为了不把 <c>photo.2024.jpg</c> 这类普通名字当成第一卷。
	/// </remarks>
	private static readonly Regex VolumePattern = new(
		@"^(?<stem>.+)\.(?<token>(?:[^.\d\\/]*\d){3})(?<tail>(?:\.[^./\\]+)?)$", RegexOptions.Compiled);

	/// <summary>
	/// PKZIP 老式分卷的前几卷：<c>名字.z01</c>、<c>名字.z02</c>…（最后卷固定叫 <c>名字.zip</c>）。
	/// 序号至少两位，和 <c>.001</c> 那套分开认。
	/// </summary>
	private static readonly Regex SpannedPartPattern = new(
		@"^(?<stem>.+)\.z(?<index>\d{2,})$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

	/// <summary>
	/// 基名里要一层层剥掉的「外壳」扩展名：压缩包（7z / zip / rar）、tar，以及解压之后里层通常还是容器的
	/// 外层压缩（zstd / lz4 / gzip / xz / bzip2）。
	/// </summary>
	/// <remarks>
	/// 这类外壳会套好几层（<c>夕三31.tar.lz4</c> → <c>夕三31.tar</c> → <c>夕三31</c>），只剥一层的话每层都会
	/// 留下一个「只用来放一个文件」的目录，名字还越来越长。剥到认不出的扩展名为止，输出目录才是干净的。
	/// </remarks>
	private static readonly string[] ShellExtensions =
		[".7z", ".zip", ".rar", ".tar", ".zst", ".zstd", ".lz4", ".gz", ".xz", ".bz2", ".tgz"];

	/// <summary>
	/// 首卷可以被伪装成 <c>名字.7z.exe</c> 的压缩包类型。这类分卷拼起来就是完整的归档，
	/// 两种都能靠「拼成一条流」还原；RAR 的分卷各卷有自己的头，拼不起来，不在这里处理。
	/// </summary>
	private static readonly string[] DisguisableExtensions = [".7z", ".zip"];

	/// <summary>扫描目录。</summary>
	public static List<DecryptUnit> Scan(string directory, bool recursive)
	{
		IEnumerable<string> files = Directory.EnumerateFiles(directory, "*",
			recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly);
		return Group(files);
	}

	/// <summary>把一批文件分组。</summary>
	/// <param name="files">要分组的文件。</param>
	/// <param name="crossDirectories">
	/// 允许把不同目录里的同名分卷合成一组。级联时用得上：一个 7z 的两卷可能分别是从两个
	/// 伪装 mp4 里解出来的，落在两个输出目录里，只有放到一起才能拼回完整的包。
	/// </param>
	public static List<DecryptUnit> Group(IEnumerable<string> files, bool crossDirectories = false)
	{
		List<string> singles = [];
		Dictionary<string, List<(int Index, string File)>> groups = new(StringComparer.OrdinalIgnoreCase);
		// 伪装成可执行文件的首卷（名字.7z.exe）：先记下它属于哪一组，等分卷收齐了再挂上去。
		Dictionary<string, string> disguisedFirst = new(StringComparer.OrdinalIgnoreCase);
		// PKZIP 老式分卷：z01/z02… 按序号收，最后卷 .zip 单独记。
		Dictionary<string, List<(int Index, string File)>> spannedParts = new(StringComparer.OrdinalIgnoreCase);
		Dictionary<string, string> spannedLast = new(StringComparer.OrdinalIgnoreCase);
		foreach (string file in files)
		{
			string name = Path.GetFileName(file);
			Match spannedPart = SpannedPartPattern.Match(name);
			if (spannedPart.Success && int.TryParse(spannedPart.Groups["index"].Value, NumberStyles.None,
				CultureInfo.InvariantCulture, out int spannedIndex))
			{
				string spannedKey = KeyOf(file, spannedPart.Groups["stem"].Value, "", crossDirectories);
				if (!spannedParts.TryGetValue(spannedKey, out List<(int Index, string File)>? spannedList))
				{
					spannedList = [];
					spannedParts[spannedKey] = spannedList;
				}
				spannedList.Add((spannedIndex, file));
			}
			else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
			{
				spannedLast.TryAdd(
					KeyOf(file, Path.GetFileNameWithoutExtension(name), "", crossDirectories), file);
			}
			Match match = VolumePattern.Match(name);
			if (!match.Success)
			{
				if (TryGetDisguisedFirstVolume(name, out string disguisedStem))
				{
					disguisedFirst.TryAdd(KeyOf(file, disguisedStem, "", crossDirectories), file);
				}
				singles.Add(file);
				continue;
			}
			string key = KeyOf(file, match.Groups["stem"].Value, match.Groups["tail"].Value, crossDirectories);
			if (!groups.TryGetValue(key, out List<(int Index, string File)>? list))
			{
				list = [];
				groups[key] = list;
			}
			list.Add((VolumeIndexOf(match), file));
		}
		List<DecryptUnit> units = [];
		HashSet<string> attached = new(StringComparer.OrdinalIgnoreCase);
		// 先凑 PKZIP 老式分卷：序号要从 01 连续、末尾必须有同名 .zip、首卷要以 ZIP 局部头开头。
		foreach ((string key, List<(int Index, string File)> parts) in spannedParts)
		{
			if (!spannedLast.TryGetValue(key, out string? last))
			{
				continue;
			}
			parts.Sort((a, b) => a.Index.CompareTo(b.Index));
			bool contiguous = parts.Count >= 1 && parts[0].Index == 1;
			for (int i = 1; contiguous && i < parts.Count; i++)
			{
				contiguous = parts[i].Index == parts[i - 1].Index + 1;
			}
			if (!contiguous || !ArchiveProber.HasSpannedZipSignature(parts[0].File))
			{
				continue;
			}
			List<string> spannedFiles = [.. parts.Select(p => p.File), last];
			foreach (string spannedFile in spannedFiles)
			{
				attached.Add(spannedFile);
			}
			units.Add(new DecryptUnit
			{
				BaseName = BaseNameOf(Path.GetFileName(last)),
				Files = spannedFiles,
				IsSpannedZip = true,
			});
		}
		foreach ((string key, List<(int Index, string File)> list) in groups)
		{
			list.Sort((a, b) => a.Index.CompareTo(b.Index));
			bool hasFirst = list.Any(p => p.Index == 1);
			if (!hasFirst && disguisedFirst.TryGetValue(key, out string? disguised))
			{
				// 有些站点把首卷改名成 名字.7z.exe（让下载工具以为是可执行文件），后续卷仍是 名字.7z.002。
				list.Insert(0, (1, disguised));
				attached.Add(disguised);
				hasFirst = true;
			}
			if (!hasFirst || list.Count == 1)
			{
				// 缺首卷或只有一卷：按单文件处理，认不出来会在报告里说明。
				units.AddRange(list.Select(p => Single(p.File)));
				continue;
			}
			string first = list.First(p => p.Index == 1).File;
			if (!ArchiveProber.HasArchiveSignature(first))
			{
				// 只是名字里带数字的普通文件（例如 v1.001.mp4），不要凑成一组。
				units.AddRange(list.Select(p => Single(p.File)));
				continue;
			}
			units.Add(new DecryptUnit
			{
				BaseName = BaseNameOf(Path.GetFileName(first)),
				Files = [.. list.Select(p => p.File)],
			});
		}
		units.AddRange(singles.Where(file => !attached.Contains(file)).Select(Single));
		// 顺序只影响报告的可读性，按文件名排一下，保证多跑几次结果一致。
		units.Sort((a, b) => string.Compare(a.FirstFile, b.FirstFile, StringComparison.OrdinalIgnoreCase));
		return units;
	}

	/// <summary>
	/// 分卷组的分组键：目录（允许跨目录时为空）+ 去掉序号和扩展名的名字 + 名字后面的扩展名。
	/// </summary>
	private static string KeyOf(string file, string stem, string tail, bool crossDirectories)
	{
		return string.Join('\u0000', crossDirectories ? "" : Path.GetDirectoryName(file) ?? "", stem, tail);
	}

	/// <summary>
	/// 认「伪装成别的类型的首卷」：去掉最后一层扩展名之后，剩下的部分以 <c>.7z</c> / <c>.zip</c> 结尾
	/// （<c>Bamunn.7z.exe</c> → <c>Bamunn.7z</c>）。
	/// </summary>
	/// <remarks>
	/// 真正的 7z 自解压 exe 也长这样，但它的文件头是 <c>MZ</c>、没有压缩包签名，分组时的
	/// <see cref="ArchiveProber.HasArchiveSignature"/> 会把它挡回去，仍旧按「尾部拼接的 7z」单独处理。
	/// </remarks>
	private static bool TryGetDisguisedFirstVolume(string fileName, out string stem)
	{
		// 去掉 .exe 之后剩下的部分必须本身就是「名字.7z」这种带压缩包扩展名的形式。
		stem = Path.GetFileNameWithoutExtension(fileName);
		string extension = Path.GetExtension(stem);
		return extension.Length > 0
			&& DisguisableExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
	}

	/// <summary>单文件单位。</summary>
	private static DecryptUnit Single(string file) => new()
	{
		BaseName = BaseNameOf(Path.GetFileName(file)),
		Files = [file],
	};

	/// <summary>取序号那一段里的数字（序号段可能夹着别的字符，例如 <c>00山1</c>）。</summary>
	private static int VolumeIndexOf(Match match)
	{
		string token = match.Groups["token"].Value;
		int value = 0;
		foreach (char c in token)
		{
			if (char.IsAsciiDigit(c))
			{
				value = (value * 10) + (c - '0');
			}
		}
		return value;
	}

	/// <summary>
	/// 从文件名推出输出基名：去掉分卷序号、再一层层剥掉外壳扩展名。
	/// </summary>
	public static string BaseNameOf(string fileName)
	{
		Match match = VolumePattern.Match(fileName);
		string name = match.Success ? match.Groups["stem"].Value : Path.GetFileNameWithoutExtension(fileName);
		while (true)
		{
			string extension = Path.GetExtension(name);
			if (!ShellExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
			{
				return name;
			}
			name = Path.GetFileNameWithoutExtension(name);
		}
	}
}

/// <summary>
/// 一个解密单位的探测结果：只读结构，不涉及密码。
/// </summary>
public sealed class ArchiveProbe
{
	/// <summary>对应的解密单位。</summary>
	public required DecryptUnit Unit { get; init; }
	/// <summary>容器类型。</summary>
	public ContainerKind Kind { get; set; } = ContainerKind.Unknown;
	/// <summary>容器签名在文件里的位置，0 表示就是文件本身。</summary>
	public long SignatureOffset { get; set; }
	/// <summary>单位的字节数（分卷时是各卷之和）。</summary>
	public long TotalLength { get; set; }
	/// <summary>ZIP 结构，非 ZIP 时为 null。</summary>
	public ZipEnvelope? Zip { get; set; }

	/// <summary>代表文件。</summary>
	public string FirstFile => Unit.FirstFile;
}

/// <summary>
/// 容器探测：先看头部签名（7z / RAR / tar），再看尾部有没有 ZIP 结构，最后扫尾部拼接的容器。
/// </summary>
public static class ArchiveProber
{
	/// <summary>7z 的文件签名。</summary>
	private static readonly byte[] SevenZSignature = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
	/// <summary>RAR 4.x 的文件签名。</summary>
	private static readonly byte[] Rar4Signature = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00];
	/// <summary>RAR 5.x 的文件签名。</summary>
	private static readonly byte[] Rar5Signature = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01];
	/// <summary>ZIP 局部头签名。</summary>
	private static readonly byte[] ZipLocalSignature = [0x50, 0x4B, 0x03, 0x04];
	/// <summary>
	/// tar 的 magic：在文件头第 257 字节处，POSIX ustar 写的是 <c>ustar\0</c>、GNU tar 写的是
	/// <c>ustar  \0</c>，前 5 字节都是 <c>ustar</c>。
	/// </summary>
	private static readonly byte[] TarSignature = [0x75, 0x73, 0x74, 0x61, 0x72];
	/// <summary>zstd 帧头的 magic（<c>0xFD2FB528</c> 小端）。</summary>
	private static readonly byte[] ZstdSignature = [0x28, 0xB5, 0x2F, 0xFD];
	/// <summary>LZ4 帧格式的 magic（<c>0x184D2204</c> 小端）。</summary>
	private static readonly byte[] Lz4Signature = [0x04, 0x22, 0x4D, 0x18];
	/// <summary>LZ4 旧（legacy）格式的 magic（<c>0x184C2102</c> 小端）。</summary>
	private static readonly byte[] Lz4LegacySignature = [0x02, 0x21, 0x4C, 0x18];
	/// <summary>探测压缩外壳时读的头部长度：真帧前面可能夹着一段跳过帧，要读得下整段。</summary>
	private const int CompressionHeadLength = 64 * 1024;
	/// <summary>zstd / LZ4 的「跳过帧」magic 区间起点（<c>0x184D2A50</c>）。</summary>
	private const uint SkippableFrameFirst = 0x184D2A50;
	/// <summary>「跳过帧」magic 区间终点（<c>0x184D2A5F</c>）。</summary>
	private const uint SkippableFrameLast = 0x184D2A5F;
	/// <summary>最多跳过几个跳过帧，避免坏数据把探测卡在循环里。</summary>
	private const int MaxSkippableFrames = 8;
	/// <summary><see cref="TarSignature"/> 在文件头里的偏移。</summary>
	private const int TarSignatureOffset = 257;
	/// <summary>tar 文件头（一个块）的长度：老式 V7 tar 没有 magic，只能读到整个头再验校验和。</summary>
	private const int TarHeaderLength = 512;
	/// <summary>tar 头里校验和字段的位置和长度。</summary>
	private const int TarChecksumOffset = 148;
	/// <summary>tar 头里校验和字段的长度。</summary>
	private const int TarChecksumLength = 8;
	/// <summary>tar 头里 size 字段的位置和长度（一样要是八进制，才像个头）。</summary>
	private const int TarSizeOffset = 124;
	/// <summary>tar 头里 size 字段的长度。</summary>
	private const int TarSizeLength = 12;
	/// <summary>tar 头里 typeflag 的位置。</summary>
	private const int TarTypeFlagOffset = 156;

	/// <summary>找尾部拼接的容器时认的签名（7z / RAR4 / RAR5）。</summary>
	private static readonly byte[][] TrailingSignatures = [SevenZSignature, Rar4Signature, Rar5Signature];

	/// <summary>上面那些签名里最长的字节数，扫描时按它留块间重叠。</summary>
	private const int MaxSignatureLength = 7;

	/// <summary>探测一个解密单位。</summary>
	public static ArchiveProbe Probe(DecryptUnit unit)
	{
		ArchiveProbe probe = new()
		{
			Unit = unit,
			TotalLength = unit.Files.Sum(f => new FileInfo(f).Length),
		};
		byte[] head = ReadHead(unit.FirstFile, TarHeaderLength);
		if (StartsWith(head, SevenZSignature))
		{
			probe.Kind = ContainerKind.SevenZip;
			return probe;
		}
		if (StartsWith(head, Rar4Signature) || StartsWith(head, Rar5Signature))
		{
			probe.Kind = ContainerKind.Rar;
			return probe;
		}
		if (HasTarSignature(head))
		{
			probe.Kind = ContainerKind.Tar;
			return probe;
		}
		// zstd / LZ4 外壳：压缩流本身没有加密字段，里层的 7z / tar 才是真正要处理的东西。
		// 必须在这一步就认出来：摊开的动作交给 7z，而「尾部拼接」那条路对压缩过的流是瞎的
		// （只有没被压住的那一小段原始数据里才会露出里层的容器签名）。
		ContainerKind? compressedShell = DetectCompressedShell(unit.FirstFile);
		if (compressedShell != null)
		{
			probe.Kind = compressedShell.Value;
			return probe;
		}
		// 分卷的后续卷只是数据片段，结构上认不出来；只看首卷的签名。
		if (unit.IsVolumes)
		{
			if (unit.IsSpannedZip)
			{
				probe.Kind = ContainerKind.SpannedZip;
				return probe;
			}
			// 首卷是 ZIP 局部头：这一组是「ZIP 分卷」，按顺序拼起来才是一个完整的 ZIP。
			if (StartsWith(head, ZipLocalSignature))
			{
				probe.Kind = ContainerKind.SplitZip;
			}
			return probe;
		}
		ZipEnvelope? zip = ZipProbe.TryRead(unit.FirstFile);
		if (zip != null)
		{
			probe.Kind = ContainerKind.Zip;
			probe.Zip = zip;
			return probe;
		}
		if (ApateDetector.TryRead(unit.FirstFile, out _))
		{
			probe.Kind = ContainerKind.Apate;
			return probe;
		}
		long offset = FindTrailingSignature(unit.FirstFile);
		if (offset > 0)
		{
			probe.Kind = IsSevenZAt(unit.FirstFile, offset) ? ContainerKind.SevenZip : ContainerKind.Rar;
			probe.SignatureOffset = offset;
			return probe;
		}
		return probe;
	}

	/// <summary>读文件头。</summary>
	private static byte[] ReadHead(string path, int count)
	{
		byte[] buffer = new byte[count];
		try
		{
			using FileStream stream = File.OpenRead(path);
			int read = 0;
			while (read < count)
			{
				int n = stream.Read(buffer, read, count - read);
				if (n <= 0)
				{
					break;
				}
				read += n;
			}
			return read == count ? buffer : buffer[..read];
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return [];
		}
	}

	/// <summary>头部是否以指定签名开头。</summary>
	private static bool StartsWith(ReadOnlySpan<byte> head, ReadOnlySpan<byte> signature)
	{
		return head.Length >= signature.Length && head[..signature.Length].SequenceEqual(signature);
	}

	/// <summary>
	/// 文件头是不是已知的压缩包签名（7z / RAR / ZIP）。
	/// </summary>
	public static bool HasArchiveSignature(string path)
	{
		byte[] head = ReadHead(path, 8);
		return StartsWith(head, SevenZSignature) || StartsWith(head, Rar4Signature)
			|| StartsWith(head, Rar5Signature) || StartsWith(head, ZipLocalSignature);
	}

	/// <summary>
	/// PKZIP 老式分卷的首卷签名：正常是 ZIP 局部头；也允许前面先有一个 4 字节的分卷标记
	/// <c>PK\x07\x08</c>（老式工具会在首卷开头补这个标记，后续卷的偏移也把它算在内）。
	/// </summary>
	public static bool HasSpannedZipSignature(string path)
	{
		byte[] head = ReadHead(path, 8);
		if (StartsWith(head, ZipLocalSignature))
		{
			return true;
		}
		return StartsWith(head, [0x50, 0x4B, 0x07, 0x08])
			&& head.Length >= 8 && head.AsSpan(4).StartsWith(ZipLocalSignature);
	}

	/// <summary>文件是不是 tar（magic 在头部 257 字节处，老式 V7 tar 靠校验和认）。</summary>
	public static bool HasTarSignature(string path)
	{
		return HasTarSignature(ReadHead(path, TarHeaderLength));
	}

	/// <summary>文件头是不是 zstd / LZ4 压缩流（这类外壳本身不加密，摊开之后里层通常还是容器）。</summary>
	public static bool HasCompressedSignature(string path) => DetectCompressedShell(path) != null;

	/// <summary>
	/// 认 zstd / LZ4 压缩外壳，返回对应的容器类型；不是压缩流时返回 null。
	/// </summary>
	/// <remarks>
	/// 两种格式都允许在真帧前面放若干个「跳过帧」（magic <c>0x184D2A50</c>~<c>0x184D2A5F</c>）：
	/// <c>lz4</c> 命令行工具用它记原始大小，zstd 用它放嵌入字典。真实资源里的 <c>夕三31.tar.lz4</c>
	/// 头 12 字节就是 <c>50 2A 4D 18 04 00 00 00 3A F9 00 00</c>，真帧从偏移 12 才开始，
	/// 只看头 4 字节会认不出来、整条级联就停在这一层。
	/// 跳过帧的载荷要读得进头部窗口（64 KB）才认得出；嵌入字典大到超出这个窗口的包按「认不出」处理，
	/// 级联停在压缩这一层——这种包在下载站资源里几乎见不到，为它每次多读几百 KB 不划算。
	/// </remarks>
	private static ContainerKind? DetectCompressedShell(string path)
	{
		byte[] head = ReadHead(path, CompressionHeadLength);
		int offset = SkipSkippableFrames(head);
		if (offset < 0)
		{
			return null;
		}
		ReadOnlySpan<byte> magic = head.AsSpan(offset);
		if (StartsWith(magic, ZstdSignature))
		{
			return ContainerKind.Zstd;
		}
		if (StartsWith(magic, Lz4Signature) || StartsWith(magic, Lz4LegacySignature))
		{
			return ContainerKind.Lz4;
		}
		return null;
	}

	/// <summary>
	/// 跳过 zstd / LZ4 的「跳过帧」，返回真正帧头在头部缓冲区里的偏移；跳过帧超出缓冲区时返回 -1。
	/// </summary>
	private static int SkipSkippableFrames(ReadOnlySpan<byte> head)
	{
		int offset = 0;
		for (int frames = 0; frames < MaxSkippableFrames; frames++)
		{
			if (offset + 8 > head.Length)
			{
				return -1;
			}
			uint magic = BinaryPrimitives.ReadUInt32LittleEndian(head[offset..]);
			if (magic is < SkippableFrameFirst or > SkippableFrameLast)
			{
				return offset;
			}
			uint size = BinaryPrimitives.ReadUInt32LittleEndian(head[(offset + 4)..]);
			long next = offset + 8L + size;
			if (next >= head.Length)
			{
				return -1;
			}
			offset = (int)next;
		}
		return -1;
	}

	/// <summary>字节头里的 257 字节处是不是 tar 的 magic。</summary>
	private static bool HasTarSignature(ReadOnlySpan<byte> head)
	{
		if (head.Length < TarHeaderLength)
		{
			return false;
		}
		return head.Slice(TarSignatureOffset).StartsWith(TarSignature) || IsV7TarHeader(head);
	}

	/// <summary>
	/// 老式 V7 tar 没有 magic（257 字节处全是 0），只能靠头部的校验和认：
	/// 把 148..156 这 8 字节当成空格、把整个 512 字节头加起来，正好等于头里记的八进制校验和。
	/// </summary>
	/// <remarks>
	/// 真实的资源里很常见（下载站用老工具打包），认不出来时整条级联就停在 tar 这一层；
	/// 校验和是 6 位八进制、还要和 512 字节的和相等，普通文件凑出来的概率可以忽略。
	/// </remarks>
	private static bool IsV7TarHeader(ReadOnlySpan<byte> head)
	{
		// 全 0 的块是 tar 的结尾标记，不是文件头。
		if (head.IndexOfAnyExcept((byte)0) < 0)
		{
			return false;
		}
		// typeflag 和 size 也要长得像 tar：前者是 '0'..'7' / '\0' 或 GNU 的扩展标记，后者是八进制。
		if (!IsTarTypeFlag(head[TarTypeFlagOffset])
			|| !TryParseTarOctal(head.Slice(TarSizeOffset, TarSizeLength), out _)
			|| !TryParseTarOctal(head.Slice(TarChecksumOffset, TarChecksumLength), out long stored))
		{
			return false;
		}
		long sum = 0;
		for (int i = 0; i < TarHeaderLength; i++)
		{
			// 校验和字段自己按空格算（V7 的约定）。
			sum += i >= TarChecksumOffset && i < TarChecksumOffset + TarChecksumLength ? 32 : head[i];
		}
		return sum == stored;
	}

	/// <summary>tar 的 typeflag 是不是合法值（V7 的 '0' / '\0' / '1' / '2'，GNU 和 POSIX 又多几个）。</summary>
	private static bool IsTarTypeFlag(byte flag)
	{
		return flag is 0 or (byte)'0' or (byte)'1' or (byte)'2' or (byte)'3' or (byte)'4' or (byte)'5'
			or (byte)'6' or (byte)'7' or (byte)'x' or (byte)'g' or (byte)'L' or (byte)'K' or (byte)'S';
	}

	/// <summary>
	/// 按八进制解析 tar 头里的数字字段。字段是 8 / 12 字节固定宽度，常见两种写法：
	/// 前面补 0（<c>%06o\0 </c>、7-Zip 的 <c>%07o\0</c>）和前面补空格，所以两种补位都要跳过，
	/// 遇到补位就说明数字到这儿结束了。
	/// </summary>
	private static bool TryParseTarOctal(ReadOnlySpan<byte> field, out long value)
	{
		value = 0;
		int digits = 0;
		foreach (byte b in field)
		{
			if (b is >= (byte)'0' and <= (byte)'7')
			{
				value = (value * 8) + (b - '0');
				digits++;
				continue;
			}
			if (b is 0 or (byte)' ')
			{
				if (digits == 0)
				{
					// 前导补位，接着找数字。
					continue;
				}
				break;
			}
			return false;
		}
		return digits > 0;
	}

	/// <summary>
	/// 在文件里扫尾部拼接的容器签名，返回第一个命中的位置（0 表示头部就是容器，交给调用方忽略）。
	/// </summary>
	/// <remarks>
	/// 扫的是整个文件：伪装成 mp4 的容器可以接在任意长的宿主后面（实测 mp4 头有 100 MB 级的），
	/// 只扫开头几十 MB 会漏。7z 签名 6 字节、RAR 签名 7 字节，视频数据里随机凑出来的概率可以忽略。
	/// </remarks>
	private static long FindTrailingSignature(string path)
	{
		try
		{
			using FileStream stream = File.OpenRead(path);
			long length = stream.Length;
			byte[] buffer = new byte[1 << 20];
			long position = 0;
			while (position < length)
			{
				stream.Seek(position, SeekOrigin.Begin);
				int read = stream.Read(buffer, 0, buffer.Length);
				if (read <= 0)
				{
					break;
				}
				int hit = FindSignature(buffer.AsSpan(0, read));
				if (hit >= 0)
				{
					long offset = position + hit;
					if (offset > 0)
					{
						return offset;
					}
				}
				// 保留 7 字节重叠，跨块边界的签名才不会漏；剩下的不够 7 字节就不必再读了，
				// 否则 step 会变成 0，原地打转。
				int step = read - (MaxSignatureLength - 1);
				if (step <= 0)
				{
					break;
				}
				position += step;
			}
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			// 读不了就当没有尾部容器。
		}
		return 0;
	}

	/// <summary>在缓冲区里找最早出现的容器签名，返回下标，没有时返回 -1。</summary>
	private static int FindSignature(ReadOnlySpan<byte> buffer)
	{
		int best = -1;
		foreach (byte[] signature in TrailingSignatures)
		{
			int index = buffer.IndexOf(signature);
			if (index >= 0 && (best < 0 || index < best))
			{
				best = index;
			}
		}
		return best;
	}

	/// <summary>指定位置是不是 7z 签名。</summary>
	private static bool IsSevenZAt(string path, long offset)
	{
		using FileStream stream = File.OpenRead(path);
		stream.Seek(offset, SeekOrigin.Begin);
		byte[] buffer = new byte[6];
		return ZipProbe.TryReadExactly(stream, buffer) && buffer.AsSpan().SequenceEqual(SevenZSignature);
	}
}
