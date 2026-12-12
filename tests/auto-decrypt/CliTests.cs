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

	/// <summary>
	/// 成员名不带 UTF-8 标志位时按 GBK 解：中文环境打出来的 ZIP 名字都是本地代码页的字节，
	/// 解错的话落盘就是 <c>±¦Ê¯Ö®¹ú</c> 这种「目录名乱码」。
	/// </summary>
	/// <remarks>
	/// 用命令行层跑是有意的：代码页是进程级的，同一个测试进程里前面的用例（7z 那条路）已经把
	/// GBK 解码器注册上了，单元层再断言就抓不到「ZIP 这条路径忘了注册」这个 bug。
	/// </remarks>
	[Fact]
	public void DecodesGbkMemberNames()
	{
		(string? tool, string log) = ToolBuilder.Get();
		Assert.True(tool != null, log);
		string workspace = TestPaths.NewWorkspace("cli-gbk");
		try
		{
			// 「宝石之国.txt」的 GBK 字节。
			byte[] rawName = [0xB1, 0xA6, 0xCA, 0xAF, 0xD6, 0xAE, 0xB9, 0xFA,
				(byte)'.', (byte)'t', (byte)'x', (byte)'t'];
			string archive = Path.Combine(workspace, "gbk.zip");
			File.WriteAllBytes(archive, BuildStoredZip(rawName, "payload"u8.ToArray()));
			string config = Path.Combine(workspace, "auto-decrypt.config.json");
			string output = Path.Combine(workspace, "out");
			(int exitCode, string text) = TestPaths.Run(tool!,
				[workspace, "-o", output, "--config", config], workspace);

			Assert.True(exitCode == 0, text);
			string extracted = Path.Combine(output, "gbk", "宝石之国.txt");
			Assert.True(File.Exists(extracted), $"{text}\n实际落盘："
				+ string.Join(" | ", Directory.EnumerateFileSystemEntries(output, "*", SearchOption.AllDirectories)));
			Assert.Equal("payload", File.ReadAllText(extracted));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 每个压缩包都自带一层跟包同名的顶层文件夹时，每个都要压掉——哪怕输出目录里还有别的兄弟目录。
	/// </summary>
	/// <remarks>
	/// 只在「父目录里只剩它一个」时才压同名层的话，十几个卷各自带 <c>A/A/</c> 的结构会原样留下，
	/// 结果里就是满屏 <c>Vol.NN/Vol.NN/</c>。这里用两个包制造「有兄弟」的场景。
	/// </remarks>
	[Fact]
	public void CollapsesSameNamedFolderInEachSibling()
	{
		(string? tool, string log) = ToolBuilder.Get();
		Assert.True(tool != null, log);
		string workspace = TestPaths.NewWorkspace("cli-siblings");
		try
		{
			File.WriteAllBytes(Path.Combine(workspace, "first.zip"),
				BuildStoredZip("first/01.txt"u8.ToArray(), "one"u8.ToArray()));
			File.WriteAllBytes(Path.Combine(workspace, "second.zip"),
				BuildStoredZip("second/02.txt"u8.ToArray(), "two"u8.ToArray()));
			string config = Path.Combine(workspace, "auto-decrypt.config.json");
			string output = Path.Combine(workspace, "out");
			(int exitCode, string text) = TestPaths.Run(tool!,
				[workspace, "-o", output, "--config", config], workspace);

			Assert.True(exitCode == 0, text);
			Assert.True(File.Exists(Path.Combine(output, "first", "01.txt")), text);
			Assert.True(File.Exists(Path.Combine(output, "second", "02.txt")), text);
			Assert.False(Directory.Exists(Path.Combine(output, "first", "first")), text);
			Assert.False(Directory.Exists(Path.Combine(output, "second", "second")), text);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 手写一个只有一个 STORED 成员的最小 ZIP：成员名直接用给定字节写、不带 UTF-8 标志位，
	/// 模拟中文 Windows / 老工具打出来的包（System.IO.Compression 只会老老实实写 UTF-8）。
	/// </summary>
	private static byte[] BuildStoredZip(byte[] rawName, byte[] content)
	{
		uint crc = Crc32.Update(0, content);
		using MemoryStream stream = new();
		using (BinaryWriter writer = new(stream, System.Text.Encoding.UTF8, leaveOpen: true))
		{
			// 局部头。
			writer.Write(0x04034B50u);
			writer.Write((ushort)20);
			writer.Write((ushort)0);
			writer.Write((ushort)0);
			writer.Write((ushort)0);
			writer.Write((ushort)0);
			writer.Write(crc);
			writer.Write((uint)content.Length);
			writer.Write((uint)content.Length);
			writer.Write((ushort)rawName.Length);
			writer.Write((ushort)0);
			writer.Write(rawName);
			writer.Write(content);
			uint cdOffset = (uint)stream.Position;
			// 中央目录。
			writer.Write(0x02014B50u);
			writer.Write((ushort)20);
			writer.Write((ushort)20);
			writer.Write((ushort)0);
			writer.Write((ushort)0);
			writer.Write((ushort)0);
			writer.Write((ushort)0);
			writer.Write(crc);
			writer.Write((uint)content.Length);
			writer.Write((uint)content.Length);
			writer.Write((ushort)rawName.Length);
			writer.Write((ushort)0);
			writer.Write((ushort)0);
			writer.Write((ushort)0);
			writer.Write((ushort)0);
			writer.Write(0u);
			writer.Write(0u);
			writer.Write(rawName);
			uint cdSize = (uint)stream.Position - cdOffset;
			// EOCD。
			writer.Write(0x06054B50u);
			writer.Write((ushort)0);
			writer.Write((ushort)0);
			writer.Write((ushort)1);
			writer.Write((ushort)1);
			writer.Write(cdSize);
			writer.Write(cdOffset);
			writer.Write((ushort)0);
		}
		return stream.ToArray();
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
