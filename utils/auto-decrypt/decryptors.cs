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
		new SplitZipDecryptor(),
		new SpannedZipDecryptor(),
		new ApateDecryptor(),
		new SevenZipDecryptor(),
		new RarDecryptor(),
		new TarDecryptor(),
		new ZstdDecryptor(),
		new Lz4Decryptor(),
	];

	/// <summary>按探测结果挑一个。</summary>
	public static IDecryptor? Select(ArchiveProbe probe) => All.FirstOrDefault(d => d.Match(probe));
}

/// <summary>
/// 宿主文件后面拼一个 ZIP 信封（也可能是普通 ZIP）：按 WinZip AES / ZipCrypto 解密成员。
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
/// 一组 ZIP 分卷（<c>名字.zip.001</c>、<c>.002</c>…）：按顺序拼成一条流再当普通 ZIP 解。
/// </summary>
/// <remarks>
/// 有些站点把「一个 zip」切成几段、每段再单独塞进一个外壳里；拼出来的就是完整的 ZIP，
/// 所以不需要先落盘成一个 GB 级的临时文件，直接在这条流上解析和解密。
/// </remarks>
public sealed class SplitZipDecryptor : IDecryptor
{
	/// <inheritdoc/>
	public string Name(ArchiveProbe probe) => $"ZIP 分卷（{probe.Unit.Files.Count} 卷）";

	/// <inheritdoc/>
	public bool Match(ArchiveProbe probe) => probe.Kind == ContainerKind.SplitZip;

