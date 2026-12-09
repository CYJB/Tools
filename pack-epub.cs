#!/usr/bin/env -S dotnet --

/**
 * 打包 epub，支持文本（小说）或只包含图片的目录（漫画）。
 */
// 这里只 include 直接依赖的模块，它们各自会 include 自己的依赖。
// NuGet 包同理：`Cyjb.Markdown` 由 utils/epub/exporter.cs 声明，重复声明会产生 NU1504 警告。
#:include utils/7z.cs
#:include utils/calibre.cs
#:include utils/compress.cs
#:include utils/epub/exporter.cs
#:include utils/novel/chapters.cs
#:include utils/novel/reader.cs
#:package Cyjb
#:package Spectre.Console
#:package Spectre.Console.Cli
// 基于文件的应用默认按 AOT 发布配置构建，会关掉「基于反射的 JSON 序列化」；
// utils/config-holder.cs 用 JsonSerializer 读写配置，所以关掉 AOT。
#:property PublishAot=false
// 发布成单文件 exe：`dotnet publish pack-epub.cs` 只产出一个 pack-epub.exe。
// 采用依赖框架（framework-dependent）的方式，运行时用本机安装的 .NET 10；
// Magick.NET 的原生库用 IncludeNativeLibrariesForSelfExtract 打进单文件，运行时自解压到临时目录。
// 注意：单文件压缩（EnableCompressionInSingleFile）只在自包含发布时可用。
#:property PublishSingleFile=true
#:property SelfContained=false
#:property RuntimeIdentifier=$(NETCoreSdkRuntimeIdentifier)
#:property IncludeNativeLibrariesForSelfExtract=true
#:property DebugType=embedded
#nullable enable

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using Spectre.Console;
using Spectre.Console.Cli;
using Cyjb;
using Cyjb.Markdown;
using Cyjb.Markdown.Syntax;
using Link = Cyjb.Markdown.Syntax.Link;
using Paragraph = Cyjb.Markdown.Syntax.Paragraph;

var app = new CommandApp<PackCommand>();
return await app.RunAsync(args);

/// <summary>
/// 打包命令。
/// </summary>
sealed class PackCommand : AsyncCommand<PackCommand.Settings>
{
	/// <summary>
	/// 命令的设置。
	/// </summary>
	public sealed class Settings : CommandSettings
	{
		[Description("要处理的文件目录，默认为当前目录。")]
		[CommandArgument(0, "[path]")]
		public string? Path { get; init; }

		[Description("静默打包，不做任何交互式优化（不询问作者、标题等）。")]
		[CommandOption("-s|--silent ")]
		[DefaultValue(false)]
		public bool Silent { get; init; }

		[Description("压缩漫画，减少 epub 尺寸；原图片会压缩为 7z。")]
		[CommandOption("-c|--compress ")]
		[DefaultValue(false)]
		public bool Compress { get; init; }

		[Description("生成缩略图导航页（只支持只包含图片的漫画），点击缩略图跳转到对应的页面。")]
		[CommandOption("-t|--thumbs ")]
		[DefaultValue(false)]
		public bool Thumbs { get; init; }

		[Description("将 epub 直接添加到指定 calibre 库，支持本地数据库路径，或内容服务器地址。")]
		[CommandOption("--calibre-library")]
		public string? CalibreLibrary { get; init; }

		[Description("自动添加到之前指定的 Calibre 数据库中。")]
		[CommandOption("-a|--auto-add ")]
		[DefaultValue(false)]
		public bool AutoAdd { get; init; }

		[Description("强制小说文本的编码，例如 utf-8、gb18030、big5。")]
		[CommandOption("--encoding")]
		public string? Encoding { get; init; }

		[Description("指定输出的 epub 路径，只在只处理一个文件时有效。")]
		[CommandOption("-o|--output")]
		public string? Output { get; init; }

		[Description("本地词表路径，默认为脚本目录下的 lexicon.json。")]
		[CommandOption("--lexicon")]
		public string? Lexicon { get; init; }
	}

