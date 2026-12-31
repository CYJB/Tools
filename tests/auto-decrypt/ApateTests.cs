namespace AutoDecryptTests;

/// <summary>
/// Apate 伪装文件的识别与还原。
/// </summary>
/// <remarks>
/// 夹具按 Apate v1.x 的布局生成（见 fixtures/generate.ps1）：结尾 4 字节是面具长度，
/// 面具头后面是原文件从第 L 字节开始的主体，末尾补反序的原文件头。
/// 原文件比面具短时布局不同，有自己的夹具 `apate/short.mp4`。
/// </remarks>
public sealed class ApateTests
{
	/// <summary>普通的 Apate 伪装：还原出 ZIP，扩展名按还原出来的内容猜。</summary>
	[Fact]
	public void ReadsDisguisedZip()
	{
		Assert.True(ApateDetector.TryRead(TestPaths.Fixture("apate/disguised.mp4"), out ApateInfo info));
		Assert.Equal(32, info.MaskLength);
		Assert.Equal(".zip", ApateDetector.GetExtension(info.OriginalHead));
		Assert.True(info.OriginalLength > info.MaskLength);
		// 反序头翻回来之后就是 ZIP 局部头。
		Assert.Equal("PK\x03\x04"u8.ToArray(), info.OriginalHead[..4]);
	}

	/// <summary>还原出来的内容要重新是一个完整的 ZIP（夹具里的原文件就是 ZipCrypto 的 ZIP）。</summary>
	[Fact]
	public async Task RevealsOriginalBytes()
	{
		string workspace = TestPaths.NewWorkspace("apate-reveal");
		try
		{
			string source = TestPaths.Fixture("apate/disguised.mp4");
			Assert.True(ApateDetector.TryRead(source, out ApateInfo info));
			string destination = Path.Combine(workspace, "restored.zip");
			await ApateDetector.RevealAsync(source, destination, info);

			Assert.Equal("PK\x03\x04"u8.ToArray(), File.ReadAllBytes(destination)[..4]);
			Assert.Equal(info.OriginalLength, new FileInfo(destination).Length);
			ZipEnvelope? envelope = ZipProbe.TryRead(destination);
			Assert.NotNull(envelope);
			Assert.Contains(envelope!.Members, m => m.Name == "readme.txt");
			Assert.Contains(envelope.Members, m => m.Name == "docs/big.txt");
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>原文件比面具短：整个原文件都反序贴在面具后面，还原后长度也对得上。</summary>
	[Fact]
	public async Task RevealsShortOriginal()
	{
		string workspace = TestPaths.NewWorkspace("apate-short");
		try
		{
			string source = TestPaths.Fixture("apate/short.mp4");
			Assert.True(ApateDetector.TryRead(source, out ApateInfo info));
			Assert.True(info.OriginalLength < info.MaskLength);
			Assert.Equal(6, info.OriginalLength);
			Assert.Equal(".gif", ApateDetector.GetExtension(info.OriginalHead));
			string destination = Path.Combine(workspace, "restored");
			await ApateDetector.RevealAsync(source, destination, info);

			Assert.Equal("GIF89a", File.ReadAllText(destination));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 普通文件最后 4 字节凑出一个合法长度不能算 Apate：反序头还原出来不是已知文件头，要拒绝。
	/// </summary>
	[Fact]
	public void RejectsPlainFileWithLengthLikeTail()
	{
		string workspace = TestPaths.NewWorkspace("apate-plain");
		try
		{
			byte[] bytes = new byte[64];
			for (int i = 0; i < bytes.Length; i++)
			{
				bytes[i] = (byte)((i * 7) + 3);
			}
			BitConverter.TryWriteBytes(bytes.AsSpan(bytes.Length - 4, 4), 16);
			string path = Path.Combine(workspace, "plain.bin");
			File.WriteAllBytes(path, bytes);

			Assert.False(ApateDetector.IsApate(path));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}
}
