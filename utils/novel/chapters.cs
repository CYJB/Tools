#!/usr/bin/env -S dotnet --
#:include text.cs
#nullable enable

using System.Text.RegularExpressions;

/// <summary>
/// 一个章节。
/// </summary>
public sealed class NovelChapter
{
	/// <summary>
	/// 章节标题所在的行号（从 1 开始）。
	/// </summary>
	public int LineNumber { get; init; }
	/// <summary>
	/// 页面和导航里显示的标题（不含卷名）。
	/// </summary>
	public string Title { get; init; } = "";
	/// <summary>
	/// 导航里的父级标题链（从最外层到直接父级）；没有父级时为 <c>null</c>。
	/// </summary>
	public string[]? NavPath { get; init; }
	/// <summary>
	/// 导航里的直接父级标题；没有父级时为 <c>null</c>。
	/// </summary>
	public string? NavParent => NavPath is { Length: > 0 } ? NavPath[^1] : null;
	/// <summary>
	/// 页面标题：把父级标题链和本章标题拼起来（例如「第一章 第一节」）。
	/// </summary>
	public string FullTitle => NavPath is { Length: > 0 } ? string.Join(' ', NavPath) + " " + Title : Title;
	/// <summary>
	/// 章节顺序号，用于检查章节是否连续；没有序号时为 0。
	/// </summary>
	public int Number { get; init; }
	/// <summary>
	/// 所属的父级标题（卷或章），用于检查章节序号是否连续；没有父级时为 <c>null</c>。
	/// </summary>
	public string? Volume { get; init; }
	/// <summary>
	/// 是否是「没有章节标题」时自动生成的正文页；这种页面不在正文里重复显示标题。
	/// </summary>
	public bool IsImplicit { get; init; }
	/// <summary>
	/// 章节的段落。
	/// </summary>
	public List<string> Paragraphs { get; } = [];
	/// <summary>
	/// 每个段落前的空行数，只在解析时使用；<see cref="ApplyBlankLines"/> 之后清空。
	/// </summary>
	public List<int> BlankBefore { get; } = [];

	/// <summary>
	/// 段落之间有空行的比例达到这个值，就认为这一章是「每行空一行」的排版。
	/// </summary>
	private const double BlankLayoutRatio = 0.3;

	/// <summary>
	/// 按规则把真正的空行插入到段落之间。
	/// </summary>
	/// <remarks>
	/// 章节首尾的空行已经在解析时丢弃。如果一章里空行分隔的比例达到 <see cref="BlankLayoutRatio"/>，
	/// 说明这一章是「每行空一行」的排版，单个空行不保留，只有连续两个及以上的空行才算真正的空行；
	/// 比例不到阈值时，单个空行也算真正的空行。每个章节独立判断。
	/// </remarks>
	public void ApplyBlankLines()
	{
		if (Paragraphs.Count == 0 || BlankBefore.Count != Paragraphs.Count)
		{
			BlankBefore.Clear();
			return;
		}
		if (Paragraphs.Count == 1)
		{
			BlankBefore.Clear();
			return;
		}
		// 只有两段时没法判断比例，按真正的空行处理。
		bool blankLayout = false;
		if (Paragraphs.Count >= 3)
		{
			int separated = 0;
			for (int i = 1; i < Paragraphs.Count; i++)
			{
				if (BlankBefore[i] > 0)
				{
					separated++;
				}
			}
			blankLayout = (double)separated / (Paragraphs.Count - 1) >= BlankLayoutRatio;
		}
		List<string> result = new(Paragraphs.Count * 2);
		result.Add(Paragraphs[0]);
		for (int i = 1; i < Paragraphs.Count; i++)
		{
			int blanks = BlankBefore[i];
			if (blanks > 0 && (!blankLayout || blanks >= 2))
			{
				result.Add(NovelText.BlankMark);
			}
			result.Add(Paragraphs[i]);
		}
		Paragraphs.Clear();
		Paragraphs.AddRange(result);
		BlankBefore.Clear();
	}

	public override string ToString()
	{
		return Title;
	}
}

/// <summary>
/// 解析后的小说。
/// </summary>
public sealed class NovelBook
{
	/// <summary>
	/// 书名。
	/// </summary>
	public string? Title { get; set; }
	/// <summary>
	/// 作者。
	/// </summary>
	public string? Author { get; set; }
	/// <summary>
	/// 简介，生成 epub 时放在首页，和作者在一起。
	/// </summary>
	public List<string> Summary { get; } = [];
	/// <summary>
	/// 章节列表。
	/// </summary>
	public List<NovelChapter> Chapters { get; } = [];
	/// <summary>
	/// 被识别为章节标题的行号（从 0 开始），用于交互式补充分章时排除已处理的行。
	/// </summary>
	public HashSet<int> ChapterLines { get; } = [];
	/// <summary>
	/// 解析过程中的警告。
	/// </summary>
	public List<string> Warnings { get; } = [];
	/// <summary>
	/// 被清理掉的空行/广告行数。
	/// </summary>
	public int CleanedLines { get; set; }
	/// <summary>
	/// 被忽略的空章节数。
	/// </summary>
	public int EmptyChapters { get; set; }

	/// <summary>
	/// 段落总数（不算分隔线和空行占位）。
	/// </summary>
	public int ParagraphCount => Chapters.Sum(chapter =>
		chapter.Paragraphs.Count(paragraph => paragraph != NovelText.SeparatorMark && paragraph != NovelText.BlankMark));
}

