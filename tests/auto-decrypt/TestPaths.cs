using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace AutoDecryptTests;

/// <summary>
/// 测试用到的路径、夹具和临时目录。
/// </summary>
internal static class TestPaths
{
	/// <summary>本文件所在目录，即 tests/auto-decrypt。</summary>
	private static string SourceFolder([CallerFilePath] string? path = null) => Path.GetDirectoryName(path)!;

	/// <summary>测试夹具目录。</summary>
	public static string Fixtures { get; } = Path.Combine(SourceFolder(), "fixtures");

	/// <summary>仓库根目录。</summary>
	public static string RepoRoot { get; } = Directory.GetParent(Directory.GetParent(SourceFolder())!.FullName)!.FullName;

	/// <summary>夹具里的某个文件。</summary>
	public static string Fixture(string relative) => Path.Combine(Fixtures, relative);

	/// <summary>PATH 上的 7z 路径，没有时为 null（7z / RAR 相关的用例需要它）。</summary>
	public static string? SevenZPath { get; } = FindOnPath(OperatingSystem.IsWindows() ? "7z.exe" : "7z");

	/// <summary>PATH 上能不能找到 7z。</summary>
	public static bool HasSevenZip => SevenZPath != null;

	/// <summary>在 PATH 上找可执行文件。</summary>
	public static string? FindOnPath(string executable)
	{
		string? path = Environment.GetEnvironmentVariable("PATH");
		if (path == null)
		{
			return null;
		}
		foreach (string folder in path.Split(Path.PathSeparator))
		{
			if (folder.Length == 0)
			{
				continue;
			}
			try
			{
				string candidate = Path.Combine(folder, executable);
				if (File.Exists(candidate))
				{
					return candidate;
				}
			}
			catch (ArgumentException)
			{
				// PATH 里有非法字符，跳过。
			}
		}
		return null;
	}

	/// <summary>建一个独占的临时目录，测试结束时删掉。</summary>
	public static string NewWorkspace(string name)
	{
		string root = Path.Combine(Path.GetTempPath(), $"auto-decrypt-tests-{name}-{Guid.NewGuid():N}");
		Directory.CreateDirectory(root);
		return root;
	}

	/// <summary>把夹具复制到临时目录，返回复制后的路径。</summary>
	public static string CopyFixture(string workspace, string relative)
	{
		string destination = Path.Combine(workspace, Path.GetFileName(relative));
		File.Copy(Fixture(relative), destination, true);
		return destination;
	}

	/// <summary>删目录，删不掉就算了。</summary>
	public static void Cleanup(string path)
	{
		try
		{
			if (Directory.Exists(path))
			{
				Directory.Delete(path, true);
			}
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			// 临时目录清不掉不影响结论。
		}
	}

	/// <summary>执行外部命令，返回退出码和输出。</summary>
	public static (int ExitCode, string Output) Run(string fileName, IEnumerable<string> args, string workingDirectory)
	{
		using Process process = new();
		process.StartInfo = new ProcessStartInfo(fileName, [.. args])
		{
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			WorkingDirectory = workingDirectory,
			StandardOutputEncoding = new UTF8Encoding(false),
			StandardErrorEncoding = new UTF8Encoding(false),
		};
		StringBuilder output = new();
		process.OutputDataReceived += (_, e) => { if (e.Data != null) output.AppendLine(e.Data); };
		process.ErrorDataReceived += (_, e) => { if (e.Data != null) output.AppendLine(e.Data); };
		process.Start();
		process.BeginOutputReadLine();
		process.BeginErrorReadLine();
		process.WaitForExit();
		return (process.ExitCode, output.ToString());
	}
}

/// <summary>
/// 需要 7z 的用例；没装 7z 时自动跳过（7z 由工具在运行时调用，必须是 PATH 上的）。
/// </summary>
public sealed class SevenZFactAttribute : FactAttribute
{
	public SevenZFactAttribute()
	{
		if (!TestPaths.HasSevenZip)
		{
			Skip = "PATH 上没有 7z，跳过需要外部解压工具的用例";
		}
	}
}
