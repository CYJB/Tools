#!/usr/bin/env -S dotnet --
#:include lexicon.cs
#nullable enable

using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>
/// 小说文本的规范化：全半角、HTML 实体、混淆符号、标点和空白，以及按词表去广告。
/// </summary>
/// <remarks>
/// 这里只做**确定性**的规则，不依赖任何外部词表；依赖词表的两件事——「广告规则」（行内片段和整行垃圾）和「混淆文本还原」——由 <see cref="NovelLexicon"/> 提供。
/// 规则参考了旧的 Node 实现（formatNovel.js）和旧的 .NET 实现（Cyjb.EBookTool）。
/// </remarks>
public static class NovelText
{
	/// <summary>
	/// 常用的正则选项。
	/// </summary>
	private const RegexOptions Options = RegexOptions.Compiled | RegexOptions.CultureInvariant;

	/// <summary>
	/// 用于判断「标点前一个字是不是中文」的字符类。
	/// </summary>
	private const string CjkChars = @"[\u3000-\u303F\u4E00-\u9FFF\u2018-\u201F\uFF01-\uFF60]";

	/// <summary>
	/// 表示分隔线的占位文本；解析时存进段落列表，生成 epub 时换成 <c>&lt;hr/&gt;</c>。
	/// </summary>
	public const string SeparatorMark = "\u0001";

	/// <summary>
	/// 表示空行的占位文本；解析时存进段落列表，生成 epub 时换成 <c>&lt;p&gt;&lt;br/&gt;&lt;/p&gt;</c>。
	/// </summary>
	public const string BlankMark = "\u0002";

	/// <summary>
	/// 标点修正最多重复应用的次数：连着几个半角标点时，每遍只转得掉第一个。
	/// </summary>
	private const int MaxPunctuationPasses = 16;

	/// <summary>
	/// 可以组成分隔线的符号。
	/// </summary>
	private static readonly HashSet<char> SeparatorChars =
	[
		'—', '–', '‒', '―', '-', '－', '─', '━',
		'=', '＊', '*', '＃', '#', '～', '~', '_', '＿', '+', '＋',
		'※', '◆', '◇', '●', '○', '■', '□', '★', '☆', '✦', '✧', '❖', '♦', '♢',
		'▲', '△', '▼', '▽', '▶', '▷', '◀', '◁', '▪', '▫', '◾', '◽',
	];