/// <summary>
/// 解析小说的选项。
/// </summary>
public sealed class NovelParseOptions
{
	/// <summary>
	/// 从文件名检测到的书名。
	/// </summary>
	public string? Title { get; set; }
	/// <summary>
	/// 从文件名检测到的作者。
	/// </summary>
	public string? Author { get; set; }
	/// <summary>
	/// 本地词表。
	/// </summary>
	public NovelLexicon? Lexicon { get; set; }
	/// <summary>
	/// 强制作为章节标题的行号（从 0 开始），用于交互式确认后的重新解析。
	/// </summary>
	public IReadOnlySet<int>? ForcedChapterLines { get; set; }
}

/// <summary>
/// 从一行文本里解析出来的章节标题。
/// </summary>
public sealed class NovelChapterTitle
{
	public string? VolumeNumber { get; init; }
	public string? VolumeTitle { get; init; }
	public string? ChapterNumber { get; init; }
	public string? ChapterTitle { get; init; }
	/// <summary>
	/// 标题的层级：0 = 卷，1 = 章（序、终章、幕间等），2 = 节。
	/// </summary>
	public int Level { get; init; }
	/// <summary>
	/// 是否带有序号（第X章、第X节、一、1 等）；序、番外这类不算。
	/// </summary>
	public bool IsNumbered { get; init; }

	/// <summary>
	/// 卷的完整标题。
	/// </summary>
	public string? VolumeFullTitle => Concat(VolumeNumber, VolumeTitle);
	/// <summary>
	/// 章的完整标题。
	/// </summary>
	public string? ChapterFullTitle => Concat(ChapterNumber, ChapterTitle);
	/// <summary>
	/// 是否包含卷。
	/// </summary>
	public bool HasVolume => VolumeFullTitle != null;
	/// <summary>
	/// 是否包含章。
	/// </summary>
	public bool HasChapter => ChapterFullTitle != null;
	/// <summary>
	/// 显示用的标题：有章时用章，否则用卷。
	/// </summary>
	public string DisplayTitle => ChapterFullTitle ?? VolumeFullTitle ?? "";

	public override string ToString()
	{
		return DisplayTitle;
	}

	/// <summary>
	/// 拼接标题的两个部分。
	/// </summary>
	private static string? Concat(string? first, string? second)
	{
		if (string.IsNullOrEmpty(first))
		{
			return string.IsNullOrEmpty(second) ? null : second;
		}
		return string.IsNullOrEmpty(second) ? first : first + " " + second;
	}
}

/// <summary>
/// 小说文本的解析器：检测章节、书名和作者。
/// </summary>
public static class NovelParser
{
	/// <summary>
	/// 数字的字符类。
	/// </summary>
	private const string NumberChars = "[零〇一二两三四五六七八九十百千万0-9]+";
	/// <summary>
	/// 首页最多放多少段简介，超出的内容留给正文。
	/// </summary>
	private const int MaxSummaryParagraphs = 5;
	/// <summary>
	/// 特殊的章节标题。
	/// </summary>
	private const string SpecialChapter = @"序\s*章|初\s*章|开\s*头|楔\s*子|引\s*子|引\s*文|前\s*言|终\s*章|尾\s*声|后\s*记|后\s*日\s*谈|幕\s*间|完\s*本\s*感\s*言|作\s*品\s*相\s*关|版\s*权\s*信\s*息";
	/// <summary>
	/// 常用的正则选项。
	/// </summary>
	private const RegexOptions Options = RegexOptions.Compiled | RegexOptions.CultureInvariant;