	/// <inheritdoc/>
	public Task<DecryptResult> RunAsync(ArchiveProbe probe, IReadOnlyList<string> passwords, string outputDir,
		Action<string>? log, CancellationToken cancellationToken)
	{
		try
		{
			using ConcatenatedStream stream = new(probe.Unit.Files);
			ZipEnvelope? envelope = ZipProbe.TryRead(stream, stream.Length);
			if (envelope == null)
			{
				return Task.FromResult(DecryptResult.Fail("分卷拼起来不是完整的 ZIP（可能缺卷或卷序不对）"));
			}
			log?.Invoke($"分卷拼成 {stream.Length} 字节的 ZIP：{envelope.Describe()}");
			ZipExtractResult result = ZipExtractor.Extract(envelope, stream, passwords, outputDir, log);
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
/// PKZIP 老式分卷（<c>名字.z01</c>、<c>名字.z02</c>…<c>名字.zip</c>）：和 <c>.001</c> 那套的分卷一样拼成一条流，
/// 区别在于中央目录里的局部头偏移是「相对条目所在的那一卷」的，解析时按卷起点换算
/// （<see cref="ZipProbe"/> 会通过 <see cref="ConcatenatedStream.TryGetVolumeStart"/> 拿到各卷起点）。
/// </summary>
public sealed class SpannedZipDecryptor : IDecryptor
{
	/// <inheritdoc/>
	public string Name(ArchiveProbe probe) => $"ZIP 分卷（PKZIP，{probe.Unit.Files.Count} 卷）";

	/// <inheritdoc/>
	public bool Match(ArchiveProbe probe) => probe.Kind == ContainerKind.SpannedZip;

	/// <inheritdoc/>
	public Task<DecryptResult> RunAsync(ArchiveProbe probe, IReadOnlyList<string> passwords, string outputDir,
		Action<string>? log, CancellationToken cancellationToken)
	{
		try
		{
			using ConcatenatedStream stream = new(probe.Unit.Files);
			ZipEnvelope? envelope = ZipProbe.TryRead(stream, stream.Length);
			if (envelope == null)
			{
				return Task.FromResult(DecryptResult.Fail("分卷拼起来不是完整的 ZIP（可能缺卷或卷序不对）"));
			}
			log?.Invoke($"分卷拼成 {stream.Length} 字节的 ZIP：{envelope.Describe()}");
			ZipExtractResult result = ZipExtractor.Extract(envelope, stream, passwords, outputDir, log);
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
/// Apate（v1.x）伪装文件：把原文件头换成一个「面具」文件头、原文件头倒序藏在末尾并记下面具长度。
/// 还原不需要密码，只要按末尾的长度把倒序的原文件头翻回来、截掉尾巴；还原出来的东西
/// 再交给级联（通常是加密的 ZIP / 7z）继续解。
/// </summary>
public sealed class ApateDecryptor : IDecryptor
{
	/// <inheritdoc/>
	public string Name(ArchiveProbe probe) => "Apate 伪装";

	/// <inheritdoc/>
	public bool Match(ArchiveProbe probe) => probe.Kind == ContainerKind.Apate;

	/// <inheritdoc/>
	public async Task<DecryptResult> RunAsync(ArchiveProbe probe, IReadOnlyList<string> passwords, string outputDir,
		Action<string>? log, CancellationToken cancellationToken)
	{
		try
		{
			if (!ApateDetector.TryRead(probe.FirstFile, out ApateInfo info))
			{
				return DecryptResult.Fail("不是 Apate 伪装文件");
			}
			// 还原出来的文件名沿用源文件的基名，扩展名按内容猜（ZIP / 7z / RAR……），
			// 级联的下一层和报告里都能一眼看出是什么。
			string destination = Path.Combine(outputDir, probe.Unit.BaseName + ApateDetector.GetExtension(info.OriginalHead));
			log?.Invoke($"还原 Apate 伪装：面具 {info.MaskLength} 字节，原文件 {info.OriginalLength} 字节");
			await ApateDetector.RevealAsync(probe.FirstFile, destination, info, cancellationToken);
			return DecryptResult.Ok(null, [destination]);
		}
		catch (Exception e) when (e is not OperationCanceledException)
		{
			return DecryptResult.Fail(e.Message);
		}
	}
}

/// <summary>
/// 交给 7z 解压的容器（7z / RAR / 分卷 / tar），难点在于先把「不是一个普通文件」的情况拼成普通文件。
/// </summary>
public abstract class SevenZBasedDecryptor : IDecryptor
{
	/// <summary>候选密码为空时用这个去试：7z 对不加密的包不校验密码，能过就说明不需要密码。</summary>
	protected const string PlaceholderPassword = "-";

	/// <summary>
	/// 这种容器能不能带密码。tar 之类格式里根本没有加密字段，返回 false：不试候选密码，
	/// 也不用再去问 7z「这个包加没加密」。
	/// </summary>
	protected virtual bool CanBeEncrypted => true;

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
			// 临时文件放在输出盘上（7z 分卷拼出来可能有几个 GB，放 %TEMP% 容易把系统盘撑爆）。
			string staging = Path.GetDirectoryName(outputDir) ?? outputDir;
			string source = await PrepareAsync(probe, staging, path => temporary = path, log, cancellationToken);
			// tar 这种没有加密字段的容器只试一次占位密码：换密码重试是白费时间。
			List<string> candidates = CanBeEncrypted && passwords.Count > 0 ? [.. passwords] : [PlaceholderPassword];
			string? lastError = null;
			string? used = null;
			bool succeeded = false;
			// 试错的候选密码不打到控制台：一次可能试十几个，刷屏还难看；结果统一放在报告表里。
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
				}
			}
			if (!succeeded)
			{
				return DecryptResult.Fail(lastError ?? "解压失败", CanBeEncrypted && passwords.Count == 0);
			}
			// 确认包到底加没加密：不加密的包对任何密码都放行，不能把占位密码记进历史。
			bool encrypted = CanBeEncrypted && used != PlaceholderPassword
				&& await SevenZInspector.IsEncryptedAsync(source, used!, cancellationToken);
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
	/// <param name="probe">探测结果。</param>
	/// <param name="staging">临时文件放哪个目录（输出目录的上一层，保证跟产物同一个盘）。</param>
	/// <param name="temporary">交回临时文件路径，用完由调用方删除。</param>
	/// <param name="log">日志。</param>
	/// <param name="cancellationToken">取消令牌。</param>
	protected abstract Task<string> PrepareAsync(ArchiveProbe probe, string staging, Action<string> temporary,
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
	protected static string CreateTemporaryPath(string extension, string staging)
	{
		return Path.Combine(staging, $"~auto-decrypt-{Guid.NewGuid():N}{extension}");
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
	protected override async Task<string> PrepareAsync(ArchiveProbe probe, string staging, Action<string> temporary,
		Action<string>? log, CancellationToken cancellationToken)
	{
		if (probe.SignatureOffset > 0)
		{
			string path = CreateTemporaryPath(".7z", staging);
			temporary(path);
			await CopyRangeAsync(probe.FirstFile, probe.SignatureOffset, path, cancellationToken);
			log?.Invoke($"从偏移 {probe.SignatureOffset} 截出 7z 主体");
			return path;
		}
		if (!probe.Unit.IsVolumes)
		{
			return probe.FirstFile;
		}
		// 分卷名字是标准的 名字.7z.001 时 7z 自己能顺着找后续卷；改过名的（例如 .001.TXT、
		// 伪装成可执行文件的 名字.7z.exe）就只能先拼起来。
		if (IsCanonicalVolume(probe.Unit))
		{
			return probe.FirstFile;
		}
		string merged = CreateTemporaryPath(".7z", staging);
		temporary(merged);
		await ConcatAsync(probe.Unit.Files, merged, cancellationToken);
		log?.Invoke($"把 {probe.Unit.Files.Count} 个分卷拼成临时 7z");
		return merged;
	}

	/// <summary>
	/// 分卷名是不是 7z 认得的 <c>名字.7z.001</c> 形式，而且各卷都在同一个目录里——
	/// 7z 只会去首卷所在目录顺着找后续卷，跨目录成组时它找不到。
	/// </summary>
	private static bool IsCanonicalVolume(DecryptUnit unit)
	{
		if (!Path.GetFileName(unit.Files[0]).EndsWith(".7z.001", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		string? directory = Path.GetDirectoryName(unit.Files[0]);
		return unit.Files.All(file => string.Equals(Path.GetDirectoryName(file), directory,
			StringComparison.OrdinalIgnoreCase));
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
	protected override async Task<string> PrepareAsync(ArchiveProbe probe, string staging, Action<string> temporary,
		Action<string>? log, CancellationToken cancellationToken)
	{
		if (probe.SignatureOffset <= 0)
		{
			return probe.FirstFile;
		}
		string path = CreateTemporaryPath(".rar", staging);
		temporary(path);
		await SevenZipDecryptor.CopyRangeAsync(probe.FirstFile, probe.SignatureOffset, path, cancellationToken);
		log?.Invoke($"从偏移 {probe.SignatureOffset} 截出 RAR 主体");
		return path;
	}
}

/// <summary>
/// 本身没有加密字段的外壳（tar、zstd、LZ4）：不用试密码，也不用拼接，直接把原文件交给 7z 摊开，
/// 里层的容器由引擎的级联接着解。
/// </summary>
public abstract class UnencryptedShellDecryptor : SevenZBasedDecryptor
{
	/// <inheritdoc/>
	protected override bool CanBeEncrypted => false;

	/// <inheritdoc/>
	protected override Task<string> PrepareAsync(ArchiveProbe probe, string staging, Action<string> temporary,
		Action<string>? log, CancellationToken cancellationToken)
	{
		return Task.FromResult(probe.FirstFile);
	}
}

/// <summary>
/// tar：本身没有加密，只是把里面的文件原样摊出来。
/// </summary>
/// <remarks>
/// 这类资源的第一层是个 tar（站点用它打包「分卷」，下载器见到 tar 就不会按扩展名自动拼卷），
/// 真正的密码在里层，通常是 <c>553.7z.001</c> / <c>553.7z.002</c> 这样的 7z 分卷。解开 tar 之后，
/// 里层的容器由引擎的级联接着解，所以认得出 tar 就等于支持「第一层无密码、第二层有密码」这种套法。
/// </remarks>
public sealed class TarDecryptor : UnencryptedShellDecryptor
{
	/// <inheritdoc/>
	public override string Name(ArchiveProbe probe) => "tar";

	/// <inheritdoc/>
	public override bool Match(ArchiveProbe probe) => probe.Kind == ContainerKind.Tar;
}

/// <summary>
/// zstd 压缩流（<c>.zst</c>）：只是外壳，本身没有加密字段。
/// </summary>
/// <remarks>
/// 下载站会把整个 7z 或 tar 再 zstd 一遍发出来，名字还故意写成 <c>001.jpg.zst</c>。这种文件有两个坑：
/// 一是按扩展名看不出里面是什么（zstd 帧里根本不存原始文件名），二是压缩过的数据里扫不到里层的容器签名，
/// 所以必须靠 zstd 帧头认出来、交给 7z 摊开再按签名重新探测。7z 摊开时用外壳文件名去掉 <c>.zst</c>
/// 当内层名字，里层因此可能叫 <c>001.jpg</c> 实际上是 7z —— 探测只看签名，不看扩展名。
/// </remarks>
public sealed class ZstdDecryptor : UnencryptedShellDecryptor
{
	/// <inheritdoc/>
	public override string Name(ArchiveProbe probe) => "zstd";

	/// <inheritdoc/>
	public override bool Match(ArchiveProbe probe) => probe.Kind == ContainerKind.Zstd;
}

/// <summary>
/// LZ4 压缩流（<c>.lz4</c>、<c>.tar.lz4</c>）：只是外壳，本身没有加密字段。
/// </summary>
/// <remarks>
/// 和 zstd 一样是纯压缩，区别在解码得靠带 LZ4 的 7z（官方 7-Zip 只加了 zstd，LZ4 要 mcmilk 的
/// 7-Zip ZS 或 NanaZip）；里层通常是 tar 或 7z，按级联继续解。
/// </remarks>
public sealed class Lz4Decryptor : UnencryptedShellDecryptor
{
	/// <inheritdoc/>
	public override string Name(ArchiveProbe probe) => "lz4";

	/// <inheritdoc/>
	public override bool Match(ArchiveProbe probe) => probe.Kind == ContainerKind.Lz4;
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