	/// <summary>
	/// 全角字母数字。
	/// </summary>
	private static readonly Regex FullWidthAlnum = new(@"[０-９Ａ-Ｚａ-ｚ]", Options);
	/// <summary>
	/// 需要转成半角符号的全角字符。
	/// </summary>
	private static readonly Dictionary<char, char> FullWidthSymbols = new()
	{
		['＂'] = '"', ['＃'] = '#', ['＄'] = '$', ['％'] = '%', ['＆'] = '&', ['＇'] = '\'',
		['＊'] = '*', ['＋'] = '+', ['－'] = '-', ['．'] = '.', ['／'] = '/', ['＜'] = '<',
		['＝'] = '=', ['＞'] = '>', ['＠'] = '@', ['［'] = '[', ['＼'] = '\\', ['］'] = ']',
		['＾'] = '^', ['＿'] = '_', ['｀'] = '`', ['｛'] = '{', ['｜'] = '|', ['｝'] = '}',
		['｟'] = '(', ['｠'] = ')',
	};
	/// <summary>
	/// 全角符号。
	/// </summary>
	/// <remarks>
	/// 不转换全角波浪号 <c>～</c>：它在中文里是正常的标点，不像其它符号那样基本只用来混淆。
	/// </remarks>
	private static readonly Regex FullWidthSymbol = new(@"[＂＃＄％＆＇＊＋－．／＜＝＞＠［＼］＾＿｀｛｜｝｟｠]", Options);
	/// <summary>
	/// HTML 实体。
	/// </summary>
	private static readonly Regex HtmlEntity = new(@"[&＆](?<name>amp|nbsp|lt|gt|quot|apos|yen|#x[0-9a-fA-F]+|#[0-9]+)(?:;|；)?", Options | RegexOptions.IgnoreCase);
	/// <summary>
	/// 不可见字符和控制字符。
	/// </summary>
	private static readonly Regex Invisible = new(@"[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F\u00AD\u200B-\u200F\u2028\u2029\uFEFF]", Options);
	/// <summary>
	/// 一些网站用来混淆字符的生僻字。
	/// </summary>
	private static readonly Regex ConfusableSymbols = new(@"[丅丄卝]", Options);
	/// <summary>
	/// 夹在汉字中间的竖线，通常是「学|校」这种混淆写法。
	/// </summary>
	private static readonly Regex CjkBar = new(@"(?<=[\u4E00-\u9FFF])[|｜](?=[\u4E00-\u9FFF])", Options);
	/// <summary>
	/// 空的语义标签对：包在里面的广告被删掉后会剩下 <c>&lt;strong&gt;&lt;/strong&gt;</c> 这种残渣。
	/// </summary>
	private static readonly Regex EmptyTag = new(
		@"\s*<(strong|b|em|i|u|s|del|ins|mark|sub|sup)\b[^>]*>\s*</\1>",
		Options | RegexOptions.IgnoreCase);
	/// <summary>
	/// 语义标签（成对时保留，只有半个时丢掉）。
	/// </summary>
	private static readonly Regex SemanticTag = new(
		@"</?(strong|b|em|i|u|s|del|ins|mark|sub|sup)\b[^>]*>",
		Options | RegexOptions.IgnoreCase);
	/// <summary>
	/// 汉字、全角标点和引号之间的空白。
	/// </summary>
	private static readonly Regex CjkGap = new($@"(?<={CjkChars})[ \t\u00A0\u3000]+(?={CjkChars})", Options);
	/// <summary>
	/// 多个连续的半角空白。
	/// </summary>
	private static readonly Regex MultiSpace = new(@"[ \t\u00A0]{2,}", Options);
	/// <summary>
	/// 任意连续空白（标题里统一折叠成一个半角空格）。
	/// </summary>
	private static readonly Regex AnySpace = new(@"\s+", Options);
	/// <summary>
	/// 中文后面的半角标点，以及对应的全角标点。
	/// </summary>
	private static readonly (Regex Regex, string Value)[] HalfWidthPunctuations =
	[
		(new Regex($@"(?<={CjkChars}),", Options), "，"),
		(new Regex($@"(?<={CjkChars})!", Options), "！"),
		(new Regex($@"(?<={CjkChars})\?", Options), "？"),
		(new Regex($@"(?<={CjkChars});", Options), "；"),
		(new Regex($@"(?<={CjkChars}):", Options), "："),
	];
	/// <summary>
	/// 中文后面的半角省略号。
	/// </summary>
	private static readonly Regex HalfWidthEllipsis = new($@"(?<={CjkChars})\.{{3,}}", Options);
	/// <summary>
	/// 中文后面的单个半角句点。
	/// </summary>
	private static readonly Regex HalfWidthPeriod = new($@"(?<={CjkChars})\.(?![.\d])", Options);