	/// <summary>
	/// 卷 + 章。
	/// </summary>
	private static readonly Regex CombinedRegex = new(
		$@"^(?<vol>第\s*{NumberChars}\s*[卷集部篇册季])\s*(?<vt>.{{0,20}}?)\s*(?<ch>第\s*{NumberChars}\s*(?:[章节话回]|个故事)|(?:{SpecialChapter}))\s*(?<ct>.{{0,30}})$",
		Options);
	/// <summary>
	/// 只有章。
	/// </summary>
	private static readonly Regex ChapterRegex = new(
		$@"^(?<ch>第\s*{NumberChars}\s*(?:[章节话回]|个故事)|(?:{SpecialChapter}))\s*(?<ct>.{{0,30}})$",
		Options);
	/// <summary>
	/// 只有卷。
	/// </summary>
	private static readonly Regex VolumeRegex = new(
		$@"^(?<vol>第\s*{NumberChars}\s*[卷集部篇册季])\s*(?<vt>.{{0,20}})$",
		Options);
	/// <summary>
	/// 序、序言、番外这类没有「章」字的标题。
	/// </summary>
	private static readonly Regex StandaloneRegex = new(
		@"^(?<ch>序|序\s*言|番外(?:篇)?[零〇一二两三四五六七八九十百千万0-9]*)(?:[\s：:、·\-—_]+(?<ct>.{1,30}))?$",
		Options);
	/// <summary>
	/// 「1、标题」这类阿拉伯数字编号。
	/// </summary>
	private static readonly Regex NumberedRegex = new(
		@"^(?<ch>\d{1,4})\s*[、.．,，:：\-–—]\s*(?<ct>[^\d\s].{0,29})$",
		Options);
	/// <summary>
	/// 「1.」「2．」这种只有序号加点的章节。
	/// </summary>
	private static readonly Regex NumberDotRegex = new(
		@"^(?<ch>\d{1,4})\s*[.．]\s*$",
		Options);
	/// <summary>
	/// 「一、标题」这类中文数字编号。
	/// </summary>
	private static readonly Regex ChineseNumberedRegex = new(
		@"^(?<ch>[一二三四五六七八九十]{1,4})\s*[、.．]\s*(?<ct>.{1,30})$",
		Options);
	/// <summary>
	/// 「Chapter 1」这类英文编号。
	/// </summary>
	private static readonly Regex EnglishChapterRegex = new(
		@"^(?<ch>chapter|chap)\s*(?<num>\d{1,4})\s*[:：、.．\-—\s]\s*(?<ct>.{0,30})$",
		Options | RegexOptions.IgnoreCase);
	/// <summary>
	/// 「一」「十三」「一 示例」这类只有序号（或序号 + 空格 + 标题）的章节。
	/// </summary>
	private static readonly Regex LooseNumberRegex = new(
		@"^(?<ch>[零〇一二两三四五六七八九十百千万]{1,6})(?:\s+(?<ct>.{0,40}))?$",
		Options);
	/// <summary>
	/// 「1」「13 标题」这类只有阿拉伯数字序号的章节。
	/// </summary>
	private static readonly Regex LooseArabicRegex = new(
		@"^(?<ch>\d{1,4})(?:\s+(?<ct>.{0,40}))?$",
		Options);
	/// <summary>
	/// 「上部」「中部」这类分部标题。
	/// </summary>
	private static readonly Regex PartRegex = new(
		@"^(?<ch>[上中下]部)\s*[：:、\-—\s]\s*(?<ct>.{0,20})$",
		Options);
	/// <summary>
	/// 标题里用【】或 [] 括起来的名字。
	/// </summary>
	private static readonly Regex BracketTitleRegex = new(@"^(?:【|\[)(.+?)(?:】|\])(.*)$", Options);
	/// <summary>
	/// 整行被【】或 [] 括起来的章节标题。
	/// </summary>
	private static readonly Regex LineBracketRegex = new(@"^(?:【|\[)(.+?)(?:】|\])\s*(.*)$", Options);
	/// <summary>
	/// 章节标题前面的「正文」「VIP」之类的标记。
	/// </summary>
	private static readonly Regex LeadingNoiseRegex = new(@"^(?:正文|vip|免费|收费)[\s:：、\-—_]+(?<rest>.+)$", Options | RegexOptions.IgnoreCase);
	/// <summary>
	/// 作者行。
	/// </summary>
	private static readonly Regex AuthorRegex = new(@"^\s*作\s*者\s*[:：]\s*(?<author>.{1,20})$", Options);
	/// <summary>
	/// 作者后面的「著」「文」等后缀。
	/// </summary>
	private static readonly Regex AuthorSuffixRegex = new(@"\s*(?:[（(]?著[）)]?|文|原作)\s*$", Options);
	/// <summary>
	/// 「书名：xxx」这类元数据行。
	/// </summary>
	private static readonly Regex TitleMetaRegex = new(@"^\s*(?:书\s*名|作品名|小说名)\s*[:：]\s*(?<title>.{1,60})$", Options);
	/// <summary>
	/// 内容简介的标记行。
	/// </summary>
	private static readonly Regex SummaryRegex = new(@"^\s*(?:内容简介|作品简介|内容介绍|简\s*介|文\s*案)\s*[:：]?\s*$", Options);
	/// <summary>
	/// 「简介：正文」这种把简介写在同一行的形式。
	/// </summary>
	private static readonly Regex SummaryInlineRegex = new(@"^\s*(?:内容简介|作品简介|内容介绍|简\s*介|文\s*案)\s*[:：]\s*(?<text>.+)$", Options);
	/// <summary>
	/// 书名比较时忽略的字符。
	/// </summary>
	private static readonly Regex ComparableIgnored = new(@"[\s《》〈〉]", Options);

