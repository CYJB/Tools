#!/usr/bin/env -S dotnet --
#nullable enable

using System.Buffers.Binary;

/// <summary>
/// 一个 Apate 伪装文件的布局信息。
/// </summary>
/// <remarks>
/// Apate（v1.x）的伪装只改写文件头、不改动文件主体：<c>[面具头 L 字节][原文件第 L 字节起的内容]</c>，
/// 末尾再补上 <c>反序的原文件头（min(L, 原长) 字节）</c> 和 4 字节小端的 L。
/// 因此还原时不需要知道面具是什么，也不需要密码：只要读尾巴拿到 L 和反序的原文件头，
/// 把它翻回来写到开头、截掉尾巴就行。原文件比面具短时布局稍有不同（面具头后面直接跟反序头），
/// 见 <see cref="ApateDetector"/>。
/// </remarks>
public sealed class ApateInfo
{
	/// <summary>伪装后文件的总长度。</summary>
	public required long FileLength { get; init; }
	/// <summary>面具头长度（文件末尾 4 字节记的值）。</summary>
	public required int MaskLength { get; init; }
	/// <summary>反序的原文件头在文件里的起始偏移。</summary>
	public required long HeadBlockStart { get; init; }
	/// <summary>反序的原文件头长度：min(原文件长度, 面具头长度)。</summary>
	public required int HeadBlockLength { get; init; }
	/// <summary>还原后原文件的长度。</summary>
	public long OriginalLength => FileLength - ApateDetector.LengthFieldSize - MaskLength;
	/// <summary>原文件开头的一段字节（已经把反序翻回来），用于判断内容类型。</summary>
	public required byte[] OriginalHead { get; init; }
}

/// <summary>
/// Apate 伪装文件的识别与还原。
/// </summary>
/// <remarks>
/// 判断依据是尾巴里的长度 + 反序头还原出来的开头字节：长度必须落在 Apate 允许的范围内，
/// 还原出来的原文件头还要是已知的文件签名（ZIP / 7z / RAR / 各种媒体格式……），
/// 否则一个任意大文件的最后 4 字节很容易凑出一个「合法」的长度，会把普通文件误认成 Apate 伪装。
/// </remarks>
public static class ApateDetector
{
	/// <summary>文件末尾记录面具头长度的字段占几个字节。</summary>
	public const int LengthFieldSize = 4;

	/// <summary>Apate 允许的面具最大长度（源码里的 <c>2147483647 / 7</c>，约 300 MB）。</summary>
	public const int MaxMaskLength = int.MaxValue / 7;

	/// <summary>识别原文件类型时读多少字节的头。</summary>
	private const int HeadSampleLength = 512;

	/// <summary>读文件尾部的缓冲区长度。</summary>
	private const int ReadBufferLength = 64 * 1024;

	/// <summary>这个文件是不是 Apate 伪装过的。</summary>
	public static bool IsApate(string path) => TryRead(path, out _);

