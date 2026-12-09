namespace NovelTests;

/// <summary>
/// 小说文本清洗的单元测试。
/// </summary>
public class TextTests
{
	[Fact]
	public void Normalize_ConvertsFullWidthLettersAndDigits()
	{
		Assert.Equal("ABC123abc", NovelText.Normalize("ＡＢＣ１２３ａｂｃ"));
	}

	[Fact]
	public void Normalize_DecodesHtmlEntities()
	{
		Assert.Equal("a & b <c> \"d\" 中", NovelText.Normalize("a &amp; b &lt;c&gt; &quot;d&quot; 中"));
		Assert.Equal("A", NovelText.Normalize("&#65;"));
		Assert.Equal("中", NovelText.Normalize("&#x4E2D;"));
		Assert.Equal(" 空格 ", NovelText.Normalize("&nbsp;空格&nbsp;"));
	}

	[Fact]
	public void Normalize_RemovesInvisibleAndConfusableChars()
	{
		Assert.Equal("学校", NovelText.Normalize("学\u200B丅校"));
		Assert.Equal("学校", NovelText.Normalize("学|校"));
	}

	/// <summary>
	/// 测试用的站点规则：行内广告和整行垃圾都在词表的 <c>ads</c> 里。
	/// </summary>
	private static NovelLexicon AdLexicon()
	{
		return NovelLexicon.FromConfig(new NovelLexiconConfig
		{
			Ads =
			[
				@"\s*(?:首发)?www\.shudao\.net(?:首发书.道)?\s*",
				@"\s*[（(][^）)]{0,20}手机\s*阅读[^）)]{0,20}[）)]\s*",
				@"\s*[（(][^）)]{0,12}(?:求收藏|求推荐|求月票)[^）)]{0,12}[）)]\s*",
				// 整行垃圾：删掉整行就等于这一行没了，Clean 会返回空串。
				@"^\s*(?:本章未完|未完待续)[，,。.！!]?\s*(?:请?(?:点击|继续)|下一页|看下一).*$",
				@"^\s*(?:请)?(?:收藏|记住).{0,6}(?:本站|本书首发|网址|域名|网站).*$",
				@"^\s*(?:最新)?(?:网址|域名|阅读网址)\s*[:：].*$",
				@"^\s*(?:百度|谷歌)搜索.{0,20}(?:书名|小说|首发|即可).*$",
				@"^\s*(?:加入书签|投推荐票|投月票|求收藏|求推荐|求月票|求订阅|打赏)[!！。.…]*\s*$",
				@"^\s*(?:https?://|www\.)\S+\s*$",
			],
		});
	}

	[Fact]
	public void Clean_RemovesAdsFromLexicon()
	{
		NovelLexicon lexicon = AdLexicon();
		Assert.Equal("他说", NovelText.Clean("他说www.shudao.net", lexicon));
		Assert.Equal("今天", NovelText.Clean("今天（手机阅读）", lexicon));
		Assert.Equal("正文", NovelText.Clean("正文（求收藏）", lexicon));
	}

	[Fact]
	public void Clean_KeepsAdsWithoutLexicon()
	{
		// 没有词表就不去广告，只做全半角、标点这些确定性清洗。
		Assert.Equal("他说www.shudao.net", NovelText.Clean("他说www.shudao.net", null));
		Assert.Equal("本章未完，请点击下一页继续阅读", NovelText.Clean("本章未完，请点击下一页继续阅读", null));
	}

	[Fact]
	public void Clean_RemovesJunkLines()
	{
		NovelLexicon lexicon = AdLexicon();
		Assert.Equal("", NovelText.Clean("本章未完，请点击下一页继续阅读", lexicon));
		Assert.Equal("", NovelText.Clean("http://www.example.com", lexicon));
		Assert.Equal("", NovelText.Clean("请收藏本站", lexicon));
		Assert.Equal("", NovelText.Clean("请记住本站首发域名", lexicon));
		Assert.Equal("", NovelText.Clean("最新网址：www.example.com", lexicon));
		Assert.Equal("", NovelText.Clean("加入书签", lexicon));
		Assert.Equal("", NovelText.Clean("百度搜索书名即可", lexicon));
		// 缩进、行尾空格不影响整行判定。
		Assert.Equal("", NovelText.Clean("　　加入书签  ", lexicon));
		// 纯标点的感叹、省略号是正文的一部分，不能当成垃圾行删掉。
		Assert.Equal("…………", NovelText.Clean("…………", lexicon));
		Assert.Equal("！", NovelText.Clean("！", lexicon));
		Assert.Equal("“……”", NovelText.Clean("“……”", lexicon));
	}

