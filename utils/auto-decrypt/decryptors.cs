#!/usr/bin/env -S dotnet --
#:include ../7z.cs
#nullable enable

using System.Text;

/// <summary>一次解密的结果。</summary>
public sealed class DecryptResult
{
	/// <summary>是否成功。</summary>
	public bool Success { get; init; }
	/// <summary>用到的密码，未加密时为 null。</summary>
	public string? Password { get; init; }
	/// <summary>写出的文件。</summary>
	public List<string> Outputs { get; init; } = [];
	/// <summary>失败原因。</summary>
	public string? Error { get; init; }
	/// <summary>是否属于「需要密码但一个候选都没有」。</summary>
	public bool NeedsPassword { get; init; }

	/// <summary>构造成功结果。</summary>
	public static DecryptResult Ok(string? password, IEnumerable<string> outputs) => new()
	{
		Success = true,
		Password = password,
		Outputs = [.. outputs],
	};

	/// <summary>构造失败结果。</summary>
	public static DecryptResult Fail(string error, bool needsPassword = false) => new()
	{
		Success = false,
		Error = error,
		NeedsPassword = needsPassword,
	};
}

/// <summary>
/// 一种解密手段：先由 <see cref="Match"/> 判断结构匹配，再执行对应的解密逻辑。
/// </summary>
/// <remarks>
/// 新增一种加密方式时，实现这个接口并登记到 <see cref="Decryptors.All"/> 即可，
/// 探测、密码猜测、报告都不用改。
/// </remarks>
public interface IDecryptor
{
	/// <summary>报告里显示的加密方式。</summary>
	string Name(ArchiveProbe probe);

	/// <summary>结构是否匹配（只看文件结构，不看密码）。</summary>
	bool Match(ArchiveProbe probe);

	/// <summary>执行解密。</summary>
	Task<DecryptResult> RunAsync(ArchiveProbe probe, IReadOnlyList<string> passwords, string outputDir,
		Action<string>? log, CancellationToken cancellationToken);
}

/// <summary>
/// 全部解密手段。顺序即优先级；结构上互斥的放前面也无所谓，但 ZIP 放最前面。
/// </summary>
public static class Decryptors
{
	/// <summary>已登记的解密手段。</summary>
	public static IReadOnlyList<IDecryptor> All { get; } =
	[
		new ZipEnvelopeDecryptor(),
		new SevenZipDecryptor(),
		new RarDecryptor(),
	];

	/// <summary>按探测结果挑一个。</summary>
	public static IDecryptor? Select(ArchiveProbe probe) => All.FirstOrDefault(d => d.Match(probe));
}

/// <summary>
/// 宿主文件后面拼一个 ZIP 信封（也可能是普通 ZIP）：按 WinZip AES 解密成员。
/// </summary>
public sealed class ZipEnvelopeDecryptor : IDecryptor
{
	/// <inheritdoc/>
	public string Name(ArchiveProbe probe) => probe.Zip?.Describe() ?? "ZIP";

	/// <inheritdoc/>
	public bool Match(ArchiveProbe probe) => probe.Kind == ContainerKind.Zip && probe.Zip != null;

	/// <inheritdoc/>
	public Task<DecryptResult> RunAsync(ArchiveProbe probe, IReadOnlyList<string> passwords, string outputDir,
		Action<string>? log, CancellationToken cancellationToken)
	{
		try
		{
			ZipExtractResult result = ZipExtractor.Extract(probe.Zip!, probe.FirstFile, passwords, outputDir, log);
			return Task.FromResult(DecryptResult.Ok(result.Password, result.Files));
		}
		catch (ZipPasswordException e)
		{
			return Task.FromResult(DecryptResult.Fail(e.Message, e.NeedsPassword));
		}
		catch (Exception e) when (e is not OperationCanceledException)
		{
			return Task.FromResult(DecryptResult.Fail(e.Message));
		}
	}
}

/// <summary>
/// 交给 7z 解压的容器（7z / RAR / 分卷），难点在于先把「不是一个普通文件」的情况拼成普通文件。
/// </summary>
public abstract class SevenZBasedDecryptor : IDecryptor
{
	/// <summary>候选密码为空时用这个去试：7z 对不加密的包不校验密码，能过就说明不需要密码。</summary>
	protected const string PlaceholderPassword = "-";

	/// <inheritdoc/>
	public abstract string Name(ArchiveProbe probe);

	/// <inheritdoc/>
	public abstract bool Match(ArchiveProbe probe);

