using System.Text;

namespace AutoDecryptTests;

/// <summary>
/// ZIP 信封的结构解析与 WinZip AES / ZipCrypto 解密。
/// </summary>
/// <remarks>
/// 夹具都是 7-Zip 生成的（见 fixtures/generate.ps1），这里断言的是文档里写的结构：
/// 偏移布局（绝对 / 相对 / 只打了 EOCD 补丁）、AES 强度、真压缩方法、口令校验值和 HMAC。
/// </remarks>
public sealed class ZipEnvelopeTests
{
	private const string Password256 = "Aes256-Fix";
	private const string Password128 = "Aes128-Fix";
	private const string PasswordCrypto = "ZipCrypto-Fix";

	/// <summary>绝对偏移布局：中央目录里记的就是文件绝对偏移，EOCD 后面还跟着 PDF 尾巴。</summary>
	[Fact]
	public void ReadsAbsoluteOffsetEnvelope()
	{
		ZipEnvelope? envelope = ZipProbe.TryRead(TestPaths.Fixture("envelope/aes256.pdf"));
		Assert.NotNull(envelope);
		Assert.Equal(0, envelope!.Shift);
		Assert.True(envelope.HasAes);
		Assert.Equal(256, envelope.AesBits);
		Assert.Equal(2, envelope.Members.Count);
		Assert.All(envelope.Members, m => Assert.Equal("abs", m.Layout));
		Assert.All(envelope.Members, m => Assert.Equal(ZipEnvelope.AesMethod, m.Method));
		// STORED：密文比明文多出「盐 + 校验值 + MAC」这 28 字节。
		ZipMember readme = envelope.Members.Single(m => m.Name == "readme.txt");
		Assert.Equal(readme.UncompressedSize + 28, readme.CompressedSize);
		Assert.Equal(16, readme.AesSaltSize);
	}

	/// <summary>相对偏移布局：ZIP 是原样拼在宿主后面的，偏移要整体加宿主长度。</summary>
	[Fact]
	public void ReadsRelativeOffsetEnvelope()
	{
		ZipEnvelope? envelope = ZipProbe.TryRead(TestPaths.Fixture("envelope/aes128.jpg"));
		Assert.NotNull(envelope);
		Assert.True(envelope!.Shift > 0);
		Assert.Equal(128, envelope.AesBits);
		ZipMember member = Assert.Single(envelope.Members);
		Assert.Equal("rel", member.Layout);
		// 成员是真正压缩过的：压缩后比明文小。
		Assert.Equal(8, member.RealMethod);
		Assert.True(member.CompressedSize < member.UncompressedSize);
		Assert.Equal(8, member.AesSaltSize);
	}

	/// <summary>只给 EOCD 打了补丁的布局：偏移全都对不上，只能按签名物理扫描。</summary>
	[Fact]
	public void FallsBackToPhysicalScan()
	{
		ZipEnvelope? envelope = ZipProbe.TryRead(TestPaths.Fixture("envelope/mixed.pdf"));
		Assert.NotNull(envelope);
		Assert.NotEmpty(envelope!.Members);
		Assert.All(envelope.Members, m => Assert.Equal("scan", m.Layout));
		Assert.All(envelope.Members, m => Assert.True(m.DataOffset > 0));
	}

