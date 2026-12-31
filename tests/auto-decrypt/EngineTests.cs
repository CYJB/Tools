namespace AutoDecryptTests;

/// <summary>
/// 批量解密引擎：密码猜测、历史记录、级联、7z 分卷、ZipCrypto、ZIP 分卷。
/// </summary>
public sealed class EngineTests
{
	private const string Password256 = "Aes256-Fix";
	private const string SevenZipPassword = "SevenZip-Fix";
	private const string PasswordCrypto = "ZipCrypto-Fix";

	/// <summary>命令行给的密码按顺序试，命中的记进历史。</summary>
	[Fact]
	public async Task DecryptsWithGivenPassword()
	{
		string workspace = TestPaths.NewWorkspace("engine-given");
		try
		{
			TestPaths.CopyFixture(workspace, "envelope/aes256.pdf");
			PasswordBook book = new();
			AutoDecryptReport report = await RunAsync(workspace, book, ["not-it", Password256]);

			Assert.Equal(1, report.Succeeded);
			Assert.Equal(0, report.Failed);
			Assert.Equal(1, report.Remembered);
			Assert.Equal(Password256, book.History[0].Password);
			Assert.Equal(1, book.History[0].Uses);
			Assert.Equal("auto-decrypt fixture payload v1",
				File.ReadAllText(Path.Combine(workspace, "_out", "aes256", "readme.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>不传密码时用历史密码猜，且不重复记录。</summary>
	[Fact]
	public async Task GuessesFromHistory()
	{
		string workspace = TestPaths.NewWorkspace("engine-history");
		try
		{
			TestPaths.CopyFixture(workspace, "envelope/aes256.pdf");
			PasswordBook book = new([new PasswordUsage { Password = Password256 }]);
			AutoDecryptReport report = await RunAsync(workspace, book, []);

			Assert.Equal(1, report.Succeeded);
			Assert.Equal(0, report.Remembered);
			Assert.Single(book.History);
			// 历史里的密码再命中一次，只加次数，不算新密码。
			Assert.Equal(1, book.History[0].Uses);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>没有任何候选密码时失败，并给出「需要密码」的提示。</summary>
	[Fact]
	public async Task FailsWithoutPassword()
	{
		string workspace = TestPaths.NewWorkspace("engine-nopwd");
		try
		{
			TestPaths.CopyFixture(workspace, "envelope/aes256.pdf");
			PasswordBook book = new();
			AutoDecryptReport report = await RunAsync(workspace, book, []);

			Assert.Equal(1, report.Failed);
			Assert.Contains("需要密码", report.Rows[0].Note);
			Assert.Empty(book.History);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>未加密的信封不需要密码，也不该被记成「密码有效」。</summary>
	[Fact]
	public async Task DecryptsWithoutPasswordAndDoesNotRemember()
	{
		string workspace = TestPaths.NewWorkspace("engine-plain");
		try
		{
			TestPaths.CopyFixture(workspace, "envelope/plain.pdf");
			PasswordBook book = new();
			AutoDecryptReport report = await RunAsync(workspace, book, ["随便给一个"]);

			Assert.Equal(1, report.Succeeded);
			Assert.Equal(0, report.Remembered);
			Assert.Empty(book.History);
			Assert.Equal("（无需密码）", report.Rows[0].Password);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>一个目录里混着不同加密方式，各自按自己的方式解。</summary>
	[SevenZFact]
	public async Task HandlesMixedMechanisms()
	{
		string workspace = TestPaths.NewWorkspace("engine-mixed");
		try
		{
			TestPaths.CopyFixture(workspace, "envelope/aes256.pdf");
			TestPaths.CopyFixture(workspace, "volumes/secret.7z.001");
			TestPaths.CopyFixture(workspace, "volumes/secret.7z.002");
			PasswordBook book = new();
			AutoDecryptReport report = await RunAsync(workspace, book, [SevenZipPassword, Password256]);

			Assert.Equal(2, report.Succeeded);
			Assert.Equal(0, report.Failed);
			Assert.Contains("volume payload one",
				File.ReadAllText(Directory.GetFiles(Path.Combine(workspace, "_out", "secret"), "readme.txt",
					SearchOption.AllDirectories).Single()));
			Assert.True(File.Exists(Path.Combine(workspace, "_out", "aes256", "readme.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>标准命名的 7z 分卷。</summary>
	[SevenZFact]
	public async Task ExtractsSevenZipVolumes()
	{
		string workspace = TestPaths.NewWorkspace("engine-volumes");
		try
		{
			TestPaths.CopyFixture(workspace, "volumes/plain.7z.001");
			TestPaths.CopyFixture(workspace, "volumes/plain.7z.002");
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), []);

			Assert.Equal(1, report.Succeeded);
			Assert.Contains("2 个分卷", report.Rows[0].Source);
			Assert.Equal("volume payload one",
				File.ReadAllText(Path.Combine(workspace, "_out", "plain", "readme.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 首卷是伪装成可执行文件的 <c>Bamunn.7z.exe</c>、后续卷是 <c>Bamunn.7z.002</c>：
	/// 名字不是 7z 认得的 <c>.7z.001</c>，要先把两卷拼成临时 7z 才能解（直接交给 7z 会报「不是 PE 包」）。
	/// </summary>
	[SevenZFact]
	public async Task ExtractsVolumesWithExeDisguisedFirstPart()
	{
		string workspace = TestPaths.NewWorkspace("engine-exe-volumes");
		try
		{
			File.Copy(TestPaths.Fixture("volumes/plain.7z.001"), Path.Combine(workspace, "Bamunn.7z.exe"));
			File.Copy(TestPaths.Fixture("volumes/plain.7z.002"), Path.Combine(workspace, "Bamunn.7z.002"));
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), []);

			Assert.Equal(1, report.Succeeded);
			Assert.Contains("2 个分卷", report.Rows[0].Source);
			Assert.Equal("volume payload one",
				File.ReadAllText(Path.Combine(workspace, "_out", "Bamunn", "readme.txt")));
			// 两卷都是源文件，不能删；拼出来的临时 7z 要清掉。
			Assert.Equal(0, report.Cleaned);
			Assert.True(File.Exists(Path.Combine(workspace, "Bamunn.7z.exe")));
			Assert.True(File.Exists(Path.Combine(workspace, "Bamunn.7z.002")));
			Assert.Empty(Directory.GetFiles(Path.Combine(workspace, "_out"), "~auto-decrypt-*"));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>改名后的分卷（.001.txt）：必须先把各卷拼起来才能解。</summary>
	[SevenZFact]
	public async Task ExtractsRenamedVolumeParts()
	{
		string workspace = TestPaths.NewWorkspace("engine-renamed");
		try
		{
			foreach (string file in Directory.GetFiles(TestPaths.Fixture("renamed")))
			{
				File.Copy(file, Path.Combine(workspace, Path.GetFileName(file)));
			}
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), [SevenZipPassword]);

			Assert.Equal(1, report.Succeeded);
			Assert.Equal(1, report.Remembered);
			Assert.Contains("volume notes",
				File.ReadAllText(Path.Combine(workspace, "_out", "folder", "notes.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>级联：信封里装着一个加密 7z，解完再解一层。</summary>
	[SevenZFact]
	public async Task CascadesIntoNestedContainer()
	{
		string workspace = TestPaths.NewWorkspace("engine-nested");
		try
		{
			TestPaths.CopyFixture(workspace, "envelope/nested.pdf");
			PasswordBook book = new();
			AutoDecryptReport report = await RunAsync(workspace, book, [Password256, SevenZipPassword], depth: 2);

			Assert.Equal(2, report.Succeeded);
			Assert.Equal(2, report.Remembered);
			Assert.Equal("nested inner payload",
				File.ReadAllText(Path.Combine(workspace, "_out", "nested", "inner.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>级联层数为 1 时只解第一层，里面的容器原样留着。</summary>
	[SevenZFact]
	public async Task StopsCascadeAtDepthOne()
	{
		string workspace = TestPaths.NewWorkspace("engine-depth1");
		try
		{
			TestPaths.CopyFixture(workspace, "envelope/nested.pdf");
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), [Password256], depth: 1);

			Assert.Equal(1, report.Succeeded);
			Assert.True(File.Exists(Path.Combine(workspace, "_out", "nested", "payload.7z")));
			Assert.False(File.Exists(Path.Combine(workspace, "_out", "nested", "inner.txt")));
			// 层数不够时要在报告里提示可以继续解，否则用户不知道里面还有一层。
			Assert.Contains("继续解", report.Rows[0].Note);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 解出下一层之后就把上一层那个加密容器删掉（默认行为），源文件不动。
	/// </summary>
	[SevenZFact]
	public async Task DeletesIntermediatesAfterNextLayerSucceeds()
	{
		string workspace = TestPaths.NewWorkspace("engine-clean");
		try
		{
			string source = TestPaths.CopyFixture(workspace, "envelope/nested.pdf");
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(),
				[Password256, SevenZipPassword], depth: 2);

			Assert.Equal(2, report.Succeeded);
			Assert.Equal(1, report.Cleaned);
			// 中间产物没了，最终内容在；源文件必须还在。
			Assert.False(File.Exists(Path.Combine(workspace, "_out", "nested", "payload.7z")));
			Assert.Equal("nested inner payload",
				File.ReadAllText(Path.Combine(workspace, "_out", "nested", "inner.txt")));
			Assert.True(File.Exists(source));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>下一层没解成功时不能删它的输入，否则换个密码就得从头再来。</summary>
	[SevenZFact]
	public async Task KeepsIntermediatesWhenNextLayerFails()
	{
		string workspace = TestPaths.NewWorkspace("engine-clean-fail");
		try
		{
			TestPaths.CopyFixture(workspace, "envelope/nested.pdf");
			// 只给信封的密码，里层 7z 解不开。
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), [Password256], depth: 2);

			Assert.Equal(1, report.Succeeded);
			Assert.Equal(1, report.Failed);
			Assert.Equal(0, report.Cleaned);
			Assert.True(File.Exists(Path.Combine(workspace, "_out", "nested", "payload.7z")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>三层套娃：最后只剩叶子文件，中间那两层的 .7z 都被删掉。</summary>
	[SevenZFact]
	public async Task CleansWholeCascadeChain()
	{
		string workspace = TestPaths.NewWorkspace("engine-clean-chain");
		try
		{
			string build = Path.Combine(workspace, "build");
			Directory.CreateDirectory(build);
			File.WriteAllText(Path.Combine(build, "leaf.txt"), "nested leaf");
			foreach ((string archive, string member) in new[]
			{
				("level3.7z", "leaf.txt"),
				("level2.7z", "level3.7z"),
				("level1.7z", "level2.7z"),
			})
			{
				(int exitCode, string output) = TestPaths.Run(TestPaths.SevenZPath!,
					["a", archive, member, "-mx=0", "-mtm=off", "-mtc=off", "-mta=off"], build);
				Assert.True(exitCode == 0, output);
			}
			File.Copy(Path.Combine(build, "level1.7z"), Path.Combine(workspace, "level1.7z"));

			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), [], depth: 0);

			Assert.Equal(3, report.Succeeded);
			Assert.Equal(2, report.Cleaned);
			Assert.Equal("nested leaf",
				File.ReadAllText(Path.Combine(workspace, "_out", "level1", "leaf.txt")));
			Assert.Empty(Directory.GetFiles(Path.Combine(workspace, "_out"), "*.7z", SearchOption.AllDirectories));
			Assert.True(File.Exists(Path.Combine(workspace, "level1.7z")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 默认级联 5 层：三层套娃的 7z 会一直解到底，不用手动加 -d。
	/// </summary>
	[SevenZFact]
	public async Task CascadesThroughNestedArchivesByDefault()
	{
		string workspace = TestPaths.NewWorkspace("engine-chain");
		try
		{
			// 中间产物放在 build/ 里（非递归扫描不会碰它），只把最外层放进待解目录。
			string build = Path.Combine(workspace, "build");
			Directory.CreateDirectory(build);
			File.WriteAllText(Path.Combine(build, "leaf.txt"), "nested leaf");
			foreach ((string archive, string member) in new[]
			{
				("level3.7z", "leaf.txt"),
				("level2.7z", "level3.7z"),
				("level1.7z", "level2.7z"),
			})
			{
				(int exitCode, string output) = TestPaths.Run(TestPaths.SevenZPath!,
					["a", archive, member, "-mx=0", "-mtm=off", "-mtc=off", "-mta=off"], build);
				Assert.True(exitCode == 0, output);
			}
			File.Copy(Path.Combine(build, "level1.7z"), Path.Combine(workspace, "level1.7z"));

			// 不给 depth，用引擎的默认值。
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), [], depth: 0);

			Assert.Equal(3, report.Succeeded);
			Assert.Equal("nested leaf", File.ReadAllText(
				Path.Combine(workspace, "_out", "level1", "leaf.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>伪装成 mp4 的 ZIP64 容器：直接按 ZIP 解，成员落到以 mp4 名字命名的目录里。</summary>
	[Fact]
	public async Task DecryptsDisguisedMp4()
	{
		string workspace = TestPaths.NewWorkspace("engine-mp4");
		try
		{
			TestPaths.CopyFixture(workspace, "disguise/mp4-zip64.mp4");
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), []);

			Assert.Equal(1, report.Succeeded);
			Assert.Equal(0, report.Failed);
			Assert.Contains("ZIP", report.Rows[0].Mechanism);
			Assert.Equal("auto-decrypt fixture payload v1",
				File.ReadAllText(Path.Combine(workspace, "_out", "mp4-zip64", "readme.txt")));
			Assert.Equal("second member",
				File.ReadAllText(Path.Combine(workspace, "_out", "mp4-zip64", "docs", "second.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 两个伪装 mp4 各装一卷、解出来落在两个目录里，而且第一卷的名字被改成了夹汉字的写法。
	/// 级联要把它们跨目录凑成一组、按序号拼起来，再解出真正的内容。
	/// </summary>
	[SevenZFact]
	public async Task MergesVolumePartsFromSeparateDisguisedMp4()
	{
		string workspace = TestPaths.NewWorkspace("engine-mp4-split");
		try
		{
			TestPaths.CopyFixture(workspace, "disguise/split-001.mp4");
			TestPaths.CopyFixture(workspace, "disguise/split-002.mp4");
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), [], depth: 2);

			// 两个 mp4 + 拼回来再解的那一层。
			Assert.Equal(3, report.Succeeded);
			Assert.Equal(0, report.Failed);
			Assert.Contains(report.Rows, row => row.Source.Contains("2 个分卷", StringComparison.Ordinal));
			string output = Path.Combine(workspace, "_out", "231867");
			Assert.Equal("volume payload one", File.ReadAllText(Path.Combine(output, "readme.txt")));
			Assert.Equal("extra " + new string('y', 3000), File.ReadAllText(Path.Combine(output, "extra.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>伪装成 mp4 的 RAR：从签名处截出来再交给 7z，尾部那段垃圾不影响解压。</summary>
	[SevenZFact]
	public async Task DecryptsDisguisedRarMp4()
	{
		string workspace = TestPaths.NewWorkspace("engine-mp4-rar");
		try
		{
			TestPaths.CopyFixture(workspace, "disguise/mp4-rar.mp4");
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), []);

			Assert.Equal(1, report.Succeeded);
			Assert.Equal("RAR（尾部拼接）", report.Rows[0].Mechanism);
			Assert.Equal("rar payload text",
				File.ReadAllText(Path.Combine(workspace, "_out", "mp4-rar", "note.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>传统 ZipCrypto：按候选密码解出来，命中的记进历史。</summary>
	[Fact]
	public async Task DecryptsZipCryptoWithPassword()
	{
		string workspace = TestPaths.NewWorkspace("engine-zipcrypto");
		try
		{
			TestPaths.CopyFixture(workspace, "zipcrypto/zipcrypto.zip");
			PasswordBook book = new();
			AutoDecryptReport report = await RunAsync(workspace, book, ["not-it", PasswordCrypto]);

			Assert.Equal(1, report.Succeeded);
			Assert.Equal(1, report.Remembered);
			Assert.Equal(PasswordCrypto, book.History[0].Password);
			Assert.Contains("ZipCrypto", report.Rows[0].Mechanism);
			Assert.Equal("auto-decrypt fixture payload v1",
				File.ReadAllText(Path.Combine(workspace, "_out", "zipcrypto", "readme.txt")));
			Assert.Equal(new string('A', 2000),
				File.ReadAllText(Path.Combine(workspace, "_out", "zipcrypto", "docs", "big.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// ZipCrypto 外壳里装着「被切成两段的 zip」：先解外壳拿到分卷，再把分卷拼起来当普通 ZIP 解一层。
	/// 线上常见的 <c>M6.zip</c> 就是这种套法（外壳 + 分卷 + 里面还有一层 7z）。
	/// </summary>
	[Fact]
	public async Task CascadesThroughZipCryptoIntoSplitZip()
	{
		string workspace = TestPaths.NewWorkspace("engine-splitzip");
		try
		{
			TestPaths.CopyFixture(workspace, "splitzip/outer.zip");
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), [PasswordCrypto], depth: 2);

			Assert.Equal(2, report.Succeeded);
			Assert.Equal(0, report.Failed);
			Assert.Contains(report.Rows, row => row.Mechanism.Contains("ZIP 分卷", StringComparison.Ordinal));
			string output = Path.Combine(workspace, "_out", "outer");
			Assert.Equal("auto-decrypt fixture payload v1", File.ReadAllText(Path.Combine(output, "readme.txt")));
			Assert.Equal("second member", File.ReadAllText(Path.Combine(output, "docs", "second.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 分卷这种「一个单位多个输入」的情况也要删干净：解出里层内容后两卷都不留。
	/// </summary>
	[Fact]
	public async Task DeletesSplitZipPartsAfterMerging()
	{
		string workspace = TestPaths.NewWorkspace("engine-splitzip-clean");
		try
		{
			TestPaths.CopyFixture(workspace, "splitzip/outer.zip");
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), [PasswordCrypto], depth: 2);

			Assert.Equal(2, report.Succeeded);
			Assert.Equal(2, report.Cleaned);
			Assert.False(File.Exists(Path.Combine(workspace, "_out", "outer", "parts.zip.001")));
			Assert.False(File.Exists(Path.Combine(workspace, "_out", "outer", "parts.zip.002")));
			Assert.Equal("auto-decrypt fixture payload v1",
				File.ReadAllText(Path.Combine(workspace, "_out", "outer", "readme.txt")));
			Assert.True(File.Exists(Path.Combine(workspace, "outer.zip")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 第一层是 tar（本身没密码）、里层是加密的 7z 分卷：把 tar 摊开之后靠级联把分卷解出来。
	/// </summary>
	[SevenZFact]
	public async Task CascadesThroughTarIntoEncryptedVolumes()
	{
		string workspace = TestPaths.NewWorkspace("engine-tar");
		try
		{
			string source = TestPaths.CopyFixture(workspace, "tar/volumes.tar");
			PasswordBook book = new();
			AutoDecryptReport report = await RunAsync(workspace, book, [SevenZipPassword]);

			Assert.Equal(2, report.Succeeded);
			Assert.Equal(0, report.Failed);
			Assert.Equal(1, report.Remembered);
			// tar 那一层不需要密码，也不该把候选密码记在它头上。
			Assert.Equal("tar", report.Rows[0].Mechanism);
			Assert.Equal("（无需密码）", report.Rows[0].Password);
			Assert.Equal(SevenZipPassword, report.Rows[1].Password);
			Assert.Equal(SevenZipPassword, book.History[0].Password);
			Assert.Equal("volume payload one",
				File.ReadAllText(Path.Combine(workspace, "_out", "volumes", "readme.txt")));
			// 解出里层内容后两卷中间产物都不留，tar 本身是源文件、必须还在。
			Assert.Equal(2, report.Cleaned);
			Assert.False(File.Exists(Path.Combine(workspace, "_out", "volumes", "secret.7z.001")));
			Assert.True(File.Exists(source));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// tar 套在 ZIP 里（外层 zip 无密码、里层 tar 里的 7z 有密码）：级联时也要认得出 tar，
	/// 否则 tar 摊不开，里面的分卷永远解不到。
	/// </summary>
	[SevenZFact]
	public async Task CascadesThroughZipIntoTar()
	{
		string workspace = TestPaths.NewWorkspace("engine-zip-tar");
		try
		{
			string build = Path.Combine(workspace, "build");
			Directory.CreateDirectory(build);
			File.Copy(TestPaths.Fixture("tar/volumes.tar"), Path.Combine(build, "volumes.tar"));
			(int exitCode, string output) = TestPaths.Run(TestPaths.SevenZPath!,
				["a", "-tzip", "-mx=0", "outer.zip", "volumes.tar", "-mtm=off", "-mtc=off", "-mta=off"], build);
			Assert.True(exitCode == 0, output);
			File.Copy(Path.Combine(build, "outer.zip"), Path.Combine(workspace, "outer.zip"));

			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), [SevenZipPassword]);

			Assert.Equal(3, report.Succeeded);
			Assert.Equal(0, report.Failed);
			Assert.Contains(report.Rows, row => row.Mechanism == "tar");
			Assert.Equal("volume payload one", File.ReadAllText(
				Path.Combine(workspace, "_out", "outer", "readme.txt")));
			// 中间两层的 tar 和两卷 7z 都删掉，只剩叶子文件。
			Assert.Equal(3, report.Cleaned);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 7z 里装着老式 V7 tar（没有 ustar magic）：只能靠头部校验和认出 tar，认不出来就停在 tar
	/// 这一层——真实资源里 <c>NO.237.7z</c> 解出 <c>NO.237.tar</c> 之后卡住就是这种形态。
	/// </summary>
	[SevenZFact]
	public async Task CascadesThroughOldStyleTarInsideSevenZip()
	{
		string workspace = TestPaths.NewWorkspace("engine-v7tar");
		try
		{
			string build = Path.Combine(workspace, "build");
			Directory.CreateDirectory(build);
			File.Copy(TestPaths.Fixture("tar/v7.tar"), Path.Combine(build, "NO.237.tar"));
			(int exitCode, string output) = TestPaths.Run(TestPaths.SevenZPath!,
				["a", "-t7z", "-mx=0", "NO.237.7z", "NO.237.tar", "-mtm=off", "-mtc=off", "-mta=off"], build);
			Assert.True(exitCode == 0, output);
			File.Copy(Path.Combine(build, "NO.237.7z"), Path.Combine(workspace, "NO.237.7z"));

			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), []);

			Assert.Equal(2, report.Succeeded);
			Assert.Equal(0, report.Failed);
			Assert.Contains(report.Rows, row => row.Mechanism == "tar");
			Assert.Equal("old style tar payload", File.ReadAllText(
				Path.Combine(workspace, "_out", "title", "readme.txt")));
			// 7z 解出来的 tar 是中间产物，摊开之后就删掉。
			Assert.Equal(1, report.Cleaned);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 解出来的就是一层目录时，把它提到输出根目录下；压缩包里的文件夹跟源文件同名也不会撞成「title (2)」。
	/// </summary>
	[SevenZFact]
	public async Task LiftsSingleTopDirectoryToRoot()
	{
		string workspace = TestPaths.NewWorkspace("engine-flatten-lift");
		try
		{
			string build = Path.Combine(workspace, "build");
			Directory.CreateDirectory(Path.Combine(build, "title"));
			File.WriteAllText(Path.Combine(build, "title", "001.txt"), "flat payload");
			(int exitCode, string output) = TestPaths.Run(TestPaths.SevenZPath!,
				["a", "-t7z", "-mx=0", "title.7z", "title", "-mtm=off", "-mtc=off", "-mta=off"], build);
			Assert.True(exitCode == 0, output);
			File.Copy(Path.Combine(build, "title.7z"), Path.Combine(workspace, "title.7z"));

			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), []);

			Assert.Equal(1, report.Succeeded);
			string lifted = Path.Combine(workspace, "_out", "title");
			Assert.Equal("flat payload", File.ReadAllText(Path.Combine(lifted, "001.txt")));
			Assert.False(Directory.Exists(Path.Combine(workspace, "_out", "title (2)")), "同名文件夹不该被加序号");
			// 报告里的输出位置也要指到提上来的目录。
			Assert.Equal(lifted, report.Rows[0].Output);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// tar 套加密 7z、7z 里又是「标题文件夹」：中间那几层目录全压掉，最终标题文件夹直接落在输出根目录下。
	/// </summary>
	[SevenZFact]
	public async Task FlattensTarCascadeIntoTitleDirectory()
	{
		string workspace = TestPaths.NewWorkspace("engine-flatten-tar");
		try
		{
			string build = Path.Combine(workspace, "build");
			Directory.CreateDirectory(Path.Combine(build, "title"));
			File.WriteAllText(Path.Combine(build, "title", "001.txt"), "tar payload");
			(int exitCode, string output) = TestPaths.Run(TestPaths.SevenZPath!,
				["a", "-t7z", "-mx=0", "-pSevenZip-Fix", "payload.7z", "title",
					"-mtm=off", "-mtc=off", "-mta=off"], build);
			Assert.True(exitCode == 0, output);
			(exitCode, output) = TestPaths.Run(TestPaths.SevenZPath!,
				["a", "-ttar", "outer.tar", "payload.7z", "-mtm=off", "-mtc=off", "-mta=off"], build);
			Assert.True(exitCode == 0, output);
			File.Copy(Path.Combine(build, "outer.tar"), Path.Combine(workspace, "outer.tar"));

			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), [SevenZipPassword]);

			Assert.Equal(2, report.Succeeded);
			Assert.Equal(1, report.Cleaned);
			string lifted = Path.Combine(workspace, "_out", "title");
			Assert.Equal("tar payload", File.ReadAllText(Path.Combine(lifted, "001.txt")));
			Assert.False(Directory.Exists(Path.Combine(workspace, "_out", "outer")), "中间层目录应该被压掉");
			Assert.All(report.Rows, row => Assert.Equal(lifted, row.Output));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// zstd 外壳：<c>001.jpg.zst</c> 里其实是一个加密 7z（名字故意写成 jpg，而 zstd 帧里不存原始文件名）。
	/// 压缩过的数据里扫不到里层的签名，所以只能靠 zstd 帧头认出来、摊开之后重新探测，再把密码交给里层 7z。
	/// </summary>
	[SevenZFact]
	public async Task CascadesThroughZstdIntoLyingNamedSevenZip()
	{
		string workspace = TestPaths.NewWorkspace("engine-zstd");
		try
		{
			string source = TestPaths.CopyFixture(workspace, "compressed/001.jpg.zst");
			PasswordBook book = new();
			AutoDecryptReport report = await RunAsync(workspace, book, [SevenZipPassword], depth: 2);

			Assert.Equal(2, report.Succeeded);
			Assert.Equal(0, report.Failed);
			Assert.Equal(1, report.Remembered);
			// 第一层是纯压缩，不需要密码、也不该把候选密码记在它头上。
			Assert.Equal("zstd", report.Rows[0].Mechanism);
			Assert.Equal("（无需密码）", report.Rows[0].Password);
			Assert.Equal(SevenZipPassword, report.Rows[1].Password);
			Assert.Equal(SevenZipPassword, book.History[0].Password);
			// 里层文件摊出来叫 001.jpg，实际是 7z：探测只看签名。
			Assert.Equal("nested inner payload",
				File.ReadAllText(Path.Combine(workspace, "_out", "001.jpg", "inner.txt")));
			// 摊出来的 7z 是中间产物，解完就删；源文件不动。
			Assert.Equal(1, report.Cleaned);
			Assert.True(File.Exists(source));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// LZ4 外壳：<c>volumes.tar.lz4</c> 摊开是 tar、tar 里是加密的 7z 分卷。真实资源里
	/// <c>夕三31.zst</c> 就是「zst → tar → tar.lz4 → tar」这种套法，每一层都不能漏。
	/// </summary>
	[SevenZFact]
	public async Task CascadesThroughLz4IntoTarIntoEncryptedVolumes()
	{
		string workspace = TestPaths.NewWorkspace("engine-lz4");
		try
		{
			TestPaths.CopyFixture(workspace, "compressed/volumes.tar.lz4");
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), [SevenZipPassword]);

			Assert.Equal(3, report.Succeeded);
			Assert.Equal(0, report.Failed);
			Assert.Contains(report.Rows, row => row.Mechanism == "lz4");
			Assert.Contains(report.Rows, row => row.Mechanism == "tar");
			Assert.Equal("volume payload one",
				File.ReadAllText(Path.Combine(workspace, "_out", "volumes", "readme.txt")));
			// lz4 是源文件；摊出来的 tar 和两卷 7z 都是中间产物，解出叶子之后全删掉。
			Assert.Equal(3, report.Cleaned);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 套娃里「外壳目录」和「压缩包里的顶层文件夹」同名时（<c>A.tar</c> → <c>A.7z</c> → <c>A/</c>，
	/// 真实资源里的 <c>001.jpg.zst</c> → <c>001.jpg</c> → <c>001/</c> 就是这个形态），
	/// 搬内容会撞上目标路径，要把同名的那层目录顶替掉，而不是留下 <c>A/A/A/</c>。
	/// </summary>
	[SevenZFact]
	public async Task CollapsesSameNamedWrapperDirectory()
	{
		string workspace = TestPaths.NewWorkspace("engine-flatten-same-name");
		try
		{
			string build = Path.Combine(workspace, "build");
			Directory.CreateDirectory(Path.Combine(build, "A"));
			File.WriteAllText(Path.Combine(build, "A", "x.txt"), "same named payload");
			(int exitCode, string output) = TestPaths.Run(TestPaths.SevenZPath!,
				["a", "-t7z", "-mx=0", "A.7z", "A", "-mtm=off", "-mtc=off", "-mta=off"], build);
			Assert.True(exitCode == 0, output);
			(exitCode, output) = TestPaths.Run(TestPaths.SevenZPath!,
				["a", "-ttar", "A.tar", "A.7z", "-mtm=off", "-mtc=off", "-mta=off"], build);
			Assert.True(exitCode == 0, output);
			File.Copy(Path.Combine(build, "A.tar"), Path.Combine(workspace, "A.tar"));

			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), []);

			Assert.Equal(2, report.Succeeded);
			string lifted = Path.Combine(workspace, "_out", "A");
			Assert.Equal("same named payload", File.ReadAllText(Path.Combine(lifted, "x.txt")));
			Assert.False(Directory.Exists(Path.Combine(lifted, "A")), "同名的那层中间目录应该被压掉");
			// 两层都指到压平后的目录：内层报告的位置也要跟着提上来，不能写成 A/A。
			Assert.All(report.Rows, row => Assert.Equal(lifted, row.Output));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// Apate 伪装 → ZipCrypto 的 ZIP：先还原伪装，再拿密码解压 ZIP。
	/// 还原出来的中间文件在解出下一层之后删掉，源文件不动。
	/// </summary>
	[Fact]
	public async Task CascadesThroughApateIntoZipCrypto()
	{
		string workspace = TestPaths.NewWorkspace("engine-apate");
		try
		{
			string source = TestPaths.CopyFixture(workspace, "apate/disguised.mp4");
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), [PasswordCrypto]);

			Assert.Equal(2, report.Succeeded);
			Assert.Equal(0, report.Failed);
			Assert.Equal("Apate 伪装", report.Rows[0].Mechanism);
			Assert.Equal("（无需密码）", report.Rows[0].Password);
			Assert.Contains("ZipCrypto", report.Rows[1].Mechanism, StringComparison.Ordinal);
			Assert.Equal(PasswordCrypto, report.Rows[1].Password);
			string output = Path.Combine(workspace, "_out", "disguised");
			Assert.Equal("auto-decrypt fixture payload v1", File.ReadAllText(Path.Combine(output, "readme.txt")));
			Assert.Equal(new string('A', 2000), File.ReadAllText(Path.Combine(output, "docs", "big.txt")));
			// 还原出来的 ZIP 是中间产物，解出下一层后就删了；源文件不动。
			Assert.False(File.Exists(Path.Combine(output, "disguised.zip")));
			Assert.True(File.Exists(source));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>原文件比面具短：还原出来是普通文件，没有下一层可解，但也不能把内容弄丢。</summary>
	[Fact]
	public async Task RevealsApateWithShortOriginal()
	{
		string workspace = TestPaths.NewWorkspace("engine-apate-short");
		try
		{
			TestPaths.CopyFixture(workspace, "apate/short.mp4");
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), []);

			Assert.Equal(1, report.Succeeded);
			Assert.Equal(0, report.Failed);
			Assert.Equal("Apate 伪装", report.Rows[0].Mechanism);
			Assert.Equal("GIF89a", File.ReadAllText(Path.Combine(workspace, "_out", "short", "short.gif")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>PKZIP 老式分卷：.z01/.z02/.zip 拼成一条流，按中央目录里的卷号换算偏移再解压。</summary>
	[Fact]
	public async Task DecryptsSpannedZipVolumes()
	{
		string workspace = TestPaths.NewWorkspace("engine-spanned");
		try
		{
			foreach (string fixture in Directory.GetFiles(TestPaths.Fixture("spanned")))
			{
				File.Copy(fixture, Path.Combine(workspace, Path.GetFileName(fixture)));
			}
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), [PasswordCrypto]);

			Assert.Equal(1, report.Succeeded);
			Assert.Equal(0, report.Failed);
			Assert.Equal("ZIP 分卷（PKZIP，3 卷）", report.Rows[0].Mechanism);
			string output = Path.Combine(workspace, "_out", "archive");
			Assert.Equal("auto-decrypt fixture payload v1", File.ReadAllText(Path.Combine(output, "readme.txt")));
			Assert.Equal("second member", File.ReadAllText(Path.Combine(output, "docs", "second.txt")));
			Assert.Equal(new string('A', 2000), File.ReadAllText(Path.Combine(output, "docs", "big.txt")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 和真实资源一样的套娃：Apate 伪装 → ZipCrypto 的 ZIP → PKZIP 老式分卷 → 文件。
	/// 三层都解完，中间产物（还原出的 ZIP、三个分卷）都清掉。
	/// </summary>
	[Fact]
	public async Task CascadesThroughApateIntoZipCryptoIntoSpanningVolumes()
	{
		string workspace = TestPaths.NewWorkspace("engine-apate-chain");
		try
		{
			string source = TestPaths.CopyFixture(workspace, "apate/chain.mp4");
			AutoDecryptReport report = await RunAsync(workspace, new PasswordBook(), [PasswordCrypto]);

			Assert.Equal(3, report.Succeeded);
			Assert.Equal(0, report.Failed);
			Assert.Equal(3, report.Rows.Count);
			Assert.Equal("Apate 伪装", report.Rows[0].Mechanism);
			Assert.Contains("ZipCrypto", report.Rows[1].Mechanism, StringComparison.Ordinal);
			Assert.Equal("ZIP 分卷（PKZIP，3 卷）", report.Rows[2].Mechanism);
			string output = Path.Combine(workspace, "_out", "chain");
			Assert.Equal("auto-decrypt fixture payload v1", File.ReadAllText(Path.Combine(output, "readme.txt")));
			Assert.Equal("second member", File.ReadAllText(Path.Combine(output, "docs", "second.txt")));
			Assert.Equal(new string('A', 2000), File.ReadAllText(Path.Combine(output, "docs", "big.txt")));
			Assert.Equal(4, report.Cleaned);
			Assert.False(File.Exists(Path.Combine(output, "chain.zip")));
			Assert.False(File.Exists(Path.Combine(output, "archive.z01")));
			Assert.True(File.Exists(source));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>跑一次引擎，depth 为 0 时用默认值。</summary>
	private static Task<AutoDecryptReport> RunAsync(string workspace, PasswordBook book,
		IReadOnlyList<string> passwords, int depth = 0)
	{
		AutoDecryptEngine engine = new(book);
		string output = Path.Combine(workspace, "_out");
		// 不设 MaxDepth 走的就是 AutoDecryptOptions 里的默认值，专门留着测「默认 5 层」。
		return depth > 0
			? engine.RunAsync(new AutoDecryptOptions
			{
				Directory = workspace,
				OutputDirectory = output,
				MaxDepth = depth,
				Passwords = passwords,
			})
			: engine.RunAsync(new AutoDecryptOptions
			{
				Directory = workspace,
				OutputDirectory = output,
				Passwords = passwords,
			});
	}
}
