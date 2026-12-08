#!/usr/bin/env -S dotnet --
/**
 * 拆分合订 epub：一个 epub 里装了好几本书（例如各卷合订的轻小说），
 * 按 epub 自己的目录把每一卷拆成独立的 epub，格式和样式与 pack-epub 完全一致。
 *
 * 卷的边界直接取自标准 epub 的目录：
 *   - 顶层（`navMap` 的第一层）目录项就是一卷，卷名用它的标题；
 *   - 卷下面的条目是章节，每个条目一页；
 *   - 只有标题、没有正文的页面（分卷页）不单独成页，只用来分组；
 *   - 没有可用目录时退回按 `spine` 顺序整本处理。
 * 因此对 novel-downloader 这类工具产出的合订 epub、以及普通单本 epub 都能用。
 */
#:include utils/epub/importer.cs
#:package Magick.NET-Q8-x64
#:package Spectre.Console
#:package Spectre.Console.Cli
// 发布成单文件 exe，配置与 pack-epub 一致。
#:property PublishAot=false
#:property PublishSingleFile=true
#:property SelfContained=false
#:property RuntimeIdentifier=$(NETCoreSdkRuntimeIdentifier)
#:property IncludeNativeLibrariesForSelfExtract=true
#:property DebugType=embedded
#nullable enable

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading;
using Spectre.Console;
using Spectre.Console.Cli;

var app = new CommandApp<SplitCommand>();
return await app.RunAsync(args);

/// <summary>
/// 拆分命令。
/// </summary>
sealed class SplitCommand : AsyncCommand<SplitCommand.Settings>
{
	/// <summary>
	/// 命令的设置。
	/// </summary>
	public sealed class Settings : CommandSettings
	{
		[Description("要拆分的 epub 文件路径。")]
		[CommandArgument(0, "<path>")]
		public string Path { get; init; } = "";

		[Description("输出目录，默认为 epub 所在的目录。")]
		[CommandOption("-o|--output ")]
		public string? Output { get; init; }

		[Description("覆盖 epub 里的作者。")]
		[CommandOption("--author ")]
		public string? Author { get; init; }

		[Description("把哪些段落当作简介标题，逗号分隔，默认为「简介,内容简介」。")]
		[CommandOption("--summary-heading ")]
		public string? SummaryHeading { get; init; }

		[Description("静默模式，只打印生成的文件路径。")]
		[CommandOption("-s|--silent ")]
		public bool Silent { get; init; }

		[Description("即使顶层目录项都没有子项，也把每个顶层目录项当作一本书。")]
		[CommandOption("--force-split ")]
		public bool ForceSplit { get; init; }
	}

	/// <summary>
	/// 简介最多往后取几段。
	/// </summary>
	private const int MaxSummaryParagraphs = 10;

	/// <summary>
	/// 执行命令。
	/// </summary>
	protected override Task<int> ExecuteAsync([NotNull] CommandContext context, [NotNull] Settings settings, CancellationToken cancellationToken)
	{
		string path = Path.GetFullPath(settings.Path);
		if (!File.Exists(path))
		{
			AnsiConsole.MarkupLine($"[red]找不到 {path.EscapeMarkup()}[/]");
			return Task.FromResult(1);
		}
		string outputDir = settings.Output == null ? Path.GetDirectoryName(path)! : Path.GetFullPath(settings.Output);
		Directory.CreateDirectory(outputDir);

		using EPubReader reader = EPubReader.Open(path);
		using EPubImageStore images = new(reader);
		string author = string.IsNullOrWhiteSpace(settings.Author) ? reader.Author : settings.Author;
		string[] summaryHeadings = (settings.SummaryHeading ?? "简介,内容简介")
			.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

		List<Volume> volumes = DetectVolumes(reader, settings.ForceSplit);
		if (volumes.Count == 0)
		{
			AnsiConsole.MarkupLine($"[red]{Path.GetFileName(path).EscapeMarkup()} 里没有找到可以拆分的页面[/]");
			return Task.FromResult(1);
		}
		if (volumes.Count == 1)
		{
			AnsiConsole.MarkupLine($"[yellow]{Path.GetFileName(path).EscapeMarkup()} 只有一本，按单本重新打包[/]");
		}
		AnsiConsole.MarkupLine($"正在拆分 [green]{path.EscapeMarkup()}[/]：[green]{volumes.Count}[/] 本");

		// 单本 epub 的封面优先用元数据里指定的那张。
		string? coverOverride = volumes.Count == 1 ? reader.CoverHref : null;
		foreach (Volume volume in volumes)
		{
			cancellationToken.ThrowIfCancellationRequested();
			PackVolume(reader, images, volume, author, summaryHeadings, outputDir, settings.Silent, coverOverride);
		}
		return Task.FromResult(0);
	}