	/// <inheritdoc/>
	public async Task<DecryptResult> RunAsync(ArchiveProbe probe, IReadOnlyList<string> passwords, string outputDir,
		Action<string>? log, CancellationToken cancellationToken)
	{
		string? temporary = null;
		try
		{
			string source = await PrepareAsync(probe, path => temporary = path, log, cancellationToken);
			List<string> candidates = passwords.Count > 0 ? [.. passwords] : [PlaceholderPassword];
			string? lastError = null;
			string? used = null;
			bool succeeded = false;
			foreach (string password in candidates)
			{
				cancellationToken.ThrowIfCancellationRequested();
				CleanDirectory(outputDir);
				try
				{
					await SevenZ.Extract(new SevenZExtractConfig
					{
						FileName = source,
						OutputDirectory = outputDir,
						Password = password,
					});
					used = password;
					succeeded = true;
					break;
				}
				catch (Exception e) when (e is not OperationCanceledException)
				{
					lastError = e.Message;
					if (IsFatalFailure(e.Message))
					{
						// 磁盘满、没权限这类问题换密码也没用，别把同一份数据再解一遍。
						log?.Invoke($"解压中断：{e.Message}");
						break;
					}
					log?.Invoke($"用密码 {password} 解压失败：{e.Message}");
				}
			}
			if (!succeeded)
			{
				return DecryptResult.Fail(lastError ?? "解压失败", passwords.Count == 0);
			}
			// 确认包到底加没加密：不加密的包对任何密码都放行，不能把占位密码记进历史。
			bool encrypted = used == PlaceholderPassword
				? false
				: await SevenZInspector.IsEncryptedAsync(source, used!, cancellationToken);
			return DecryptResult.Ok(encrypted ? used : null, ListFiles(outputDir));
		}
		catch (Exception e) when (e is not OperationCanceledException)
		{
			return DecryptResult.Fail(e.Message);
		}
		finally
		{
			if (temporary != null)
			{
				TryDelete(temporary);
			}
		}
	}

	/// <summary>准备可以直接交给 7z 的单个文件，需要临时文件时通过回调交回所有权。</summary>
	protected abstract Task<string> PrepareAsync(ArchiveProbe probe, Action<string> temporary,
		Action<string>? log, CancellationToken cancellationToken);

	/// <summary>
	/// 判断这个错误是不是「跟密码无关、换密码也没用」的那类（磁盘满、没有写权限）。
	/// </summary>
	protected static bool IsFatalFailure(string message)
	{
		return message.Contains("磁盘空间", StringComparison.Ordinal)
			|| message.Contains("No space left", StringComparison.OrdinalIgnoreCase)
			|| message.Contains("拒绝访问", StringComparison.Ordinal)
			|| message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
			|| message.Contains("Read-only file system", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>清空输出目录（换密码重试前要把上一次的残渣清掉）。</summary>
	protected static void CleanDirectory(string path)
	{
		if (!Directory.Exists(path))
		{
			Directory.CreateDirectory(path);
			return;
		}
		foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
		{
			TryDelete(file);
		}
		foreach (string dir in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories)
			.OrderByDescending(d => d.Length))
		{
			try
			{
				Directory.Delete(dir, false);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				// 删不掉就留着，不影响解压。
			}
		}
	}

	/// <summary>列出目录里的文件。</summary>
	protected static List<string> ListFiles(string path)
	{
		return Directory.Exists(path)
			? [.. Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal)]
			: [];
	}

	/// <summary>删文件，删不掉就算了。</summary>
	protected static void TryDelete(string path)
	{
		try
		{
			File.Delete(path);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			// 临时文件删不掉不影响结果。
		}
	}

	/// <summary>建一个临时文件路径。</summary>
	protected static string CreateTemporaryPath(string extension)
	{
		return Path.Combine(Path.GetTempPath(), $"auto-decrypt-{Guid.NewGuid():N}{extension}");
	}
}

/// <summary>7z：普通 7z、7z 分卷、改名后的 7z 分卷。</summary>
public sealed class SevenZipDecryptor : SevenZBasedDecryptor
{
	/// <inheritdoc/>
	public override string Name(ArchiveProbe probe)
	{
		if (probe.Unit.IsVolumes)
		{
			return $"7z 分卷（{probe.Unit.Files.Count} 卷）";
		}
		return probe.SignatureOffset > 0 ? "7z（尾部拼接）" : "7z";
	}

	/// <inheritdoc/>
	public override bool Match(ArchiveProbe probe) => probe.Kind == ContainerKind.SevenZip;

