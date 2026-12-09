namespace NovelTests;

/// <summary>
/// 章节划分的单元测试。
/// </summary>
public class ChapterTests
{
	private static NovelBook Parse(params string[] lines)
	{
		return NovelParser.Parse(lines);
	}

	[Fact]
	public void Parse_DetectsChaptersAndHeader()
	{
		NovelBook book = Parse(
			"测试小说", "", "作者：某作者", "",
			"第一章 开端", "　　第一段。", "　　第二段。",
			"第二章 继续", "　　第三段。");
		Assert.Equal("测试小说", book.Title);
		Assert.Equal("某作者", book.Author);
		Assert.Equal(2, book.Chapters.Count);
		Assert.Equal("第一章 开端", book.Chapters[0].Title);
		Assert.Equal(new[] { "第一段。", "第二段。" }, book.Chapters[0].Paragraphs);
		Assert.Equal("第二章 继续", book.Chapters[1].Title);
	}

	[Fact]
	public void Parse_DetectsTitleFromContent()
	{
		NovelBook book = Parse("《书名》", "", "作者：某人 著", "", "第一章 开端", "　　正文。");
		Assert.Equal("书名", book.Title);
		Assert.Equal("某人", book.Author);
	}

	[Fact]
	public void Parse_IgnoresChapterWordsInBody()
	{
		NovelBook book = Parse(
			"第一章 开端", "　　他翻到第三章的时候，发现书里写着“第四章”。", "　　第二段。",
			"第二章 继续", "　　第三段。");
		Assert.Equal(2, book.Chapters.Count);
		Assert.Equal(2, book.Chapters[0].Paragraphs.Count);
	}

	[Fact]
	public void Parse_AllowsIndentedTitlesWhenNothingElseMatches()
	{
		NovelBook book = Parse("　　第一章 开端", "　　第一段。", "　　第二章 继续", "　　第二段。");
		Assert.Equal(2, book.Chapters.Count);
		Assert.Equal("第一章 开端", book.Chapters[0].Title);
	}

	[Fact]
	public void Parse_RejectsIndentedTitleWhenBodyIsIndented()
	{
		NovelBook book = Parse(
			"第一章 开端", "　　第一段。", "　　第二章 其实是正文", "　　第二段。",
			"第二章 继续", "　　第三段。");
		Assert.Equal(2, book.Chapters.Count);
		Assert.Equal(3, book.Chapters[0].Paragraphs.Count);
		Assert.Equal("第二章其实是正文", book.Chapters[0].Paragraphs[1]);
	}

	[Fact]
	public void Parse_VolumesNestChapters()
	{
		NovelBook book = Parse(
			"第一卷 风起", "第一章 开端", "　　正文。", "第二章 继续", "　　正文2。");
		Assert.Equal(2, book.Chapters.Count);
		Assert.Equal("第一卷 风起", book.Chapters[0].NavParent);
		Assert.Equal("第一章 开端", book.Chapters[0].Title);
		Assert.Equal("第一卷 风起", book.Chapters[1].NavParent);
	}

	[Fact]
	public void Parse_VolumeWithContentBecomesPage()
	{
		NovelBook book = Parse("第一卷 风起", "　　卷首语。", "第一章 开端", "　　正文。");
		Assert.Equal(2, book.Chapters.Count);
		Assert.Equal("第一卷 风起", book.Chapters[0].Title);
		Assert.Null(book.Chapters[0].NavParent);
		Assert.Equal("第一章 开端", book.Chapters[1].Title);
		Assert.Null(book.Chapters[1].NavParent);
	}

	[Fact]
	public void Parse_CombinedVolumeAndChapter()
	{
		NovelBook book = Parse("第一卷 风起 第一章 开端", "　　正文。", "第二章 继续", "　　正文2。");
		Assert.Equal(2, book.Chapters.Count);
		Assert.Equal("第一章 开端", book.Chapters[0].Title);
		Assert.Equal("第一卷 风起", book.Chapters[0].NavParent);
	}

	[Theory]
	[InlineData("番外一 后日谈", "番外一 后日谈")]
	[InlineData("幕间 插曲", "幕间 插曲")]
	[InlineData("后日谈", "后日谈")]
	[InlineData("终章落幕", "终章 落幕")]
	[InlineData("楔子", "楔子")]
	[InlineData("楔 子", "楔子")]
	[InlineData("序章", "序章")]
	[InlineData("第一百二十三章 终局", "第一百二十三章 终局")]
	[InlineData("第1章 开始", "第1章 开始")]
	[InlineData("第十回 战", "第十回 战")]
	[InlineData("正文 第一章 开端", "第一章 开端")]
	[InlineData("【第一章】开端", "第一章 开端")]
	public void Parse_AcceptsCommonChapterFormats(string title, string expected)
	{
		NovelBook book = Parse(title, "　　正文。");
		Assert.Single(book.Chapters);
		Assert.Equal(expected, book.Chapters[0].Title);
	}