	/// <summary>
	/// 把一卷打包成 epub。
	/// </summary>
	private static void PackVolume(EPubReader reader, EPubImageStore images, Volume volume, string author,
		string[] summaryHeadings, string outputDir, bool silent, string? coverOverride)
	{
		string title = volume.Title.Length == 0 ? reader.Title : volume.Title;
		string epubPath = Path.Combine(outputDir, GetEpubFileName(title, author));
		// 卷首章里的第一张图通常就是这一卷的封面。
		string? coverHref = coverOverride ?? volume.Chapters.SelectMany(chapter => chapter.Page.Images).FirstOrDefault()
			?? reader.CoverHref;
		string? coverPath = coverHref == null ? null : images.Get(coverHref);
		List<string> summary = ExtractSummary(volume.Chapters[0].Page, summaryHeadings);

		EPubExporter exporter = new(epubPath, title, author);
		exporter.AddTitlePage(coverPath, summary);
		EPubPageBuilder builder = new(reader, images);
		for (int i = 0; i < volume.Chapters.Count; i++)
		{
			Chapter chapter = volume.Chapters[i];
			string id = (i + 1).ToString("D2", CultureInfo.InvariantCulture);
			var document = builder.Build(chapter.Page, chapter.Title);
			exporter.AddPage(id, chapter.Title, chapter.Title, document, null);
		}
		exporter.Finish();

		if (silent)
		{
			AnsiConsole.WriteLine(epubPath);
		}
		else
		{
			int imageCount = volume.Chapters.Sum(chapter => chapter.Page.Images.Count());
			string warning = builder.MissingImages > 0 ? $"，[yellow]缺少 {builder.MissingImages} 张图[/]" : "";
			AnsiConsole.MarkupLine($"  已生成 [green]{epubPath.EscapeMarkup()}[/]"
				+ $"（{volume.Chapters.Count} 章，{imageCount} 图{warning}）");
		}
	}

	/// <summary>
	/// 按目录把 epub 拆成多卷。
	/// </summary>
	/// <remarks>
	/// 顶层目录项带子项时，认为是「卷 + 章」的结构，每个顶层项是一本书；
	/// 顶层目录项都没有子项时，整个 epub 是一本书，顶层项就是章节。
	/// </remarks>
	private static List<Volume> DetectVolumes(EPubReader reader, bool forceSplit)
	{
		IReadOnlyList<EPubNavEntry> navigation = reader.Navigation;
		int grouped = navigation.Count(entry => entry.Children.Count > 0);
		bool split = forceSplit ? navigation.Count > 0 : navigation.Count >= 2 && grouped >= 2;
		if (split)
		{
			List<Volume> volumes = [];
			foreach (EPubNavEntry entry in navigation)
			{
				if (entry.Children.Count == 0)
				{
					// 合订本里的封面、目录页之类的散页，不属于任何一卷。
					AnsiConsole.MarkupLine($"  [yellow]跳过没有子目录的条目：{entry.Title.EscapeMarkup()}[/]");
					continue;
				}
				Volume volume = new() { Title = entry.Title.Trim() };
				CollectChapters(reader, entry, volume, new HashSet<string>(StringComparer.OrdinalIgnoreCase), true);
				if (volume.Chapters.Count > 0)
				{
					volumes.Add(volume);
				}
			}
			if (volumes.Count > 0)
			{
				return volumes;
			}
		}
		// 单本：整本作为一卷，章节按目录（没有目录时按书脊）展开。
		Volume single = new() { Title = reader.Title };
		HashSet<string> pages = new(StringComparer.OrdinalIgnoreCase);
		// 书脊最前面、标题就是书名的页面是书名页（pack-epub 的 title.xhtml），不重复成章。
		string? titlePageHref = FindTitlePage(reader);
		if (navigation.Count > 0)
		{
			foreach (EPubNavEntry entry in navigation)
			{
				CollectChapters(reader, entry, single, pages, false, titlePageHref);
			}
		}
		else
		{
			foreach (string href in reader.Spine)
			{
				if (!pages.Add(href))
				{
					continue;
				}
				EPubPage page = reader.ReadPage(href);
				single.Chapters.Add(new Chapter
				{
					Title = page.Title ?? Path.GetFileNameWithoutExtension(href),
					Page = page,
				});
			}
		}
		return single.Chapters.Count > 0 ? [single] : [];
	}

