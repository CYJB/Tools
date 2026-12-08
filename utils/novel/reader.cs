#!/usr/bin/env -S dotnet --
#:include ../code-pages.cs
#nullable enable

using System.Text;

/// <summary>
/// 读取到的文本文件。
/// </summary>
/// <param name="Lines">按行拆开的文本（不含换行符）。</param>
/// <param name="EncodingName">识别到的编码名称，用于显示。</param>
/// <param name="Certain">编码是否可信；按 GB18030 兜底时不可信，可以询问用户。</param>
public sealed record NovelTextFile(string[] Lines, string EncodingName, bool Certain);

/// <summary>
/// 小说文本的读取与编码识别。
/// </summary>
public static class NovelReader
{
	/// <summary>
	/// 交互式询问编码时可以选的常见编码。
	/// </summary>
	public static readonly string[] CommonEncodings = ["UTF-8", "GB18030", "GBK", "Big5", "UTF-16LE"];

	/// <summary>
	/// 读取指定的文本文件。
	/// </summary>
	/// <param name="path">文件路径。</param>
	/// <param name="encoding">强制使用的编码；为空时自动识别。</param>
	public static NovelTextFile Read(string path, string? encoding = null)
	{
		byte[] bytes = File.ReadAllBytes(path);
		string text;
		string name;
		bool certain = true;
		if (!string.IsNullOrWhiteSpace(encoding))
		{
			Encoding forced = GetEncoding(encoding);
			text = forced.GetString(bytes);
			name = GetDisplayName(forced);
		}
		else if (TryReadBom(bytes, out Encoding bomEncoding, out int bomLength, out string bomName))
		{
			text = bomEncoding.GetString(bytes, bomLength, bytes.Length - bomLength);
			name = bomName;
		}
		else
		{
			try
			{
				// 严格的 UTF-8 解码，遇到非法字节会抛异常，这样才可以安全地回退到 GB18030。
				text = new UTF8Encoding(false, true).GetString(bytes);
				name = "UTF-8";
			}
			catch (DecoderFallbackException)
			{
				CodePages.RegisterGBK();
				text = Encoding.GetEncoding(54936).GetString(bytes);
				name = "GB18030";
				certain = false;
			}
		}
		return new NovelTextFile(SplitLines(text), name, certain);
	}

	/// <summary>
	/// 按名称获取编码。
	/// </summary>
	/// <param name="name">编码名称，例如 <c>utf-8</c>、<c>gb18030</c>、<c>big5</c>。</param>
	public static Encoding GetEncoding(string name)
	{
		string value = name.Trim().ToLowerInvariant();
		switch (value)
		{
			case "utf-8" or "utf8":
				return new UTF8Encoding(false);
			case "utf-16" or "utf16" or "unicode":
				return new UnicodeEncoding(false, false);
			case "utf-16be" or "unicodebe":
				return new UnicodeEncoding(true, false);
		}
		CodePages.RegisterGBK();
		return value switch
		{
			"gbk" or "cp936" or "gb2312" => Encoding.GetEncoding(936),
			"gb18030" => Encoding.GetEncoding(54936),
			"big5" or "big5-hkscs" => Encoding.GetEncoding(950),
			_ => Encoding.GetEncoding(name),
		};
	}

	/// <summary>
	/// 按行拆分文本，兼容 CRLF、LF 和 CR。
	/// </summary>
	private static string[] SplitLines(string text)
	{
		text = text.Replace("\r\n", "\n").Replace('\r', '\n');
		return text.Split('\n');
	}

	/// <summary>
	/// 返回编码的显示名称。
	/// </summary>
	private static string GetDisplayName(Encoding encoding)
	{
		return encoding.CodePage switch
		{
			65001 => "UTF-8",
			1200 => "UTF-16LE",
			1201 => "UTF-16BE",
			936 => "GBK",
			54936 => "GB18030",
			950 => "Big5",
			_ => encoding.WebName.ToUpperInvariant(),
		};
	}

	/// <summary>
	/// 识别 BOM。
	/// </summary>
	private static bool TryReadBom(byte[] bytes, out Encoding encoding, out int length, out string name)
	{
		if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
		{
			encoding = new UTF32Encoding(false, true);
			length = 4;
			name = "UTF-32LE (BOM)";
			return true;
		}
		if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
		{
			encoding = new UTF32Encoding(true, true);
			length = 4;
			name = "UTF-32BE (BOM)";
			return true;
		}
		if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
		{
			encoding = new UTF8Encoding(true);
			length = 3;
			name = "UTF-8 (BOM)";
			return true;
		}
		if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
		{
			encoding = new UnicodeEncoding(false, true);
			length = 2;
			name = "UTF-16LE (BOM)";
			return true;
		}
		if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
		{
			encoding = new UnicodeEncoding(true, true);
			length = 2;
			name = "UTF-16BE (BOM)";
			return true;
		}
		encoding = Encoding.UTF8;
		length = 0;
		name = "";
		return false;
	}
}