	[Fact]
	public void Clean_KeepsAmbiguousLines()
	{
		NovelLexicon lexicon = AdLexicon();
		// 这些句子可能是正文，不能按广告误删。
		Assert.Equal("欲知后事如何，且听下回分解。", NovelText.Clean("欲知后事如何，且听下回分解。", lexicon));
		Assert.Equal("网址是什么？", NovelText.Clean("网址是什么？", lexicon));
		Assert.Equal("请记住本书的名字。", NovelText.Clean("请记住本书的名字。", lexicon));
		Assert.Equal("搜索小说，找到了。", NovelText.Clean("搜索小说，找到了。", lexicon));
		Assert.Equal("123", NovelText.Clean("123", lexicon));
		// 明确的站点提示后面没有「点击/继续/下一页」时也保留。
		Assert.Equal("未完待续", NovelText.Clean("未完待续", lexicon));
		// 正文里带「收藏」的句子不会被整行规则吃掉。
		Assert.Equal("我收藏了这本书。", NovelText.Clean("我收藏了这本书。", lexicon));
	}

	[Fact]
	public void Clean_KeepsSemanticTagsButDropsEmptyOrUnbalancedOnes()
	{
		NovelLexicon lexicon = NovelLexicon.FromConfig(new NovelLexiconConfig
		{
			Ads = [@"\s*求书网\s*", @"\s*</?span\b[^>]*>"],
		});
		// 正文里的语义标签保留，无语义标签删掉、文字留下。
		Assert.Equal("正文<strong>加粗</strong>，<em>斜体</em>。", NovelText.Clean("正文<strong>加粗</strong>，<em>斜体</em>。", lexicon));
		Assert.Equal("span 里的话", NovelText.Clean("<span style=\"x\">span 里的话</span>", lexicon));
		// 包在标签里的广告被删掉后，空标签对一起去掉。
		Assert.Equal("他说道。", NovelText.Clean("他说道。<strong>求书网</strong>", lexicon));
		// 只剩半个标签（广告把闭合标签吃掉）也不会留下 <strong>。
		Assert.Equal("他说道。", NovelText.Clean("他说道。求书网<strong>", lexicon));
	}

	[Fact]
	public void Clean_ConvertsSeparatorLines()
	{
		Assert.True(NovelText.IsSeparatorLine("——————————————————————————————————"));
		Assert.True(NovelText.IsSeparatorLine("******"));
		Assert.True(NovelText.IsSeparatorLine("※※※"));
		Assert.False(NovelText.IsSeparatorLine("——"));
		Assert.False(NovelText.IsSeparatorLine("…………"));
		Assert.Equal(NovelText.SeparatorMark, NovelText.Clean("——————————————————", null));
	}

	[Fact]
	public void Clean_FixesPunctuation()
	{
		Assert.Equal("你好，世界！真的吗？", NovelText.Clean("你好,世界!真的吗?", null));
		Assert.Equal("等等……", NovelText.Clean("等等...", null));
		Assert.Equal("他走了。", NovelText.Clean("他走了.", null));
		// 全角波浪号在中文里是正常标点，不能被转成半角。
		Assert.Equal("呼～呼～", NovelText.Clean("呼～呼～", null));
	}

	[Fact]
	public void Clean_ProtectsContentTagsButNotHtmlJunk()
	{
		// 正文里的 <img> 等标签要原样保留（连网址一起），但注释、<script> 是抓网页留下的垃圾，
		// 不保护，交给词表的广告规则删掉。
		NovelLexicon lexicon = NovelLexicon.FromConfig(new NovelLexiconConfig
		{
			Ads =
			[
				@"\s*<script\b[^>]*>\s*",
				@"\s*</script>\s*",
				@"\s*<!--.{0,300}?-->\s*",
			],
		});
		Assert.Equal("<img src=\"https://a/b.png\" />", NovelText.Clean("<img src=\"https://a/b.png\" />", lexicon));
		Assert.Equal("", NovelText.Clean("<script src=\"a.js\"></script>", lexicon));
		Assert.Equal("正文", NovelText.Clean("正文<!--80txt.com-->", lexicon));
	}

	[Fact]
	public void Clean_FixesConsecutivePunctuation()
	{
		// 连着几个半角标点时，前一个转成全角后后一个才认得出，所以要反复跑到稳定。
		Assert.Equal("啊？？？？", NovelText.Clean("啊????", null));
		Assert.Equal("真的吗？！", NovelText.Clean("真的吗?!", null));
		// 同一个输入重复清洗结果不变（幂等）。
		string once = NovelText.Clean("真的吗?!", null);
		Assert.Equal(once, NovelText.Clean(once, null));
	}

	[Fact]
	public void Clean_RemovesSpacesBetweenChinese()
	{
		Assert.Equal("他说的是真的", NovelText.Clean("他说 的是 真的", null));
		Assert.Equal("中文 English 混排", NovelText.Clean("中文 English 混排", null));
	}

	[Fact]
	public void Lexicon_AppliesRulesAndWords()
	{
		NovelLexicon lexicon = NovelLexicon.FromConfig(new NovelLexiconConfig
		{
			Rules =
			[
				new NovelLexiconRule { Pattern = @"(jing|jīng)(光)", Replacement = "精$2" },
			],
			Words = new Dictionary<string, string>
			{
				["反zf"] = "反政府",
				["dollar"] = "$1元",
			},
		});
		Assert.Equal("精光一闪", lexicon.Apply("jing光一闪"));
		Assert.Equal("反政府", lexicon.Apply("反zf"));
		// 词表的值按字面量处理，$1 不会被当成组引用。
		Assert.Equal("$1元", lexicon.Apply("dollar"));
		Assert.Equal("公司", lexicon.Apply("公司"));
	}