	/// <summary>
	/// 递归收集目录条目对应的章节。
	/// </summary>
	private static void CollectChapters(EPubReader reader, EPubNavEntry entry, Volume volume, HashSet<string> pages, bool isRoot, string? skipHref = null)
	{
		bool added = false;
		if (!isRoot && entry.Href != null && !pages.Contains(entry.Href)
			&& !string.Equals(entry.Href, skipHref, StringComparison.OrdinalIgnoreCase))
		{
			EPubPage page = reader.ReadPage(entry.Href);
			// 只有标题、没有正文的页面是分卷/分部页，只用来分组，不单独成页。
			bool hasContent = page.Blocks.Any(block => block.Kind != EPubBlockKind.BlankLine);
			if (!(entry.Children.Count > 0 && !hasContent))
			{
				pages.Add(entry.Href);
				volume.Chapters.Add(new Chapter { Title = entry.Title.Trim(), Page = page });
				added = true;
			}
		}
		foreach (EPubNavEntry child in entry.Children)
		{
			CollectChapters(reader, child, volume, pages, false, skipHref);
		}
		// 顶层条目没有子项时，它自己就是这一卷的正文。
		if (isRoot && !added && volume.Chapters.Count == 0 && entry.Href != null)
		{
			EPubPage page = reader.ReadPage(entry.Href);
			volume.Chapters.Add(new Chapter { Title = entry.Title.Trim(), Page = page });
		}
	}

	/// <summary>
	/// 找出书名页（书脊最前面、标题就是书名的页面），没有时返回 <c>null</c>。
	/// </summary>
	private static string? FindTitlePage(EPubReader reader)
	{
		if (reader.Spine.Count == 0 || reader.Title.Length == 0)
		{
			return null;
		}
		string first = reader.Spine[0];
		EPubPage page = reader.ReadPage(first);
		if (page.Title != null && page.Title.Trim() == reader.Title.Trim())
		{
			return first;
		}
		return null;
	}

	/// <summary>
	/// 从卷首章里取出简介，并从正文里删掉这段。
	/// </summary>
	private static List<string> ExtractSummary(EPubPage page, string[] headings)
	{
		List<string> summary = [];
		int start = -1;
		int scan = Math.Min(page.Blocks.Count, 40);
		for (int i = 0; i < scan; i++)
		{
			if (headings.Any(heading => page.Blocks[i].IsText(heading)))
			{
				start = i;
				break;
			}
		}
		if (start < 0)
		{
			return summary;
		}
		int end = start + 1;
		while (end < page.Blocks.Count && page.Blocks[end].Kind == EPubBlockKind.Paragraph
			&& summary.Count < MaxSummaryParagraphs)
		{
			string text = page.Blocks[end].Text.Trim();
			if (text.Length == 0)
			{
				break;
			}
			summary.Add(text);
			end++;
		}
		if (summary.Count > 0)
		{
			page.Blocks.RemoveRange(start, end - start);
		}
		return summary;
	}

	/// <summary>
	/// 返回 epub 的文件名，规则与 pack-epub 的 [{author}] {title}.epub 一致。
	/// </summary>
	private static string GetEpubFileName(string title, string author)
	{
		string name = string.IsNullOrWhiteSpace(author) ? title + ".epub" : $"[{author}] {title}.epub";
		foreach (char ch in Path.GetInvalidFileNameChars())
		{
			name = name.Replace(ch, '_');
		}
		return name;
	}

	/// <summary>
	/// 一卷书。
	/// </summary>
	private sealed class Volume
	{
		/// <summary>
		/// 卷名。
		/// </summary>
		public string Title { get; init; } = "";
		/// <summary>
		/// 章节列表。
		/// </summary>
		public List<Chapter> Chapters { get; } = [];
	}

	/// <summary>
	/// 一章。
	/// </summary>
	private sealed class Chapter
	{
		/// <summary>
		/// 章节标题。
		/// </summary>
		public string Title { get; init; } = "";
		/// <summary>
		/// 章节对应的页面。
		/// </summary>
		public required EPubPage Page { get; init; }
	}
}
