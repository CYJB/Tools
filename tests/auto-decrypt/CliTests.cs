using System.Text.Json;

namespace AutoDecryptTests;

/// <summary>
/// 命令行级用例：真的把 auto-decrypt.cs 构建成可执行文件再调用（参数解析、退出码、配置落盘都在这层）。
/// </summary>
public sealed class CliTests
{
	private const string Password256 = "Aes256-Fix";

	/// <summary>带密码跑一次：解出文件，并把密码记进配置文件。</summary>
	[Fact]
	public void DecryptsAndWritesHistory()
	{
		(string? tool, string log) = ToolBuilder.Get();
		Assert.True(tool != null, log);
		string workspace = TestPaths.NewWorkspace("cli-ok");
		try
		{
			string fixture = TestPaths.CopyFixture(workspace, "envelope/aes256.pdf");
			string config = Path.Combine(workspace, "auto-decrypt.config.json");
			string output = Path.Combine(workspace, "out");
			(int exitCode, string text) = TestPaths.Run(tool!,
				[workspace, Password256, "-o", output, "--config", config], workspace);

			Assert.True(exitCode == 0, text);
			Assert.True(File.Exists(Path.Combine(output, "aes256", "readme.txt")), text);
			Assert.Equal("auto-decrypt fixture payload v1",
				File.ReadAllText(Path.Combine(output, "aes256", "readme.txt")));
			Assert.True(File.Exists(config), text);
			// 历史密码带使用次数，跑完一次性写回配置。
			string saved = File.ReadAllText(config);
			Assert.Contains(Password256, saved);
			Assert.Contains("\"Uses\": 1", saved);
			Assert.True(File.Exists(fixture));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>没给密码、历史也是空的时候，退出码非 0，并且提示怎么补密码。</summary>
	[Fact]
	public void FailsWithHintWhenPasswordMissing()
	{
		(string? tool, string log) = ToolBuilder.Get();
		Assert.True(tool != null, log);
		string workspace = TestPaths.NewWorkspace("cli-fail");
		try
		{
			TestPaths.CopyFixture(workspace, "envelope/aes256.pdf");
			string config = Path.Combine(workspace, "auto-decrypt.config.json");
			string output = Path.Combine(workspace, "out");
			(int exitCode, string text) = TestPaths.Run(tool!,
				[workspace, "-o", output, "--config", config], workspace);

			Assert.Equal(1, exitCode);
			string flat = Flat(text);
			Assert.Contains("没解开", flat);
			Assert.Contains("需要密码", flat);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>--dry-run 只认结构，不落盘。</summary>
	[Fact]
	public void DryRunDoesNotWriteFiles()
	{
		(string? tool, string log) = ToolBuilder.Get();
		Assert.True(tool != null, log);
		string workspace = TestPaths.NewWorkspace("cli-dry");
		try
		{
			TestPaths.CopyFixture(workspace, "envelope/aes256.pdf");
			string config = Path.Combine(workspace, "auto-decrypt.config.json");
			string output = Path.Combine(workspace, "out");
			(int exitCode, string text) = TestPaths.Run(tool!,
				[workspace, "--dry-run", "-o", output, "--config", config], workspace);

			Assert.True(exitCode == 0, text);
			Assert.Contains("可解密", Flat(text));
			Assert.False(Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any(), text);
			Assert.False(File.Exists(config), text);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>中间那层容器解完就删掉（默认行为），最终内容和源文件都还在。</summary>
	[SevenZFact]
	public void CleansIntermediates()
	{
		(string? tool, string log) = ToolBuilder.Get();
		Assert.True(tool != null, log);
		string workspace = TestPaths.NewWorkspace("cli-clean");
		try
		{
			string source = TestPaths.CopyFixture(workspace, "envelope/nested.pdf");
			string config = Path.Combine(workspace, "auto-decrypt.config.json");
			string output = Path.Combine(workspace, "out");
			(int exitCode, string text) = TestPaths.Run(tool!,
				[workspace, "Aes256-Fix", "SevenZip-Fix", "-o", output, "--config", config], workspace);

			Assert.True(exitCode == 0, text);
			Assert.False(File.Exists(Path.Combine(output, "nested", "payload.7z")), text);
			Assert.True(File.Exists(Path.Combine(output, "nested", "inner.txt")), text);
			Assert.True(File.Exists(source), text);
			Assert.Contains("已删掉 1 个中间产物", Flat(text));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 试错的候选密码不打到控制台：一次可能试十几个，逐条打会刷屏。控制台只留结果表。
	/// </summary>
	[SevenZFact]
	public void DoesNotPrintFailedPasswordAttempts()
	{
		(string? tool, string log) = ToolBuilder.Get();
		Assert.True(tool != null, log);
		string workspace = TestPaths.NewWorkspace("cli-quiet");
		try
		{
			TestPaths.CopyFixture(workspace, "volumes/secret.7z.001");
			TestPaths.CopyFixture(workspace, "volumes/secret.7z.002");
			string config = Path.Combine(workspace, "auto-decrypt.config.json");
			string output = Path.Combine(workspace, "out");
			(int exitCode, string text) = TestPaths.Run(tool!,
				[workspace, "wrong-one", "wrong-two", "SevenZip-Fix", "-o", output, "--config", config], workspace);

			Assert.True(exitCode == 0, text);
			Assert.True(File.Exists(Path.Combine(output, "secret", "readme.txt")), text);
			string flat = Flat(text);
			Assert.DoesNotContain("wrong-one", flat);
			Assert.DoesNotContain("wrong-two", flat);
			Assert.DoesNotContain("用密码", flat);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 读配置时不按上限裁剪：上限不是硬要求，只有写配置时才裁。这次什么都没解开，配置文件原样不动。
	/// </summary>
	[Fact]
	public void DoesNotTrimHistoryOnLoad()
	{
		(string? tool, string log) = ToolBuilder.Get();
		Assert.True(tool != null, log);
		string workspace = TestPaths.NewWorkspace("cli-no-trim-load");
		try
		{
			string config = Path.Combine(workspace, "auto-decrypt.config.json");
			File.WriteAllText(config, """
				{
				  "Passwords": [ { "Password": "a" }, { "Password": "b" }, { "Password": "c" } ],
				  "MaxPasswords": 2
				}
				""");
			string before = File.ReadAllText(config);
			(int exitCode, string text) = TestPaths.Run(tool!,
				[workspace, "-o", Path.Combine(workspace, "out"), "--config", config], workspace);

			Assert.Equal(0, exitCode);
			Assert.Equal(before, File.ReadAllText(config));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>写配置时才按上限裁：新密码记进去，末尾的两个按 LRU 淘汰。</summary>
	[Fact]
	public void TrimsHistoryOnlyOnSave()
	{
		(string? tool, string log) = ToolBuilder.Get();
		Assert.True(tool != null, log);
		string workspace = TestPaths.NewWorkspace("cli-trim-save");
		try
		{
			TestPaths.CopyFixture(workspace, "envelope/aes256.pdf");
			string config = Path.Combine(workspace, "auto-decrypt.config.json");
			File.WriteAllText(config, """
				{
				  "Passwords": [ { "Password": "a" }, { "Password": "b" }, { "Password": "c" } ],
				  "MaxPasswords": 2
				}
				""");
			(int exitCode, string text) = TestPaths.Run(tool!,
				[workspace, Password256, "-o", Path.Combine(workspace, "out"), "--config", config], workspace);

			Assert.True(exitCode == 0, text);
			AutoDecryptConfig saved = JsonSerializer.Deserialize<AutoDecryptConfig>(File.ReadAllText(config))!;
			Assert.Equal(new[] { Password256, "a" },
				saved.Passwords.Select(item => item.Password).ToArray());
			Assert.Contains("按 LRU 淘汰了 2 个", Flat(text));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>把输出里的空白折叠成单个空格：Spectre 会按控制台宽度折行。</summary>
	private static string Flat(string text)
	{
		return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
	}
}

/// <summary>
/// 只构建一次 auto-decrypt.cs，所有命令行用例共用。
/// </summary>
internal static class ToolBuilder
{
	private static readonly Lock Gate = new();
	private static string? tool;
	private static string log = "";

	/// <summary>返回可执行文件路径和构建输出；构建失败时路径为 null。</summary>
	public static (string? Tool, string Log) Get()
	{
		lock (Gate)
		{
			if (tool != null || log.Length > 0)
			{
				return (tool, log);
			}
			string bin = Path.Combine(Path.GetTempPath(), $"auto-decrypt-cli-{Guid.NewGuid():N}");
			Directory.CreateDirectory(bin);
			(int exitCode, string output) = TestPaths.Run("dotnet",
				["build", Path.Combine(TestPaths.RepoRoot, "auto-decrypt.cs"), "-o", bin, "--nologo", "-v", "q"],
				TestPaths.RepoRoot);
			string executable = Path.Combine(bin, OperatingSystem.IsWindows() ? "auto-decrypt.exe" : "auto-decrypt");
			if (exitCode != 0 || !File.Exists(executable))
			{
				log = output.Contains("无法识别的指令") || output.Contains("unrecognized directive")
					? $"构建 auto-decrypt.cs 失败：`#:include` 需要 .NET SDK 10.0.300 或更高版本。\n{output}"
					: $"构建 auto-decrypt.cs 失败（退出码 {exitCode}）：\n{output}";
				return (null, log);
			}
			tool = executable;
			log = output;
			return (tool, log);
		}
	}
}
