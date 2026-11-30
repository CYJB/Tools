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

	/// <summary>构造一个单文件单位。</summary>
	private static DecryptUnit Single(string path) => new()
	{
		BaseName = UnitScanner.BaseNameOf(Path.GetFileName(path)),
		Files = [path],
	};
}