	/// <summary>
	/// 规范化指定的文本：全半角、HTML 实体、不可见字符和混淆符号。
	/// </summary>
	/// <param name="text">要规范化的文本。</param>
	public static string Normalize(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return "";
		}
		// 全角字母数字转半角。
		text = FullWidthAlnum.Replace(text, match => ((char)(match.Value[0] - 0xFF10 + '0')).ToString());
		// 全角符号转半角（只转 ASCII 里有的符号，全角标点保持原样）。
		text = FullWidthSymbol.Replace(text, match => FullWidthSymbols.GetValueOrDefault(match.Value[0], match.Value[0]).ToString());
		// HTML 实体。
		text = HtmlEntity.Replace(text, DecodeEntity);
		// 不可见字符。
		text = Invisible.Replace(text, "");
		// 混淆用的生僻字和竖线。
		text = ConfusableSymbols.Replace(text, "");
		text = CjkBar.Replace(text, "");
		return text;
	}

	/// <summary>
	/// 清洗一行正文：规范化、去广告、还原混淆、修标点、去空白。
	/// </summary>
	/// <param name="text">原始的一行文本。</param>
	/// <param name="lexicon">本地词表，可以为 <c>null</c>。</param>
	/// <returns>清洗后的文本；分隔线返回 <see cref="SeparatorMark"/>，整行都是广告或垃圾内容时返回空字符串。</returns>
	public static string Clean(string text, NovelLexicon? lexicon)
	{
		return Clean(text, lexicon, out _);
	}

	/// <summary>
	/// 清洗一行正文：规范化、去广告、还原混淆、修标点、去空白。
	/// </summary>
	/// <remarks>
	/// 行内的 HTML 标签和 markdown 链接/图片（例如 <c>&lt;img src="…" /&gt;</c>、<c>![图](…)</c>）会先换成占位符，
	/// 清洗完再原样还原，免得被广告规则删掉网址、被标点修正改坏。
	/// </remarks>
	/// <param name="text">原始的一行文本。</param>
	/// <param name="lexicon">本地词表，可以为 <c>null</c>。</param>
	/// <param name="isSeparator">这一行是否是需要转换成 <c>&lt;hr/&gt;</c> 的分隔线。</param>
	/// <returns>清洗后的文本；分隔线返回 <see cref="SeparatorMark"/>，整行都是广告或垃圾内容时返回空字符串。</returns>
	public static string Clean(string text, NovelLexicon? lexicon, out bool isSeparator)
	{
		isSeparator = false;
		string value = Normalize(text);
		if (value.Length == 0)
		{
			return "";
		}
		if (IsSeparatorLine(value))
		{
			isSeparator = true;
			return SeparatorMark;
		}
		MarkupGuard guard = new();
		value = guard.Protect(value);
		value = RemoveAds(value, lexicon);
		if (lexicon != null)
		{
			value = lexicon.Apply(value);
		}
		value = FixPunctuation(value);
		value = Compact(value).Trim();
		if (value.Length == 0)
		{
			return "";
		}
		if (IsSeparatorLine(value))
		{
			isSeparator = true;
			return SeparatorMark;
		}
		// 语义标签里包着的广告被删掉后会留下空标签对（<strong></strong>），顺手去掉。
		return BalanceTags(EmptyTag.Replace(guard.Restore(value), ""));
	}

	/// <summary>
	/// 去掉不成对的语义标签：广告规则可能吃掉一半标签（<c>&lt;strong&gt;求书网&lt;/strong&gt;</c> 只剩开头），
	/// 成对的标签保留，只有半个的整个丢掉（文字不动）。
	/// </summary>
	private static string BalanceTags(string text)
	{
		if (!text.Contains('<') || !text.Contains('>'))
		{
			return text;
		}
		Dictionary<string, int> balance = new(StringComparer.OrdinalIgnoreCase);
		foreach (Match match in SemanticTag.Matches(text))
		{
			bool closing = match.Value.StartsWith("</", StringComparison.Ordinal);
			string name = match.Groups[1].Value;
			balance[name] = balance.GetValueOrDefault(name) + (closing ? -1 : 1);
		}
		bool unbalanced = false;
		foreach (int count in balance.Values)
		{
			if (count != 0)
			{
				unbalanced = true;
				break;
			}
		}
		if (!unbalanced)
		{
			return text;
		}
		return SemanticTag.Replace(text, match =>
			balance[match.Groups[1].Value] == 0 ? match.Value : "");
	}

	/// <summary>
	/// 行内标记（HTML 标签、markdown 链接/图片）的占位与还原。
	/// </summary>
	/// <remarks>
	/// 广告规则会删掉网址、标点修正会改半角标点、空白折叠会合并空格，这些都会把
	/// <c>&lt;img src="https://…" /&gt;</c>、<c>![](…)</c> 这类写法改坏，所以先换成私用区字符的占位符，
	/// 等清洗完再原样还原。正文里裸着的网址不受保护，仍然会被广告规则删掉。
	/// </remarks>
	private sealed class MarkupGuard
	{
		/// <summary>
		/// 占位符的边界字符（Unicode 私用区，正文里基本不会出现）。
		/// </summary>
		private const char Start = '\uE000';
		private const char End = '\uE001';

		/// <summary>
		/// 需要原样保留的行内标记。注释、<c>&lt;script&gt;</c>、<c>&lt;style&gt;</c>、链接、
		/// 以及 <c>&lt;span&gt;</c>/<c>&lt;font&gt;</c>/<c>&lt;p&gt;</c> 这类无语义的标签不在此列，
		/// 它们是抓取网页留下的垃圾，交给词表的广告规则删掉；<c>&lt;strong&gt;</c>/<c>&lt;em&gt;</c>
		/// 这类语义标签保留。
		/// </summary>
		private static readonly Regex Markup = new(
			@"<(?!\/?(?:script|style|a|span|font|p|div|br|center|small|big)\b|!--)[^<>\n]+>|!?\[[^\[\]\n]*\]\([^()\n]*\)",
			RegexOptions.Compiled | RegexOptions.IgnoreCase);

		/// <summary>
		/// 占位符。
		/// </summary>
		private static readonly Regex Placeholder = new(@"\uE000(\d+)\uE001", RegexOptions.Compiled);

		/// <summary>
		/// 占位符对应的原始文本。
		/// </summary>
		private readonly List<string> values = [];

		/// <summary>
		/// 把一行文本里的行内标记换成占位符。
		/// </summary>
		public string Protect(string text)
		{
			if (!text.Contains('<') && !text.Contains('['))
			{
				return text;
			}
			return Markup.Replace(text, match =>
			{
				values.Add(match.Value);
				return $"{Start}{values.Count - 1}{End}";
			});
		}

		/// <summary>
		/// 把文本里的占位符还原成原来的行内标记。
		/// </summary>
		public string Restore(string text)
		{
			if (values.Count == 0)
			{
				return text;
			}
			return Placeholder.Replace(text, match =>
			{
				int index = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
				return index >= 0 && index < values.Count ? values[index] : match.Value;
			});
		}
	}

	/// <summary>
	/// 判断一行是否是分隔线（连续的横线、星号、等号等）。
	/// </summary>
	public static bool IsSeparatorLine(string text)
	{
		int count = 0;
		foreach (char ch in text)
		{
			if (char.IsWhiteSpace(ch))
			{
				continue;
			}
			if (!SeparatorChars.Contains(ch))
			{
				return false;
			}
			count++;
		}
		return count >= 3;
	}

	/// <summary>
	/// 去掉文本里的广告内容（广告规则来自本地词表，没有词表时什么也不做）。
	/// </summary>
	/// <param name="text">要处理的文本。</param>
	/// <param name="lexicon">本地词表里配置的广告规则，可以为 <c>null</c>。</param>
	public static string RemoveAds(string text, NovelLexicon? lexicon = null)
	{
		if (string.IsNullOrEmpty(text) || lexicon == null)
		{
			return text;
		}
		foreach (Regex rule in lexicon.AdRules)
		{
			text = rule.Replace(text, "");
		}
		return text;
	}

	/// <summary>
	/// 把中文后面的半角标点改成全角，并把半角省略号改成中文省略号。
	/// </summary>
	/// <remarks>
	/// 连着几个半角标点时，前一个换成全角之后，后一个的「前一个字符」才变成全角，所以一次只转得掉第一个
	/// （<c>啊??</c> → <c>啊？?</c>）。这里反复跑到稳定，保证同一个输入永远得到同一个结果。
	/// </remarks>
	public static string FixPunctuation(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return "";
		}
		for (int i = 0; i < MaxPunctuationPasses; i++)
		{
			string before = text;
			foreach (var (regex, value) in HalfWidthPunctuations)
			{
				text = regex.Replace(text, value);
			}
			text = HalfWidthEllipsis.Replace(text, "……");
			text = HalfWidthPeriod.Replace(text, "。");
			if (text == before)
			{
				break;
			}
		}
		return text;
	}

	/// <summary>
	/// 去掉汉字、全角标点和引号之间的空白，并合并连续空白。
	/// </summary>
	public static string Compact(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return "";
		}
		text = CjkGap.Replace(text, "");
		return MultiSpace.Replace(text, " ");
	}

	/// <summary>
	/// 整理标题里的空白：把连续空白折叠成一个空格，保留字与字之间的单个空格。
	/// </summary>
	/// <remarks>
	/// 正文里的空格大多是站点混淆加的，所以要删；标题里的空格往往是作者有意写的
	/// （例如「第三章 附 示例标题是什么？」），需要保留。
	/// </remarks>
	public static string CompactTitle(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return "";
		}
		return AnySpace.Replace(text, " ").Trim();
	}

	/// <summary>
	/// 去掉书名号。
	/// </summary>
	public static string StripBookMarks(string text)
	{
		string value = text.Trim();
		if (value.Length >= 2 && (value[0] is '《' or '〈') && (value[^1] is '》' or '〉'))
		{
			return value[1..^1].Trim();
		}
		return value;
	}

	/// <summary>
	/// 找出文本里所有可能未还原的拉丁词（过滤掉忽略列表和不像拼音的缩写）。
	/// </summary>
	/// <param name="text">要扫描的文本。</param>
	/// <param name="lexicon">本地词表。</param>
	public static IEnumerable<string> EnumerateUnresolvedTokens(string text, NovelLexicon lexicon)
	{
		foreach (string token in NovelLexicon.EnumerateLatinTokens(text))
		{
			if (token.Length < 2 || lexicon.IsIgnored(token) || !NovelLexicon.LooksLikePinyin(token))
			{
				continue;
			}
			yield return token;
		}
	}

	/// <summary>
	/// 解码一个 HTML 实体。
	/// </summary>
	private static string DecodeEntity(Match match)
	{
		string name = match.Groups["name"].Value.ToLowerInvariant();
		switch (name)
		{
			case "amp": return "&";
			case "nbsp": return " ";
			case "lt": return "<";
			case "gt": return ">";
			case "quot": return "\"";
			case "apos": return "'";
			case "yen": return "¥";
		}
		try
		{
			int code = name.StartsWith("#x", StringComparison.Ordinal)
				? Convert.ToInt32(name[2..], 16)
				: int.Parse(name[1..]);
			return char.ConvertFromUtf32(code);
		}
		catch (Exception)
		{
			// 非法的数字实体，原样保留。
			return match.Value;
		}
	}
}