	/// <summary>
	/// 解析指定的文本行。
	/// </summary>
	/// <param name="lines">文本行。</param>
	/// <param name="options">解析选项。</param>
	public static NovelBook Parse(IReadOnlyList<string> lines, NovelParseOptions? options = null)
	{
		options ??= new NovelParseOptions();
		NovelLexicon lexicon = options.Lexicon ?? new NovelLexicon();
		NovelBook book = new() { Title = options.Title, Author = options.Author };
		(bool allowIndented, bool allowNumbered) = Scan(lines);
		NovelChapter? current = null;
		List<(int Level, string Title)> containers = [];
		bool header = true;
		bool firstLine = true;
		bool inSummary = false;
		int pendingBlanks = 0;
		int lastNumber = 0;
		string? lastVolume = null;
		string? lastName = null;

		// 单独的标题部分：规范化 + 去广告 + 词表还原 + 去空白。
		string FormatPart(string? value)
		{
			string text = lexicon.Apply(NovelText.RemoveAds(NovelText.Normalize(value ?? ""), lexicon));
			return NovelText.CompactTitle(text);
		}

		// 已经拼接好的标题（各部分之间用空格分隔）：只做规范化，不再压缩汉字之间的空格。
		string FormatJoined(string? value)
		{
			return NovelText.CompactTitle(lexicon.Apply(NovelText.RemoveAds(NovelText.Normalize(value ?? ""), lexicon)));
		}

		void Flush()
		{
			if (current == null)
			{
				return;
			}
			// 章节结尾的装饰性横线（例如「------------」）没有意义，直接去掉；
			// 去掉后就空了的章节（书首那条横线）不算章节，也不再报「空章节」。
			bool hadParagraphs = current.Paragraphs.Count > 0;
			while (current.Paragraphs.Count > 0 && current.Paragraphs[^1] == NovelText.SeparatorMark)
			{
				current.Paragraphs.RemoveAt(current.Paragraphs.Count - 1);
				if (current.BlankBefore.Count > 0)
				{
					current.BlankBefore.RemoveAt(current.BlankBefore.Count - 1);
				}
			}
			if (current.Paragraphs.Count == 0)
			{
				if (!hadParagraphs)
				{
					book.EmptyChapters++;
					book.Warnings.Add($"忽略空章节：{current.Title}（第 {current.LineNumber} 行）");
				}
			}
			else
			{
				current.ApplyBlankLines();
				if (current.Number > 0)
				{
					if (lastVolume == null || current.Volume == null || current.Volume == lastVolume)
					{
						if (lastNumber > 0 && current.Number < lastNumber)
						{
							book.Warnings.Add($"章节序号可能不连续：{lastName} 之后是 {current.Title}（第 {current.LineNumber} 行）");
						}
					}
					lastNumber = current.Number;
					lastName = current.Title;
				}
				if (current.Volume != null)
				{
					lastVolume = current.Volume;
				}
				book.Chapters.Add(current);
			}
			current = null;
			pendingBlanks = 0;
		}

		for (int i = 0; i < lines.Count; i++)
		{
			string raw = lines[i];
			string text = raw.Trim();
			if (text.Length == 0)
			{
				// 只统计章节内部、且前面已经有段落的空行；章节开头和结尾的空行不保留。
				if (current != null && current.Paragraphs.Count > 0)
				{
					pendingBlanks++;
				}
				continue;
			}
			bool indented = raw.Length != raw.TrimStart().Length;

			if (header)
			{
				if (TryParseAuthor(text, out string? author))
				{
					book.Author ??= author;
					continue;
				}
				if (TitleMetaRegex.Match(text) is { Success: true } titleMeta)
				{
					book.Title = FormatPart(titleMeta.Groups["title"].Value);
					firstLine = false;
					continue;
				}
				if (SummaryInlineRegex.Match(text) is { Success: true } inlineSummary)
				{
					// 「简介：正文」这种写法，直接把冒号后面的内容放到首页。
					string summaryText = NovelText.Clean(inlineSummary.Groups["text"].Value, lexicon);
					if (summaryText.Length > 0)
					{
						book.Summary.Add(summaryText);
					}
					firstLine = false;
					continue;
				}
				if (SummaryRegex.IsMatch(text))
				{
					// 「内容简介」单独一行，后面一段放进首页。
					inSummary = true;
					header = false;
					firstLine = false;
					continue;
				}
				if (text is "正文" or "目录" or "目录：" or "目录:")
				{
					// 站点生成的分隔标记，不是正文。
					header = false;
					firstLine = false;
					continue;
				}
			}

			bool forced = options.ForcedChapterLines != null && options.ForcedChapterLines.Contains(i);
			bool parsed = TryParseChapter(text, allowNumbered, out NovelChapterTitle? chapterTitle);
			bool isContainer = parsed && chapterTitle != null && IsContainerHeading(lines, i, chapterTitle, allowNumbered);
			if (forced || (parsed && (!indented || allowIndented || allowNumbered || isContainer)))
			{
				inSummary = false;
				pendingBlanks = 0;
				NovelChapterTitle target = forced && !parsed
					? new NovelChapterTitle { ChapterTitle = text, Level = 1 }
					: chapterTitle!;
				string display = FormatJoined(target.DisplayTitle);
				if (display.Length == 0)
				{
					display = FormatPart(text);
				}
				if (current != null && current.Paragraphs.Count == 0 && string.Equals(current.Title, display, StringComparison.Ordinal))
				{
					// 连续的重复标题，忽略后一个。
					book.ChapterLines.Add(i);
					pendingBlanks = 0;
					continue;
				}
				Flush();
				header = false;
				firstLine = false;
				book.ChapterLines.Add(i);

				// 卷 + 章 写在同一行时，卷是父级。
				if (target.HasVolume)
				{
					string volume = FormatJoined(target.VolumeFullTitle);
					if (volume.Length > 0)
					{
						RemoveContainers(containers, 0);
						containers.Add((0, volume));
					}
				}

				if (isContainer)
				{
					// 后面紧跟着更深一层的标题（例如「第一章」后面直接是「第一节」），
					// 这一行只作为导航父级，不单独成页。
					RemoveContainers(containers, target.Level);
					containers.Add((target.Level, display));
					current = null;
					pendingBlanks = 0;
					continue;
				}

				RemoveContainers(containers, target.Level);
				string[]? navPath = containers.Count > 0 ? containers.Select(container => container.Title).ToArray() : null;
				current = new NovelChapter
				{
					LineNumber = i + 1,
					Title = display,
					NavPath = navPath,
					Number = target.IsNumbered ? ParseNumber(target.ChapterNumber) : 0,
					Volume = navPath is { Length: > 0 } ? navPath[^1] : (target.HasVolume ? display : null),
				};
				continue;
			}

			if (inSummary)
			{
				string summaryLine = NovelText.Clean(text, lexicon, out _);
				if (summaryLine.Length > 0)
				{
					book.Summary.Add(summaryLine);
					// 简介一般就几段，太多的话后面的内容还给正文，避免整本书都被当成简介。
					if (book.Summary.Count >= MaxSummaryParagraphs)
					{
						inSummary = false;
					}
				}
				continue;
			}

			if (header && firstLine)
			{
				if (IsTitleLine(lines, i, text, indented, options.Title))
				{
					book.Title = FormatPart(NovelText.StripBookMarks(text));
					firstLine = false;
					continue;
				}
				firstLine = false;
			}
			header = false;

			if (current == null)
			{
				if (containers.Count > 0)
				{
					// 容器标题后面直接是正文（极少见），把这个容器当作一个页面。
					(int _, string containerTitle) = containers[^1];
					containers.RemoveAt(containers.Count - 1);
					string[]? containerPath = containers.Count > 0
						? containers.Select(container => container.Title).ToArray()
						: null;
					current = new NovelChapter
					{
						LineNumber = i + 1,
						Title = containerTitle,
						NavPath = containerPath,
						Volume = containerPath is { Length: > 0 } ? containerPath[^1] : containerTitle,
					};
				}
				else
				{
					// 没有任何章节标题，整本书作为一章。页面上不再重复显示「正文」这个标题。
					current = new NovelChapter { LineNumber = i + 1, Title = "正文", IsImplicit = true };
				}
			}
			string cleaned = NovelText.Clean(text, lexicon);
			if (cleaned.Length == 0)
			{
				book.CleanedLines++;
				continue;
			}
			current.Paragraphs.Add(cleaned);
			current.BlankBefore.Add(pendingBlanks);
			pendingBlanks = 0;
		}
		Flush();
		return book;
	}

