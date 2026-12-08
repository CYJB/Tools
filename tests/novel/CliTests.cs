using System.IO.Compression;
using System.Text;

namespace NovelTests;

/// <summary>
/// 命令行端到端测试：真正构建并运行 pack-epub，检查生成的 epub。
/// </summary>
[Collection(PackCollection.Name)]
public class CliTests(PackEnv env)
{
	private const string SingleBook =
		"测试小说\n\n作者：作者甲\n\n第一章 开端\n\n　　第一段。\n\n第二章 继续\n\n　　第二段。\n";

	private static string ReadEntry(ZipArchive zip, string name)
	{
		ZipArchiveEntry entry = zip.GetEntry(name) ?? throw new InvalidOperationException($"epub 里没有 {name}");
		using StreamReader reader = new(entry.Open(), Encoding.UTF8);
		return reader.ReadToEnd();
	}

	[Fact]
	public void PacksSingleNovelToEpub()
	{
		string dir = env.NewDir("single");
		string txt = env.WriteText(Path.Combine(dir, "测试小说 - 作者甲.txt"), SingleBook);
		string epub = Path.Combine(dir, "out.epub");
		string output = env.RunOk(txt, "--silent", "--output", epub);
		Assert.True(File.Exists(epub), output);

		using ZipArchive zip = ZipFile.OpenRead(epub);
		Assert.Equal("application/epub+zip", ReadEntry(zip, "mimetype").Trim());
		Assert.Contains("测试小说", ReadEntry(zip, "metadata.opf"));
		Assert.Contains("作者甲", ReadEntry(zip, "metadata.opf"));

		string toc = ReadEntry(zip, "toc.ncx");
		Assert.Contains("第一章 开端", toc);
		Assert.Contains("第二章 继续", toc);

		string title = ReadEntry(zip, "title.xhtml");
		Assert.Contains("<h1>测试小说</h1>", title);
		Assert.Contains("作者：作者甲", title);

		string page = ReadEntry(zip, "page_01.xhtml");
		Assert.Contains("<h2>第一章 开端</h2>", page);
		Assert.Contains("第一段。", page);
	}

	[Fact]
	public void PacksBatchWithoutPrompting()
	{
		string dir = env.NewDir("batch");
		env.WriteText(Path.Combine(dir, "书名一 - 作者甲.txt"), "书名一\n\n第一章 开端\n\n　　正文一。\n");
		// 故意用「作者 - 书名」的顺序，正文第一行「书名二」应该能把两者纠正过来。
		env.WriteText(Path.Combine(dir, "作者乙 - 书名二.txt"), "书名二\n\n第一章 开端\n\n　　正文二。\n");
		// 不加 --silent：批量处理也应该只走确定性规则，不问任何问题。
		ProcessResult result = Proc.Run(env.Tool, [dir], env.Root, 120000);
		Assert.True(result.ExitCode == 0, $"退出码 {result.ExitCode}\n{result.Output}");
		Assert.True(File.Exists(Path.Combine(dir, "书名一 - 作者甲.epub")), result.Output);
		Assert.True(File.Exists(Path.Combine(dir, "作者乙 - 书名二.epub")), result.Output);

		using ZipArchive zip = ZipFile.OpenRead(Path.Combine(dir, "作者乙 - 书名二.epub"));
		string opf = ReadEntry(zip, "metadata.opf");
		Assert.Contains("<dc:title>书名二</dc:title>", opf);
		Assert.Contains("file-as=\"作者乙\"", opf);
	}

	[Fact]
	public void ImplicitBodyPageHasNoHeading()
	{
		string dir = env.NewDir("body");
		string txt = env.WriteText(Path.Combine(dir, "短篇.txt"), "短篇\n\n　　第一段。\n　　第二段。\n");
		string epub = Path.Combine(dir, "out.epub");
		string output = env.RunOk(txt, "--silent", "--output", epub);
		Assert.True(File.Exists(epub), output);

		using ZipArchive zip = ZipFile.OpenRead(epub);
		string page = ReadEntry(zip, "page_01.xhtml");
		Assert.Contains("<title>正文</title>", page);
		Assert.DoesNotContain("<h2>", page);
		Assert.Contains("第一段。", page);
	}