	[Fact]
	public void Parse_RemovesAdsFromChapterTitle()
	{
		// 广告规则来自词表的 ads，这里给一条「求收藏」的规则。
		NovelLexicon lexicon = NovelLexicon.FromConfig(new NovelLexiconConfig
		{
			Ads = [@"\s*[（(][^）)]{0,12}(?:求收藏|求推荐)[^）)]{0,12}[）)]\s*"],
		});
		string[] lines = ["第一章 开端（求收藏）", "　　正文。"];
		NovelBook book = NovelParser.Parse(lines, new NovelParseOptions { Lexicon = lexicon });
		Assert.Single(book.Chapters);
		Assert.Equal("第一章 开端", book.Chapters[0].Title);
	}

	[Fact]
	public void Parse_NestsSectionsUnderChapterHeadings()
	{
		NovelBook book = Parse(
			"第一章", "", "第一节", "", "　　正文一。", "", "第二节", "", "　　正文二。",
			"第二章 示例章", "", "第一节", "", "　　正文三。");
		Assert.Equal(3, book.Chapters.Count);
		Assert.Equal(new[] { "第一章" }, book.Chapters[0].NavPath);
		Assert.Equal("第一章 第一节", book.Chapters[0].FullTitle);
		Assert.Equal("第一章", book.Chapters[1].NavParent);
		Assert.Equal("第二章 示例章", book.Chapters[2].NavParent);
		Assert.DoesNotContain(book.Warnings, warning => warning.Contains("空章节"));
	}

	[Fact]
	public void Parse_NestsThreeLevels()
	{
		NovelBook book = Parse(
			"第一卷 风起", "", "第一章 开端", "", "第一节 小节", "", "　　正文。", "", "第二节", "", "　　正文2。");
		Assert.Equal(2, book.Chapters.Count);
		Assert.Equal(new[] { "第一卷 风起", "第一章 开端" }, book.Chapters[0].NavPath);
		Assert.Equal("第一卷 风起 第一章 开端 第一节 小节", book.Chapters[0].FullTitle);
	}

	[Fact]
	public void Parse_AcceptsIndentedContainerHeading()
	{
		NovelBook book = Parse(
			"第七章 示例章", "第一节", "　　正文一。",
			"　　终章落幕", "第一节", "　　正文二。");
		Assert.Equal(2, book.Chapters.Count);
		Assert.Equal("第七章 示例章", book.Chapters[0].NavParent);
		Assert.Equal("终章 落幕", book.Chapters[1].NavParent);
	}

	[Fact]
	public void Parse_PreservesSpacesInChapterTitle()
	{
		NovelBook book = Parse("第三章 附 示例标题是什么？", "　　正文。");
		Assert.Single(book.Chapters);
		Assert.Equal("第三章 附 示例标题是什么？", book.Chapters[0].Title);
	}

	[Fact]
	public void Parse_ImplicitBodyChapter()
	{
		NovelBook book = Parse("第一段。", "第二段。");
		Assert.Single(book.Chapters);
		Assert.True(book.Chapters[0].IsImplicit);
		Assert.Equal("正文", book.Chapters[0].Title);

		NovelBook chapterBook = Parse("第一章 开端", "　　正文。");
		Assert.False(chapterBook.Chapters[0].IsImplicit);
	}

	[Fact]
	public void Parse_NumberedOnlyHeadings()
	{
		NovelBook book = Parse(
			"一 示例", "", "　　正文一。", "", "二 示例标题？", "", "　　正文二。", "", "三", "", "　　正文三。");
		Assert.Equal(3, book.Chapters.Count);
		Assert.Equal("一 示例", book.Chapters[0].Title);
		Assert.Equal("二 示例标题？", book.Chapters[1].Title);
		Assert.Equal("三", book.Chapters[2].Title);
		Assert.Equal(1, book.Chapters[0].Number);
		Assert.Equal(3, book.Chapters[2].Number);
	}

