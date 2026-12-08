using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace NovelTests;

/// <summary>
/// 一次外部进程调用的结果。
/// </summary>
public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr)
{
	/// <summary>合并后的输出。</summary>
	public string Output => StdOut + StdErr;
}

/// <summary>
/// 跑外部进程的辅助方法。
/// </summary>
public static class Proc
{
	/// <summary>
	/// 执行指定的命令。
	/// </summary>
	public static ProcessResult Run(string fileName, IEnumerable<string> args, string? workingDir = null, int timeoutMs = 300000)
	{
		using Process process = new();
		process.StartInfo = new ProcessStartInfo(fileName, args)
		{
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			WorkingDirectory = workingDir ?? Directory.GetCurrentDirectory(),
			StandardOutputEncoding = new UTF8Encoding(false),
			StandardErrorEncoding = new UTF8Encoding(false),
		};
		process.StartInfo.Environment["DOTNET_NOLOGO"] = "1";
		process.StartInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
		process.Start();
		Task<string> output = process.StandardOutput.ReadToEndAsync();
		Task<string> error = process.StandardError.ReadToEndAsync();
		if (!process.WaitForExit(timeoutMs))
		{
			process.Kill(true);
			Assert.Fail($"{Path.GetFileName(fileName)} 超时 {timeoutMs} ms（可能是在等交互输入）");
		}
		Task.WaitAll(output, error);
		return new ProcessResult(process.ExitCode, output.Result, error.Result);
	}
}

/// <summary>
/// 命令行端到端测试的环境：构建一次 pack-epub.cs 和 novel-format.cs，之后复用。
/// </summary>
public sealed class PackEnv : IDisposable
{
	/// <summary>仓库根目录，按源码位置解析。</summary>
	public static readonly string RepoRoot = Directory.GetParent(SourceFolder())!.Parent!.FullName;

	/// <summary>本次测试的临时目录。</summary>
	public string Root { get; }

	/// <summary>pack-epub 的可执行文件。</summary>
	public string Tool { get; }

	/// <summary>novel-format 的可执行文件。</summary>
	public string FormatTool { get; }

	public PackEnv()
	{
		Root = Path.Combine(Path.GetTempPath(), $"novel-tests-{Guid.NewGuid():N}");
		Directory.CreateDirectory(Root);
		string bin = Path.Combine(Root, "bin");
		Directory.CreateDirectory(bin);
		Tool = Build("pack-epub.cs", bin);
		FormatTool = Build("novel-format.cs", bin);
	}

	/// <summary>
	/// 构建一个脚本，返回可执行文件路径。
	/// </summary>
	private static string Build(string name, string bin)
	{
		ProcessResult result = Proc.Run("dotnet",
			["build", Path.Combine(RepoRoot, name), "-o", bin, "--nologo", "-v", "q"], RepoRoot);
		Assert.True(result.ExitCode == 0, $"构建 {name} 失败：\n{result.Output}");
		string tool = Path.Combine(bin, OperatingSystem.IsWindows() ? Path.ChangeExtension(name, ".exe") : Path.GetFileNameWithoutExtension(name));
		Assert.True(File.Exists(tool), $"构建产物不存在：{tool}");
		return tool;
	}

	/// <summary>在临时目录里新建一个子目录。</summary>
	public string NewDir(string name)
	{
		string path = Path.Combine(Root, name);
		Directory.CreateDirectory(path);
		return path;
	}

	/// <summary>写一个 txt 文件。</summary>
	public string WriteText(string path, string content)
	{
		string? dir = Path.GetDirectoryName(path);
		if (!string.IsNullOrEmpty(dir))
		{
			Directory.CreateDirectory(dir);
		}
		File.WriteAllText(path, content, new UTF8Encoding(false));
		return path;
	}

	/// <summary>跑一次 pack-epub。</summary>
	public ProcessResult Run(params string[] args)
	{
		return Proc.Run(Tool, args, Root);
	}

	/// <summary>跑一次 pack-epub 并断言成功。</summary>
	public string RunOk(params string[] args)
	{
		ProcessResult result = Run(args);
		Assert.True(result.ExitCode == 0, $"pack-epub {string.Join(' ', args)} 退出码 {result.ExitCode}\n{result.Output}");
		return result.Output;
	}

	/// <summary>跑一次 novel-format。</summary>
	public ProcessResult RunFormat(params string[] args)
	{
		return Proc.Run(FormatTool, args, Root);
	}

	/// <summary>跑一次 novel-format 并断言成功，返回标准输出。</summary>
	public string RunFormatOk(params string[] args)
	{
		ProcessResult result = RunFormat(args);
		Assert.True(result.ExitCode == 0, $"novel-format {string.Join(' ', args)} 退出码 {result.ExitCode}\n{result.Output}");
		return result.StdOut;
	}

	private static string SourceFolder([CallerFilePath] string? path = null) => Path.GetDirectoryName(path)!;

	public void Dispose()
	{
		try
		{
			if (Directory.Exists(Root))
			{
				Directory.Delete(Root, true);
			}
		}
		catch (Exception)
		{
			// 临时目录清不掉就算了。
		}
	}
}

/// <summary>
/// 让 CLI 测试共享同一个 <see cref="PackEnv"/>（只构建一次）。
/// </summary>
[CollectionDefinition(Name)]
public sealed class PackCollection : ICollectionFixture<PackEnv>
{
	public const string Name = "pack";
}
