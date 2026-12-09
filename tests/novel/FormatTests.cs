namespace NovelTests;

/// <summary>
/// 命令行端到端测试：真正构建并运行 novel-format，检查改写后的 txt。
/// </summary>
[Collection(PackCollection.Name)]
public class FormatTests(PackEnv env)
{
	/// <summary>
	/// 写一份测试用的词表。
	/// </summary>
	private static string WriteLexicon(PackEnv env, string dir, string json)
	{
		return env.WriteText(Path.Combine(dir, "lexicon.json"), json);
	}

	[Fact]
	public void FormatsTxtInPlaceAndKeepsBackup()
	{
		string dir = env.NewDir("format");
		string lexicon = WriteLexicon(env, dir, """{ "words": { "B近": "逼近", "yijing": "已经" } }""");
		string txt = env.WriteText(Path.Combine(dir, "示例书名.txt"),
			"示例书名\n作者：示例作者\n\n内容简介\n\n这是简介。\n\n"
			+ "第一章 开端\n\n　　他B近了她，yijing说过了。\n\n"
			+ "第二章 继续\n\n　　**粗体** 和 [链接](https://example.com/a.png) 还有 <img src=\"https://example.com/b.png\" alt=\"插图\" width=\"600\" />。\n");
		env.RunFormatOk(txt, "--silent", "--lexicon", lexicon);

		Assert.Equal(
			"示例书名\n\n作者：示例作者\n\n简介：这是简介。\n\n"
			+ "第一章 开端\n\n　　他逼近了她，已经说过了。\n\n"
			+ "第二章 继续\n\n　　**粗体** 和 [链接](https://example.com/a.png) 还有 ![插图](https://example.com/b.png)。\n",
			File.ReadAllText(txt));
		// 原文件备份成 .bak，内容保持不变。
		Assert.True(File.Exists(txt + ".bak"));
		Assert.Contains("yijing", File.ReadAllText(txt + ".bak"));
	}

	[Fact]
	public void WritesFullTitleWithVolume()
	{
		string dir = env.NewDir("volume");
		string lexicon = WriteLexicon(env, dir, "{}");
		string txt = env.WriteText(Path.Combine(dir, "示例书名.txt"),
			"示例书名\n\n第一卷 风起\n\n第一章 开端\n\n　　内容一。\n\n"
			+ "第二章 继续\n\n　　内容二。\n\n第二卷 云涌\n\n第一章 新的开始\n\n　　内容三。\n");
		env.RunFormatOk(txt, "--silent", "--lexicon", lexicon);

		// 每个章节标题都带上完整的卷名，重新解析时还能拆回两级导航。
		Assert.Equal(
			"示例书名\n\n第一卷 风起 第一章 开端\n\n　　内容一。\n\n"
			+ "第一卷 风起 第二章 继续\n\n　　内容二。\n\n第二卷 云涌 第一章 新的开始\n\n　　内容三。\n",
			File.ReadAllText(txt));
	}

	[Fact]
	public void WritesOneBlankLineForRealBlank()
	{
		string dir = env.NewDir("blank");
		string lexicon = WriteLexicon(env, dir, "{}");
		// 6 段里只有 1 处空行（不到 30%），那一个空行是真空行；章节开头和结尾的空行丢掉。
		string txt = env.WriteText(Path.Combine(dir, "示例书名.txt"),
			"示例书名\n\n\n第一章 开端\n\n　　第一段。\n　　第二段。\n　　第三段。\n　　第四段。\n　　第五段。\n\n　　真空行之后的第六段。\n\n\n第二章 继续\n\n　　正文。\n");
		env.RunFormatOk(txt, "--silent", "--lexicon", lexicon);

		Assert.Equal(
			"示例书名\n\n第一章 开端\n\n　　第一段。\n　　第二段。\n　　第三段。\n　　第四段。\n　　第五段。\n\n　　真空行之后的第六段。\n\n第二章 继续\n\n　　正文。\n",
			File.ReadAllText(txt));
	}

	[Fact]
	public void DryRunOnlyPrints()
	{
		string dir = env.NewDir("dry");
		string lexicon = WriteLexicon(env, dir, "{}");
		string original = "示例书名\n\n第一章 开端\n\n　　他说yijing说过了。\n";
		string txt = env.WriteText(Path.Combine(dir, "示例书名.txt"), original);
		string output = env.RunFormatOk(txt, "--dry-run", "--lexicon", lexicon);

		Assert.Contains("第一章 开端", output);
		Assert.Contains("　　他说yijing说过了。", output);
		// 文件没被改，也没有生成备份。
		Assert.Equal(original, File.ReadAllText(txt));
		Assert.False(File.Exists(txt + ".bak"));
	}

	[Fact]
	public void KeepsFormattingStable()
	{
		string dir = env.NewDir("stable");
		string lexicon = WriteLexicon(env, dir, "{}");
		string txt = env.WriteText(Path.Combine(dir, "示例书名.txt"),
			"示例书名\n\n作者：作者甲\n\n第一章 开端\n\n　　第一段。\n\n　　第二段。\n");
		env.RunFormatOk(txt, "--silent", "--lexicon", lexicon);
		string first = File.ReadAllText(txt);
		env.RunFormatOk(txt, "--silent", "--lexicon", lexicon);
		Assert.Equal(first, File.ReadAllText(txt));
	}

	[Fact]
	public void WritesSuspectsFile()
	{
		string dir = env.NewDir("suspects");
		// suspects 只用来提示，不动正文。
		string lexicon = WriteLexicon(env, dir, """{ "suspects": ["首发"] }""");
		string txt = env.WriteText(Path.Combine(dir, "示例书名.txt"),
			"示例书名\n\n第一章 开端\n\n　　他终于首发出场了。\n　　这是普通正文。\n");
		env.RunFormatOk(txt, "--silent", "--lexicon", lexicon);

		Assert.Equal(
			"示例书名\n\n第一章 开端\n\n　　他终于首发出场了。\n　　这是普通正文。\n",
			File.ReadAllText(txt));
		string suspects = File.ReadAllText(txt + ".suspects.txt");
		Assert.Contains("首发", suspects);
		Assert.Contains("疑似广告", suspects);
		Assert.DoesNotContain("普通正文", suspects);
	}
}
