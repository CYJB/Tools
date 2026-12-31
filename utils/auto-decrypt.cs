#!/usr/bin/env -S dotnet --
#:include auto-decrypt/apate.cs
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
	/// <summary>输出位置（跑完压平目录后会改成最终位置）。</summary>
	public string Output { get; set; } = "";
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
	/// <summary>删掉的中间产物个数（级联时解完一层就把上一层解出来的容器删掉）。</summary>
	public int Cleaned { get; set; }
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
	/// <summary>ZIP EOCD 签名。</summary>
	private static readonly byte[] ZipEocdSignature = [0x50, 0x4B, 0x05, 0x06];
	/// <summary>执行批量解密。</summary>
	/// <remarks>
	/// 按层推进：先把这一层所有单位解完，再把这一层解出来的文件重新分组、挑出还是容器的当作下一层。
	/// 必须整层一起分组，因为一个 7z 的几卷可能分别来自两个伪装 mp4，解出来落在两个不同的输出目录里，
	/// 只有跨目录合并才能拼回完整的包。
	/// </remarks>
	public async Task<AutoDecryptReport> RunAsync(AutoDecryptOptions options, Action<string>? log = null,
		CancellationToken cancellationToken = default)
	{
		AutoDecryptReport report = new();
		List<(DecryptUnit Unit, int Depth, string Root)> pending =
		[
			.. UnitScanner.Scan(options.Directory, options.Recursive)
				.Select(unit => (unit, 0, options.OutputDirectory)),
		];
		// 本次运行建出来的输出目录，跑完要拿它们把中间层压平（不碰压缩包自己的目录结构）。
		List<string> createdDirs = [];
		// 同一次运行里试出来的密码，后面的文件可以直接重用。
		List<string> sessionPasswords = [];
		while (pending.Count > 0)
		{
			int depth = pending[0].Depth;
			List<string> produced = [];
			foreach ((DecryptUnit unit, int unitDepth, string root) in pending)
			{
				cancellationToken.ThrowIfCancellationRequested();
				ArchiveProbe probe = ArchiveProber.Probe(unit);
				IDecryptor? decryptor = Decryptors.Select(probe);
				if (decryptor == null)
				{
					report.Rows.Add(new AutoDecryptRow
					{
						Source = unit.DisplayName,
						Mechanism = "未识别",
						Status = "跳过",
						Note = unitDepth == 0 ? "不是已知的加密容器" : "",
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
				createdDirs.Add(outputDir);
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
				List<string> outputs = [.. result.Outputs.Where(File.Exists)];
				produced.AddRange(outputs);
				// 层数不够时在报告里提示一句，否则用户不知道里面还套着压缩包。
				List<DecryptUnit> containers = [.. UnitScanner.Group(outputs).Where(ProbablyContainer)];
				report.Rows.Add(new AutoDecryptRow
				{
					Source = unit.DisplayName,
					Mechanism = decryptor.Name(probe),
					Password = result.Password ?? "（无需密码）",
					Status = "成功",
					Output = outputDir,
					Note = result.Outputs.Count == 1 && containers.Count == 0
						? Path.GetFileName(result.Outputs[0])
						: InlineNote(result, containers, unitDepth, options.MaxDepth),
				});
				report.Succeeded++;
				// 这一层解出来了，它自己的输入（上一层解出来的加密容器）就没用了，随手删掉省磁盘：
				// 「源文件 → A → B → C」解出 B 就把 A 删掉。传进来的源文件永远不动；
				// 某一层失败时它的输入也留着，换个密码能原地重试。
				if (unitDepth > 0)
				{
					report.Cleaned += DeleteIntermediates(unit.Files, options.OutputDirectory, log);
				}
			}
			if (depth + 1 >= options.MaxDepth)
			{
				break;
			}
			pending = BuildNextLevel(produced, options.OutputDirectory, depth + 1);
		}
		if (!options.DryRun)
		{
			// 套娃会留下 553/553/标题/ 这种重复目录，跑完统一往上提，报告里的输出位置也跟着改。
			List<(string From, string To)> moves = Flatten(options.OutputDirectory, createdDirs, log);
			foreach (AutoDecryptRow row in report.Rows)
			{
				row.Output = MapPath(row.Output, moves);
			}
		}
		return report;
	}

	/// <summary>
	/// 跑完之后把结果往上提，别让套娃留下那么深的目录。
	/// </summary>
	/// <remarks>
	/// 每层解密都会按内层容器的基名建一个目录，所以 553.tar → 553.7z 这种会出现 <c>553/553/标题/</c>。
	/// 中间产物删掉之后这些目录往往只剩一个子目录，于是分两步压：
	/// 先把「父目录里只剩它自己」的中间层内容上提一层，最后把顶层目录里唯一的那一个子目录提到输出根目录下。
	/// 只动本次运行建出来的目录，压缩包自己的目录结构（例如 <c>2019/0001.jpg</c>）不碰；
	/// 解出来是一堆散文件时仍旧留在以源文件命名的目录里，不会摊到根目录。
	/// </remarks>
	/// <returns>目录移动记录，用来把报告里的输出路径改到新位置。</returns>
	private static List<(string From, string To)> Flatten(string outputRoot, IReadOnlyList<string> createdDirs,
		Action<string>? log)
	{
		List<(string From, string To)> moves = [];
		string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputRoot));
		HashSet<string> known = new(createdDirs, StringComparer.OrdinalIgnoreCase);
		// 越深越先压：压完里层，外层才可能变成「只剩一个子目录」。
		foreach (string dir in createdDirs.OrderByDescending(path => path.Length))
		{
			if (!Directory.Exists(dir))
			{
				continue;
			}
			string? parent = Path.GetDirectoryName(dir);
			if (parent == null || !known.Contains(parent))
			{
				// 父目录不是本次运行建的（输出根目录，或者压缩包内部的目录），这一层不压。
				continue;
			}
			string[] entries = Directory.GetFileSystemEntries(parent);
			// 「父目录里只剩它一个」才谈得上把内容上提一层；同级还有别的兄弟时不能动。
			if (entries.Length == 1 && string.Equals(entries[0], dir, StringComparison.OrdinalIgnoreCase)
				&& MoveContents(dir, parent))
			{
				moves.Add((dir, parent));
				log?.Invoke($"压掉多余的一层目录：{dir}");
				continue;
			}
			// 压缩包里的顶层目录跟这一层目录同名（001.jpg.zst → 001.jpg → 001/001/）时，搬内容会撞名字，
			// 直接把同名的那层子目录提上来顶替自己：路径没变，报告里的位置也不用改。
			// 这一条跟兄弟目录的多少无关——13 个压缩包各自带一层同名顶层文件夹时，
			// 每个 <包名>/<同名文件夹>/ 都要压掉，不然结果里会留下 Vol.NN/Vol.NN/ 这种重复。
			if (CollapseSameNamedSubdirectory(dir))
			{
				log?.Invoke($"压掉同名的一层目录：{dir}");
			}
		}
		// 顶层目录里只剩一个子目录时，把它提到输出根目录下（重名时加序号）。
		foreach (string dir in createdDirs.OrderBy(path => path.Length))
		{
			if (!Directory.Exists(dir) || !IsDirectChild(dir, root))
			{
				continue;
			}
			string[] entries = Directory.GetFileSystemEntries(dir);
			if (entries.Length != 1 || !Directory.Exists(entries[0]))
			{
				continue;
			}
			string source = entries[0];
			string name = Path.GetFileName(source);
			string target = Path.Combine(root, name);
			try
			{
				if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase))
				{
					// 压缩包里的文件夹跟源目录同名：先给源目录改个名腾出位置，再把子目录搬上去。
					string spare = UniquePath(root, Path.GetFileName(dir));
					Directory.Move(dir, spare);
					target = Path.Combine(root, name);
					Directory.Move(Path.Combine(spare, name), target);
					Directory.Delete(spare);
				}
				else
				{
					target = UniquePath(root, name);
					Directory.Move(source, target);
					Directory.Delete(dir);
				}
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				log?.Invoke($"没能把 {name} 提到输出根目录：{e.Message}");
				continue;
			}
			moves.Add((dir, target));
			// 报告里可能正好指着被提上来的那个子目录（它往往是下一层解密的输出目录），一并改到新位置。
			moves.Add((source, target));
			log?.Invoke($"把 {name} 提到输出根目录：{target}");
		}
		return moves;
	}

	/// <summary>
	/// 目录里只有一个和它同名的子目录时，让那层子目录顶替自己：<c>001.jpg/001/001/</c> → <c>001.jpg/001/</c>。
	/// </summary>
	/// <remarks>
	/// 每层解密都按内层容器的基名建目录，而压缩包自己的顶层文件夹常常正好同名（<c>001.jpg.zst</c> 摊出来的
	/// 7z 落在 <c>001.jpg/001/</c> 里，7z 里又是一层 <c>001/</c>）。这时搬内容会撞上目标路径，
	/// 只能让同名的那层顶替上来；路径没变，报告里的输出位置也不用改。
	/// </remarks>
	private static bool CollapseSameNamedSubdirectory(string directory)
	{
		string? parent = Path.GetDirectoryName(directory);
		string name = Path.GetFileName(directory);
		string[] entries = Directory.GetFileSystemEntries(directory);
		if (parent == null || entries.Length != 1 || !Directory.Exists(entries[0])
			|| !string.Equals(Path.GetFileName(entries[0]), name, StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		// 先整个挪到旁边的临时名字，再把里面的同名目录搬回原位（挪着挪着失败就还原）。
		string spare = Path.Combine(parent, $"~auto-decrypt-{Guid.NewGuid():N}");
		try
		{
			Directory.Move(directory, spare);
			try
			{
				Directory.Move(Path.Combine(spare, name), directory);
			}
			catch
			{
				Directory.Move(spare, directory);
				throw;
			}
			try
			{
				Directory.Delete(spare);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				// 空壳删不掉不影响结果。
			}
			return true;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	/// <summary>把目录里的东西搬到另一个目录，然后删掉空掉的自己。</summary>
	/// <returns>是否搬成功（目标已存在等情况下放弃，原样留着）。</returns>
	private static bool MoveContents(string source, string destination)
	{
		try
		{
			foreach (string entry in Directory.GetFileSystemEntries(source))
			{
				Directory.Move(entry, Path.Combine(destination, Path.GetFileName(entry)));
			}
			Directory.Delete(source);
			return true;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	/// <summary>这个目录是不是 <paramref name="root"/> 的直接子目录。</summary>
	private static bool IsDirectChild(string path, string root)
	{
		return string.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)), root,
			StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>把报告里的路径按目录移动记录改到新位置。</summary>
	private static string MapPath(string path, IReadOnlyList<(string From, string To)> moves)
	{
		if (path.Length == 0 || moves.Count == 0)
		{
			return path;
		}
		// 一次移动可能只是链条里的一环（里层 → 外层 → 根目录），多走几遍直到不再变化。
		for (int pass = 0; pass <= moves.Count; pass++)
		{
			bool changed = false;
			// 先只认「整条路径正好是被移动的那个目录」：父目录的前缀规则必须让位，否则
			// 001.jpg 提到根目录这条规则会先把 001.jpg/001 改成 001/001，压掉同名目录的那条就匹配不上了。
			foreach ((string from, string to) in moves)
			{
				if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase)
					&& string.Equals(path, from, StringComparison.OrdinalIgnoreCase))
				{
					path = to;
					changed = true;
				}
			}
			if (!changed)
			{
				foreach ((string from, string to) in moves)
				{
					if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
					{
						continue;
					}
					if (path.StartsWith(from + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
					{
						path = to + path[from.Length..];
						changed = true;
						break;
					}
				}
			}
			if (!changed)
			{
				break;
			}
		}
		return path;
	}

	/// <summary>
	/// 删掉一组中间产物，顺手把因此变空的目录也删掉。
	/// </summary>
	/// <remarks>
	/// 只在上一层解成功之后调用，所以失败的那些容器会留着，换个密码还能原地重试；
	/// 删除范围也限制在输出根目录以内，不会碰到源文件。
	/// </remarks>
	/// <returns>删掉的文件个数。</returns>
	private static int DeleteIntermediates(IReadOnlyList<string> files, string outputRoot, Action<string>? log)
	{
		string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputRoot));
		int deleted = 0;
		foreach (string file in files)
		{
			try
			{
				File.Delete(file);
				deleted++;
				log?.Invoke($"删掉中间产物：{file}");
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				log?.Invoke($"删不掉中间产物：{file}（{e.Message}）");
				continue;
			}
			PruneEmptyDirectories(Path.GetDirectoryName(file), root);
		}
		return deleted;
	}

	/// <summary>从这个目录往上删空目录，到输出根目录为止。</summary>
	private static void PruneEmptyDirectories(string? directory, string root)
	{
		while (directory != null)
		{
			string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
			// 只删输出根目录「里面」的目录，根目录本身和它外面的都不动。
			if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
			{
				return;
			}
			try
			{
				if (Directory.EnumerateFileSystemEntries(full).Any())
				{
					return;
				}
				Directory.Delete(full);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				return;
			}
			directory = Path.GetDirectoryName(full);
		}
	}

	/// <summary>
	/// 把这一层解出来的文件重新分组，挑出还是容器的当作下一层。
	/// </summary>
	/// <remarks>
	/// 分组允许跨目录：伪装 mp4 里各装一卷时，两卷会分别落在两个单位自己的输出目录里。
	/// 跨目录的组没有共同的上级目录，输出统一放到会话的输出根目录下。
	/// </remarks>
	private static List<(DecryptUnit Unit, int Depth, string Root)> BuildNextLevel(IEnumerable<string> files,
		string sessionRoot, int depth)
	{
		List<(DecryptUnit Unit, int Depth, string Root)> next = [];
		foreach (DecryptUnit unit in UnitScanner.Group(files, crossDirectories: true))
		{
			if (!ProbablyContainer(unit))
			{
				continue;
			}
			next.Add((unit, depth, CommonDirectory(unit.Files) ?? sessionRoot));
		}
		return next;
	}

	/// <summary>一组文件共同的上级目录；跨目录时返回 null。</summary>
	private static string? CommonDirectory(IReadOnlyList<string> files)
	{
		string? directory = Path.GetDirectoryName(files[0]);
		return files.All(file => string.Equals(Path.GetDirectoryName(file), directory, StringComparison.Ordinal))
			? directory
			: null;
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

	/// <summary>粗筛：这个文件像不像加密容器（只看头部签名和尾部 128 KB，成本恒定）。</summary>
	private static bool ProbablyContainer(DecryptUnit unit)
	{
		string file = unit.FirstFile;
		try
		{
			// 7z / RAR / ZIP 的签名在文件头；tar 的 magic 在头部 257 字节处（老式 V7 tar 没有 magic，按校验和认）；
			// zstd / LZ4 这种纯压缩外壳只看头部 4 字节，摊开之后里层还要接着解。
			// PKZIP 老式分卷的首卷后面还要接着拼卷；Apate 伪装文件靠尾巴判断，还原出来通常还是容器。
			if (unit.IsSpannedZip || ApateDetector.IsApate(file) || ArchiveProber.HasArchiveSignature(file)
				|| ArchiveProber.HasTarSignature(file) || ArchiveProber.HasCompressedSignature(file))
			{
				return true;
			}
			using FileStream stream = File.OpenRead(file);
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
		string path = UniquePath(root, baseName);
		Directory.CreateDirectory(path);
		return path;
	}

	/// <summary>在 <paramref name="root"/> 里取一个还不存在的路径，重名时加序号。</summary>
	private static string UniquePath(string root, string name)
	{
		string safe = SanitizeName(name);
		string path = Path.Combine(root, safe);
		int index = 2;
		while (Directory.Exists(path) || File.Exists(path))
		{
			path = Path.Combine(root, $"{safe} ({index++})");
		}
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