	/// <summary>AES-256 + STORED：解出来就是原始字节，含子目录成员。</summary>
	[Fact]
	public void ExtractsAes256Members()
	{
		string workspace = TestPaths.NewWorkspace("aes256");
		try
		{
			ZipEnvelope envelope = ZipProbe.TryRead(TestPaths.Fixture("envelope/aes256.pdf"))!;
			string output = Path.Combine(workspace, "out");
			ZipExtractResult result = ZipExtractor.Extract(envelope, TestPaths.Fixture("envelope/aes256.pdf"),
				[Password256], output);

			Assert.Equal(Password256, result.Password);
			Assert.Equal(2, result.Files.Count);
			Assert.Equal("auto-decrypt fixture payload v1", File.ReadAllText(Path.Combine(output, "readme.txt")));
			Assert.Equal("second member", File.ReadAllText(Path.Combine(output, "docs", "second.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>AES-128 + DEFLATE：先解密再解压。</summary>
	[Fact]
	public void ExtractsDeflatedAes128Member()
	{
		string workspace = TestPaths.NewWorkspace("aes128");
		try
		{
			ZipEnvelope envelope = ZipProbe.TryRead(TestPaths.Fixture("envelope/aes128.jpg"))!;
			string output = Path.Combine(workspace, "out");
			ZipExtractResult result = ZipExtractor.Extract(envelope, TestPaths.Fixture("envelope/aes128.jpg"),
				[Password128], output);

			Assert.Equal(Password128, result.Password);
			string text = File.ReadAllText(Assert.Single(result.Files));
			Assert.Equal(2000, text.Length);
			Assert.Equal(new string('A', 2000), text);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>未加密的信封不需要密码，也不应该把任何密码记成「有效」。</summary>
	[Fact]
	public void ExtractsPlainEnvelopeWithoutPassword()
	{
		string workspace = TestPaths.NewWorkspace("plain");
		try
		{
			ZipEnvelope envelope = ZipProbe.TryRead(TestPaths.Fixture("envelope/plain.pdf"))!;
			Assert.False(envelope.HasEncryption);
			string output = Path.Combine(workspace, "out");
			ZipExtractResult result = ZipExtractor.Extract(envelope, TestPaths.Fixture("envelope/plain.pdf"),
				[], output);

			Assert.Null(result.Password);
			Assert.Equal("auto-decrypt fixture payload v1", File.ReadAllText(Path.Combine(output, "readme.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>密码不对时要在写盘之前就失败（靠 2 字节口令校验值）。</summary>
	[Fact]
	public void RejectsWrongPassword()
	{
		string workspace = TestPaths.NewWorkspace("wrong");
		try
		{
			ZipEnvelope envelope = ZipProbe.TryRead(TestPaths.Fixture("envelope/aes256.pdf"))!;
			string output = Path.Combine(workspace, "out");
			ZipPasswordException error = Assert.Throws<ZipPasswordException>(() =>
				ZipExtractor.Extract(envelope, TestPaths.Fixture("envelope/aes256.pdf"), ["not-the-password"], output));
			Assert.False(error.NeedsPassword);
			Assert.False(Directory.Exists(output) && Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories).Any());
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>一个候选密码都没有时要明确说「需要密码」。</summary>
	[Fact]
	public void ReportsMissingPassword()
	{
		ZipEnvelope envelope = ZipProbe.TryRead(TestPaths.Fixture("envelope/aes256.pdf"))!;
		ZipPasswordException error = Assert.Throws<ZipPasswordException>(() =>
			ZipExtractor.Extract(envelope, TestPaths.Fixture("envelope/aes256.pdf"), [],
				Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
		Assert.True(error.NeedsPassword);
	}

	/// <summary>改一个字节的密文，HMAC 必须报错（不能静默输出坏文件）。</summary>
	[Fact]
	public void DetectsTamperedCiphertext()
	{
		string workspace = TestPaths.NewWorkspace("tamper");
		try
		{
			string path = TestPaths.CopyFixture(workspace, "envelope/aes256.pdf");
			ZipEnvelope envelope = ZipProbe.TryRead(path)!;
			ZipMember member = envelope.Members.First(m => m.Name == "readme.txt");
			using (FileStream stream = new(path, FileMode.Open, FileAccess.ReadWrite))
			{
				// 跳过盐和 2 字节校验值，改密文中间的一个字节。
				long position = member.DataOffset + member.AesSaltSize + 2 + 5;
				stream.Seek(position, SeekOrigin.Begin);
				int value = stream.ReadByte();
				stream.Seek(position, SeekOrigin.Begin);
				stream.WriteByte((byte)(value ^ 0xFF));
			}
			ZipEnvelope tampered = ZipProbe.TryRead(path)!;
			Assert.Throws<ZipIntegrityException>(() =>
				ZipExtractor.Extract(tampered, path, [Password256], Path.Combine(workspace, "out")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 伪装成 mp4 的 ZIP64 容器：条目大小是 0xFFFFFFFF 的占位值（真实大小在 ZIP64 扩展字段里），
	/// ZIP64 的「记录 + 定位器」夹在中央目录和 EOCD 之间，EOCD 后面还有垃圾和一个空的 mdat box。
	/// </summary>
	[Fact]
	public void ReadsZip64DisguisedMp4()
	{
		const string path = "disguise/mp4-zip64.mp4";
		ZipEnvelope? envelope = ZipProbe.TryRead(TestPaths.Fixture(path));
		Assert.NotNull(envelope);
		Assert.False(envelope!.HasEncryption);
		Assert.True(envelope.Shift > 0);
		Assert.Equal(2, envelope.Members.Count);
		Assert.All(envelope.Members, m => Assert.Equal("rel", m.Layout));
		// 大小来自 ZIP64 扩展字段，不是 0xFFFFFFFF。
		ZipMember readme = envelope.Members.Single(m => m.Name == "readme.txt");
		Assert.Equal(31, readme.UncompressedSize);
		Assert.Equal(31, readme.CompressedSize);

		string workspace = TestPaths.NewWorkspace("zip64");
		try
		{
			string output = Path.Combine(workspace, "out");
			ZipExtractResult result = ZipExtractor.Extract(envelope, TestPaths.Fixture(path), [], output);
			Assert.Null(result.Password);
			Assert.Equal("auto-decrypt fixture payload v1", File.ReadAllText(Path.Combine(output, "readme.txt")));
			Assert.Equal("second member", File.ReadAllText(Path.Combine(output, "docs", "second.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>没有 ZIP64 尾巴的普通信封不能因为多试了几个中央目录位置而认错。</summary>
	[Fact]
	public void ReadsPlainEnvelopeWithoutZip64()
	{
		ZipEnvelope? envelope = ZipProbe.TryRead(TestPaths.Fixture("envelope/aes128.jpg"));
		Assert.NotNull(envelope);
		ZipMember member = Assert.Single(envelope!.Members);
		Assert.Equal("docs/big.txt", member.Name);
	}

	/// <summary>传统 ZipCrypto：STORED 和 DEFLATE 两种成员都要能解。</summary>
	[Fact]
	public void ExtractsZipCryptoMembers()
	{
		const string path = "zipcrypto/zipcrypto.zip";
		ZipEnvelope? envelope = ZipProbe.TryRead(TestPaths.Fixture(path));
		Assert.NotNull(envelope);
		Assert.True(envelope!.HasEncryption);
		Assert.False(envelope.HasAes);
		Assert.All(envelope.Members, m => Assert.True(m.IsZipCrypto));
		Assert.Contains("ZipCrypto", envelope.Describe());

		string workspace = TestPaths.NewWorkspace("zipcrypto");
		try
		{
			string output = Path.Combine(workspace, "out");
			ZipExtractResult result = ZipExtractor.Extract(envelope, TestPaths.Fixture(path), [PasswordCrypto], output);
			Assert.Equal(PasswordCrypto, result.Password);
			Assert.Equal("auto-decrypt fixture payload v1", File.ReadAllText(Path.Combine(output, "readme.txt")));
			Assert.Equal(new string('A', 2000), File.ReadAllText(Path.Combine(output, "docs", "big.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>ZipCrypto 密码不对时要在写盘之前就失败（靠加密头里那 1 字节校验）。</summary>
	[Fact]
	public void RejectsWrongZipCryptoPassword()
	{
		const string path = "zipcrypto/zipcrypto.zip";
		ZipEnvelope envelope = ZipProbe.TryRead(TestPaths.Fixture(path))!;
		string workspace = TestPaths.NewWorkspace("zipcrypto-wrong");
		try
		{
			string output = Path.Combine(workspace, "out");
			ZipPasswordException error = Assert.Throws<ZipPasswordException>(() =>
				ZipExtractor.Extract(envelope, TestPaths.Fixture(path), ["not-the-password"], output));
			Assert.False(error.NeedsPassword);
			Assert.False(Directory.Exists(output) && Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories).Any());
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>AE-2 的密钥长度是盐长度的两倍，写错会导致口令校验失败。</summary>
	[Fact]
	public void DerivesAesKeySizeFromSalt()
	{
		ZipEnvelope envelope = ZipProbe.TryRead(TestPaths.Fixture("envelope/aes256.pdf"))!;
		ZipMember member = envelope.Members.First(m => m.Name == "readme.txt");
		Assert.Equal(16, member.AesSaltSize);
		Assert.Equal(32, member.AesKeySize);
		Assert.Equal(28, member.AesOverhead);
	}
}
