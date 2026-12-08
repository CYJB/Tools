#!/usr/bin/env -S dotnet --

/**
 * 把 txt 小说按 pack-epub 的规则整理成统一格式，原地改写文件（原文件备份为 .bak）。
 */
// 这里只 include 直接依赖的模块，它们各自会 include 自己的依赖。
#:include utils/file.cs
#:include utils/novel/chapters.cs
#:include utils/novel/reader.cs
#:package Spectre.Console
#:package Spectre.Console.Cli
// 基于文件的应用默认按 AOT 发布配置构建，会关掉「基于反射的 JSON 序列化」；
// utils/config-holder.cs 用 JsonSerializer 读写配置，所以关掉 AOT。
#:property PublishAot=false
// 发布成单文件 exe：`dotnet publish novel-format.cs` 只产出一个 novel-format.exe。
#:property PublishSingleFile=true
#:property SelfContained=false
#:property RuntimeIdentifier=$(NETCoreSdkRuntimeIdentifier)
#:property DebugType=embedded
#nullable enable

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;
using Spectre.Console;
using Spectre.Console.Cli;

// 输出被重定向时（例如测试）默认按系统代码页写控制台，中文会变成 GBK，这里显式改成 UTF-8；
// 交互式终端保持系统代码页。
if (Console.IsOutputRedirected)
{
	Console.OutputEncoding = new UTF8Encoding(false);
}

var app = new CommandApp<FormatCommand>();
return app.Run(args);

/// <summary>
/// 格式化命令。
/// </summary>
sealed class FormatCommand : Command<FormatCommand.Settings>
{
	/// <summary>
	/// 命令的设置。
	/// </summary>
	public sealed class Settings : CommandSettings
	{
		[Description("要格式化的 txt 文件路径。")]
		[CommandArgument(0, "<path>")]
		public string Path { get; init; } = "";

		[Description("只把结果打印到标准输出，不改写文件。")]
		[CommandOption("--dry-run")]
		[DefaultValue(false)]
		public bool DryRun { get; init; }

		[Description("静默运行，只输出错误。")]
		[CommandOption("-s|--silent")]
		[DefaultValue(false)]
		public bool Silent { get; init; }

		[Description("强制小说文本的编码，例如 utf-8、gb18030、big5。")]
		[CommandOption("--encoding")]
		public string? Encoding { get; init; }

		[Description("本地词表路径，默认为脚本目录下的 lexicon.json，和 pack-epub 共用。")]
		[CommandOption("--lexicon")]
		public string? Lexicon { get; init; }
	}

	/// <summary>
	/// 输出里分隔线的写法。
	/// </summary>
	private static readonly string SeparatorLine = new('—', 20);