	[Fact]
	public void Parse_NumberDotOnlyHeadings()
	{
		NovelBook book = Parse(
			"1.", "", "　　正文一。", "", "2.", "", "　　正文二。", "", "3．", "", "　　正文三。");
		Assert.Equal(3, book.Chapters.Count);
		Assert.Equal("1", book.Chapters[0].Title);
		Assert.Equal("2", book.Chapters[1].Title);
		Assert.Equal("3", book.Chapters[2].Title);
		Assert.Equal(1, book.Chapters[0].Number);
		Assert.Equal(3, book.Chapters[2].Number);
	}

	[Fact]
	public void Parse_NumberedHeadingsWithExtras()
	{
		NovelBook book = Parse("一 示例", "　　正文。", "番外一", "　　番外正文。");
		Assert.Equal(2, book.Chapters.Count);
		Assert.Equal("番外一", book.Chapters[1].Title);
		// 番外没有序号，不参与章节连续性检查。
		Assert.Equal(0, book.Chapters[1].Number);
	}

	[Fact]
	public void Parse_NumberedFallbackIgnoredWhenFirstHeadingIsChapter()
	{
		NovelBook book = Parse("第一章 开端", "　　正文。", "一 个人走在路上。", "　　更多正文。");
		Assert.Single(book.Chapters);
		Assert.Equal(3, book.Chapters[0].Paragraphs.Count);
	}

	[Fact]
	public void Parse_ArabicNumberedOnlyHeadings()
	{
		NovelBook book = Parse("1 开始", "　　正文。", "2", "　　正文二。");
		Assert.Equal(2, book.Chapters.Count);
		Assert.Equal("1 开始", book.Chapters[0].Title);
		Assert.Equal("2", book.Chapters[1].Title);
	}

	[Fact]
	public void Parse_StandaloneTitles()
	{
		NovelBook book = Parse("序 示例标题", "　　正文。", "后记", "　　完。");
		Assert.Equal(2, book.Chapters.Count);
		Assert.Equal("序 示例标题", book.Chapters[0].Title);
		Assert.Equal("后记", book.Chapters[1].Title);
	}

	[Fact]
	public void Parse_SummaryChapter()
	{
		NovelBook book = Parse("内容简介", "", "　　这是第一段。", "", "　　这是第二段。", "", "第一章 开端", "　　正文。");
		Assert.Single(book.Chapters);
		Assert.Equal(new[] { "这是第一段。", "这是第二段。" }, book.Summary);
	}

	[Fact]
	public void Parse_InlineSummary()
	{
		NovelBook book = Parse(
			"书名", "", "作者：某作者", "", "简介：这是简介。", "", "第一章 开端", "　　正文。");
		Assert.Single(book.Chapters);
		Assert.Equal(new[] { "这是简介。" }, book.Summary);
	}

	[Fact]
	public void Parse_DropsEmptyChapters()
	{
		NovelBook book = Parse("第一章 一", "第二章 二", "第三章 三", "第一章 真正的开始", "　　正文。");
		Assert.Single(book.Chapters);
		Assert.Equal("第一章 真正的开始", book.Chapters[0].Title);
		Assert.Equal(3, book.EmptyChapters);
	}

	[Fact]
	public void Parse_KeepsSingleBlankLineInsideChapter()
	{
		// 6 段里只有 1 处空行（1/5 = 20%），不到 30%，单个空行算真正的空行。
		NovelBook book = Parse(
			"第一章 开端", "", "　　第一段。", "　　第二段。", "", "　　第三段。",
			"　　第四段。", "　　第五段。", "　　第六段。");
		Assert.Single(book.Chapters);
		Assert.Equal(
			new[] { "第一段。", "第二段。", NovelText.BlankMark, "第三段。", "第四段。", "第五段。", "第六段。" },
			book.Chapters[0].Paragraphs);
	}

	[Fact]
	public void Parse_DropsBlankLinesWhenManyParagraphsAreSeparated()
	{
		// 4 段里有 3 处空行（3/3 = 100%），是「每行空一行」的排版，单个空行不保留。
		NovelBook book = Parse(
			"第一章 开端", "", "　　第一段。", "", "　　第二段。", "", "　　第三段。", "", "　　第四段。");
		Assert.Equal(
			new[] { "第一段。", "第二段。", "第三段。", "第四段。" },
			book.Chapters[0].Paragraphs);
	}

	[Fact]
	public void Parse_DropsBlankLinesWhenRatioReachesThreshold()
	{
		// 11 段里有 3 处空行（3/10 = 30%），刚好到阈值，按「每行空一行」的排版处理。
		NovelBook book = Parse(
			"第一章 开端", "", "　　第一段。", "", "　　第二段。", "　　第三段。", "", "　　第四段。",
			"　　第五段。", "　　第六段。", "　　第七段。", "", "　　第八段。", "　　第九段。", "　　第十段。", "　　第十一段。");
		Assert.Equal(
			new[] { "第一段。", "第二段。", "第三段。", "第四段。", "第五段。", "第六段。", "第七段。", "第八段。", "第九段。", "第十段。", "第十一段。" },
			book.Chapters[0].Paragraphs);
	}