	[Fact]
	public void Lexicon_WordsRunBeforeRules()
	{
		// 整词映射比正则具体，先执行：否则规则会先把 赤luǒluǒ 吃成 赤裸luǒ。
		NovelLexicon lexicon = NovelLexicon.FromConfig(new NovelLexiconConfig
		{
			Rules = [new NovelLexiconRule { Pattern = "(赤)(luo|luǒ)", Replacement = "$1裸" }],
			Words = new Dictionary<string, string> { ["赤luǒluǒ"] = "赤裸裸" },
		});
		Assert.Equal("他赤裸裸地站着", lexicon.Apply("他赤luǒluǒ地站着"));
		// 没有整词映射时规则照常生效。
		Assert.Equal("他赤裸着", lexicon.Apply("他赤luǒ着"));
	}

	[Fact]
	public void Lexicon_WordsMatchWholeTokenOnly()
	{
		NovelLexicon lexicon = NovelLexicon.FromConfig(new NovelLexiconConfig
		{
			Words = new Dictionary<string, string>
			{
				["yijing"] = "已经",
				["反zf"] = "反政府",
				["j队"] = "军队",
			},
		});
		Assert.Equal("已经说过了", lexicon.Apply("yijing说过了"));
		Assert.Equal("已经", lexicon.Apply("YIJING"));
		// 字母部分紧挨着别的字母就不是整词。
		Assert.Equal("yijingshu", lexicon.Apply("yijingshu"));
		Assert.Equal("反zfb", lexicon.Apply("反zfb"));
		// key 只在一侧有字母时，只看那一侧。
		Assert.Equal("军队人了", lexicon.Apply("j队人了"));
		Assert.Equal("aj队", lexicon.Apply("aj队"));
	}

	[Fact]
	public void Lexicon_RepeatsRuleUntilStable()
	{
		NovelLexicon lexicon = NovelLexicon.FromConfig(new NovelLexiconConfig
		{
			Rules = [new NovelLexiconRule { Pattern = "AA", Replacement = "A" }],
		});
		// AAAA -> AA -> A，需要连续应用两次。
		Assert.Equal("A", lexicon.Apply("AAAA"));
	}

	[Fact]
	public void Lexicon_LearnsAndIgnoresTokens()
	{
		NovelLexicon lexicon = NovelLexicon.FromConfig(new NovelLexiconConfig());
		Assert.True(lexicon.Learn("yijing", "已经"));
		Assert.Equal("已经说过了", lexicon.Apply("yijing说过了"));
		lexicon.AddIgnored("yijing");
		Assert.True(lexicon.IsIgnored("YIJING"));
		Assert.False(NovelLexicon.LooksLikePinyin("RBQ"));
		Assert.True(NovelLexicon.LooksLikePinyin("yijing"));
		// 已加入忽略列表的词不再提示，不像拼音的缩写也不提示。
		Assert.Equal(new[] { "shime" }, NovelText.EnumerateUnresolvedTokens("yijing 和 RBQ 还有 shime", lexicon));
	}

	[Fact]
	public void Lexicon_InvalidRuleIsReported()
	{
		NovelLexicon lexicon = NovelLexicon.FromConfig(new NovelLexiconConfig
		{
			Rules = [new NovelLexiconRule { Pattern = "(", Replacement = "" }],
		});
		Assert.Single(lexicon.Warnings);
	}

	[Fact]
	public void Lexicon_InvalidJsonFallsBackToEmpty()
	{
		string path = Path.Combine(Path.GetTempPath(), $"novel-lexicon-{Guid.NewGuid():N}.json");
		try
		{
			File.WriteAllText(path, "{ 不是合法的 JSON", new System.Text.UTF8Encoding(false));
			NovelLexicon lexicon = NovelLexicon.Load(path);
			Assert.Single(lexicon.Warnings);
			Assert.False(lexicon.HasRules);
		}
		finally
		{
			File.Delete(path);
		}
	}

	[Fact]
	public void Lexicon_SavesAndReloadsLearnedRules()
	{
		string path = Path.Combine(Path.GetTempPath(), $"novel-lexicon-{Guid.NewGuid():N}.json");
		try
		{
			NovelLexicon lexicon = NovelLexicon.Load(path);
			Assert.False(File.Exists(path));
			Assert.True(lexicon.Learn("yijing", "已经"));
			lexicon.AddIgnored("foo");
			lexicon.Save();
			Assert.True(File.Exists(path));

			NovelLexicon reloaded = NovelLexicon.Load(path);
			Assert.Equal("已经", reloaded.Apply("yijing"));
			Assert.True(reloaded.IsIgnored("FOO"));
		}
		finally
		{
			File.Delete(path);
		}
	}
}
