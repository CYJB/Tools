namespace AutoDecryptTests;

/// <summary>
/// 批量解密引擎：密码猜测、历史记录、级联、7z 分卷。
/// </summary>
public sealed class EngineTests
{
	private const string Password256 = "Aes256-Fix";
	private const string SevenZipPassword = "SevenZip-Fix";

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
			Assert.Equal(Password256, book.History[0]);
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
			PasswordBook book = new([Password256]);
			AutoDecryptReport report = await RunAsync(workspace, book, []);

			Assert.Equal(1, report.Succeeded);
			Assert.Equal(0, report.Remembered);
			Assert.Single(book.History);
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
				File.ReadAllText(Path.Combine(workspace, "_out", "nested", "payload", "inner.txt")));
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
			Assert.False(File.Exists(Path.Combine(workspace, "_out", "nested", "payload", "inner.txt")));
			// 层数不够时要在报告里提示可以继续解，否则用户不知道里面还有一层。
			Assert.Contains("继续解", report.Rows[0].Note);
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
				Path.Combine(workspace, "_out", "level1", "level2", "level3", "leaf.txt")));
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