	[Fact]
	public void Parse_DropsBlankLinesWhenEveryParagraphIsSeparated()
	{
		// 每段之间都有空行的 txt：单个空行只是排版，不保留。
		NovelBook book = Parse("第一章 开端", "", "　　第一段。", "", "　　第二段。", "", "　　第三段。");
		Assert.Equal(new[] { "第一段。", "第二段。", "第三段。" }, book.Chapters[0].Paragraphs);
	}

	[Fact]
	public void Parse_KeepsDoubleBlankWhenEveryParagraphIsSeparated()
	{
		// 每段之间都有空行时，连续两个空行才算真正的空行。
		NovelBook book = Parse("第一章 开端", "", "　　第一段。", "", "　　第二段。", "", "", "　　第三段。");
		Assert.Equal(
			new[] { "第一段。", "第二段。", NovelText.BlankMark, "第三段。" },
			book.Chapters[0].Paragraphs);
	}

	[Fact]
	public void Parse_DropsLeadingAndTrailingBlankLines()
	{
		NovelBook book = Parse(
			"第一章 开端", "", "", "　　第一段。", "", "", "", "第二章 开端", "", "　　第二段。");
		Assert.Equal(new[] { "第一段。" }, book.Chapters[0].Paragraphs);
		Assert.Equal(new[] { "第二段。" }, book.Chapters[1].Paragraphs);
	}

	[Fact]
	public void Parse_DropsTrailingSeparator()
	{
		// 章节结尾的装饰性横线没有意义，丢掉。
		NovelBook book = Parse(
			"第一章 开端", "", "　　第一段。", "", "------------", "",
			"第二章 继续", "", "　　第二段。", "", "------------");
		Assert.Equal(2, book.Chapters.Count);
		Assert.Equal(new[] { "第一段。" }, book.Chapters[0].Paragraphs);
		Assert.Equal(new[] { "第二段。" }, book.Chapters[1].Paragraphs);
	}

	[Fact]
	public void Parse_DropsChapterWithOnlySeparator()
	{
		// 只有一条横线的「章节」（书首那条装饰线）不算章节，也不报空章节。
		NovelBook book = Parse("第一章 开端", "", "------------", "", "第二章 继续", "　　正文。");
		Assert.Single(book.Chapters);
		Assert.Equal("第二章 继续", book.Chapters[0].Title);
		Assert.Equal(0, book.EmptyChapters);
	}

	[Fact]
	public void Parse_KeepsSeparatorInsideChapter()
	{
		NovelBook book = Parse("第一章 开端", "　　第一段。", "", "------------", "", "　　第二段。");
		Assert.Contains(NovelText.SeparatorMark, book.Chapters[0].Paragraphs);
	}

	[Fact]
	public void Parse_KeepsBlankBetweenTwoParagraphs()
	{
		// 只有两段时，没法判断是不是「每段都空一行」的排版，按真正的空行处理。
		NovelBook book = Parse("第一章 开端", "　　第一段。", "", "　　第二段。");
		Assert.Equal(
			new[] { "第一段。", NovelText.BlankMark, "第二段。" },
			book.Chapters[0].Paragraphs);
	}

	[Fact]
	public void Parse_CollapsesMultipleBlankLines()
	{
		NovelBook book = Parse("第一章 开端", "　　第一段。", "", "", "", "　　第二段。", "　　第三段。");
		Assert.Equal(
			new[] { "第一段。", NovelText.BlankMark, "第二段。", "第三段。" },
			book.Chapters[0].Paragraphs);
	}

	[Fact]
	public void Parse_IgnoresRepeatedHeading()
	{
		NovelBook book = Parse("第一章 开端", "第一章 开端", "　　正文。");
		Assert.Single(book.Chapters);
		Assert.Single(book.Chapters[0].Paragraphs);
	}

	[Fact]
	public void Parse_NumberedChaptersWhenNothingElseMatches()
	{
		NovelBook book = Parse("1、开端", "　　正文。", "2、继续", "　　正文2。");
		Assert.Equal(2, book.Chapters.Count);
		Assert.Equal("1 开端", book.Chapters[0].Title);
		Assert.Equal("2 继续", book.Chapters[1].Title);
	}