	/// <summary>
	/// 尝试把一行文本解析成章节标题。
	/// </summary>
	/// <param name="text">去掉首尾空白后的文本。</param>
	/// <param name="allowNumbered">是否允许「1、标题」这类编号（只在没有其它章节标题时启用）。</param>
	/// <param name="title">解析结果。</param>
	public static bool TryParseChapter(string text, bool allowNumbered, out NovelChapterTitle? title)
	{
		if (TryParseChapterText(text, allowNumbered, out title))
		{
			return true;
		}
		// 「正文 第一章 开端」这种带前缀的写法：去掉前缀再试一次。
		Match noise = LeadingNoiseRegex.Match(text);
		if (noise.Success && TryParseChapterText(noise.Groups["rest"].Value.Trim(), allowNumbered, out title))
		{
			return true;
		}
		title = null;
		return false;
	}

	/// <summary>
	/// 尝试解析一行文本（包括去掉【】后的形式）。
	/// </summary>
	private static bool TryParseChapterText(string text, bool allowNumbered, out NovelChapterTitle? title)
	{
		if (TryParseChapterCore(text, allowNumbered, out title))
		{
			return true;
		}
		// 「【第一章】开端」这种把编号括起来的写法：去掉括号再试一次。
		Match bracket = LineBracketRegex.Match(text);
		if (bracket.Success)
		{
			string unwrapped = bracket.Groups[1].Value.Trim() + " " + bracket.Groups[2].Value.Trim();
			if (TryParseChapterCore(unwrapped, allowNumbered, out title))
			{
				return true;
			}
		}
		title = null;
		return false;
	}

	/// <summary>
	/// 判断某个标题后面是否直接跟着更深一层的标题（中间没有正文），是的话它只作为导航父级。
	/// </summary>
	private static bool IsContainerHeading(IReadOnlyList<string> lines, int index, NovelChapterTitle title, bool allowNumbered)
	{
		for (int j = index + 1; j < lines.Count; j++)
		{
			string text = lines[j].Trim();
			if (text.Length == 0)
			{
				continue;
			}
			if (!TryParseChapter(text, allowNumbered, out NovelChapterTitle? next) || next == null)
			{
				return false;
			}
			return next.Level > title.Level;
		}
		return false;
	}

	/// <summary>
	/// 弹出容器栈里层级不小于 <paramref name="level"/> 的项。
	/// </summary>
	private static void RemoveContainers(List<(int Level, string Title)> containers, int level)
	{
		while (containers.Count > 0 && containers[^1].Level >= level)
		{
			containers.RemoveAt(containers.Count - 1);
		}
	}

