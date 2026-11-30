#!/usr/bin/env -S dotnet --
#:include auto-decrypt/passwords.cs
#:include auto-decrypt/zip-envelope.cs
#:include auto-decrypt/units.cs
#:include auto-decrypt/decryptors.cs
#nullable enable

using System.Text;

/// <summary>
/// 一次批量解密的参数。
/// </summary>
public sealed class AutoDecryptOptions
{
	/// <summary>要扫描的目录。</summary>
	public required string Directory { get; init; }
	/// <summary>输出根目录。</summary>
	public required string OutputDirectory { get; init; }
	/// <summary>是否递归子目录。</summary>
	public bool Recursive { get; init; }
	/// <summary>
	/// 级联层数：解出来的文件如果还是加密容器（例如 ZIP 信封里放的是 rar），最多再解几层。
	/// 1 表示只处理传入目录里的文件。
	/// </summary>
	public int MaxDepth { get; init; } = 5;
	/// <summary>命令行显式传入的密码，按顺序尝试。</summary>
	public IReadOnlyList<string> Passwords { get; init; } = [];
	/// <summary>只识别不落盘。</summary>
	public bool DryRun { get; init; }
}

/// <summary>报告里的一行。</summary>
public sealed class AutoDecryptRow
{
	/// <summary>源文件（或分卷组）。</summary>
	public string Source { get; init; } = "";
	/// <summary>匹配到的加密方式。</summary>
	public string Mechanism { get; init; } = "";
	/// <summary>用到的密码。</summary>
	public string Password { get; init; } = "";
	/// <summary>结果：成功 / 失败 / 跳过。</summary>
	public string Status { get; init; } = "";
	/// <summary>输出位置。</summary>
	public string Output { get; init; } = "";
	/// <summary>补充说明。</summary>
	public string Note { get; init; } = "";
}

/// <summary>批量解密的结果汇总。</summary>
public sealed class AutoDecryptReport
{
	/// <summary>明细。</summary>
	public List<AutoDecryptRow> Rows { get; } = [];
	/// <summary>成功数。</summary>
	public int Succeeded { get; set; }
	/// <summary>失败数。</summary>
	public int Failed { get; set; }
	/// <summary>跳过数。</summary>
	public int Skipped { get; set; }
	/// <summary>本次新记入历史的密码个数。</summary>
	public int Remembered { get; set; }
	/// <summary>是否有失败项（决定退出码）。</summary>
	public bool HasFailure => Failed > 0;
}

