#!/usr/bin/env -S dotnet --
#:include ../config-holder.cs
#nullable enable

using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

/// <summary>
/// 小说文本的本地词表：混淆文本还原、整词替换、忽略列表和广告规则。
/// </summary>
/// <remarks>
/// <para>词表里可能包含不适合提交到仓库的内容（例如敏感词的反混淆映射），所以默认放在仓库根目录的
/// <c>lexicon.json</c> 里（已被 <c>.gitignore</c> 忽略），由使用者本地维护。</para>
/// <para>词表不存在时仍然会做结构性的规范化（全半角、HTML 实体、分隔线、标点），只是不会去广告、也不会还原具体的混淆词。</para>
/// <para>规则按数组顺序执行，每条规则都是「不区分大小写的 .NET 正则 → 替换文本」，替换文本支持 <c>$1</c> 这类分组引用。
/// 每条规则会反复应用，直到文本不再发生变化（处理嵌套混淆），不需要额外配置次数。</para>
/// <para>整词替换表（<c>words</c>）在规则之前按顺序执行一次，key 可以是任意字符串（拼音、汉字、符号混排都行），没有长度限制、
/// 不区分大小写；key 首尾是拉丁字母时，还要求它们不和其它拉丁字母紧挨——<c>yijing</c> 不会命中 <c>yijingshu</c>。
/// 整词映射比正则更具体，所以先执行，避免被 <c>(赤)(luo|luǒ)</c> 这种规则抢走前半个词。</para>
/// </remarks>
public sealed class NovelLexicon
{
	/// <summary>
	/// 单条规则最多应用的次数。正常规则一两次就会稳定，这里只是防止「替换结果又匹配自己」
	/// 的规则无限增长（例如把 <c>A</c> 换成 <c>AA</c>，次数太多会耗尽内存）。
	/// </summary>
	private const int MaxIterations = 10;

	/// <summary>
	/// 拉丁字母（含拼音里的带声调字母），不含 <c>×</c>／<c>÷</c>。
	/// </summary>
	private const string LatinLetterClass = "[A-Za-z\u00C0-\u00D6\u00D8-\u00F6\u00F8-\u024F]";

	/// <summary>
	/// 拉丁文本（含拼音声调字母）的正则表达式。
	/// </summary>
	private static readonly Regex LatinTokenRegex = new(LatinLetterClass + "{2,}", RegexOptions.Compiled);

	/// <summary>
	/// 拼音里可能出现的元音（含带声调的写法）。
	/// </summary>
	private const string Vowels = "aeiouüāáǎàēéěèīíǐìōóǒòūúǔùǖǘǚǜ";

	/// <summary>
	/// 默认忽略的拉丁词，避免交互式还原时被这些常见英文缩写打断。
	/// </summary>
	private static readonly string[] DefaultIgnoredTokens =
	[
		"AI", "APP", "BGM", "BOSS", "BROTHER", "CG", "COS", "COSPLAY", "CPU", "CTRL",
		"DLC", "DNA", "ED", "EPUB", "EXP", "FLAG", "GDP", "GIF", "HP", "ISBN", "JPEG", "JPG",
		"LEVEL", "LOL", "MAX", "MIN", "MM", "MP", "NPC", "OK", "OP", "PC", "PDF", "PK", "PNG",
		"PS", "QQ", "RBQ", "RNA", "RX", "TM", "TV", "TXT", "URL", "USB", "VIP", "VS", "WIFI",
	];

	/// <summary>
	/// 配置的持有者，词表文件为空时为 <c>null</c>（不落盘）。
	/// </summary>
	private readonly ConfigHolder<NovelLexiconConfig>? holder;
	/// <summary>
	/// 按顺序执行的还原规则。
	/// </summary>
	private readonly List<Rule> rules = [];
	/// <summary>
	/// 额外的广告规则（词表里配置的）。
	/// </summary>
	private readonly List<Regex> adRules = [];
	/// <summary>
	/// 疑似广告规则：不清洗，只用来找出需要人工确认的行。
	/// </summary>
	private readonly List<Regex> suspectRules = [];
	/// <summary>
	/// 整词替换表，按插入顺序执行（key 不区分大小写）。
	/// </summary>
	private readonly Dictionary<string, WordRule> words = new(StringComparer.OrdinalIgnoreCase);
	/// <summary>
	/// 忽略的拉丁词。
	/// </summary>
	private readonly HashSet<string> ignore = new(StringComparer.OrdinalIgnoreCase);
	/// <summary>
	/// 是否有尚未保存的修改。
	/// </summary>
	private bool dirty;

	/// <summary>
	/// 创建一个空词表。
	/// </summary>
	public NovelLexicon() : this(null)
	{
	}

	/// <summary>
	/// 创建一个空词表，并在保存时写入指定的配置文件。
	/// </summary>
	private NovelLexicon(ConfigHolder<NovelLexiconConfig>? holder)
	{
		this.holder = holder;
		foreach (string token in DefaultIgnoredTokens)
		{
			ignore.Add(token);
		}
		if (holder != null)
		{
			LoadConfig(holder.Config);
		}
	}