	[Fact]
	public void SeparatorLineBecomesHorizontalRule()
	{
		string dir = env.NewDir("hr");
		string txt = env.WriteText(Path.Combine(dir, "短篇.txt"),
			"短篇\n\n第一章 开端\n\n　　第一段。\n\n——————————————————\n\n　　第二段。\n");
		string epub = Path.Combine(dir, "out.epub");
		string output = env.RunOk(txt, "--silent", "--output", epub);
		Assert.True(File.Exists(epub), output);

		using ZipArchive zip = ZipFile.OpenRead(epub);
		string page = ReadEntry(zip, "page_01.xhtml");
		Assert.Contains("<hr", page);
		Assert.Contains("第一段。", page);
		Assert.Contains("第二段。", page);
		Assert.DoesNotContain("————————", page);
	}

	[Fact]
	public void BlankLineInsideChapterBecomesBr()
	{
		string dir = env.NewDir("blank");
		// 6 段里只有 1 处空行（不到 30%），单个空行算真正的空行，打包成 <p><br/></p>。
		string txt = env.WriteText(Path.Combine(dir, "短篇.txt"),
			"短篇\n\n第一章 开端\n\n　　第一段。\n　　第二段。\n　　第三段。\n　　第四段。\n　　第五段。\n\n　　第六段。\n");
		string epub = Path.Combine(dir, "out.epub");
		string output = env.RunOk(txt, "--silent", "--output", epub);
		Assert.True(File.Exists(epub), output);

		using ZipArchive zip = ZipFile.OpenRead(epub);
		string page = ReadEntry(zip, "page_01.xhtml");
		Assert.Contains("<br", page);
		Assert.Contains("第一段。", page);
		Assert.Contains("第六段。", page);
	}

	[Fact]
	public void AddsCoverAndSummaryToTitlePage()
	{
		string dir = env.NewDir("cover");
		string txt = env.WriteText(Path.Combine(dir, "示例小说 - 示例作者.txt"),
			"示例小说\n\n作者：示例作者\n\n简介：这是简介。\n\n第一章 开端\n\n　　正文。\n");
		File.WriteAllBytes(Path.Combine(dir, "封面.png"), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
		string epub = Path.Combine(dir, "out.epub");
		string output = env.RunOk(txt, "--silent", "--output", epub);
		Assert.True(File.Exists(epub), output);

		using ZipArchive zip = ZipFile.OpenRead(epub);
		string title = ReadEntry(zip, "title.xhtml");
		Assert.Contains("class=\"cover\"", title);
		Assert.Contains("images/cover.png", title);
		Assert.Contains("作者：示例作者", title);
		Assert.Contains("简介：这是简介。", title);
		int summaryAt = title.IndexOf("简介：这是简介。", StringComparison.Ordinal);
		int coverAt = title.IndexOf("class=\"cover\"", StringComparison.Ordinal);
		Assert.True(summaryAt >= 0 && coverAt > summaryAt, "封面应该放在简介后面");
		Assert.NotNull(zip.GetEntry("images/cover.png"));
	}

	[Fact]
	public void UsesCustomLexicon()
	{
		string dir = env.NewDir("lexicon");
		string txt = env.WriteText(Path.Combine(dir, "lexicon.txt"),
			"书名\n\n第一章 开端\n\n　　这是yijing说过的。\n");
		string lexicon = Path.Combine(dir, "lexicon.json");
		env.WriteText(lexicon, "{\"words\":{\"yijing\":\"已经\"}}");
		string epub = Path.Combine(dir, "out.epub");
		string output = env.RunOk(txt, "--silent", "--lexicon", lexicon, "--output", epub);
		Assert.True(File.Exists(epub), output);

		using ZipArchive zip = ZipFile.OpenRead(epub);
		Assert.Contains("这是已经说过的。", ReadEntry(zip, "page_01.xhtml"));
	}

	[Fact]
	public void OutputOptionRejectedForMultipleTasks()
	{
		string dir = env.NewDir("multi");
		env.WriteText(Path.Combine(dir, "一 - 甲.txt"), "一\n");
		env.WriteText(Path.Combine(dir, "二 - 乙.txt"), "二\n");
		ProcessResult result = env.Run(dir, "--silent", "--output", Path.Combine(env.Root, "x.epub"));
		Assert.NotEqual(0, result.ExitCode);
		Assert.False(File.Exists(Path.Combine(env.Root, "x.epub")));
	}
}