	[Fact]
	public void Parse_ForcedChapterLines()
	{
		NovelBook book = NovelParser.Parse(
			["标题一", "　　正文一。", "标题二", "　　正文二。"],
			new NovelParseOptions { ForcedChapterLines = new HashSet<int> { 0, 2 } });
		Assert.Equal(2, book.Chapters.Count);
		Assert.Equal("标题一", book.Chapters[0].Title);
		Assert.Equal("正文一。", book.Chapters[0].Paragraphs[0]);
	}

	[Fact]
	public void Parse_WarnsWhenChapterOrderBreaks()
	{
		NovelBook book = Parse("第二章 二", "　　正文。", "第一章 一", "　　正文。");
		Assert.Equal(2, book.Chapters.Count);
		Assert.Contains(book.Warnings, warning => warning.Contains("不连续"));
	}

	[Fact]
	public void ParseNumber_HandlesChineseAndArabic()
	{
		Assert.Equal(19, NovelParser.ParseNumber("第十九章"));
		Assert.Equal(21, NovelParser.ParseNumber("第21章"));
		Assert.Equal(100, NovelParser.ParseNumber("第一百章"));
		Assert.Equal(123, NovelParser.ParseNumber("第一百二十三章"));
		Assert.Equal(0, NovelParser.ParseNumber("番外"));
	}

	[Fact]
	public void FindChapterCandidates_ReturnsRejectedIndentedTitles()
	{
		string[] lines = ["第一章 开端", "　　正文。", "　　第二章 被缩进的标题", "　　正文2。"];
		NovelBook book = NovelParser.Parse(lines);
		Assert.Single(book.Chapters);
		var candidates = NovelParser.FindChapterCandidates(lines, book);
		Assert.Single(candidates);
		Assert.Equal(2, candidates[0].Index);
		Assert.Equal("第二章 被缩进的标题", candidates[0].Text);
	}

	[Fact]
	public void BookInfo_DetectsFromFileName()
	{
		Assert.Equal(("示例小说", "示例作者"),
			NovelBookInfo.Detect(Path.Combine("tmp", "示例小说 - 示例作者.txt")));
		Assert.Equal(("书名", "某作者"),
			NovelBookInfo.Detect(Path.Combine("tmp", "[某作者] 书名.txt")));
		Assert.Equal(("带空格的书名", "示例作者"),
			NovelBookInfo.Detect(Path.Combine("tmp", "带空格的书名 - 示例作者.txt")));
		Assert.Equal(("普通书名", null),
			NovelBookInfo.Detect(Path.Combine("tmp", "普通书名.txt")));
	}

	[Fact]
	public void BookInfo_RefinesTitleAuthorOrder()
	{
		// 文件名是「作者 - 书名」时，正文第一行能证明真正的书名。
		Assert.Equal(("书名", "作者"), NovelBookInfo.Refine("书名", "作者", "书名"));
		Assert.Equal(("作者", "书名"), NovelBookInfo.Refine("别的", "作者", "书名"));
		Assert.Equal(("作者", "书名"), NovelBookInfo.Refine(null, "作者", "书名"));
	}

	[Fact]
	public void FindCover_PrefersSameNameThenCover()
	{
		string dir = Path.Combine(Path.GetTempPath(), $"novel-cover-{Guid.NewGuid():N}");
		Directory.CreateDirectory(dir);
		try
		{
			string txt = Path.Combine(dir, "示例小说 - 示例作者.txt");
			File.WriteAllText(txt, "x");
			Assert.Null(NovelBookInfo.FindCover(txt, "示例小说"));

			string cover = Path.Combine(dir, "cover.png");
			File.WriteAllBytes(cover, [1]);
			Assert.Equal(cover, NovelBookInfo.FindCover(txt, "示例小说"));

			string sameName = Path.Combine(dir, "示例小说 - 示例作者.jpg");
			File.WriteAllBytes(sameName, [2]);
			Assert.Equal(sameName, NovelBookInfo.FindCover(txt, "示例小说"));

			File.Delete(sameName);
			string titleName = Path.Combine(dir, "示例小说.webp");
			File.WriteAllBytes(titleName, [3]);
			Assert.Equal(titleName, NovelBookInfo.FindCover(txt, "示例小说"));

			File.Delete(titleName);
			File.Delete(cover);
			string chineseCover = Path.Combine(dir, "封面.png");
			File.WriteAllBytes(chineseCover, [4]);
			Assert.Equal(chineseCover, NovelBookInfo.FindCover(txt, null));
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}
}