	/// <summary>
	/// 词表加载过程中的警告（例如无效的正则）。
	/// </summary>
	public List<string> Warnings { get; } = [];

	/// <summary>
	/// 词表里配置的广告规则（清洗时把命中的内容删掉）。
	/// </summary>
	public IReadOnlyList<Regex> AdRules => adRules;

	/// <summary>
	/// 词表里配置的疑似广告规则（不清洗，只用来提示人工确认）。
	/// </summary>
	public IReadOnlyList<Regex> SuspectRules => suspectRules;

	/// <summary>
	/// 判断一行是否疑似广告（规则放宽，可能有误判，需要人工确认）。
	/// </summary>
	/// <param name="text">要判断的文本。</param>
	public bool IsSuspect(string text)
	{
		foreach (Regex rule in suspectRules)
		{
			if (rule.IsMatch(text))
			{
				return true;
			}
		}
		return false;
	}

	/// <summary>
	/// 词表是否包含任何还原规则。
	/// </summary>
	public bool HasRules => rules.Count > 0 || words.Count > 0;

	/// <summary>
	/// 加载指定路径的词表；路径为空或文件不存在时返回空词表。
	/// </summary>
	/// <param name="path">词表文件路径。</param>
	public static NovelLexicon Load(string? path)
	{
		if (string.IsNullOrEmpty(path))
		{
			return new NovelLexicon();
		}
		try
		{
			return new NovelLexicon(new ConfigHolder<NovelLexiconConfig>(path));
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
		{
			// 词表坏了不影响打包，只是还原不了混淆词。
			NovelLexicon lexicon = new();
			lexicon.Warnings.Add($"词表 {path} 读取失败：{ex.Message}");
			return lexicon;
		}
	}

	/// <summary>
	/// 用指定的配置创建词表（不落盘，主要给测试用）。
	/// </summary>
	public static NovelLexicon FromConfig(NovelLexiconConfig config)
	{
		NovelLexicon lexicon = new();
		lexicon.LoadConfig(config);
		return lexicon;
	}

	/// <summary>
	/// 还原指定文本里的混淆内容。
	/// </summary>
	/// <param name="text">要还原的文本。</param>
	public string Apply(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return text;
		}
		foreach (WordRule word in words.Values)
		{
			// 整词映射比正则更具体，先执行：否则 (赤)(luo|luǒ) 这类规则会先把 赤luǒluǒ 吃成 赤裸luǒ。
			// 按 key 的插入顺序依次替换，前一条的结果会被后一条继续匹配（串行执行）。
			text = word.Regex.Replace(text, word.Replacement);
		}
		foreach (Rule rule in rules)
		{
			// 一条规则可能产生新的可匹配内容（嵌套混淆），一直应用到不再变化为止。
			for (int i = 0; i < MaxIterations; i++)
			{
				string replaced = rule.Regex.Replace(text, rule.Replacement);
				if (replaced == text)
				{
					break;
				}
				text = replaced;
			}
		}
		return text;
	}

	/// <summary>
	/// 记录一条还原映射（整词替换，不区分大小写）。
	/// </summary>
	/// <param name="token">被混淆的文本。</param>
	/// <param name="value">还原后的文本。</param>
	/// <returns>是否记录成功。</returns>
	public bool Learn(string token, string value)
	{
		if (token.Length == 0 || value.Length == 0)
		{
			return false;
		}
		words[token] = CreateWordRule(token, value);
		if (holder != null)
		{
			holder.Config.Words ??= [];
			holder.Config.Words[token] = value;
		}
		dirty = true;
		return true;
	}

	/// <summary>
	/// 把指定的拉丁词加入忽略列表。
	/// </summary>
	public void AddIgnored(string token)
	{
		if (token.Length == 0 || !ignore.Add(token))
		{
			return;
		}
		if (holder != null)
		{
			holder.Config.Ignore ??= [];
			if (!holder.Config.Ignore.Contains(token, StringComparer.OrdinalIgnoreCase))
			{
				holder.Config.Ignore.Add(token);
			}
		}
		dirty = true;
	}

	/// <summary>
	/// 指定的拉丁词是否在忽略列表里。
	/// </summary>
	public bool IsIgnored(string token)
	{
		return ignore.Contains(token);
	}

	/// <summary>
	/// 把词表的修改写回配置文件（没有修改或没有配置文件时什么也不做）。
	/// </summary>
	public void Save()
	{
		if (!dirty || holder == null)
		{
			return;
		}
		holder.Save();
		dirty = false;
	}