	/// <inheritdoc/>
	protected override async Task<string> PrepareAsync(ArchiveProbe probe, Action<string> temporary,
		Action<string>? log, CancellationToken cancellationToken)
	{
		if (probe.SignatureOffset > 0)
		{
			string path = CreateTemporaryPath(".7z");
			temporary(path);
			await CopyRangeAsync(probe.FirstFile, probe.SignatureOffset, path, cancellationToken);
			log?.Invoke($"从偏移 {probe.SignatureOffset} 截出 7z 主体");
			return path;
		}
		if (!probe.Unit.IsVolumes)
		{
			return probe.FirstFile;
		}
		// 分卷名字是标准的 名字.7z.001 时 7z 自己能顺着找后续卷；改过名的（例如 .001.TXT）就只能先拼起来。
		if (IsCanonicalVolume(probe.Unit))
		{
			return probe.FirstFile;
		}
		string merged = CreateTemporaryPath(".7z");
		temporary(merged);
		await ConcatAsync(probe.Unit.Files, merged, cancellationToken);
		log?.Invoke($"把 {probe.Unit.Files.Count} 个分卷拼成临时 7z");
		return merged;
	}

	/// <summary>分卷名是不是 7z 认得的 <c>名字.7z.001</c> 形式。</summary>
	private static bool IsCanonicalVolume(DecryptUnit unit)
	{
		return Path.GetFileName(unit.Files[0]).EndsWith(".7z.001", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>把多个分卷按顺序拼成一个文件。</summary>
	internal static async Task ConcatAsync(IReadOnlyList<string> parts, string destination, CancellationToken cancellationToken)
	{
		await using FileStream output = File.Create(destination);
		foreach (string part in parts)
		{
			cancellationToken.ThrowIfCancellationRequested();
			await using FileStream input = File.OpenRead(part);
			await input.CopyToAsync(output, cancellationToken);
		}
	}

	/// <summary>从指定偏移截到文件末尾。</summary>
	internal static async Task CopyRangeAsync(string source, long offset, string destination, CancellationToken cancellationToken)
	{
		await using FileStream input = File.OpenRead(source);
		input.Seek(offset, SeekOrigin.Begin);
		await using FileStream output = File.Create(destination);
		await input.CopyToAsync(output, cancellationToken);
	}
}

/// <summary>RAR：普通 RAR，或拼在宿主文件尾部的一段 RAR。</summary>
public sealed class RarDecryptor : SevenZBasedDecryptor
{
	/// <inheritdoc/>
	public override string Name(ArchiveProbe probe)
	{
		return probe.SignatureOffset > 0 ? "RAR（尾部拼接）" : "RAR";
	}

	/// <inheritdoc/>
	public override bool Match(ArchiveProbe probe) => probe.Kind == ContainerKind.Rar;

	/// <inheritdoc/>
	protected override async Task<string> PrepareAsync(ArchiveProbe probe, Action<string> temporary,
		Action<string>? log, CancellationToken cancellationToken)
	{
		if (probe.SignatureOffset <= 0)
		{
			return probe.FirstFile;
		}
		string path = CreateTemporaryPath(".rar");
		temporary(path);
		await SevenZipDecryptor.CopyRangeAsync(probe.FirstFile, probe.SignatureOffset, path, cancellationToken);
		log?.Invoke($"从偏移 {probe.SignatureOffset} 截出 RAR 主体");
		return path;
	}
}

/// <summary>
/// 判断 7z 包有没有加密。7z 对不加密的包不校验密码，所以「解得开」不代表「密码对了」。
/// </summary>
public static class SevenZInspector
{
	/// <summary>
	/// 用指定密码列一下包内容，看条目里有没有加密标记。
	/// </summary>
	public static async Task<bool> IsEncryptedAsync(string archive, string password, CancellationToken cancellationToken)
	{
		try
		{
			CodePages.RegisterGBK();
			ProcessResult result = await ProcessRun.RunAsync("7z", ["l", "-slt", $"-p{password}", archive],
				workingDirectory: Path.GetDirectoryName(archive), encoding: Encoding.GetEncoding("GBK"),
				cancellationToken: cancellationToken);
			return result.StdOut.Contains("Encrypted = +", StringComparison.Ordinal);
		}
		catch (Exception e) when (e is not OperationCanceledException)
		{
			// 列不出来就当加密处理（不会污染历史密码），解压本身已经成功了。
			return true;
		}
	}
}