	/// <summary>
	/// <c>&lt;img&gt;</c> 标签。
	/// </summary>
	private static readonly Regex ImageTag = new(@"<img\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
	/// <summary>
	/// 标签里的 <c>src</c> 属性。
	/// </summary>
	private static readonly Regex ImageSrc = new(
		@"\bsrc\s*=\s*(?:""(?<value>[^""]*)""|'(?<value>[^']*)'|(?<value>[^\s>]+))",
		RegexOptions.IgnoreCase | RegexOptions.Compiled);
	/// <summary>
	/// 标签里的 <c>alt</c> 属性。
	/// </summary>
	private static readonly Regex ImageAlt = new(
		@"\balt\s*=\s*(?:""(?<value>[^""]*)""|'(?<value>[^']*)'|(?<value>[^\s>]+))",
		RegexOptions.IgnoreCase | RegexOptions.Compiled);

	/// <summary>
	/// 执行命令。
	/// </summary>
	protected override int Execute([NotNull] CommandContext context, [NotNull] Settings settings, CancellationToken cancellationToken)
	{
		string path = System.IO.Path.GetFullPath(settings.Path);
		if (!File.Exists(path))
		{
			AnsiConsole.MarkupLine($"  [red]文件不存在：{path.EscapeMarkup()}[/]");
			return 1;
		}
		NovelTextFile file;
		try
		{
			file = NovelReader.Read(path, settings.Encoding);
		}
		catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
		{
			AnsiConsole.MarkupLine($"  [red]读取失败：{ex.Message.EscapeMarkup()}[/]");
			return 1;
		}

		string lexiconPath = settings.Lexicon ?? System.IO.Path.Combine(FileUtils.GetScriptFolder(), "lexicon.json");
		NovelLexicon lexicon = NovelLexicon.Load(lexiconPath);
		if (!settings.Silent)
		{
			foreach (string warning in lexicon.Warnings)
			{
				AnsiConsole.MarkupLine($"  [yellow]{warning.EscapeMarkup()}[/]");
			}
		}

		// 行内标记（HTML 标签、markdown 链接/图片）在 NovelText.Clean 里会被保护起来，
		// 这里只需要把 <img> 统一改写成 markdown 的图片语法。
		(string? fileTitle, string? fileAuthor) = NovelBookInfo.Detect(path);
		(fileTitle, fileAuthor) = NovelBookInfo.Refine(FirstNonEmptyLine(file.Lines), fileTitle, fileAuthor);
		NovelBook book = NovelParser.Parse(file.Lines, new NovelParseOptions
		{
			Title = fileTitle,
			Author = fileAuthor,
			Lexicon = lexicon,
		});
		if (book.Chapters.Count == 0)
		{
			AnsiConsole.MarkupLine("  [red]没有解析出正文，未改写文件[/]");
			return 1;
		}

		string title = book.Title ?? fileTitle ?? System.IO.Path.GetFileNameWithoutExtension(path);
		string text = FormatBook(book, title);
		if (settings.DryRun)
		{
			Console.Out.Write(text);
			return 0;
		}

		string backupPath = path + ".bak";
		try
		{
			File.Copy(path, backupPath, true);
			File.WriteAllText(path, text, new UTF8Encoding(false));
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			AnsiConsole.MarkupLine($"  [red]写入失败：{ex.Message.EscapeMarkup()}[/]");
			return 1;
		}

		if (!settings.Silent)
		{
			AnsiConsole.MarkupLine($"  [green]{System.IO.Path.GetFileName(path).EscapeMarkup()}[/]：{book.Chapters.Count} 章，{book.ParagraphCount} 段"
				+ (book.CleanedLines > 0 ? $"，清理 {book.CleanedLines} 行" : ""));
			if (!file.Certain)
			{
				AnsiConsole.MarkupLine($"  [yellow]不是 UTF-8，按 {file.EncodingName} 读取；结果一律写成 UTF-8，编码不对时用 --encoding 指定[/]");
			}
			foreach (string warning in book.Warnings)
			{
				AnsiConsole.MarkupLine($"  [yellow]{warning.EscapeMarkup()}[/]");
			}
			AnsiConsole.MarkupLine($"  原文件备份为 [green]{System.IO.Path.GetFileName(backupPath).EscapeMarkup()}[/]");
		}
		return 0;
	}

	/// <summary>
	/// 按统一格式写出整本书。
	/// </summary>
	/// <param name="book">解析结果。</param>
	/// <param name="title">书名。</param>
	private static string FormatBook(NovelBook book, string title)
	{
		StringBuilder text = new();
		WriteBlock(text, ToMarkdown(title));
		if (!string.IsNullOrWhiteSpace(book.Author))
		{
			WriteBlock(text, "作者：" + ToMarkdown(book.Author).Trim());
		}
		foreach (string summary in book.Summary)
		{
			string value = ToMarkdown(summary);
			if (value.Length > 0)
			{
				WriteBlock(text, "简介：" + value);
			}
		}

		foreach (NovelChapter chapter in book.Chapters)
		{
			if (IsEmptyImplicitChapter(chapter))
			{
				// 书最前面只有一条装饰性横线的「正文」页，没有意义，跳过。
				continue;
			}
			if (!chapter.IsImplicit)
			{
				// 标题里带上完整的卷名（「卷一 第一章 XXX」），重新解析时还能拆回卷 + 章。
				WriteBlock(text, ToMarkdown(chapter.FullTitle));
			}
			string content = FormatContent(chapter);
			if (content.Length > 0)
			{
				WriteBlock(text, content);
			}
		}
		return text.ToString();
	}

	/// <summary>
	/// 判断是否是只有分隔线/空行、没有正文的隐式章节。
	/// </summary>
	private static bool IsEmptyImplicitChapter(NovelChapter chapter)
	{
		if (!chapter.IsImplicit)
		{
			return false;
		}
		foreach (string paragraph in chapter.Paragraphs)
		{
			if (paragraph != NovelText.SeparatorMark && paragraph != NovelText.BlankMark)
			{
				return false;
			}
		}
		return true;
	}

	/// <summary>
	/// 写一个块：块之间空一行，块内部的行（例如正文段落）不空行。
	/// </summary>
	private static void WriteBlock(StringBuilder text, string block)
	{
		if (block.Length == 0)
		{
			return;
		}
		if (text.Length > 0)
		{
			text.Append('\n');
		}
		text.Append(block).Append('\n');
	}

	/// <summary>
	/// 写出一个章节的正文：每段前面两个全角空格。
	/// </summary>
	private static string FormatContent(NovelChapter chapter)
	{
		StringBuilder text = new();
		foreach (string paragraph in chapter.Paragraphs)
		{
			if (paragraph == NovelText.SeparatorMark)
			{
				// 分隔线顶格写，重新解析时还会被认成分隔线。
				text.Append(SeparatorLine).Append('\n');
			}
			else if (paragraph == NovelText.BlankMark)
			{
				// 真空行写成一个空行：只要不是每两段之间都有空行，重新解析时就会被认成真空行。
				text.Append('\n');
			}
			else
			{
				text.Append("　　").Append(ToMarkdown(paragraph)).Append('\n');
			}
		}
		return text.ToString().TrimEnd('\n');
	}

	/// <summary>
	/// 返回第一个非空行。
	/// </summary>
	private static string? FirstNonEmptyLine(IEnumerable<string> lines)
	{
		foreach (string line in lines)
		{
			string text = line.Trim();
			if (text.Length > 0)
			{
				return text;
			}
		}
		return null;
	}

	/// <summary>
	/// 把 <c>&lt;img&gt;</c> 标签改写成 markdown 的图片语法 <c>![alt](src)</c>。
	/// </summary>
	/// <remarks>
	/// 图片统一用 markdown 表示（读进来时 <c>&lt;img&gt;</c> 和 <c>![](...)</c> 两种写法都认），
	/// 只保留 <c>src</c> 和 <c>alt</c>，其它属性（宽度、样式等）丢掉。
	/// </remarks>
	private static string ToMarkdown(string text)
	{
		if (!text.Contains("<img", StringComparison.OrdinalIgnoreCase))
		{
			return text;
		}
		return ImageTag.Replace(text, match =>
		{
			Match src = ImageSrc.Match(match.Value);
			if (!src.Success)
			{
				return match.Value;
			}
			Match alt = ImageAlt.Match(match.Value);
			string label = alt.Success ? alt.Groups["value"].Value : "";
			return $"![{label}]({src.Groups["value"].Value})";
		});
	}
}
