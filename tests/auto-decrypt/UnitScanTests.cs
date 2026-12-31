namespace AutoDecryptTests;

/// <summary>
/// 目录扫描、分卷分组与容器探测。
/// </summary>
public sealed class UnitScanTests
{
	/// <summary>标准命名的分卷要合成一个解密单位。</summary>
	[Fact]
	public void GroupsStandardVolumeParts()
	{
		List<string> files =
		[
			TestPaths.Fixture("volumes/plain.7z.002"),
			TestPaths.Fixture("volumes/plain.7z.001"),
		];
		List<DecryptUnit> units = UnitScanner.Group(files);
		DecryptUnit unit = Assert.Single(units);
		Assert.True(unit.IsVolumes);
		Assert.Equal(2, unit.Files.Count);
		Assert.EndsWith("plain.7z.001", unit.FirstFile);
		Assert.Equal("plain", unit.BaseName);
	}

	/// <summary>改名后的分卷（.001.txt）同样要认出来，基名不带序号也不带 .txt。</summary>
	[Fact]
	public void GroupsRenamedVolumeParts()
	{
		List<string> files = Directory.GetFiles(TestPaths.Fixture("renamed")).OrderBy(f => f, StringComparer.Ordinal).ToList();
		Assert.True(files.Count >= 2);
		DecryptUnit unit = Assert.Single(UnitScanner.Group(files));
		Assert.True(unit.IsVolumes);
		Assert.Equal("folder", unit.BaseName);
	}