	/// <summary>
	/// 按 key 生成一条整词替换规则：key 首尾的拉丁字母不能和别的拉丁字母紧挨。
	/// </summary>
	/// <param name="key">被替换的文本。</param>
	/// <param name="value">替换后的文本。</param>
	private static WordRule CreateWordRule(string key, string value)
	{
		string pattern = Regex.Escape(key);
		if (IsLatinLetter(key[0]))
		{
			pattern = $"(?<!{LatinLetterClass}){pattern}";
		}
		if (IsLatinLetter(key[^1]))
		{
			pattern += $"(?!{LatinLetterClass})";
		}
		// 替换文本里的 $ 是正则的组引用语法，词表的值要按字面量处理。
		return new WordRule(
			new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled),
			value.Replace("$", "$$"));
	}

	/// <summary>
	/// 判断指定的字符是否算拉丁字母（不含 <c>×</c>／<c>÷</c>）。
	/// </summary>
	private static bool IsLatinLetter(char ch)
	{
		return char.IsAsciiLetter(ch) || (ch >= '\u00C0' && ch <= '\u024F' && ch != '\u00D7' && ch != '\u00F7');
	}

	/// <summary>
	/// 判断指定的拉丁词是否像拼音（至少含一个元音），不像的大多是缩写。
	/// </summary>
	public static bool LooksLikePinyin(string token)
	{
		foreach (char ch in token)
		{
			if (Vowels.Contains(char.ToLowerInvariant(ch)))
			{
				return true;
			}
		}
		return false;
	}

	/// <summary>
	/// 找出文本里所有的拉丁词。
	/// </summary>
	public static IEnumerable<string> EnumerateLatinTokens(string text)
	{
		foreach (Match match in LatinTokenRegex.Matches(text))
		{
			yield return match.Value;
		}
	}

	/// <summary>
	/// 加载配置里的规则。
	/// </summary>
	private void LoadConfig(NovelLexiconConfig config)
	{
		foreach (NovelLexiconRule rule in config.Rules ?? [])
		{
			if (string.IsNullOrWhiteSpace(rule.Pattern))
			{
				continue;
			}
			try
			{
				rules.Add(new Rule(
					new Regex(rule.Pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled),
					rule.Replacement ?? ""));
			}
			catch (ArgumentException ex)
			{
				Warnings.Add($"忽略无效的还原规则 {rule.Pattern}：{ex.Message}");
			}
		}
		if (config.Words != null)
		{
			foreach (var pair in config.Words)
			{
				if (!string.IsNullOrEmpty(pair.Key) && pair.Value != null)
				{
					words[pair.Key] = CreateWordRule(pair.Key, pair.Value);
				}
			}
		}
		foreach (string token in config.Ignore ?? [])
		{
			if (!string.IsNullOrEmpty(token))
			{
				ignore.Add(token);
			}
		}
		foreach (string pattern in config.Ads ?? [])
		{
			if (string.IsNullOrWhiteSpace(pattern))
			{
				continue;
			}
			try
			{
				adRules.Add(new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled));
			}
			catch (ArgumentException ex)
			{
				Warnings.Add($"忽略无效的广告规则 {pattern}：{ex.Message}");
			}
		}
		foreach (string pattern in config.Suspects ?? [])
		{
			if (string.IsNullOrWhiteSpace(pattern))
			{
				continue;
			}
			try
			{
				suspectRules.Add(new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled));
			}
			catch (ArgumentException ex)
			{
				Warnings.Add($"忽略无效的疑似广告规则 {pattern}：{ex.Message}");
			}
		}
	}

	/// <summary>
	/// 一条还原规则。
	/// </summary>
	private sealed class Rule(Regex regex, string replacement)
	{
		public Regex Regex { get; } = regex;
		public string Replacement { get; } = replacement;
	}

	/// <summary>
	/// 一条整词替换规则。
	/// </summary>
	private sealed class WordRule(Regex regex, string replacement)
	{
		public Regex Regex { get; } = regex;
		/// <summary>
		/// 已经按字面量转义过 <c>$</c> 的替换文本。
		/// </summary>
		public string Replacement { get; } = replacement;
	}
}

/// <summary>
/// 本地词表的配置。
/// </summary>
public sealed class NovelLexiconConfig
{
	/// <summary>
	/// 按顺序执行的还原规则。
	/// </summary>
	[JsonPropertyName("rules")]
	public List<NovelLexiconRule>? Rules { get; set; }

	/// <summary>
	/// 整词替换表：key 可以是任意字符串，首尾是拉丁字母时要求整词匹配。
	/// </summary>
	[JsonPropertyName("words")]
	public Dictionary<string, string>? Words { get; set; }

	/// <summary>
	/// 忽略的拉丁词。
	/// </summary>
	[JsonPropertyName("ignore")]
	public List<string>? Ignore { get; set; }

	/// <summary>
	/// 广告正则：清洗时把命中的内容删掉。
	/// </summary>
	[JsonPropertyName("ads")]
	public List<string>? Ads { get; set; }

	/// <summary>
	/// 疑似广告正则：不清洗，只用来列出需要人工确认的行。可以比 <see cref="Ads"/> 放宽。
	/// </summary>
	[JsonPropertyName("suspects")]
	public List<string>? Suspects { get; set; }
}

/// <summary>
/// 一条还原规则。
/// </summary>
public sealed class NovelLexiconRule
{
	/// <summary>
	/// 要匹配的正则表达式（不区分大小写）。
	/// </summary>
	[JsonPropertyName("pattern")]
	public string? Pattern { get; set; }

	/// <summary>
	/// 替换文本，支持 <c>$1</c> 这类分组引用。
	/// </summary>
	[JsonPropertyName("replacement")]
	public string? Replacement { get; set; }
}