	/// <summary>
	/// 按各种章节标题格式解析一行文本。
	/// </summary>
	private static bool TryParseChapterCore(string text, bool allowNumbered, out NovelChapterTitle? title)
	{
		title = null;
		if (text.Length == 0 || text.Length > 60)
		{
			return false;
		}
		if (CombinedRegex.Match(text) is { Success: true } combined)
		{
			title = Build(combined, hasVolume: true, hasChapter: true);
			return true;
		}
		if (ChapterRegex.Match(text) is { Success: true } chapter)
		{
			title = Build(chapter, hasVolume: false, hasChapter: true);
			return true;
		}
		if (VolumeRegex.Match(text) is { Success: true } volume)
		{
			title = Build(volume, hasVolume: true, hasChapter: false, numbered: false);
			return true;
		}
		if (StandaloneRegex.Match(text) is { Success: true } standalone)
		{
			title = Build(standalone, hasVolume: false, hasChapter: true, numbered: false);
			return true;
		}
		if (allowNumbered)
		{
			if (NumberedRegex.Match(text) is { Success: true } numbered)
			{
				title = Build(numbered, hasVolume: false, hasChapter: true);
				return true;
			}
			if (NumberDotRegex.Match(text) is { Success: true } numberDot)
			{
				title = Build(numberDot, hasVolume: false, hasChapter: true);
				return true;
			}
			if (ChineseNumberedRegex.Match(text) is { Success: true } chinese)
			{
				title = Build(chinese, hasVolume: false, hasChapter: true);
				return true;
			}
			if (EnglishChapterRegex.Match(text) is { Success: true } english)
			{
				title = Build(english, hasVolume: false, hasChapter: true, english: true);
				return true;
			}
			if (PartRegex.Match(text) is { Success: true } part)
			{
				// 「上部」「中部」「下部」是分部标题，和卷同级。
				title = Build(part, hasVolume: false, hasChapter: true, level: 0, numbered: false);
				return true;
			}
			// 「一」「十三」「一 示例」「1」「13 标题」这类只有序号的标题，最后再试。
			if (LooseNumberRegex.Match(text) is { Success: true } loose)
			{
				title = Build(loose, hasVolume: false, hasChapter: true);
				return true;
			}
			if (LooseArabicRegex.Match(text) is { Success: true } looseArabic)
			{
				title = Build(looseArabic, hasVolume: false, hasChapter: true);
				return true;
			}
		}
		return false;
	}

	/// <summary>
	/// 找出可能是章节标题、但当前没有被当作章节的行，用于交互式补充分章。
	/// </summary>
	/// <param name="lines">文本行。</param>
	/// <param name="book">已经解析出来的书。</param>
	public static List<(int Index, string Text)> FindChapterCandidates(IReadOnlyList<string> lines, NovelBook book)
	{
		List<(int Index, string Text)> result = [];
		for (int i = 0; i < lines.Count; i++)
		{
			if (book.ChapterLines.Contains(i))
			{
				continue;
			}
			string text = lines[i].Trim();
			if (text.Length < 2 || text.Length > 40 || EndsWithSentence(text))
			{
				continue;
			}
			bool matched = TryParseChapter(text, true, out _)
				|| NumberedRegex.IsMatch(text)
				|| ChineseNumberedRegex.IsMatch(text)
				|| EnglishChapterRegex.IsMatch(text)
				|| PartRegex.IsMatch(text);
			if (!matched)
			{
				continue;
			}
			if (NovelText.Clean(text, null).Length == 0)
			{
				continue;
			}
			result.Add((i, text));
		}
		return result;
	}