	/// <summary>名字里带三位数字的普通文件不能被凑成分卷。</summary>
	[Fact]
	public void DoesNotGroupNonArchiveFiles()
	{
		string workspace = TestPaths.NewWorkspace("scan");
		try
		{
			File.WriteAllText(Path.Combine(workspace, "v1.001.mp4"), "not an archive");
			File.WriteAllText(Path.Combine(workspace, "v1.002.mp4"), "not an archive");
			List<DecryptUnit> units = UnitScanner.Scan(workspace, false);
			Assert.Equal(2, units.Count);
			Assert.All(units, u => Assert.False(u.IsVolumes));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 首卷被改名成 <c>Bamunn.7z.exe</c>（让下载工具当成可执行文件）、后续卷还是 <c>Bamunn.7z.002</c>：
	/// 要合成一组；名字不是 7z 认得的 <c>.7z.001</c>，所以解压前还得先拼起来。
	/// </summary>
	[Fact]
	public void GroupsExeDisguisedFirstVolume()
	{
		string workspace = TestPaths.NewWorkspace("scan-exe");
		try
		{
			File.Copy(TestPaths.Fixture("volumes/plain.7z.001"), Path.Combine(workspace, "Bamunn.7z.exe"));
			File.Copy(TestPaths.Fixture("volumes/plain.7z.002"), Path.Combine(workspace, "Bamunn.7z.002"));

			DecryptUnit unit = Assert.Single(UnitScanner.Scan(workspace, false));
			Assert.True(unit.IsVolumes);
			Assert.Equal(2, unit.Files.Count);
			Assert.EndsWith("Bamunn.7z.exe", unit.FirstFile);
			Assert.Equal("Bamunn", unit.BaseName);
			ArchiveProbe probe = ArchiveProber.Probe(unit);
			Assert.Equal(ContainerKind.SevenZip, probe.Kind);
			Assert.IsType<SevenZipDecryptor>(Decryptors.Select(probe));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 单独一个 <c>名字.7z.exe</c> 没有后续卷，不能当分卷；真的是可执行文件（<c>MZ</c> 头）时
	/// 也不算——那种文件由「尾部拼接的 7z」那条路处理。
	/// </summary>
	[Fact]
	public void DoesNotGroupExeFirstVolumeWithoutArchiveSignature()
	{
		string workspace = TestPaths.NewWorkspace("scan-exe-single");
		try
		{
			File.Copy(TestPaths.Fixture("volumes/plain.7z.001"), Path.Combine(workspace, "lone.7z.exe"));
			DecryptUnit lone = Assert.Single(UnitScanner.Scan(workspace, false));
			Assert.False(lone.IsVolumes);

			// 真的可执行文件：MZ 头，内容里没有压缩包签名。
			File.WriteAllBytes(Path.Combine(workspace, "fake.7z.exe"), "MZ not a volume"u8.ToArray());
			File.Copy(TestPaths.Fixture("volumes/plain.7z.002"), Path.Combine(workspace, "fake.7z.002"));
			List<DecryptUnit> units = UnitScanner.Group(
			[
				Path.Combine(workspace, "fake.7z.exe"),
				Path.Combine(workspace, "fake.7z.002"),
			]);
			Assert.Equal(2, units.Count);
			Assert.All(units, u => Assert.False(u.IsVolumes));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 伪装 mp4 里解出来的两卷：001 的名字被改成夹了汉字的写法、两卷还落在不同目录里。
	/// 只看同一目录分不出组，级联时必须允许跨目录合并。
	/// </summary>
	[Fact]
	public void GroupsDisguisedVolumePartsAcrossDirectories()
	{
		string workspace = TestPaths.NewWorkspace("scan-disguised");
		try
		{
			string first = Path.Combine(workspace, "one");
			string second = Path.Combine(workspace, "two");
			Directory.CreateDirectory(first);
			Directory.CreateDirectory(second);
			// 首卷必须带 7z 签名，否则不会被认成分卷。
			string partOne = Path.Combine(first, "231867.7z.00\u5c711");
			string partTwo = Path.Combine(second, "231867.7z.002");
			File.Copy(TestPaths.Fixture("volumes/plain.7z.001"), partOne);
			File.Copy(TestPaths.Fixture("volumes/plain.7z.002"), partTwo);

			// 按目录分组时是两卷各自一个单位（各自解不出来）。
			List<DecryptUnit> byDirectory = UnitScanner.Group([partOne, partTwo]);
			Assert.Equal(2, byDirectory.Count);
			Assert.All(byDirectory, u => Assert.False(u.IsVolumes));

			List<DecryptUnit> unitGroup = UnitScanner.Group([partOne, partTwo], crossDirectories: true);
			DecryptUnit unit = Assert.Single(unitGroup);
			Assert.True(unit.IsVolumes);
			Assert.Equal(partOne, unit.FirstFile);
			Assert.Equal("231867", unit.BaseName);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>缺首卷时不能当成分卷组，否则会去解一个不完整的包。</summary>
	[Fact]
	public void IgnoresVolumeGroupsWithoutFirstPart()
	{
		string workspace = TestPaths.NewWorkspace("scan-nofirst");
		try
		{
			File.Copy(TestPaths.Fixture("volumes/plain.7z.002"), Path.Combine(workspace, "part.7z.002"));
			File.Copy(TestPaths.Fixture("volumes/plain.7z.002"), Path.Combine(workspace, "part.7z.003"));
			List<DecryptUnit> units = UnitScanner.Scan(workspace, false);
			Assert.Equal(2, units.Count);
			Assert.All(units, u => Assert.False(u.IsVolumes));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>基名去掉分卷序号和压缩包扩展名。</summary>
	[Theory]
	[InlineData("book.pdf", "book")]
	[InlineData("book.7z", "book")]
	[InlineData("book.7z.001", "book")]
	[InlineData("book.001.txt", "book")]
	[InlineData("book.7z.002", "book")]
	[InlineData("a.b.c.zip", "a.b.c")]
	[InlineData("231867.7z.00\u5c711", "231867")]
	[InlineData("book.7z.zst", "book")]
	[InlineData("001.jpg.zst", "001.jpg")]
	[InlineData("volumes.tar.lz4", "volumes")]
	[InlineData("volumes.tar.zst", "volumes")]
	[InlineData("volumes.tar.gz", "volumes")]
	public void DerivesBaseName(string fileName, string expected)
	{
		Assert.Equal(expected, UnitScanner.BaseNameOf(fileName));
	}

	/// <summary>探测：宿主 + ZIP 信封认成 ZIP，7z 分卷认成 7z。</summary>
	[Fact]
	public void ProbesContainers()
	{
		ArchiveProbe envelope = ArchiveProber.Probe(Single(TestPaths.Fixture("envelope/aes256.pdf")));
		Assert.Equal(ContainerKind.Zip, envelope.Kind);
		Assert.NotNull(envelope.Zip);

		ArchiveProbe volumes = ArchiveProber.Probe(new DecryptUnit
		{
			BaseName = TestPaths.Fixture("volumes/plain.7z.001"),
			Files = [TestPaths.Fixture("volumes/plain.7z.001"), TestPaths.Fixture("volumes/plain.7z.002")],
		});
		Assert.Equal(ContainerKind.SevenZip, volumes.Kind);
		Assert.Equal(0, volumes.SignatureOffset);
	}

	/// <summary>
	/// tar 只是外壳：magic 在头部第 257 字节处（不是文件最开头），要认成 <see cref="ContainerKind.Tar"/>，
	/// 不能因为里面装着 7z 就被当成「尾部拼接的 7z」。
	/// </summary>
	[Fact]
	public void ProbesTarShell()
	{
		ArchiveProbe probe = ArchiveProber.Probe(Single(TestPaths.Fixture("tar/volumes.tar")));
		Assert.Equal(ContainerKind.Tar, probe.Kind);
		Assert.Equal(0, probe.SignatureOffset);
		Assert.IsType<TarDecryptor>(Decryptors.Select(probe));
	}

	/// <summary>
	/// 老式 V7 tar 没有 ustar magic（257 字节处全是 0），只能靠头部校验和认出来。
	/// 认不出来时 7z 解出来的 tar 就停在原地，整条级联断在这一层（真实资源里很常见）。
	/// </summary>
	[Fact]
	public void ProbesOldStyleTarWithoutMagic()
	{
		string path = TestPaths.Fixture("tar/v7.tar");
		byte[] head = new byte[8];
		using (FileStream stream = File.OpenRead(path))
		{
			stream.Seek(257, SeekOrigin.Begin);
			stream.ReadExactly(head);
		}
		// 夹具必须是 V7 形态，否则这个用例测的还是 ustar 那条路。
		Assert.False(head.AsSpan(0, 5).SequenceEqual("ustar"u8));
		Assert.True(ArchiveProber.HasTarSignature(path));

		ArchiveProbe probe = ArchiveProber.Probe(Single(path));
		Assert.Equal(ContainerKind.Tar, probe.Kind);
		Assert.IsType<TarDecryptor>(Decryptors.Select(probe));
	}

	/// <summary>
	/// zstd / LZ4 只是纯压缩外壳（本身没有加密字段）：要认成对应的容器类型，交给「不试密码、直接摊开」
	/// 的解密器；级联时 <c>ProbablyContainer</c> 也要认得出它们，否则摊不开里层的容器。
	/// </summary>
	[Fact]
	public void ProbesCompressedShells()
	{
		string zstdPath = TestPaths.Fixture("compressed/001.jpg.zst");
		ArchiveProbe zstd = ArchiveProber.Probe(Single(zstdPath));
		Assert.Equal(ContainerKind.Zstd, zstd.Kind);
		Assert.Equal(0, zstd.SignatureOffset);
		Assert.True(ArchiveProber.HasCompressedSignature(zstdPath));
		Assert.IsType<ZstdDecryptor>(Decryptors.Select(zstd));

		string lz4Path = TestPaths.Fixture("compressed/volumes.tar.lz4");
		ArchiveProbe lz4 = ArchiveProber.Probe(Single(lz4Path));
		Assert.Equal(ContainerKind.Lz4, lz4.Kind);
		Assert.Equal(0, lz4.SignatureOffset);
		Assert.True(ArchiveProber.HasCompressedSignature(lz4Path));
		Assert.IsType<Lz4Decryptor>(Decryptors.Select(lz4));
	}

	/// <summary>普通文件不能被当成压缩外壳（magic 只有 4 字节，误判的话什么都会被摊开）。</summary>
	[Fact]
	public void DoesNotTakePlainFilesForCompressedShells()
	{
		string workspace = TestPaths.NewWorkspace("scan-not-compressed");
		try
		{
			string text = Path.Combine(workspace, "note.txt");
			File.WriteAllText(text, "hello, this is not a compressed stream");
			Assert.False(ArchiveProber.HasCompressedSignature(text));
			Assert.Equal(ContainerKind.Unknown, ArchiveProber.Probe(Single(text)).Kind);
			Assert.True(ArchiveProber.HasCompressedSignature(TestPaths.Fixture("compressed/001.jpg.zst")));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>全 0 的文件、普通文本都不能被当成 tar。</summary>
	[Fact]
	public void DoesNotTakePlainFilesForTar()
	{
		string workspace = TestPaths.NewWorkspace("scan-not-tar");
		try
		{
			string empty = Path.Combine(workspace, "empty.bin");
			File.WriteAllBytes(empty, new byte[1024]);
			Assert.False(ArchiveProber.HasTarSignature(empty));

			string text = Path.Combine(workspace, "note.txt");
			File.WriteAllText(text, "hello, this is not a tar archive at all");
			Assert.False(ArchiveProber.HasTarSignature(text));
			Assert.Equal(ContainerKind.Unknown, ArchiveProber.Probe(Single(text)).Kind);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>普通文本文件认不出来，交给「跳过」分支。</summary>
	[Fact]
	public void UnknownForPlainFiles()
	{
		string workspace = TestPaths.NewWorkspace("plain-file");
		try
		{
			string path = Path.Combine(workspace, "note.txt");
			File.WriteAllText(path, "hello");
			ArchiveProbe probe = ArchiveProber.Probe(Single(path));
			Assert.Equal(ContainerKind.Unknown, probe.Kind);
			Assert.Null(Decryptors.Select(probe));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>宿主里拼了一段 RAR / 7z 时，要按尾部签名截取。</summary>
	[SevenZFact]
	public void ProbesTrailingContainer()
	{
		string workspace = TestPaths.NewWorkspace("trailing");
		try
		{
			// 造一个「图片 + 7z」的文件：7z 主体来自夹具的分卷（拼起来才完整）。
			string archive = Path.Combine(workspace, "payload.7z");
			using (FileStream output = File.Create(archive))
			{
				foreach (string part in new[] { "volumes/plain.7z.001", "volumes/plain.7z.002" })
				{
					using FileStream input = File.OpenRead(TestPaths.Fixture(part));
					input.CopyTo(output);
				}
			}
			string host = Path.Combine(workspace, "photo.jpg");
			using (FileStream output = File.Create(host))
			{
				byte[] head = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01];
				output.Write(head);
				output.Write(new byte[1024]);
				using FileStream payload = File.OpenRead(archive);
				payload.CopyTo(output);
			}
			ArchiveProbe probe = ArchiveProber.Probe(Single(host));
			Assert.Equal(ContainerKind.SevenZip, probe.Kind);
			Assert.Equal(12 + 1024, probe.SignatureOffset);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 一组 ZIP 分卷：首卷是 ZIP 局部头、后续卷是数据片段，要认成 <see cref="ContainerKind.SplitZip"/>，
	/// 交给「拼起来再当 ZIP 解」的那条路。
	/// </summary>
	[Fact]
	public void ProbesSplitZipVolumes()
	{
		string workspace = TestPaths.NewWorkspace("split-zip");
		try
		{
			byte[] bytes = File.ReadAllBytes(TestPaths.Fixture("zipcrypto/zipcrypto.zip"));
			int half = bytes.Length / 2;
			File.WriteAllBytes(Path.Combine(workspace, "parts.zip.001"), bytes[..half]);
			File.WriteAllBytes(Path.Combine(workspace, "parts.zip.002"), bytes[half..]);

			DecryptUnit unit = Assert.Single(UnitScanner.Scan(workspace, false));
			Assert.True(unit.IsVolumes);
			ArchiveProbe probe = ArchiveProber.Probe(unit);
			Assert.Equal(ContainerKind.SplitZip, probe.Kind);
			Assert.IsType<SplitZipDecryptor>(Decryptors.Select(probe));
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>
	/// 伪装成 mp4 的 ZIP64 容器：EOCD 前面多出 76 字节的 ZIP64「记录 + 定位器」，
	/// 中央目录不在 <c>eocd - cdSize</c> 上，得按 ZIP64 记录去找。
	/// </summary>
	[Fact]
	public void ProbesZip64DisguisedMp4()
	{
		ArchiveProbe probe = ArchiveProber.Probe(Single(TestPaths.Fixture("disguise/mp4-zip64.mp4")));
		Assert.Equal(ContainerKind.Zip, probe.Kind);
		Assert.NotNull(probe.Zip);
		Assert.True(probe.Zip!.Shift > 0);
		Assert.Equal(2, probe.Zip.Members.Count);
		Assert.All(probe.Zip.Members, m => Assert.Equal("rel", m.Layout));
	}

	/// <summary>
	/// 宿主比原来 32 MB 的扫描上限还长时，尾部拼接的容器照样要能找到。
	/// </summary>
	[SevenZFact]
	public void ProbesTrailingContainerBeyondScanLimit()
	{
		string workspace = TestPaths.NewWorkspace("trailing-long");
		try
		{
			string archive = Path.Combine(workspace, "payload.7z");
			using (FileStream output = File.Create(archive))
			{
				foreach (string part in new[] { "volumes/plain.7z.001", "volumes/plain.7z.002" })
				{
					using FileStream input = File.OpenRead(TestPaths.Fixture(part));
					input.CopyTo(output);
				}
			}
			// 33 MB 的「视频」：比旧实现的扫描上限多 1 MB。
			int prefixLength = (33 * 1024 * 1024) + 12;
			string host = Path.Combine(workspace, "movie.mp4");
			using (FileStream output = File.Create(host))
			{
				output.Write(new byte[prefixLength]);
				using FileStream payload = File.OpenRead(archive);
				payload.CopyTo(output);
			}
			ArchiveProbe probe = ArchiveProber.Probe(Single(host));
			Assert.Equal(ContainerKind.SevenZip, probe.Kind);
			Assert.Equal(prefixLength, probe.SignatureOffset);
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}

	/// <summary>Apate 伪装文件：探测结果和选中的解密器。</summary>
	[Fact]
	public void ProbesApateDisguise()
	{
		DecryptUnit unit = Single(TestPaths.Fixture("apate/disguised.mp4"));
		ArchiveProbe probe = ArchiveProber.Probe(unit);
		Assert.Equal(ContainerKind.Apate, probe.Kind);
		Assert.IsType<ApateDecryptor>(Decryptors.Select(probe));
	}

	/// <summary>
	/// PKZIP 老式分卷：<c>.z01</c> / <c>.z02</c> / <c>.zip</c> 要合成一组，顺序是 z01 → z02 → zip，
	/// 基名取去掉 <c>.zip</c> 之后的名字。
	/// </summary>
	[Fact]
	public void GroupsSpannedZipVolumes()
	{
		List<string> files =
		[
			.. Directory.GetFiles(TestPaths.Fixture("spanned")).OrderByDescending(f => f, StringComparer.Ordinal),
		];
		DecryptUnit unit = Assert.Single(UnitScanner.Group(files));
		Assert.True(unit.IsVolumes);
		Assert.True(unit.IsSpannedZip);
		Assert.Equal(3, unit.Files.Count);
		Assert.EndsWith("archive.z01", unit.Files[0]);
		Assert.EndsWith("archive.z02", unit.Files[1]);
		Assert.EndsWith("archive.zip", unit.Files[2]);
		Assert.Equal("archive", unit.BaseName);
		ArchiveProbe probe = ArchiveProber.Probe(unit);
		Assert.Equal(ContainerKind.SpannedZip, probe.Kind);
		Assert.IsType<SpannedZipDecryptor>(Decryptors.Select(probe));
	}

	/// <summary>
	/// PKZIP 分卷的每条中央目录记录按「起始卷 + 卷内偏移」定位：这里断言成员确实给出非零卷号，
	/// 并且偏移已经换算到拼接流上的正确位置（而不是当成相对整条流的偏移）。
	/// </summary>
	[Fact]
	public void ResolvesSpannedZipMemberOffsets()
	{
		string[] parts =
		[
			.. Directory.GetFiles(TestPaths.Fixture("spanned")).OrderBy(f => f, StringComparer.OrdinalIgnoreCase),
		];
		using ConcatenatedStream stream = new(parts);
		ZipEnvelope? envelope = ZipProbe.TryRead(stream, stream.Length);
		Assert.NotNull(envelope);
		Assert.Equal(3, envelope!.Members.Count);
		Assert.All(envelope.Members, m => Assert.Equal("volume", m.Layout));
		Assert.Contains(envelope.Members, m => m.DiskStart == 0 && m.StoredOffset == 4);
		Assert.Contains(envelope.Members, m => m.DiskStart == 1);
		Assert.All(envelope.Members, m => Assert.True(m.DataOffset > 0));
	}

	/// <summary>构造一个单文件单位。</summary>
	private static DecryptUnit Single(string path) => new()
	{
		BaseName = UnitScanner.BaseNameOf(Path.GetFileName(path)),
		Files = [path],
	};
}