	/// <summary>
	/// 识别 Apate 伪装文件并读出还原所需的信息；不是的话返回 false。
	/// </summary>
	public static bool TryRead(string path, out ApateInfo info)
	{
		info = null!;
		try
		{
			using FileStream stream = File.OpenRead(path);
			return TryRead(stream, out info);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	/// <summary>在已经打开的流上识别 Apate 伪装文件。</summary>
	private static bool TryRead(FileStream stream, out ApateInfo info)
	{
		info = null!;
		long length = stream.Length;
		if (length <= LengthFieldSize + 1)
		{
			return false;
		}
		// 末尾 4 字节：面具头长度（小端 int32）。
		byte[] lengthBytes = new byte[LengthFieldSize];
		stream.Seek(length - LengthFieldSize, SeekOrigin.Begin);
		if (!ReadExactly(stream, lengthBytes))
		{
			return false;
		}
		int maskLength = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
		if (maskLength <= 0 || maskLength > MaxMaskLength)
		{
			return false;
		}
		long originalLength = length - LengthFieldSize - maskLength;
		if (originalLength <= 0)
		{
			return false;
		}
		// 反序的原文件头长度 = min(原长, 面具长)。它的位置分两种情况：
		// 原文件够长时紧挨着末尾 4 字节；原文件比面具短时贴在面具头后面。
		int headBlockLength = (int)Math.Min(originalLength, maskLength);
		long headBlockStart = originalLength >= maskLength
			? length - LengthFieldSize - maskLength
			: maskLength;
		int sampleLength = Math.Min(HeadSampleLength, headBlockLength);
		// 原文件的开头在反序块的最末尾：读那一段再翻回来就是。
		byte[] sample = new byte[sampleLength];
		stream.Seek(headBlockStart + headBlockLength - sampleLength, SeekOrigin.Begin);
		if (!ReadExactly(stream, sample))
		{
			return false;
		}
		Array.Reverse(sample);
		// 反序头里的字节要真的是某种文件的头。只看长度的话，大文件最后 4 字节凑出合法长度的概率
		// 不低（几 GB 的文件接近必然），会把普通文件误认成伪装——真实的 mp4 恰好又常带着
		// 「像面具」的 ftyp 头，所以不能拿面具头当正面证据。
		if (GetExtension(sample).Length == 0)
		{
			return false;
		}
		info = new ApateInfo
		{
			FileLength = length,
			MaskLength = maskLength,
			HeadBlockStart = headBlockStart,
			HeadBlockLength = headBlockLength,
			OriginalHead = sample,
		};
		return true;
	}

	/// <summary>
	/// 按还原出来的原文件头猜扩展名，认不出来时返回空串。
	/// </summary>
	public static string GetExtension(ReadOnlySpan<byte> head)
	{
		if (StartsWith(head, "PK\x03\x04"u8) || StartsWith(head, "PK\x05\x06"u8) || StartsWith(head, "PK\x07\x08"u8))
		{
			return ".zip";
		}
		if (StartsWith(head, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]))
		{
			return ".7z";
		}
		if (StartsWith(head, "Rar!\x1A\x07"u8))
		{
			return ".rar";
		}
		if (head.Length >= 257 + 5 && head.Slice(257, 5).SequenceEqual("ustar"u8))
		{
			return ".tar";
		}
		if (StartsWith(head, [0x28, 0xB5, 0x2F, 0xFD]))
		{
			return ".zst";
		}
		if (StartsWith(head, [0x04, 0x22, 0x4D, 0x18]) || StartsWith(head, [0x02, 0x21, 0x4C, 0x18]))
		{
			return ".lz4";
		}
		if (StartsWith(head, [0x1F, 0x8B, 0x08]))
		{
			return ".gz";
		}
		if (StartsWith(head, [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00]))
		{
			return ".xz";
		}
		if (StartsWith(head, "BZh"u8))
		{
			return ".bz2";
		}
		if (StartsWith(head, "%PDF-"u8))
		{
			return ".pdf";
		}
		if (StartsWith(head, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
		{
			return ".png";
		}
		if (StartsWith(head, [0xFF, 0xD8, 0xFF]))
		{
			return ".jpg";
		}
		if (StartsWith(head, "GIF87a"u8) || StartsWith(head, "GIF89a"u8))
		{
			return ".gif";
		}
		if (StartsWith(head, "RIFF"u8) && head.Length >= 12)
		{
			if (head.Slice(8, 4).SequenceEqual("WEBP"u8))
			{
				return ".webp";
			}
			if (head.Slice(8, 4).SequenceEqual("WAVE"u8))
			{
				return ".wav";
			}
			if (head.Slice(8, 4).SequenceEqual("AVI "u8))
			{
				return ".avi";
			}
			return ".riff";
		}
		if (head.Length >= 8 && head.Slice(4, 4).SequenceEqual("ftyp"u8))
		{
			return ".mp4";
		}
		if (StartsWith(head, [0x1A, 0x45, 0xDF, 0xA3]))
		{
			return ".mkv";
		}
		if (StartsWith(head, "fLaC"u8))
		{
			return ".flac";
		}
		if (StartsWith(head, "OggS"u8))
		{
			return ".ogg";
		}
		if (StartsWith(head, "ID3"u8))
		{
			return ".mp3";
		}
		if (StartsWith(head, [0x7F, 0x45, 0x4C, 0x46]))
		{
			// ELF 本身没有常见的扩展名，但这个签名够长，能用来确认确实是 Apate 包装。
			return ".elf";
		}
		if (StartsWith(head, [0x00, 0x00, 0x01, 0x00]))
		{
			return ".ico";
		}
		if (StartsWith(head, [0x49, 0x49, 0x2A, 0x00]) || StartsWith(head, [0x4D, 0x4D, 0x00, 0x2A]))
		{
			return ".tif";
		}
		if (StartsWith(head, "SQLite format 3\0"u8))
		{
			return ".sqlite";
		}
		return "";
	}

	/// <summary>
	/// 还原 Apate 伪装文件，把原文件写到 <paramref name="destination"/>。
	/// </summary>
	/// <remarks>按块读写，内存占用跟文件大小无关；反序写在末尾的头要倒着读，所以需要按偏移跳着读。</remarks>
	public static async Task RevealAsync(string source, string destination, ApateInfo info,
		CancellationToken cancellationToken = default)
	{
		await using FileStream input = File.OpenRead(source);
		await using FileStream output = new(destination, FileMode.Create, FileAccess.Write, FileShare.None,
			ReadBufferLength, useAsync: true);
		// 先写原文件头：反序块倒着读、翻回来。
		byte[] buffer = new byte[ReadBufferLength];
		long position = info.HeadBlockStart + info.HeadBlockLength;
		while (position > info.HeadBlockStart)
		{
			cancellationToken.ThrowIfCancellationRequested();
			int count = (int)Math.Min(buffer.Length, position - info.HeadBlockStart);
			position -= count;
			input.Seek(position, SeekOrigin.Begin);
			if (!ReadExactly(input, buffer.AsSpan(0, count)))
			{
				throw new IOException("Apate 伪装文件不完整：读不到原文件头");
			}
			Array.Reverse(buffer, 0, count);
			await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
		}
		// 原文件比面具长时，中间那段（原文件第 L 字节之后）原样保留，只是位置往前挪了 L 字节。
		long skip = info.OriginalLength > info.MaskLength ? info.MaskLength : info.OriginalLength;
		long remaining = info.OriginalLength - skip;
		if (remaining > 0)
		{
			input.Seek(skip, SeekOrigin.Begin);
			await CopyRangeAsync(input, output, remaining, buffer, cancellationToken);
		}
	}

	/// <summary>把指定长度的数据从输入流搬到输出流。</summary>
	private static async Task CopyRangeAsync(Stream input, Stream output, long length, byte[] buffer,
		CancellationToken cancellationToken)
	{
		long remaining = length;
		while (remaining > 0)
		{
			cancellationToken.ThrowIfCancellationRequested();
			int want = (int)Math.Min(buffer.Length, remaining);
			int read = await input.ReadAsync(buffer.AsMemory(0, want), cancellationToken);
			if (read <= 0)
			{
				throw new IOException("Apate 伪装文件不完整：数据提前结束");
			}
			await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
			remaining -= read;
		}
	}

	/// <summary>头部是否以指定字节序列开头。</summary>
	private static bool StartsWith(ReadOnlySpan<byte> head, ReadOnlySpan<byte> signature)
	{
		return head.Length >= signature.Length && head[..signature.Length].SequenceEqual(signature);
	}

	/// <summary>尽量读满缓冲区。</summary>
	private static bool ReadExactly(Stream stream, Span<byte> buffer)
	{
		int read = 0;
		while (read < buffer.Length)
		{
			int n = stream.Read(buffer[read..]);
			if (n <= 0)
			{
				return false;
			}
			read += n;
		}
		return true;
	}
}
