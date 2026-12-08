using System.Text;

namespace NovelTests;

/// <summary>
/// 文本编码识别的单元测试。
/// </summary>
public class ReaderTests
{
	private static string WriteTemp(byte[] bytes)
	{
		string path = Path.Combine(Path.GetTempPath(), $"novel-reader-{Guid.NewGuid():N}.txt");
		File.WriteAllBytes(path, bytes);
		return path;
	}

	[Fact]
	public void Read_DetectsUtf8WithBom()
	{
		string path = WriteTemp(new UTF8Encoding(true).GetPreamble()
			.Concat(new UTF8Encoding(false).GetBytes("第一章\r\n正文")).ToArray());
		try
		{
			NovelTextFile file = NovelReader.Read(path);
			Assert.Equal("UTF-8 (BOM)", file.EncodingName);
			Assert.True(file.Certain);
			Assert.Equal(["第一章", "正文"], file.Lines);
		}
		finally
		{
			File.Delete(path);
		}
	}

	[Fact]
	public void Read_DetectsUtf8WithoutBom()
	{
		string path = WriteTemp(new UTF8Encoding(false).GetBytes("第一章\n正文"));
		try
		{
			NovelTextFile file = NovelReader.Read(path);
			Assert.Equal("UTF-8", file.EncodingName);
			Assert.True(file.Certain);
			Assert.Equal(["第一章", "正文"], file.Lines);
		}
		finally
		{
			File.Delete(path);
		}
	}

	[Fact]
	public void Read_FallsBackToGb18030()
	{
		CodePages.RegisterGBK();
		string path = WriteTemp(Encoding.GetEncoding(936).GetBytes("第一章\n正文"));
		try
		{
			NovelTextFile file = NovelReader.Read(path);
			Assert.Equal("GB18030", file.EncodingName);
			Assert.False(file.Certain);
			Assert.Equal(["第一章", "正文"], file.Lines);
		}
		finally
		{
			File.Delete(path);
		}
	}

	[Fact]
	public void Read_DetectsUtf16WithBom()
	{
		string path = WriteTemp(new UnicodeEncoding(false, true).GetPreamble()
			.Concat(new UnicodeEncoding(false, false).GetBytes("第一章\n正文")).ToArray());
		try
		{
			NovelTextFile file = NovelReader.Read(path);
			Assert.Equal("UTF-16LE (BOM)", file.EncodingName);
			Assert.Equal(["第一章", "正文"], file.Lines);
		}
		finally
		{
			File.Delete(path);
		}
	}

	[Fact]
	public void Read_HonorsForcedEncoding()
	{
		CodePages.RegisterGBK();
		string path = WriteTemp(Encoding.GetEncoding(936).GetBytes("第一章"));
		try
		{
			NovelTextFile file = NovelReader.Read(path, "gbk");
			Assert.Equal("GBK", file.EncodingName);
			Assert.Equal(["第一章"], file.Lines);
		}
		finally
		{
			File.Delete(path);
		}
	}
}