	/// <summary>
	/// 把中文或阿拉伯数字转成整数，用于检查章节序号是否连续。
	/// </summary>
	public static int ParseNumber(string? text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return 0;
		}
		int result = 0;
		bool hasArabic = false;
		foreach (char ch in text)
		{
			if (ch is >= '0' and <= '9')
			{
				result = result * 10 + (ch - '0');
				hasArabic = true;
			}
		}
		if (hasArabic)
		{
			return result;
		}
		int current = 0;
		bool noDigit = true;
		foreach (char ch in text)
		{
			int digit = ChineseDigit(ch);
			if (digit >= 0)
			{
				current = noDigit ? digit : current * 10 + digit;
				noDigit = false;
				continue;
			}
			int unit = ch switch
			{
				'十' => 10,
				'百' => 100,
				'千' => 1000,
				_ => 0,
			};
			if (unit == 0)
			{
				continue;
			}
			if (noDigit)
			{
				result += unit;
			}
			else
			{
				result += current * unit;
				current = 0;
				noDigit = true;
			}
		}
		return result + current;
	}

	/// <summary>
	/// 中文数字字符对应的值，不是数字时返回 -1。
	/// </summary>
	private static int ChineseDigit(char ch)
	{
		return ch switch
		{
			'零' or '〇' => 0,
			'一' => 1,
			'二' or '两' => 2,
			'三' => 3,
			'四' => 4,
			'五' => 5,
			'六' => 6,
			'七' => 7,
			'八' => 8,
			'九' => 9,
			_ => -1,
		};
	}

	/// <summary>
	/// 通过扫描全部行，判断缩进行的章节标题是否可信，以及是否需要启用数字编号。
	/// </summary>
	private static (bool AllowIndented, bool AllowNumbered) Scan(IReadOnlyList<string> lines)
	{
		int unindented = 0, indented = 0;
		bool firstHeadingFound = false;
		bool firstHeadingNumbered = false;
		foreach (string line in lines)
		{
			string text = line.Trim();
			if (text.Length == 0)
			{
				continue;
			}
			bool isIndented = line.Length != line.TrimStart().Length;
			if (TryParseChapterCore(text, false, out _))
			{
				if (isIndented)
				{
					indented++;
				}
				else
				{
					unindented++;
				}
				if (!firstHeadingFound)
				{
					firstHeadingFound = true;
					firstHeadingNumbered = false;
				}
			}
			else if (!firstHeadingFound && TryParseChapterCore(text, true, out _))
			{
				// 第一个标题就是「一 示例」「十三」这种只有序号的，说明整本书用的是序号标题。
				firstHeadingFound = true;
				firstHeadingNumbered = true;
			}
		}
		bool allowNumbered = unindented + indented == 0 || firstHeadingNumbered;
		return (indented > unindented, allowNumbered);
	}

	/// <summary>
	/// 根据正则匹配结果构建章节标题。
	/// </summary>
	private static NovelChapterTitle Build(Match match, bool hasVolume, bool hasChapter, bool english = false, int level = -1, bool numbered = true)
	{
		string? volumeNumber = null, volumeTitle = null, chapterNumber = null, chapterTitle = null;
		if (hasVolume)
		{
			volumeNumber = FormatNumber(match.Groups["vol"].Value);
			volumeTitle = FormatTitle(match.Groups["vt"].Value);
		}
		if (hasChapter)
		{
			if (english)
			{
				chapterNumber = "Chapter " + match.Groups["num"].Value;
			}
			else
			{
				chapterNumber = FormatNumber(match.Groups["ch"].Value);
			}
			chapterTitle = FormatTitle(match.Groups["ct"].Value);
		}
		return new NovelChapterTitle
		{
			VolumeNumber = volumeNumber,
			VolumeTitle = volumeTitle,
			ChapterNumber = chapterNumber,
			ChapterTitle = chapterTitle,
			Level = level >= 0 ? level : !hasChapter ? 0 : IsSection(chapterNumber) ? 2 : 1,
			IsNumbered = numbered,
		};
	}

	/// <summary>
	/// 判断章节序号是不是「节」这一级。
	/// </summary>
	private static bool IsSection(string? chapterNumber)
	{
		return chapterNumber != null && chapterNumber.EndsWith('节');
	}

	/// <summary>
	/// 格式化章节序号：去掉中间的空格。
	/// </summary>
	private static string? FormatNumber(string value)
	{
		string number = Regex.Replace(value, @"\s+", "").Trim();
		return number.Length == 0 ? null : number;
	}

	/// <summary>
	/// 格式化章节标题：去掉【】包裹和多余的前导标点。
	/// </summary>
	private static string? FormatTitle(string value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return null;
		}
		string text = value.Trim();
		Match match = BracketTitleRegex.Match(text);
		if (match.Success)
		{
			text = match.Groups[1].Value.Trim();
			string rest = match.Groups[2].Value.Trim();
			if (rest.Length > 0)
			{
				text += " " + rest;
			}
		}
		text = NovelText.CompactTitle(NovelText.FixPunctuation(text));
		text = text.TrimStart('：', ':', '、', '·', '•', '—', '-', ' ');
		return text.Length == 0 ? null : text;
	}

	/// <summary>
	/// 尝试解析作者行。
	/// </summary>
	private static bool TryParseAuthor(string text, out string? author)
	{
		author = null;
		Match match = AuthorRegex.Match(text);
		if (!match.Success)
		{
			return false;
		}
		string value = AuthorSuffixRegex.Replace(match.Groups["author"].Value.Trim(), "").Trim();
		value = value.Trim('（', '(', '）', ')', '「', '」', '“', '”');
		author = value.Length == 0 ? null : value;
		return true;
	}

	/// <summary>
	/// 判断第一行的内容是否是书名。
	/// </summary>
	private static bool IsTitleLine(IReadOnlyList<string> lines, int index, string text, bool indented, string? knownTitle)
	{
		if (indented || text.Length > 60)
		{
			return false;
		}
		string stripped = NovelText.StripBookMarks(text);
		if (!string.IsNullOrEmpty(knownTitle) &&
			string.Equals(ComparableIgnored.Replace(stripped, ""), ComparableIgnored.Replace(knownTitle, ""), StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}
		if (text[0] is '“' or '「' or '『' or '‘')
		{
			return false;
		}
		if (EndsWithSentence(text))
		{
			return false;
		}
		// 后面 3 个非空行里有作者行，几乎可以肯定是书名。
		for (int j = index + 1, count = 0; j < lines.Count && count < 3; j++)
		{
			string next = lines[j].Trim();
			if (next.Length == 0)
			{
				continue;
			}
			count++;
			if (TryParseAuthor(next, out _))
			{
				return true;
			}
			break;
		}
		// 后面紧跟着空行，而且很短，也按书名处理（很多 txt 的开头就是「书名 + 空行 + 正文」）。
		return index + 1 < lines.Count && lines[index + 1].Trim().Length == 0 && text.Length <= 30;
	}

	/// <summary>
	/// 判断一行是否以句末标点结尾。
	/// </summary>
	private static bool EndsWithSentence(string text)
	{
		return text.Length > 0 && text[^1] is '。' or '！' or '？' or '…' or '；' or '，' or '、' or '!' or '?' or ';' or ',';
	}
}

/// <summary>
/// 从文件名检测书名和作者。
/// </summary>
public static class NovelBookInfo
{
	/// <summary>
	/// [作者] 标题。
	/// </summary>
	private static readonly Regex BracketRegex = new(@"^\[(.+?)\]\s*(.+)$", RegexOptions.Compiled);
	/// <summary>
	/// 标题 - 作者。
	/// </summary>
	private static readonly Regex DashRegex = new(@"^(.+?)\s+[-—–]\s+(.{1,20})$", RegexOptions.Compiled);
	/// <summary>
	/// 标题-作者（没有空格）。
	/// </summary>
	private static readonly Regex TightDashRegex = new(@"^([^\-—–]+)[\-—–]([^\-—–]{2,10})$", RegexOptions.Compiled);
	/// <summary>
	/// 封面图片的扩展名。
	/// </summary>
	private static readonly string[] CoverExtensions = [".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp"];