	/// <summary>
	/// 触发图片压缩的阈值，10MiB。
	/// </summary>
	private const long CompressThreshold = 10 * 1024 * 1024;
	/// <summary>
	/// 书籍名的正则表达式 [{author}] {title}
	/// </summary>
	private static readonly Regex FileNameRegex = new(@"^\[(
		(?>
			[^\]\[]+
			| \[ (?<Depth>)
			| \] (?<-Depth>)
		)+
		(?(Depth)(?!))
	)\]([ \[].+)", RegexOptions.IgnorePatternWhitespace);
	/// <summary>
	/// 索引的正则表达式。
	/// </summary>
	private static readonly Regex IndexRegex = new(@"^[\d\d-_]+$");
	/// <summary>
	/// 配置。
	/// </summary>
	private static readonly ConfigHolder<Config> configHolder = new();

	/// <summary>
	/// 执行命令。
	/// </summary>
	protected override async Task<int> ExecuteAsync([NotNull] CommandContext context, [NotNull] Settings settings, CancellationToken cancellationToken)
	{
		var targetPath = settings.Path ?? Directory.GetCurrentDirectory();
		Calibre? calibre = null;
		if (settings.CalibreLibrary != null)
		{
			calibre = new Calibre(settings.CalibreLibrary);
			configHolder.Config.CalibreLibrary = settings.CalibreLibrary;
			configHolder.Save();
		}
		else if (settings.AutoAdd)
		{
			if (configHolder.Config.CalibreLibrary == null)
			{
				var library = AnsiConsole.Ask<string>("请输入 calibre 数据库的[green]本地路径或服务器地址[/]:");
				configHolder.Config.CalibreLibrary = library;
			}
			calibre = new Calibre(configHolder.Config.CalibreLibrary);
		}
		var silent = settings.Silent;
		var compress = settings.Compress;
		List<PackTask> tasks = [];
		DetectTasks(targetPath, tasks);
		if (tasks.Count == 0)
		{
			AnsiConsole.MarkupLine($"[red]无效的路径 {targetPath.EscapeMarkup()}[/]");
		}
		else if (settings.Output != null && tasks.Count != 1)
		{
			AnsiConsole.MarkupLine("[red]--output 只能在只处理一个文件时使用[/]");
			return 1;
		}
		else
		{
			// 只处理一个 txt 时允许交互式优化，批量处理时只使用确定性规则。
			// 输出被重定向（非交互式终端）时也不能询问，否则 Spectre 会直接报错。
			var canPrompt = AnsiConsole.Profile.Capabilities.Interactive;
			var interactive = !silent && tasks.Count == 1 && canPrompt;
			foreach (var task in tasks)
			{
				var path = task.Path;
				AnsiConsole.MarkupLine($"正在打包 [green]{path.EscapeMarkup()}[/]");
				if (task.Type == PackType.Comic)
				{
					var (author, title) = DetectBookInfo(Path.GetFileName(path), silent || !canPrompt);
					EPubExporter exporter = new(settings.Output ?? GetEpubPath(path, title, author), title, author);
					await PackComic(task.Path, exporter, compress, settings.Thumbs, calibre);
				}
				else
				{
					if (settings.Thumbs)
					{
						AnsiConsole.MarkupLine("  [yellow]缩略图导航页只支持只包含图片的漫画，已忽略[/]");
					}
					await PackNovel(task.Path, settings, interactive, calibre);
				}
			}
		}
		return 0;
	}

	/// <summary>
	/// 返回 epub 的输出路径。
	/// </summary>
	/// <param name="path">源文件路径。</param>
	/// <param name="title">书名。</param>
	/// <param name="author">作者。</param>
	private static string GetEpubPath(string path, string title, string author)
	{
		string dirPath = Path.GetDirectoryName(path)!;
		if (dirPath.Length == 0)
		{
			// 无目录，使用当前路径。
			dirPath = Directory.GetCurrentDirectory();
		}
		string name;
		if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(author))
		{
			name = Path.GetFileName(path) + ".epub";
		}
		else if (string.IsNullOrEmpty(author))
		{
			name = title + ".epub";
		}
		else if (string.IsNullOrEmpty(title))
		{
			name = $"[{author}].epub";
		}
		else
		{
			name = $"[{author}] {title}.epub";
		}
		foreach (char ch in Path.GetInvalidFileNameChars())
		{
			name = name.Replace(ch, '_');
		}
		return Path.Combine(dirPath, name);
	}

	/// <summary>
	/// 检测指定目录内的打包任务。
	/// </summary>
	private static void DetectTasks(string path, List<PackTask> tasks)
	{
		if (Directory.Exists(path))
		{
			// 是目录，检查内容
			var entries = Directory.GetFileSystemEntries(path);
			Array.Sort(entries);
			List<string> dirs = [];
			List<string> novels = [];
			int imageCount = 0;
			foreach (var entry in entries)
			{
				if (Directory.Exists(entry))
				{
					dirs.Add(entry);
				}
				else if (File.Exists(entry))
				{
					var ext = Path.GetExtension(entry).ToLower();
					if (ImageUtils.Ext.Contains(ext))
					{
						imageCount++;
					}
					else if (ext == ".txt")
					{
						novels.Add(entry);
					}
				}
			}
			if (novels.Count > 0)
			{
				// 包含小说内容，只打包小说。
				foreach (var subPath in novels)
				{
					tasks.Add(new PackTask(subPath, PackType.Novel));
				}
			}
			else if (imageCount > 0 && dirs.Count == 0)
			{
				// 只包含图片，认为是打包漫画。
				tasks.Add(new PackTask(path, PackType.Comic));
			}
			else if (dirs.Count > 0)
			{
				// 只包含子目录，依次检查。
				foreach (var subPath in dirs)
				{
					DetectTasks(subPath, tasks);
				}
			}
		}
		else if (File.Exists(path))
		{
			// 是文件，只有 txt 能作为小说打包。
			if (Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase))
			{
				tasks.Add(new PackTask(path, PackType.Novel));
			}
			else
			{
				AnsiConsole.MarkupLine($"[yellow]跳过 {Path.GetFileName(path).EscapeMarkup()}：不是 txt 文件[/]");
			}
		}
	}

	/// <summary>
	/// 检测书籍信息。
	/// </summary>
	private static (string author, string title) DetectBookInfo(string fileName, bool silent)
	{
		string title = "", author = "";
		var match = FileNameRegex.Match(fileName);
		if (match.Success)
		{
			author = match.Groups[1].Value;
			title = match.Groups[2].Value.Trim();
		}
		if (!silent)
		{
			(title, author) = AskBookInfo(title, author);
		}
		return (author, title);
	}

	/// <summary>
	/// 询问用户确认书名和作者。
	/// </summary>
	private static (string title, string author) AskBookInfo(string? title, string? author)
	{
		// 临时绕过
		// https://github.com/spectreconsole/spectre.console/issues/1181
		string originValue = title ?? "";
		string escapedValue = originValue.EscapeMarkup();
		var titlePrompt = new TextPrompt<string>("  请输入标题:").DefaultValue(escapedValue);
		string newTitle = AnsiConsole.Prompt(titlePrompt);
		if (newTitle == escapedValue)
		{
			newTitle = originValue;
		}
		originValue = author ?? "";
		escapedValue = originValue.EscapeMarkup();
		var authorPrompt = new TextPrompt<string>("  请输入作者:").DefaultValue(escapedValue);
		string newAuthor = AnsiConsole.Prompt(authorPrompt);
		if (newAuthor == escapedValue)
		{
			newAuthor = originValue;
		}
		return (newTitle, newAuthor);
	}

	/// <summary>
	/// 打包小说（txt）。
	/// </summary>
	/// <param name="path">txt 文件路径。</param>
	/// <param name="settings">命令设置。</param>
	/// <param name="interactive">是否允许交互式优化。</param>
	/// <param name="calibre">calibre 数据库。</param>
	private static async Task PackNovel(string path, Settings settings, bool interactive, Calibre? calibre)
	{
		NovelTextFile file;
		try
		{
			file = NovelReader.Read(path, settings.Encoding);
		}
		catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
		{
			AnsiConsole.MarkupLine($"  [red]读取失败：{ex.Message.EscapeMarkup()}[/]");
			return;
		}
		if (interactive && !file.Certain)
		{
			// 不是 UTF-8，按 GB18030 兜底读出来的，问一下用户。
			if (!AnsiConsole.Confirm($"  按 [green]{file.EncodingName.EscapeMarkup()}[/] 读取？", true))
			{
				string encoding = AnsiConsole.Prompt(new SelectionPrompt<string>()
					.Title("  请选择编码：")
					.AddChoices(NovelReader.CommonEncodings));
				try
				{
					file = NovelReader.Read(path, encoding);
				}
				catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
				{
					AnsiConsole.MarkupLine($"  [red]读取失败：{ex.Message.EscapeMarkup()}[/]");
					return;
				}
			}
		}

		string lexiconPath = settings.Lexicon ?? Path.Combine(FileUtils.GetScriptFolder(), "lexicon.json");
		NovelLexicon lexicon = NovelLexicon.Load(lexiconPath);
		foreach (string warning in lexicon.Warnings)
		{
			AnsiConsole.MarkupLine($"  [yellow]{warning.EscapeMarkup()}[/]");
		}

		(string? fileTitle, string? fileAuthor) = NovelBookInfo.Detect(path);
		(fileTitle, fileAuthor) = NovelBookInfo.Refine(FirstNonEmptyLine(file.Lines), fileTitle, fileAuthor);
		NovelParseOptions options = new()
		{
			Title = fileTitle,
			Author = fileAuthor,
			Lexicon = lexicon,
		};
		NovelBook book = NovelParser.Parse(file.Lines, options);

		if (interactive)
		{
			book = OptimizeNovel(file, options, book, lexicon);
		}

		string title = string.IsNullOrWhiteSpace(book.Title) ? fileTitle ?? Path.GetFileNameWithoutExtension(path) : book.Title;
		string author = book.Author ?? fileAuthor ?? "";
		if (interactive)
		{
			(title, author) = AskBookInfo(title, author);
		}
		string? coverPath = NovelBookInfo.FindCover(path, title);

		AnsiConsole.MarkupLine($"  编码 [green]{file.EncodingName.EscapeMarkup()}[/]，[green]{book.Chapters.Count}[/] 章，{book.ParagraphCount} 段"
			+ (book.CleanedLines > 0 ? $"，清理 {book.CleanedLines} 行" : ""));
		if (coverPath != null)
		{
			AnsiConsole.MarkupLine($"  封面 [green]{Path.GetFileName(coverPath).EscapeMarkup()}[/]");
		}
		foreach (string warning in book.Warnings)
		{
			AnsiConsole.MarkupLine($"  [yellow]{warning.EscapeMarkup()}[/]");
		}
		if (book.Chapters.Count == 0)
		{
			AnsiConsole.MarkupLine("  [red]没有解析出正文，跳过[/]");
			return;
		}

		// 小说默认与 txt 同名（和参考的「xxx.txt / xxx.epub」一致），元数据里仍然写书名和作者。
		string epubPath = settings.Output ?? Path.ChangeExtension(path, ".epub");
		if (File.Exists(epubPath) && interactive && !AnsiConsole.Confirm($"  [yellow]{epubPath.EscapeMarkup()}[/] 已存在，是否覆盖？", true))
		{
			return;
		}
		string? dirPath = Path.GetDirectoryName(epubPath);
		if (!string.IsNullOrEmpty(dirPath))
		{
			Directory.CreateDirectory(dirPath);
		}
		try
		{
			await AnsiConsole.Status().StartAsync("生成 epub...", async ctx =>
			{
				EPubExporter exporter = new(epubPath, title, author);
				exporter.AddTitlePage(coverPath, book.Summary);
				for (int i = 0; i < book.Chapters.Count; i++)
				{
					NovelChapter chapter = book.Chapters[i];
					Document document = new();
					if (!chapter.IsImplicit)
					{
						// 没有章节标题的正文页只保留 <title>，正文里不再重复「正文」这个标题。
						document.Children.Add(new Heading(2) { Children = { new Literal(chapter.FullTitle) } });
					}
					foreach (string paragraph in chapter.Paragraphs)
					{
						if (paragraph == NovelText.SeparatorMark)
						{
							// 分隔线（如 ——————————）输出成 <hr/>。
							document.Children.Add(new ThematicBreak());
						}
						else if (paragraph == NovelText.BlankMark)
						{
							// 章节内的空行输出成 <p><br/></p>。
							document.Children.Add(new Paragraph { Children = { new Break(true, default) } });
						}
						else
						{
							document.Children.Add(new Paragraph { Children = { new Literal(paragraph) } });
						}
					}
					string id = (i + 1).ToString("D2", CultureInfo.InvariantCulture);
					exporter.AddPage(id, chapter.FullTitle, chapter.Title, document, chapter.NavPath);
				}
				exporter.Finish();
			});
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
		{
			AnsiConsole.MarkupLine($"  [red]生成 epub 失败：{ex.Message.EscapeMarkup()}[/]");
			return;
		}
		AnsiConsole.MarkupLine($"  已生成 [green]{epubPath.EscapeMarkup()}[/]");

		if (calibre != null)
		{
			string? id = await calibre.Add([epubPath], new CalibreBookOptions()
			{
				Title = title,
				Authors = author,
				Automerge = "new_record",
			});
			if (string.IsNullOrEmpty(id))
			{
				AnsiConsole.MarkupLine("  [yellow]未能获取书籍 ID[/]");
			}
			else
			{
				AnsiConsole.MarkupLine($"  已添加到 calibre [green]{id.EscapeMarkup()}[/]");
			}
		}
	}

	/// <summary>
	/// 返回第一个非空行。
	/// </summary>
	private static string? FirstNonEmptyLine(string[] lines)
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
	/// 一行内用左右方向键选择「跳过」或「忽略」，回车确认；默认跳过。
	/// </summary>
	/// <returns>是否选择忽略（加入忽略列表）。</returns>
	private static bool AskIgnoreToken(string token, int count, int index, int total)
	{
		int selected = 0;
		bool done = false;
		string Render()
		{
			string skip = selected == 0 ? "[invert] 跳过 [/]" : " 跳过 ";
			string ignore = selected == 1 ? "[invert] 忽略 [/]" : " 忽略 ";
			return $"  {index}/{total}  [green]{token.EscapeMarkup()}[/]（{count} 次）  {skip}  {ignore}";
		}
		AnsiConsole.Live(new Markup(Render())).Start(ctx =>
		{
			while (!done)
			{
				ctx.UpdateTarget(new Markup(Render()));
				ctx.Refresh();
				ConsoleKeyInfo? key = AnsiConsole.Console.Input.ReadKey(true);
				if (key is null)
				{
					break;
				}
				switch (key.Value.Key)
				{
					case ConsoleKey.LeftArrow:
					case ConsoleKey.UpArrow:
					case ConsoleKey.Tab:
						selected = 0;
						break;
					case ConsoleKey.RightArrow:
					case ConsoleKey.DownArrow:
						selected = 1;
						break;
					case ConsoleKey.Enter:
						done = true;
						break;
				}
			}
		});
		AnsiConsole.WriteLine();
		return selected == 1;
	}

	/// <summary>
	/// 交互式优化小说：还原未处理的混淆文本、补充分章、确认书名和作者。
	/// </summary>
	private static NovelBook OptimizeNovel(NovelTextFile file, NovelParseOptions options, NovelBook book, NovelLexicon lexicon)
	{
		// 1. 未还原的拼音/拉丁文本：一行内左右选择「跳过」或「忽略」，回车确认。
		var tokens = FindUnresolvedTokens(book, lexicon);
		if (tokens.Count > 0)
		{
			AnsiConsole.MarkupLine($"  发现 [yellow]{tokens.Count}[/] 个未还原的拉丁文本（←→ 选择跳过/忽略，回车确认，默认跳过）");
			bool learned = false;
			int index = 0;
			foreach (var pair in tokens.OrderByDescending(pair => pair.Value))
			{
				index++;
				if (AskIgnoreToken(pair.Key, pair.Value, index, tokens.Count))
				{
					lexicon.AddIgnored(pair.Key);
					learned = true;
				}
			}
			if (learned)
			{
				lexicon.Save();
				book = NovelParser.Parse(file.Lines, options);
			}
		}

		// 2. 没检测到章节时，问一下是否按可疑的行拆分。
		if (book.Chapters.Count <= 1)
		{
			var candidates = NovelParser.FindChapterCandidates(file.Lines, book);
			if (candidates.Count > 0)
			{
				AnsiConsole.MarkupLine($"  检测到 [yellow]{candidates.Count}[/] 行可能是章节标题：");
				foreach (var candidate in candidates.Take(10))
				{
					AnsiConsole.MarkupLine($"    {candidate.Index + 1}: {candidate.Text.EscapeMarkup()}");
				}
				if (candidates.Count > 10)
				{
					AnsiConsole.MarkupLine($"    ……还有 {candidates.Count - 10} 行");
				}
				if (AnsiConsole.Confirm("  按这些行拆分章节？", true))
				{
					options.ForcedChapterLines = candidates.Select(candidate => candidate.Index).ToHashSet();
					book = NovelParser.Parse(file.Lines, options);
				}
			}
		}
		return book;
	}

	/// <summary>
	/// 统计书里未还原的拉丁文本。
	/// </summary>
	private static Dictionary<string, int> FindUnresolvedTokens(NovelBook book, NovelLexicon lexicon)
	{
		Dictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);
		void Scan(string text)
		{
			foreach (string token in NovelText.EnumerateUnresolvedTokens(text, lexicon))
			{
				counts[token] = counts.GetValueOrDefault(token) + 1;
			}
		}
		foreach (NovelChapter chapter in book.Chapters)
		{
			Scan(chapter.Title);
			foreach (string paragraph in chapter.Paragraphs)
			{
				Scan(paragraph);
			}
		}
		return counts;
	}

	/// <summary>
	/// 打包漫画。
	/// </summary>
	/// <param name="path">漫画目录。</param>
	/// <param name="exporter">epub 导出器。</param>
	/// <param name="compress">是否压缩图片。</param>
	/// <param name="thumbs">是否生成缩略图导航页。</param>
	/// <param name="calibre">calibre 数据库。</param>
	private async Task PackComic(string path, EPubExporter exporter, bool compress, bool thumbs, Calibre? calibre)
	{
		string[] allFiles = GetFiles(path);
		// 记录压缩前的原始大小，用于写入 #original_size（单位 KB，按 1000 计算）。
		long originalSize = 0;
		foreach (var file in allFiles)
		{
			originalSize += new FileInfo(file).Length;
		}
		// 分离其它文件，不添加到 epub 或 cb7 中。
		string[] files = allFiles.Where(f => ImageUtils.Ext.Contains(Path.GetExtension(f).ToLower())).ToArray();
		string[] otherFiles = allFiles.Where(f => !ImageUtils.Ext.Contains(Path.GetExtension(f).ToLower())).ToArray();
		string? sevenZPath = null;
		if (compress)
		{
			var cb7Path = Path.ChangeExtension(exporter.FilePath, ".cb7");
			if (await CompressImages(path, files, cb7Path))
			{
				sevenZPath = cb7Path;
				// 压缩完重新提取文件（仍仅限图片）。
				files = GetFiles(path).Where(f => ImageUtils.Ext.Contains(Path.GetExtension(f).ToLower())).ToArray();
			}
		}
		// 对文件排序，00 或 cover 在最前面，并计算每页的 id、标题和章节。
		List<ComicPage> pages = CreateComicPages(SortComicFiles(files));
		// 缩略图先写进临时目录，打包完再删掉。
		string? thumbFolder = null;
		try
		{
			if (thumbs)
			{
				thumbFolder = await CreateThumbnails(pages);
			}
			await AnsiConsole.Status().StartAsync($"生成 epub...", async ctx =>
			{
				// 缩略图导航页放在最前面，打开书就能看到全部图片。
				if (thumbFolder != null)
				{
					exporter.AddThumbnailPage(pages.Select((page, index) => new ThumbnailItem(
						Path.Combine(thumbFolder, GetThumbnailName(index)),
						GetPagePath(page),
						page.NavTitle ?? page.Id)).ToArray());
				}
				foreach (ComicPage page in pages)
				{
					Document doc = new();
					Paragraph paragraph = new();
					doc.Children.Add(paragraph);
					Link img = new(true, page.FilePath, page.Id);
					img.Attributes.Add("id", page.Id);
					if (page.IsCover)
					{
						// 只使用首个封面。
						img.Attributes.Add("cover", "");
					}
					paragraph.Children.Add(img);
					exporter.AddPage(page.Id, page.Title, page.NavTitle, doc,
						string.IsNullOrEmpty(page.Chapter) ? null : new string[] { page.Chapter });
				}
				exporter.Finish();
			});
		}
		finally
		{
			if (thumbFolder != null)
			{
				Directory.Delete(thumbFolder, true);
			}
		}
		if (calibre != null)
		{
			// 先只添加 epub：拿到书籍 ID 后立刻写入自定义元数据，
			// 因为之后添加的 7z 和 data 文件可能因超出 calibre 的限制而失败，
			// 一旦失败，这些元数据就很难再人工补齐了。
			var id = await calibre.Add([exporter.FilePath], new CalibreBookOptions()
			{
				Title = exporter.Title,
				Authors = exporter.Author,
				Automerge = "new_record",
			});
			if (string.IsNullOrEmpty(id))
			{
				AnsiConsole.MarkupLine($"[yellow]未能获取书籍 ID[/]");
			}
			else
			{
				AnsiConsole.MarkupLine($"已添加 [green]{id.EscapeMarkup()}[/]");
				await SetCustomMetadata(calibre, id, files, otherFiles, originalSize);
				// 原图备份作为 7z 格式添加。
				if (sevenZPath != null)
				{
					await calibre.AddFormat(id, Path.GetFullPath(sevenZPath), false);
				}
				foreach (var file in otherFiles)
				{
					await calibre.AddFormat(id, Path.GetFullPath(file), true);
					AnsiConsole.MarkupLine($"已添加数据 [green]{Path.GetFileName(file).EscapeMarkup()}[/]");
				}
			}
		}
	}

	/// <summary>
	/// 返回页面的路径。
	/// </summary>
	/// <param name="page">页面。</param>
	private static string GetPagePath(ComicPage page)
	{
		return $"page_{page.Id}.xhtml";
	}

	/// <summary>
	/// 返回第 <paramref name="index"/> 个缩略图的文件名。
	/// </summary>
	/// <param name="index">缩略图的索引，从 0 开始。</param>
	private static string GetThumbnailName(int index)
	{
		return (index + 1).ToString("D2", CultureInfo.InvariantCulture) + ".jpg";
	}

	/// <summary>
	/// 生成全部页面的缩略图，缩略图按顺序命名为 01.jpg、02.jpg……
	/// </summary>
	/// <param name="pages">页面列表。</param>
	/// <returns>存放缩略图的临时目录。</returns>
	private static async Task<string> CreateThumbnails(List<ComicPage> pages)
	{
		string folder = Path.Combine(Path.GetTempPath(), "pack-epub", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		List<Func<TaskContext, Task>> tasks = [];
		for (int i = 0; i < pages.Count; i++)
		{
			// 每个任务单独捕获自己的文件，避免共享循环变量。
			string sourcePath = pages[i].FilePath;
			string targetPath = Path.Combine(folder, GetThumbnailName(i));
			string desc = Path.GetFileName(sourcePath).EscapeMarkup();
			tasks.Add(ctx =>
			{
				ctx.Status($"生成缩略图 {desc}");
				ImageUtils.CreateThumbnail(sourcePath, targetPath);
				return Task.CompletedTask;
			});
		}
		try
		{
			await TaskRun.RunAsync("生成缩略图", tasks);
		}
		catch (Exception)
		{
			Directory.Delete(folder, true);
			throw;
		}
		return folder;
	}

	/// <summary>
	/// 对漫画的文件排序，00 或 cover 在最前面。
	/// </summary>
	/// <param name="files">要排序的文件。</param>
	/// <returns>排序后的文件。</returns>
	private static string[] SortComicFiles(string[] files)
	{
		files.Sort((left, right) =>
		{
			bool leftCover = FileUtils.IsCoverFile(left);
			bool rightCover = FileUtils.IsCoverFile(right);
			if (leftCover == rightCover)
			{
				return left.CompareTo(right);
			}
			else if (leftCover)
			{
				return -1;
			}
			else
			{
				return 1;
			}
		});
		return files;
	}

	/// <summary>
	/// 计算每一页的 id、标题和章节。
	/// </summary>
	/// <param name="files">按顺序排列的图片。</param>
	private static List<ComicPage> CreateComicPages(string[] files)
	{
		// 检查章节标题
		string[] chapters = DetectComicChapters(files);
		List<ComicPage> pages = new(files.Length);
		bool hasCover = false;
		for (int i = 0; i < files.Length; i++)
		{
			var file = files[i];
			string pageId = Path.GetFileNameWithoutExtension(file);
			string title = pageId;
			string? navTitle = pageId;
			var chapter = chapters[i];
			// 导航标题不需要包含章节部分。
			if (!string.IsNullOrEmpty(chapter))
			{
				navTitle = navTitle[(chapter.Length + 1)..];
			}
			bool isCover = FileUtils.IsCoverFile(file);
			// 使用空格分割 id 和 title，要求 id 只包含索引。
			// 避免误识别 xxx 01.jpg, xxx 02.jpg 等格式
			int idx = navTitle.IndexOf(' ');
			if (idx > 0 && IndexRegex.Match(navTitle[0..idx]).Success)
			{
				// pageId 中不需要包含额外的 title 部分。
				pageId = pageId[..(pageId.Length - navTitle.Length + idx)];
			}
			else if (isCover)
			{
				// 不重复设置封面的标题。
				navTitle = hasCover ? null : "封面";
			}
			pages.Add(new ComicPage(file, pageId, title, navTitle, chapter, isCover && !hasCover));
			if (isCover)
			{
				hasCover = true;
			}
		}
		return pages;
	}

	/// <summary>
	/// 设置书籍的自定义元数据。
	/// </summary>
	private static async Task SetCustomMetadata(Calibre calibre, string id, string[] files, string[] otherFiles, long originalSize)
	{
		List<(string Name, string Value)> fields = [];
		// 图片数（含封面），未包含图片或只有封面时不设置。
		bool hasImage = files.Any(file => !FileUtils.IsCoverFile(file));
		if (hasImage)
		{
			fields.Add(("#image_count", files.Length.ToString(CultureInfo.InvariantCulture)));
		}
		// 视频数，即会添加到书籍 data 目录的视频个数。
		int videoCount = otherFiles.Count(file => VideoUtils.Ext.Contains(Path.GetExtension(file).ToLower()));
		if (videoCount > 0)
		{
			fields.Add(("#video_count", videoCount.ToString(CultureInfo.InvariantCulture)));
		}
		// 原始大小（单位 KB，按 1000 计算），只对包含图片或视频的书籍设置。
		if (hasImage || videoCount > 0)
		{
			fields.Add(("#original_size", Math.Round(originalSize / 1000.0, 3).ToString(CultureInfo.InvariantCulture)));
		}
		try
		{
			await calibre.SetMetadata(id, fields);
		}
		catch (Exception)
		{
			// 设置失败（例如书库中还没有创建这些自定义列）时直接继续，不影响后续添加 7z 和 data 文件。
		}
	}

	/// <summary>
	/// 压缩图片。
	/// </summary>
	private static async Task<bool> CompressImages(string path, string[] files, string targetPath)
	{
		long fileSize = 0;
		foreach (var file in files)
		{
			fileSize += new FileInfo(file).Length;
		}
		List<Func<TaskContext, Task>> tasks;
		if (fileSize > CompressThreshold)
		{
			tasks = await Compress.GetTasksAsync(path, null, new CompressConfig()
			{
				// 尺寸要超出 20% 才触发压缩。
				Oversize = 0.2,
				VideoSize = "ignore",
			});
		}
		else
		{
			tasks = [];
		}
		if (tasks.Count > 0)
		{
			// 将图片备份为 7z。
			int prefixLen = path.Length;
			if (!Path.EndsInDirectorySeparator(path))
			{
				prefixLen++;
			}
			SevenZConfig config = new()
			{
				FileName = targetPath,
				WorkingDirectory = path,
				Files = files.Select(filePath => filePath[prefixLen..]).ToArray(),
			};
			await AnsiConsole.Status().StartAsync($"备份原图 ...", ctx => SevenZ.Compress(config, (progress) =>
			{
				ctx.Status($"备份原图 {progress}");
			}));
			await TaskRun.RunAsync("压缩图片", tasks);
			return true;
		}
		return false;
	}

	/// <summary>
	/// 检测漫画的章节。
	/// </summary>
	private static string[] DetectComicChapters(string[] files)
	{
		string[] names = files.Select(path => Path.GetFileNameWithoutExtension(path)!).ToArray();
		string[] chapters = new string[files.Length];
		// 要求章节至少包含 4 个页面。
		int len = names.Length - 4;
		for (int i = 0; i < len; i++)
		{
			string name = names[i];
			int idx = name.IndexOf(' ');
			while (idx > 0)
			{
				// 候选包含空格。
				string candidate = name[0..(idx + 1)];
				bool isPrefix = true;
				for (int j = 1; j < 4; j++)
				{
					if (!names[i + j].StartsWith(candidate))
					{
						isPrefix = false;
						break;
					}
				}
				if (isPrefix)
				{
					// 是前缀，检查后续页面。
					string prefix = candidate[..^1];
					for (int j = i; j < names.Length; j++)
					{
						if (names[j].StartsWith(candidate))
						{
							if (string.IsNullOrEmpty(chapters[j]))
							{
								chapters[j] = prefix;
							}
							else
							{
								chapters[j] += " " + prefix;
							}
							names[j] = names[j][candidate.Length..];
						}
					}
					name = names[i];
					idx = name.IndexOf(' ');
				}
				else
				{
					// 不是前缀，返回。
					break;
				}
			}
		}
		return chapters;
	}

	/// <summary>
	/// 返回指定目录下的文件列表。
	/// </summary>
	private static string[] GetFiles(string path)
	{
		return Directory.GetFiles(path).Where(file =>
		{
			// 过滤系统文件。
			var fileName = Path.GetFileName(file);
			if (fileName is "Thumbs.db" or ".DS_Store" or "desktop.ini")
			{
				return false;
			}
			if ((File.GetAttributes(file) & FileAttributes.Hidden) != 0)
			{
				return false;
			}
			return true;
		}).OrderBy(file => file, StringNaturalComparer.Default).ToArray();
	}

	/// <summary>
	/// 配置。
	/// </summary>
	private class Config
	{
		/// <summary>
		/// Calibre 数据库。
		/// </summary>
		public string? CalibreLibrary { get; set; }
	}


	/// <summary>
	/// 漫画的页面。
	/// </summary>
	/// <param name="FilePath">图片的文件路径。</param>
	/// <param name="Id">页面的 id。</param>
	/// <param name="Title">页面的标题。</param>
	/// <param name="NavTitle">导航中的标题，为 <c>null</c> 时不添加到导航。</param>
	/// <param name="Chapter">页面所属的章节，为 <c>null</c> 时不属于任何章节。</param>
	/// <param name="IsCover">页面是否是首个封面。</param>
	private sealed record ComicPage(string FilePath, string Id, string Title, string? NavTitle, string? Chapter, bool IsCover);

	/// <summary>
	/// 打包类型。
	/// </summary>
	private enum PackType
	{
		Comic,
		Novel,
	}

	/// <summary>
	/// 打包任务。
	/// </summary>
	private class PackTask(string path, PackType type)
	{
		/// <summary>
		/// 打包路径。
		/// </summary>
		public string Path = path;
		/// <summary>
		/// 打包类型。
		/// </summary>
		public PackType Type = type;
	}
}