/// <summary>
/// 批量解密：扫描目录 → 分组（分卷）→ 探测加密方式 → 依次试密码 → 落盘 → 必要时级联。
/// </summary>
/// <remarks>
/// 结构探测和密码尝试是分开的两步：先由 <see cref="Decryptors"/> 里第一个匹配上的手段决定
/// 怎么解，再把「命令行密码 + 历史密码」按顺序丢给它。所以同一批文件里混着不同加密方式也没关系。
/// </remarks>
public sealed class AutoDecryptEngine(PasswordBook passwords, Action<string>? onRemember = null)
{
	/// <summary>7z 文件签名。</summary>
	private static readonly byte[] SevenZSignature = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
	/// <summary>RAR 文件签名（4.x 和 5.x 的前 6 字节一致）。</summary>
	private static readonly byte[] RarSignature = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07];
	/// <summary>ZIP 局部头签名。</summary>
	private static readonly byte[] ZipLocalSignature = [0x50, 0x4B, 0x03, 0x04];
	/// <summary>ZIP EOCD 签名。</summary>
	private static readonly byte[] ZipEocdSignature = [0x50, 0x4B, 0x05, 0x06];
	/// <summary>执行批量解密。</summary>
	public async Task<AutoDecryptReport> RunAsync(AutoDecryptOptions options, Action<string>? log = null,
		CancellationToken cancellationToken = default)
	{
		AutoDecryptReport report = new();
		Queue<(DecryptUnit Unit, int Depth, string Root)> queue = new();
		foreach (DecryptUnit unit in UnitScanner.Scan(options.Directory, options.Recursive))
		{
			queue.Enqueue((unit, 0, options.OutputDirectory));
		}
		// 同一次运行里试出来的密码，后面的文件可以直接重用。
		List<string> sessionPasswords = [];
		while (queue.Count > 0)
		{
			cancellationToken.ThrowIfCancellationRequested();
			(DecryptUnit unit, int depth, string root) = queue.Dequeue();
			ArchiveProbe probe = ArchiveProber.Probe(unit);
			IDecryptor? decryptor = Decryptors.Select(probe);
			if (decryptor == null)
			{
				report.Rows.Add(new AutoDecryptRow
				{
					Source = unit.DisplayName,
					Mechanism = "未识别",
					Status = "跳过",
					Note = depth == 0 ? "不是已知的加密容器" : "",
				});
				report.Skipped++;
				continue;
			}
			if (options.DryRun)
			{
				report.Rows.Add(new AutoDecryptRow
				{
					Source = unit.DisplayName,
					Mechanism = decryptor.Name(probe),
					Status = "可解密",
					Note = probe.Unit.IsVolumes ? $"{probe.Unit.Files.Count} 卷，共 {probe.TotalLength} 字节" : "",
				});
				continue;
			}
			string outputDir = CreateOutputDirectory(root, unit.BaseName);
			log?.Invoke($"[{unit.DisplayName}] 匹配到 {decryptor.Name(probe)}");
			List<string> candidates = [.. sessionPasswords];
			candidates.AddRange(passwords.Candidates(options.Passwords));
			DecryptResult result = await decryptor.RunAsync(probe, candidates, outputDir, log, cancellationToken);
			if (!result.Success)
			{
				report.Rows.Add(new AutoDecryptRow
				{
					Source = unit.DisplayName,
					Mechanism = decryptor.Name(probe),
					Status = "失败",
					Note = result.NeedsPassword ? "需要密码：用 auto-decrypt <目录> <密码> 再跑一次" : result.Error ?? "解密失败",
				});
				report.Failed++;
				continue;
			}
			if (result.Password != null)
			{
				if (passwords.Remember(result.Password))
				{
					report.Remembered++;
					onRemember?.Invoke(result.Password);
				}
				if (!sessionPasswords.Contains(result.Password))
				{
					sessionPasswords.Insert(0, result.Password);
				}
			}
			// 解出来的文件里如果还有压缩包，看级联层数够不够，不够就在报告里提示一句。
			List<DecryptUnit> nested = [.. UnitScanner.Group(result.Outputs.Where(File.Exists))];
			List<DecryptUnit> containers = [.. nested.Where(ProbablyContainer)];
			if (depth + 1 < options.MaxDepth)
			{
				foreach (DecryptUnit next in containers)
				{
					queue.Enqueue((next, depth + 1, outputDir));
				}
			}
			report.Rows.Add(new AutoDecryptRow
			{
				Source = unit.DisplayName,
				Mechanism = decryptor.Name(probe),
				Password = result.Password ?? "（无需密码）",
				Status = "成功",
				Output = outputDir,
				Note = result.Outputs.Count == 1 && containers.Count == 0
					? Path.GetFileName(result.Outputs[0])
					: InlineNote(result, containers, depth, options.MaxDepth),
			});
			report.Succeeded++;
		}
		return report;
	}

	/// <summary>成功一行的补充说明。</summary>
	private static string InlineNote(DecryptResult result, List<DecryptUnit> containers, int depth, int maxDepth)
	{
		string note = result.Outputs.Count == 1 ? Path.GetFileName(result.Outputs[0]) : $"{result.Outputs.Count} 个文件";
		if (containers.Count > 0 && depth + 1 >= maxDepth)
		{
			note += $"，里面还有 {containers.Count} 个压缩包（加 -d {maxDepth + 1} 继续解）";
		}
		return note;
	}

	/// <summary>粗筛：这个文件像不像加密容器（只读头部签名和尾部 128 KB，成本恒定）。</summary>
	private static bool ProbablyContainer(DecryptUnit unit)
	{
		string file = unit.FirstFile;
		try
		{
			using FileStream stream = File.OpenRead(file);
			byte[] head = new byte[8];
			int read = stream.Read(head, 0, head.Length);
			ReadOnlySpan<byte> span = head.AsSpan(0, read);
			if (span.StartsWith(SevenZSignature) || span.StartsWith(RarSignature) || span.StartsWith(ZipLocalSignature))
			{
				return true;
			}
			int window = (int)Math.Min(stream.Length, 128 * 1024);
			byte[] tail = new byte[window];
			stream.Seek(stream.Length - window, SeekOrigin.Begin);
			int tailRead = stream.Read(tail, 0, window);
			return tail.AsSpan(0, tailRead).IndexOf(ZipEocdSignature) >= 0;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	/// <summary>按基名建输出目录，重名时加序号。</summary>
	private static string CreateOutputDirectory(string root, string baseName)
	{
		Directory.CreateDirectory(root);
		string safe = SanitizeName(baseName);
		string path = Path.Combine(root, safe);
		int index = 2;
		while (Directory.Exists(path) || File.Exists(path))
		{
			path = Path.Combine(root, $"{safe} ({index++})");
		}
		Directory.CreateDirectory(path);
		return path;
	}

	/// <summary>把名字里不能做文件名的字符换掉。</summary>
	private static string SanitizeName(string name)
	{
		if (string.IsNullOrWhiteSpace(name))
		{
			return "output";
		}
		StringBuilder builder = new(name.Length);
		foreach (char c in name)
		{
			builder.Append(Path.GetInvalidFileNameChars().Contains(c) ? '_' : c);
		}
		string result = builder.ToString().Trim().TrimEnd('.');
		return result.Length == 0 ? "output" : result;
	}
}