	/// <summary>
	/// 从指定的文件路径检测书名和作者。
	/// </summary>
	/// <param name="path">txt 文件的路径。</param>
	public static (string? Title, string? Author) Detect(string path)
	{
		string name = Path.GetFileNameWithoutExtension(path).Trim();
		if (name.Length == 0)
		{
			return (null, null);
		}
		if (BracketRegex.Match(name) is { Success: true } bracket)
		{
			return (Clean(bracket.Groups[2].Value), Clean(bracket.Groups[1].Value));
		}
		if (DashRegex.Match(name) is { Success: true } dash)
		{
			return (Clean(dash.Groups[1].Value), Clean(dash.Groups[2].Value));
		}
		if (TightDashRegex.Match(name) is { Success: true } tight && IsTightDashMatch(tight))
		{
			return (Clean(tight.Groups[1].Value), Clean(tight.Groups[2].Value));
		}
		return (Clean(name), null);
	}

	/// <summary>
	/// 在 txt 所在目录里找封面图片：优先与 txt 或书名同名，其次是 <c>cover</c> / <c>封面</c>。
	/// </summary>
	/// <param name="txtPath">txt 文件路径。</param>
	/// <param name="title">书名，可以为 <c>null</c>。</param>
	/// <returns>封面图片的路径；没有找到时返回 <c>null</c>。</returns>
	public static string? FindCover(string txtPath, string? title = null)
	{
		string? dir = Path.GetDirectoryName(txtPath);
		if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
		{
			return null;
		}
		string[] files;
		try
		{
			files = Directory.GetFiles(dir);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return null;
		}
		string baseName = Path.GetFileNameWithoutExtension(txtPath);
		foreach (string? name in new[] { baseName, title })
		{
			if (string.IsNullOrEmpty(name))
			{
				continue;
			}
			foreach (string file in files)
			{
				if (IsCoverImage(file, name))
				{
					return file;
				}
			}
		}
		foreach (string file in files)
		{
			string name = Path.GetFileNameWithoutExtension(file);
			if ((name.Equals("cover", StringComparison.OrdinalIgnoreCase) || name == "封面") && IsImageFile(file))
			{
				return file;
			}
		}
		return null;
	}

	/// <summary>
	/// 判断指定文件是否是与 <paramref name="name"/> 同名的图片。
	/// </summary>
	private static bool IsCoverImage(string file, string name)
	{
		return IsImageFile(file) && Path.GetFileNameWithoutExtension(file).Equals(name, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// 判断指定文件是否是封面支持的图片格式。
	/// </summary>
	private static bool IsImageFile(string file)
	{
		return CoverExtensions.Contains(Path.GetExtension(file).ToLowerInvariant());
	}

	/// <summary>
	/// 判断「标题-作者」（没有空格）这种写法是否可信。
	/// </summary>
	private static bool IsTightDashMatch(Match match)
	{
		string title = match.Groups[1].Value.Trim();
		string author = match.Groups[2].Value.Trim();
		if (title.Length < 2 || author.Length < 2)
		{
			return false;
		}
		// 标题里带数字的大多是「01-标题」「第1章-标题」这类索引，不按「标题-作者」处理。
		foreach (char ch in title)
		{
			if (char.IsAsciiDigit(ch))
			{
				return false;
			}
		}
		return IsAuthorPart(author);
	}

	/// <summary>
	/// 用正文第一行纠正「A - B」里的书名和作者顺序。
	/// </summary>
	/// <remarks>
	/// `标题 - 作者` 和 `作者 - 标题` 这两种写法都很常见，只看文件名分不出来；
	/// 如果正文第一行正好是其中一边，就可以确定它是书名。
	/// </remarks>
	/// <param name="firstLine">正文第一个非空行。</param>
	/// <param name="title">从文件名检测到的书名。</param>
	/// <param name="author">从文件名检测到的作者。</param>
	public static (string? Title, string? Author) Refine(string? firstLine, string? title, string? author)
	{
		if (string.IsNullOrEmpty(firstLine) || string.IsNullOrEmpty(title) || string.IsNullOrEmpty(author) || title == author)
		{
			return (title, author);
		}
		string normalized = NovelText.Compact(NovelText.StripBookMarks(NovelText.Normalize(firstLine))).Trim();
		return normalized == author && normalized != title ? (author, title) : (title, author);
	}

	/// <summary>
	/// 清理检测到的书名/作者。
	/// </summary>
	private static string? Clean(string value)
	{
		string text = NovelText.CompactTitle(value).Trim('《', '》', '〈', '〉');
		return text.Length == 0 ? null : text;
	}

	/// <summary>
	/// 判断「标题-作者」里的作者部分是否可信。
	/// </summary>
	private static bool IsAuthorPart(string value)
	{
		if (value.Length < 2 || value.Length > 10)
		{
			return false;
		}
		foreach (char ch in value)
		{
			if (char.IsAsciiDigit(ch) || char.IsWhiteSpace(ch))
			{
				return false;
			}
		}
		return true;
	}
}
