#!/usr/bin/env -S dotnet --
/**
 * 读取标准 epub（EPUB 2 / 3）并转换成可以再次导出的页面结构。
 *
 * 只依赖 epub 规范本身的部分：
 *   - `mimetype` + `META-INF/container.xml` 找 OPF；
 *   - OPF 里的 `metadata` / `manifest` / `spine` / `guide`；
 *   - 目录用 `toc.ncx`（EPUB 2）或带 `properties="nav"` 的导航文档（EPUB 3）。
 *
 * 因此对 novel-downloader 这类工具产出的合订 epub、以及对普通单本 epub 都适用。
 * 配合 `exporter.cs` 使用：`EPubPageBuilder` 直接产出 `EPubExporter` 需要的 `Document`，
 * 所以「读进来的页面」和「新打包的 epub」用的是同一套样式（`utils/epub/main.css`）。
 */
#:include exporter.cs
#nullable enable

using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Cyjb.Markdown;
using Cyjb.Markdown.Syntax;
using Link = Cyjb.Markdown.Syntax.Link;
using Paragraph = Cyjb.Markdown.Syntax.Paragraph;

/// <summary>
/// epub 页面里的一块内容（段落、图片、空行、分割线或标题）。
/// </summary>
public sealed class EPubBlock
{
	/// <summary>
	/// 块类型。
	/// </summary>
	public required EPubBlockKind Kind { get; init; }
	/// <summary>
	/// 段落的行内内容。
	/// </summary>
	public IReadOnlyList<EPubRun> Runs { get; init; } = [];
	/// <summary>
	/// 图片在 epub 内的路径。
	/// </summary>
	public string? Href { get; init; }
	/// <summary>
	/// 图片的替代文本。
	/// </summary>
	public string? Alt { get; init; }
	/// <summary>
	/// 标题的层级（1-6）。
	/// </summary>
	public int Level { get; init; }

	/// <summary>
	/// 返回块里的纯文本。
	/// </summary>
	public string Text => string.Concat(Runs.Select(run => run.Text));

	/// <summary>
	/// 返回块的文本是否是 <paramref name="value"/>。
	/// </summary>
	public bool IsText(string value) => Kind == EPubBlockKind.Paragraph && Text.Trim() == value;
}

/// <summary>
/// 页面的块类型。
/// </summary>
public enum EPubBlockKind
{
	/// <summary>段落。</summary>
	Paragraph,
	/// <summary>图片。</summary>
	Image,
	/// <summary>空行。</summary>
	BlankLine,
	/// <summary>分割线。</summary>
	ThematicBreak,
	/// <summary>标题（正文里的，不是页标题）。</summary>
	Heading,
}

/// <summary>
/// 一段行内内容。
/// </summary>
public sealed class EPubRun
{
	/// <summary>
	/// 行内类型。
	/// </summary>
	public required EPubRunKind Kind { get; init; }
	/// <summary>
	/// 文本。
	/// </summary>
	public string Text { get; init; } = "";
	/// <summary>
	/// 注音（`<ruby>` 的读音）。
	/// </summary>
	public string? Reading { get; init; }
}

/// <summary>
/// 行内内容的类型。
/// </summary>
public enum EPubRunKind
{
	/// <summary>普通文本。</summary>
	Text,
	/// <summary>加粗（`<strong>` / `<b>`）。</summary>
	Strong,
	/// <summary>斜体（`<em>` / `<i>`）。</summary>
	Emphasis,
	/// <summary>换行（`<br/>`）。</summary>
	LineBreak,
	/// <summary>带注音的词（`<ruby>`）。</summary>
	Ruby,
}

/// <summary>
/// epub 目录里的一个条目。
/// </summary>
public sealed class EPubNavEntry
{
	/// <summary>
	/// 目录标题。
	/// </summary>
	public required string Title { get; init; }
	/// <summary>
	/// 指向的页面在 epub 内的路径，可能为 <c>null</c>（纯分组标题）。
	/// </summary>
	public string? Href { get; init; }
	/// <summary>
	/// 子条目。
	/// </summary>
	public IReadOnlyList<EPubNavEntry> Children { get; init; } = [];

	/// <summary>
	/// 返回条目的描述。
	/// </summary>
	public override string ToString() => Href == null ? Title : $"{Title} ({Href})";
}

/// <summary>
/// epub 的一个页面。
/// </summary>
public sealed class EPubPage
{
	/// <summary>
	/// 页面在 epub 内的路径。
	/// </summary>
	public required string Href { get; init; }
	/// <summary>
	/// 页面里第一个标题的文本，没有标题时为 <c>null</c>。
	/// </summary>
	public string? Title { get; set; }
	/// <summary>
	/// 页面内容。
	/// </summary>
	public List<EPubBlock> Blocks { get; } = [];

	/// <summary>
	/// 返回页面里出现的图片路径。
	/// </summary>
	public IEnumerable<string> Images => Blocks
		.Where(block => block.Kind == EPubBlockKind.Image && block.Href != null)
		.Select(block => block.Href!);
}

/// <summary>
/// 标准 epub 的读取器。用 <see cref="Open"/> 打开，用完释放。
/// </summary>
public sealed class EPubReader : IDisposable
{
	/// <summary>
	/// XHTML 的命名空间。
	/// </summary>
	private const string XhtmlNamespace = "http://www.w3.org/1999/xhtml";
	/// <summary>
	/// 命名空间前缀的正则表达式（解析 OPF 前先把 `dc:` 之类的前缀换成固定的前缀）。
	/// </summary>
	private static readonly Regex NamedEntityRegex = new("&([A-Za-z][A-Za-z0-9]+);", RegexOptions.Compiled);
	/// <summary>
	/// 源码里的换行加缩进。
	/// </summary>
	private static readonly Regex LineBreakRegex = new(@"[ \t]*\r?\n[ \t]*", RegexOptions.Compiled);

	/// <summary>
	/// epub 文件流。
	/// </summary>
	private readonly FileStream fileStream;
	/// <summary>
	/// zip 文档。
	/// </summary>
	private readonly ZipArchive archive;
	/// <summary>
	/// zip 内的条目，键是规范化后的路径。
	/// </summary>
	private readonly Dictionary<string, ZipArchiveEntry> entries = new(StringComparer.OrdinalIgnoreCase);
	/// <summary>
	/// 已读过的页面，避免重复解析。
	/// </summary>
	private readonly Dictionary<string, EPubPage> pages = new(StringComparer.OrdinalIgnoreCase);
	/// <summary>
	/// 清单里的条目。
	/// </summary>
	private readonly Dictionary<string, (string Href, string MediaType, string Properties)> manifest = new(StringComparer.Ordinal);
	/// <summary>
	/// 清单 id 到 href 的映射。
	/// </summary>
	private readonly Dictionary<string, string> manifestById = new(StringComparer.Ordinal);
	/// <summary>
	/// 图片路径到媒体类型的映射。
	/// </summary>
	private readonly Dictionary<string, string> mediaTypes = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// 使用指定的 epub 路径初始化 <see cref="EPubReader"/> 类的新实例。
	/// </summary>
	/// <param name="path">epub 文件路径。</param>
	private EPubReader(string path)
	{
		FilePath = Path.GetFullPath(path);
		fileStream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
		archive = new ZipArchive(fileStream, ZipArchiveMode.Read);
		foreach (ZipArchiveEntry entry in archive.Entries)
		{
			entries[NormalizePath(entry.FullName)] = entry;
		}
		CheckMimetype();
		PackagePath = FindPackagePath();
		ReadPackage();
		(Title, Author, Language, CoverHref) = ReadMetadata();
		Spine = ReadSpine();
		Navigation = ReadNavigation();
	}

	/// <summary>
	/// 获取 epub 的文件路径。
	/// </summary>
	public string FilePath { get; }
	/// <summary>
	/// 获取 OPF 在 epub 内的路径。
	/// </summary>
	public string PackagePath { get; }
	/// <summary>
	/// 获取书名。
	/// </summary>
	public string Title { get; }
	/// <summary>
	/// 获取作者。
	/// </summary>
	public string Author { get; }
	/// <summary>
	/// 获取语言。
	/// </summary>
	public string Language { get; }
	/// <summary>
	/// 获取封面图片在 epub 内的路径，没有封面时为 <c>null</c>。
	/// </summary>
	public string? CoverHref { get; }
	/// <summary>
	/// 获取按书脊顺序排列的页面路径。
	/// </summary>
	public IReadOnlyList<string> Spine { get; }
	/// <summary>
	/// 获取目录树。
	/// </summary>
	public IReadOnlyList<EPubNavEntry> Navigation { get; }

	/// <summary>
	/// 打开指定的 epub。
	/// </summary>
	/// <param name="path">epub 文件路径。</param>
	public static EPubReader Open(string path) => new(path);

	/// <summary>
	/// 返回指定路径的条目是否存在。
	/// </summary>
	public bool Exists(string href) => entries.ContainsKey(NormalizePath(href));

	/// <summary>
	/// 打开指定条目的流。
	/// </summary>
	public Stream OpenEntry(string href)
	{
		if (!entries.TryGetValue(NormalizePath(href), out ZipArchiveEntry? entry))
		{
			throw new FileNotFoundException($"epub 里没有 {href}", href);
		}
		return entry.Open();
	}

	/// <summary>
	/// 读取指定条目的全部内容。
	/// </summary>
	public byte[] ReadAllBytes(string href)
	{
		using Stream stream = OpenEntry(href);
		using MemoryStream output = new();
		stream.CopyTo(output);
		return output.ToArray();
	}

	/// <summary>
	/// 返回指定路径的媒体类型，未知时为 <c>null</c>。
	/// </summary>
	public string? GetMediaType(string href) => mediaTypes.GetValueOrDefault(NormalizePath(href));

	/// <summary>
	/// 读取并解析指定页面，同一页面只会解析一次。
	/// </summary>
	/// <param name="href">页面在 epub 内的路径。</param>
	public EPubPage ReadPage(string href)
	{
		string key = NormalizePath(href);
		if (pages.TryGetValue(key, out EPubPage? page))
		{
			return page;
		}
		XDocument document = LoadXml(key);
		page = new EPubPage { Href = key };
		XElement? body = Descendants(document, "body").FirstOrDefault();
		if (body != null)
		{
			WalkBlocks(body, page.Blocks, false, key);
			// 页首的标题就是页面标题，正文里不再重复输出这一行。
			if (page.Blocks.Count > 0 && page.Blocks[0].Kind == EPubBlockKind.Heading)
			{
				page.Title = page.Blocks[0].Text.Trim();
				page.Blocks.RemoveAt(0);
			}
			else
			{
				page.Title = page.Blocks.FirstOrDefault(block => block.Kind == EPubBlockKind.Heading)?.Text.Trim();
			}
		}
		pages[key] = page;
		return page;
	}

	/// <summary>
	/// 返回指定页面里的图片路径（相对 epub 根目录）。
	/// </summary>
	public IEnumerable<string> ReadPageImages(string href)
	{
		EPubPage page = ReadPage(href);
		return page.Images.Distinct(StringComparer.OrdinalIgnoreCase);
	}

	/// <summary>
	/// 释放资源。
	/// </summary>
	public void Dispose()
	{
		archive.Dispose();
		fileStream.Dispose();
	}

	#region 容器与元数据

	/// <summary>
	/// 检查 `mimetype` 条目。
	/// </summary>
	private void CheckMimetype()
	{
		if (!entries.TryGetValue("mimetype", out ZipArchiveEntry? entry))
		{
			throw new InvalidDataException("不是有效的 epub：缺少 mimetype 条目");
		}
		using Stream stream = entry.Open();
		using StreamReader reader = new(stream);
		string content = reader.ReadToEnd().Trim();
		if (content != "application/epub+zip")
		{
			throw new InvalidDataException($"不是有效的 epub：mimetype 是 {content}");
		}
	}

	/// <summary>
	/// 从 `META-INF/container.xml` 里找到 OPF 的路径。
	/// </summary>
	private string FindPackagePath()
	{
		const string containerPath = "META-INF/container.xml";
		if (!entries.ContainsKey(containerPath))
		{
			throw new InvalidDataException("不是有效的 epub：缺少 META-INF/container.xml");
		}
		XDocument document = LoadXml(containerPath);
		XElement? rootFile = Descendants(document, "rootfile")
			.FirstOrDefault(element => element.Attribute("media-type")?.Value.Contains("oebps-package") == true);
		rootFile ??= Descendants(document, "rootfile").FirstOrDefault();
		string? fullPath = rootFile?.Attribute("full-path")?.Value;
		if (string.IsNullOrEmpty(fullPath))
		{
			throw new InvalidDataException("不是有效的 epub：container.xml 里没有 rootfile");
		}
		string path = NormalizePath(Uri.UnescapeDataString(fullPath));
		if (!entries.ContainsKey(path))
		{
			throw new InvalidDataException($"不是有效的 epub：找不到 {path}");
		}
		return path;
	}

	/// <summary>
	/// 读取 OPF 里的清单、书脊和 guide。
	/// </summary>
	private void ReadPackage()
	{
		XDocument document = LoadXml(PackagePath);
		foreach (XElement element in Descendants(document, "item"))
		{
			string? id = element.Attribute("id")?.Value;
			string? href = element.Attribute("href")?.Value;
			if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(href))
			{
				continue;
			}
			string path = ResolveRelative(PackagePath, href);
			string mediaType = element.Attribute("media-type")?.Value ?? "";
			string properties = element.Attribute("properties")?.Value ?? "";
			manifest[id] = (path, mediaType, properties);
			manifestById[id] = path;
			if (mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
			{
				mediaTypes[path] = mediaType;
			}
		}
	}

	/// <summary>
	/// 读取书名、作者、语言和封面。
	/// </summary>
	private (string Title, string Author, string Language, string? Cover) ReadMetadata()
	{
		XDocument document = LoadXml(PackagePath);
		string title = Descendants(document, "title").Select(element => element.Value.Trim()).FirstOrDefault() ?? "";
		string author = Descendants(document, "creator").Select(element => element.Value.Trim()).FirstOrDefault() ?? "";
		string language = Descendants(document, "language").Select(element => element.Value.Trim()).FirstOrDefault() ?? "";
		string? cover = null;
		// EPUB 2：<meta name="cover" content="清单 id"/>
		XElement? coverMeta = Descendants(document, "meta")
			.FirstOrDefault(element => string.Equals(element.Attribute("name")?.Value, "cover", StringComparison.OrdinalIgnoreCase));
		string? coverId = coverMeta?.Attribute("content")?.Value;
		if (!string.IsNullOrEmpty(coverId) && manifestById.TryGetValue(coverId, out string? href))
		{
			cover = href;
		}
		// EPUB 3：properties 里带 cover-image 的清单项。
		cover ??= manifest.Values
			.FirstOrDefault(item => item.Properties.Contains("cover-image", StringComparison.OrdinalIgnoreCase)).Href;
		// guide 里的 cover 指向封面页（xhtml），取页面里的第一张图。
		if (cover == null)
		{
			XElement? guideCover = Descendants(document, "reference")
				.FirstOrDefault(element => string.Equals(element.Attribute("type")?.Value, "cover", StringComparison.OrdinalIgnoreCase));
			string? guideHref = guideCover?.Attribute("href")?.Value;
			if (!string.IsNullOrEmpty(guideHref))
			{
				string path = ResolveRelative(PackagePath, guideHref);
				if (entries.ContainsKey(path) && path.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase))
				{
					cover = ReadPage(path).Images.FirstOrDefault();
				}
			}
		}
		if (cover != null && !entries.ContainsKey(cover))
		{
			cover = null;
		}
		return (title, author, language, cover);
	}

	/// <summary>
	/// 读取书脊。
	/// </summary>
	private List<string> ReadSpine()
	{
		XDocument document = LoadXml(PackagePath);
		List<string> spine = [];
		foreach (XElement element in Descendants(document, "itemref"))
		{
			string? idref = element.Attribute("idref")?.Value;
			if (!string.IsNullOrEmpty(idref) && manifestById.TryGetValue(idref, out string? href))
			{
				spine.Add(href);
			}
		}
		return spine;
	}

	/// <summary>
	/// 读取目录，优先 `toc.ncx`，其次 EPUB 3 的导航文档。
	/// </summary>
	private List<EPubNavEntry> ReadNavigation()
	{
		XDocument package = LoadXml(PackagePath);
		// EPUB 2：spine@toc 指向 ncx。
		string? ncxPath = null;
		XElement? spine = Descendants(package, "spine").FirstOrDefault();
		string? tocId = spine?.Attribute("toc")?.Value;
		if (!string.IsNullOrEmpty(tocId) && manifestById.TryGetValue(tocId, out string? href))
		{
			ncxPath = href;
		}
		ncxPath ??= manifest.Values
			.FirstOrDefault(item => item.MediaType.Contains("dtbncx", StringComparison.OrdinalIgnoreCase)).Href;
		if (!string.IsNullOrEmpty(ncxPath) && entries.ContainsKey(ncxPath))
		{
			return ReadNcx(ncxPath);
		}
		// EPUB 3：properties 里带 nav 的导航文档。
		string? navHref = manifest.Values
			.FirstOrDefault(item => item.Properties.Split(' ').Contains("nav")).Href;
		if (!string.IsNullOrEmpty(navHref) && entries.ContainsKey(navHref))
		{
			return ReadNavDocument(navHref);
		}
		return [];
	}

	/// <summary>
	/// 读取 `toc.ncx` 里的目录。
	/// </summary>
	private List<EPubNavEntry> ReadNcx(string href)
	{
		XDocument document = LoadXml(href);
		List<EPubNavEntry> result = [];
		XElement? navMap = Descendants(document, "navMap").FirstOrDefault();
		if (navMap == null)
		{
			return result;
		}
		foreach (XElement point in navMap.Elements().Where(element => LocalName(element) == "navpoint"))
		{
			result.Add(ReadNcxPoint(point, href));
		}
		return result;
	}

	/// <summary>
	/// 读取 `toc.ncx` 里的一个 navPoint。
	/// </summary>
	private EPubNavEntry ReadNcxPoint(XElement point, string basePath)
	{
		string title = Descendants(point, "text").FirstOrDefault()?.Value.Trim() ?? "";
		string? src = point.Elements().FirstOrDefault(element => LocalName(element) == "content")
			?.Attribute("src")?.Value;
		string? pageHref = string.IsNullOrEmpty(src) ? null : ResolveRelative(basePath, src);
		List<EPubNavEntry> children = [];
		foreach (XElement child in point.Elements().Where(element => LocalName(element) == "navpoint"))
		{
			children.Add(ReadNcxPoint(child, basePath));
		}
		return new EPubNavEntry { Title = title, Href = pageHref, Children = children };
	}

	/// <summary>
	/// 读取 EPUB 3 导航文档里的目录。
	/// </summary>
	private List<EPubNavEntry> ReadNavDocument(string href)
	{
		XDocument document = LoadXml(href);
		XElement? nav = Descendants(document, "nav")
			.FirstOrDefault(element => (element.Attribute(XName.Get("type", "http://www.idpf.org/2007/ops"))?.Value ?? "")
				.Contains("toc"))
			?? Descendants(document, "nav").FirstOrDefault();
		if (nav == null)
		{
			return [];
		}
		XElement? list = nav.Elements().FirstOrDefault(element => LocalName(element) == "ol");
		return list == null ? [] : ReadNavList(list, href);
	}

	/// <summary>
	/// 读取导航文档里的一个列表。
	/// </summary>
	private List<EPubNavEntry> ReadNavList(XElement list, string basePath)
	{
		List<EPubNavEntry> result = [];
		foreach (XElement item in list.Elements().Where(element => LocalName(element) == "li"))
		{
			XElement? link = item.Elements().FirstOrDefault(element => LocalName(element) == "a");
			XElement? childList = item.Elements().FirstOrDefault(element => LocalName(element) == "ol");
			string title = link?.Value.Trim() ?? "";
			if (string.IsNullOrEmpty(title) && childList != null)
			{
				// 分组的标题可能直接放在 span 里。
				title = item.Elements().FirstOrDefault(element => LocalName(element) == "span")?.Value.Trim() ?? "";
			}
			string? pageHref = link?.Attribute("href") is { Value: string value } && !string.IsNullOrEmpty(value)
				? ResolveRelative(basePath, value) : null;
			result.Add(new EPubNavEntry
			{
				Title = title,
				Href = pageHref,
				Children = childList == null ? [] : ReadNavList(childList, basePath),
			});
		}
		return result;
	}

	#endregion // 容器与元数据

	#region 页面解析

	/// <summary>
	/// 遍历块级容器，把子节点转换成块。
	/// </summary>
	/// <param name="container">块级容器。</param>
	/// <param name="blocks">输出的块。</param>
	/// <param name="brIsInline">`<br/>` 是否算行内（在 `<p>` 里）。</param>
	private static void WalkBlocks(XElement container, List<EPubBlock> blocks, bool brIsInline, string pagePath)
	{
		List<EPubRun> inline = [];
		foreach (XNode node in container.Nodes())
		{
			if (node is XText text)
			{
				AppendText(inline, text.Value);
				continue;
			}
			if (node is not XElement element)
			{
				continue;
			}
			string name = LocalName(element);
			switch (name)
			{
				case "script":
				case "style":
				case "ins":
				case "noscript":
				case "template":
					// 空标签或脚本，直接丢掉。
					break;
				case "h1":
				case "h2":
				case "h3":
				case "h4":
				case "h5":
				case "h6":
					Flush(blocks, inline);
					blocks.Add(new EPubBlock
					{
						Kind = EPubBlockKind.Heading,
						Level = name[1] - '0',
						Runs = CollectInline(element),
					});
					break;
				case "img":
					Flush(blocks, inline);
					blocks.Add(new EPubBlock
					{
						Kind = EPubBlockKind.Image,
						Href = ResolveRelative(pagePath, element.Attribute("src")?.Value ?? ""),
						Alt = element.Attribute("alt")?.Value,
					});
					break;
				case "br":
					if (brIsInline)
					{
						inline.Add(new EPubRun { Kind = EPubRunKind.LineBreak });
					}
					else
					{
						Flush(blocks, inline);
						blocks.Add(new EPubBlock { Kind = EPubBlockKind.BlankLine });
					}
					break;
				case "hr":
					Flush(blocks, inline);
					blocks.Add(new EPubBlock { Kind = EPubBlockKind.ThematicBreak });
					break;
				case "p":
					Flush(blocks, inline);
					if (element.Descendants().Any(child => LocalName(child) == "img"))
					{
						// 段落里夹了图片：按块拆开，图片单独成块。
						WalkBlocks(element, blocks, true, pagePath);
					}
					else
					{
						blocks.Add(new EPubBlock { Kind = EPubBlockKind.Paragraph, Runs = CollectInline(element) });
					}
					break;
				case "div":
				case "section":
				case "article":
				case "blockquote":
				case "ol":
				case "ul":
				case "li":
				case "dl":
				case "dt":
				case "dd":
				case "table":
				case "thead":
				case "tbody":
				case "tr":
				case "td":
				case "th":
				case "figure":
				case "figcaption":
				case "header":
				case "footer":
				case "aside":
				case "main":
				case "nav":
					Flush(blocks, inline);
					WalkBlocks(element, blocks, false, pagePath);
					break;
				default:
					// 其余按行内元素处理（strong / em / a / span / ruby / sup …）。
					// 但块级位置上包着 `<br/>` / `<img>` 的行内标签（例如排版用的
					// `<strong><br/><br/></strong>`）要按块处理，否则空行和图片会丢。
					if (!brIsInline && HasBlockContent(element))
					{
						Flush(blocks, inline);
						WalkBlocks(element, blocks, false, pagePath);
					}
					else
					{
						AppendInline(inline, element);
					}
					break;
			}
		}
		Flush(blocks, inline);
	}

	/// <summary>
	/// 返回行内元素里是否包着需要按块处理的内容（`<br/>`、`<img>`、`<p>`、`<div>`）。
	/// </summary>
	private static bool HasBlockContent(XElement element)
	{
		return element.Descendants().Any(child => LocalName(child) is "br" or "img" or "p" or "div");
	}

	/// <summary>
	/// 把行内内容累积到 <paramref name="runs"/>。
	/// </summary>
	private static List<EPubRun> CollectInline(XElement container)
	{
		List<EPubRun> runs = [];
		foreach (XNode node in container.Nodes())
		{
			if (node is XText text)
			{
				AppendText(runs, text.Value);
			}
			else if (node is XElement element)
			{
				AppendInline(runs, element);
			}
		}
		return runs;
	}

	/// <summary>
	/// 把一个行内元素累积到 <paramref name="runs"/>。
	/// </summary>
	private static void AppendInline(List<EPubRun> runs, XElement element)
	{
		string name = LocalName(element);
		switch (name)
		{
			case "script":
			case "style":
			case "ins":
			case "noscript":
				break;
			case "br":
				runs.Add(new EPubRun { Kind = EPubRunKind.LineBreak });
				break;
			case "strong":
			case "b":
				AppendFormatted(runs, EPubRunKind.Strong, element);
				break;
			case "em":
			case "i":
				AppendFormatted(runs, EPubRunKind.Emphasis, element);
				break;
			case "ruby":
				AppendRuby(runs, element);
				break;
			case "img":
				// 行内图片没法放进段落，退化成替代文本。
				string alt = element.Attribute("alt")?.Value ?? "";
				if (alt.Length > 0)
				{
					runs.Add(new EPubRun { Kind = EPubRunKind.Text, Text = alt });
				}
				break;
			default:
				// a / span / sup / sub / u / small / code / img（行内图片按替代文本处理）…
				foreach (EPubRun run in CollectInline(element))
				{
					runs.Add(run);
				}
				break;
		}
	}

	/// <summary>
	/// 累积加粗、斜体这类格式化的文本（内层格式会被折叠成纯文本）。
	/// </summary>
	private static void AppendFormatted(List<EPubRun> runs, EPubRunKind kind, XElement element)
	{
		string text = PlainText(element);
		if (text.Length > 0)
		{
			runs.Add(new EPubRun { Kind = kind, Text = text });
		}
	}

	/// <summary>
	/// 累积带注音的词，输出成「词（读音）」。
	/// </summary>
	private static void AppendRuby(List<EPubRun> runs, XElement element)
	{
		string text = PlainText(element);
		string? reading = element.Elements().FirstOrDefault(child => LocalName(child) == "rt")?.Value.Trim();
		if (text.Length == 0)
		{
			if (!string.IsNullOrEmpty(reading))
			{
				runs.Add(new EPubRun { Kind = EPubRunKind.Text, Text = reading });
			}
			return;
		}
		runs.Add(new EPubRun
		{
			Kind = EPubRunKind.Ruby,
			Text = text,
			Reading = string.IsNullOrEmpty(reading) || reading == text ? null : reading,
		});
	}

	/// <summary>
	/// 返回元素的纯文本（不含 `rt` 注音）。
	/// </summary>
	private static string PlainText(XElement element)
	{
		StringBuilder builder = new();
		foreach (XNode node in element.DescendantNodes())
		{
			if (node is XText text)
			{
				if (text.Parent != null && LocalName(text.Parent) is "rt" or "rp")
				{
					continue;
				}
				builder.Append(text.Value);
			}
		}
		if (builder.Length == 0 && element.Value.Length > 0)
		{
			builder.Append(element.Value);
		}
		return NormalizeText(builder.ToString());
	}

	/// <summary>
	/// 累积一段文本。
	/// </summary>
	private static void AppendText(List<EPubRun> runs, string text)
	{
		text = NormalizeText(text);
		if (text.Length == 0 || text.Trim().Length == 0)
		{
			return;
		}
		if (runs.Count > 0 && runs[^1].Kind == EPubRunKind.Text)
		{
			runs[^1] = new EPubRun { Kind = EPubRunKind.Text, Text = runs[^1].Text + text };
		}
		else
		{
			runs.Add(new EPubRun { Kind = EPubRunKind.Text, Text = text });
		}
	}

	/// <summary>
	/// 把当前累积的行内内容输出成段落（去掉首尾空白）。
	/// </summary>
	private static void Flush(List<EPubBlock> blocks, List<EPubRun> inline)
	{
		if (inline.Count == 0)
		{
			return;
		}
		List<EPubRun> runs = [];
		foreach (EPubRun run in inline)
		{
			runs.Add(run);
		}
		inline.Clear();
		// 去掉段首、段尾的换行和空白。
		while (runs.Count > 0 && runs[0].Kind == EPubRunKind.LineBreak)
		{
			runs.RemoveAt(0);
		}
		while (runs.Count > 0 && runs[^1].Kind == EPubRunKind.LineBreak)
		{
			runs.RemoveAt(runs.Count - 1);
		}
		if (runs.Count == 0)
		{
			return;
		}
		if (runs[0].Kind == EPubRunKind.Text)
		{
			runs[0] = new EPubRun { Kind = runs[0].Kind, Text = runs[0].Text.TrimStart() };
			if (runs[0].Text.Length == 0)
			{
				runs.RemoveAt(0);
			}
		}
		if (runs.Count > 0 && runs[^1].Kind == EPubRunKind.Text)
		{
			runs[^1] = new EPubRun { Kind = runs[^1].Kind, Text = runs[^1].Text.TrimEnd() };
			if (runs[^1].Text.Length == 0)
			{
				runs.RemoveAt(runs.Count - 1);
			}
		}
		if (runs.Count > 0)
		{
			blocks.Add(new EPubBlock { Kind = EPubBlockKind.Paragraph, Runs = runs });
		}
	}

	/// <summary>
	/// 规范化源码里的空白：中文之间的换行直接去掉，西文之间留一个空格。
	/// </summary>
	private static string NormalizeText(string text)
	{
		if (text.IndexOf('\n') < 0 && text.IndexOf('\r') < 0)
		{
			return text;
		}
		return LineBreakRegex.Replace(text, match =>
		{
			int index = match.Index;
			char before = index > 0 ? text[index - 1] : ' ';
			int afterIndex = index + match.Length;
			char after = afterIndex < text.Length ? text[afterIndex] : ' ';
			// 中日韩文字和全角标点之间不留空格。
			return before > 0x7F && after > 0x7F ? "" : " ";
		});
	}

	#endregion // 页面解析

	#region XML 与路径

	/// <summary>
	/// 读取并解析 epub 里的 XML 文档。
	/// </summary>
	private XDocument LoadXml(string href)
	{
		using Stream stream = OpenEntry(href);
		return ParseXml(stream);
	}

	/// <summary>
	/// 解析 XHTML / XML。XHTML 里的 HTML 实体先换成字符，否则 XML 解析会失败。
	/// </summary>
	private static XDocument ParseXml(Stream stream)
	{
		using StreamReader reader = new(stream, Encoding.UTF8, true);
		string text = ReplaceHtmlEntities(reader.ReadToEnd());
		using StringReader stringReader = new(text);
		XmlReaderSettings settings = new()
		{
			DtdProcessing = DtdProcessing.Ignore,
			XmlResolver = null,
			CheckCharacters = false,
			IgnoreWhitespace = false,
			IgnoreComments = true,
			IgnoreProcessingInstructions = true,
		};
		using XmlReader xmlReader = XmlReader.Create(stringReader, settings);
		return XDocument.Load(xmlReader);
	}

	/// <summary>
	/// 把 HTML 命名实体换成对应的字符（XML 只认 `&amp;` `&lt;` `&gt;` `&quot;` `&apos;` 和数字实体）。
	/// </summary>
	private static string ReplaceHtmlEntities(string text)
	{
		if (text.IndexOf('&') < 0)
		{
			return text;
		}
		return NamedEntityRegex.Replace(text, match =>
		{
			string name = match.Groups[1].Value;
			switch (name)
			{
				case "amp":
				case "lt":
				case "gt":
				case "quot":
				case "apos":
					return match.Value;
			}
			string decoded = WebUtility.HtmlDecode(match.Value);
			if (decoded == match.Value)
			{
				// 不认识的实体，只能丢掉。
				return "";
			}
			return decoded.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
		});
	}

	/// <summary>
	/// 解析相对路径（结果相对于 epub 根目录）。
	/// </summary>
	/// <param name="basePath">基准路径（OPF 或页面的路径），可以为 <c>null</c>。</param>
	/// <param name="relative">相对路径，可以带查询串和片段。</param>
	public static string ResolveRelative(string? basePath, string relative)
	{
		string target = relative.Trim();
		int index = target.IndexOfAny(['#', '?']);
		if (index >= 0)
		{
			target = target[..index];
		}
		target = Uri.UnescapeDataString(target).Replace('\\', '/');
		if (target.StartsWith('/'))
		{
			return NormalizePath(target);
		}
		string baseDir = "";
		if (!string.IsNullOrEmpty(basePath))
		{
			int slash = basePath.LastIndexOf('/');
			if (slash > 0)
			{
				baseDir = basePath[..slash];
			}
		}
		return NormalizePath(baseDir.Length == 0 ? target : baseDir + "/" + target);
	}

	/// <summary>
	/// 规范化 zip 内的路径（统一分隔符，处理 `.` 和 `..`）。
	/// </summary>
	public static string NormalizePath(string path)
	{
		string[] parts = path.Replace('\\', '/').Split('/');
		List<string> result = [];
		foreach (string part in parts)
		{
			if (part.Length == 0 || part == ".")
			{
				continue;
			}
			if (part == "..")
			{
				if (result.Count > 0)
				{
					result.RemoveAt(result.Count - 1);
				}
				continue;
			}
			result.Add(part);
		}
		return string.Join('/', result);
	}

	/// <summary>
	/// 返回元素的本地名（小写，忽略命名空间）。
	/// </summary>
	private static string LocalName(XElement element) => element.Name.LocalName.ToLowerInvariant();

	/// <summary>
	/// 返回指定本地名的所有后代元素。
	/// </summary>
	private static IEnumerable<XElement> Descendants(XDocument document, string localName)
	{
		return document.Descendants().Where(element => element.Name.LocalName
			.Equals(localName, StringComparison.OrdinalIgnoreCase));
	}

	/// <summary>
	/// 返回指定本地名的所有后代元素。
	/// </summary>
	private static IEnumerable<XElement> Descendants(XElement element, string localName)
	{
		return element.Descendants().Where(child => child.Name.LocalName
			.Equals(localName, StringComparison.OrdinalIgnoreCase));
	}

	#endregion // XML 与路径
}

/// <summary>
/// 把 epub 里的图片解压到临时目录，供 <see cref="EPubExporter"/> 使用。
/// </summary>
public sealed class EPubImageStore : IDisposable
{
	/// <summary>
	/// epub 读取器。
	/// </summary>
	private readonly EPubReader reader;
	/// <summary>
	/// 图片路径到本地文件的映射。
	/// </summary>
	private readonly Dictionary<string, string> files = new(StringComparer.OrdinalIgnoreCase);
	/// <summary>
	/// 临时目录。
	/// </summary>
	private readonly string directory;

	/// <summary>
	/// 使用指定的读取器初始化 <see cref="EPubImageStore"/> 类的新实例。
	/// </summary>
	/// <param name="reader">epub 读取器。</param>
	public EPubImageStore(EPubReader reader)
	{
		this.reader = reader;
		directory = Path.Combine(Path.GetTempPath(), "epub-images-" + Guid.NewGuid().ToString("N")[..8]);
		Directory.CreateDirectory(directory);
	}

	/// <summary>
	/// 返回图片在本地的路径，同一个路径只会解压一次。
	/// </summary>
	/// <param name="href">图片在 epub 内的路径。</param>
	/// <returns>本地文件路径；epub 里没有这张图时返回 <c>null</c>。</returns>
	public string? Get(string href)
	{
		string key = EPubReader.NormalizePath(href);
		if (files.TryGetValue(key, out string? path))
		{
			return path;
		}
		if (!reader.Exists(key))
		{
			return null;
		}
		string extension = Path.GetExtension(key);
		if (extension.Length == 0)
		{
			extension = ".jpg";
		}
		path = Path.Combine(directory, $"{files.Count + 1:D4}{extension}");
		File.WriteAllBytes(path, reader.ReadAllBytes(key));
		files[key] = path;
		return path;
	}

	/// <summary>
	/// 删除临时文件。
	/// </summary>
	public void Dispose()
	{
		try
		{
			Directory.Delete(directory, true);
		}
		catch (IOException)
		{
			// 临时目录删不掉就算了。
		}
		catch (UnauthorizedAccessException)
		{
		}
	}
}

/// <summary>
/// 把 <see cref="EPubPage"/> 转换成 <see cref="EPubExporter"/> 需要的 <see cref="Document"/>。
/// 一本书用一个实例（图片 id 会在实例内递增，避免重名）。
/// </summary>
public sealed class EPubPageBuilder
{
	/// <summary>
	/// 图片仓库。
	/// </summary>
	private readonly EPubImageStore images;
	/// <summary>
	/// 已用过的图片 id 序号。
	/// </summary>
	private int imageIndex;
	/// <summary>
	/// epub 读取器（用来解析图片的相对路径）。
	/// </summary>
	private readonly EPubReader reader;

	/// <summary>
	/// 使用指定的图片仓库初始化 <see cref="EPubPageBuilder"/> 类的新实例。
	/// </summary>
	/// <param name="reader">epub 读取器。</param>
	/// <param name="images">图片仓库。</param>
	public EPubPageBuilder(EPubReader reader, EPubImageStore images)
	{
		this.reader = reader;
		this.images = images;
	}

	/// <summary>
	/// 获取找不到的图片数。
	/// </summary>
	public int MissingImages { get; private set; }

	/// <summary>
	/// 把页面转换成文档。
	/// </summary>
	/// <param name="page">页面。</param>
	/// <param name="title">页面标题，会作为 `<h2>` 输出。</param>
	/// <param name="addHeading">是否输出页首的 `<h2>`。</param>
	public Document Build(EPubPage page, string title, bool addHeading = true)
	{
		Document document = new();
		if (addHeading)
		{
			document.Children.Add(new Heading(2) { Children = { new Literal(title) } });
		}
		foreach (EPubBlock block in page.Blocks)
		{
			switch (block.Kind)
			{
				case EPubBlockKind.Paragraph:
					document.Children.Add(BuildParagraph(block.Runs));
					break;
				case EPubBlockKind.Heading:
					document.Children.Add(new Heading(Math.Clamp(block.Level, 1, 6))
					{
						Children = { new Literal(block.Text) },
					});
					break;
				case EPubBlockKind.Image:
				{
					string? path = block.Href == null ? null : images.Get(block.Href);
					if (path == null)
					{
						MissingImages++;
						break;
					}
					imageIndex++;
					string id = $"img{imageIndex:D3}";
					Paragraph paragraph = new();
					Link image = new(true, path, block.Alt ?? id);
					image.Attributes.Add("id", id);
					paragraph.Children.Add(image);
					document.Children.Add(paragraph);
					break;
				}
				case EPubBlockKind.BlankLine:
					// 和 pack-epub 的空行一致：<p><br/></p>
					document.Children.Add(new Paragraph { Children = { new Break(true, default) } });
					break;
				case EPubBlockKind.ThematicBreak:
					document.Children.Add(new ThematicBreak());
					break;
			}
		}
		return document;
	}

	/// <summary>
	/// 把行内内容转换成段落。
	/// </summary>
	private static Paragraph BuildParagraph(IReadOnlyList<EPubRun> runs)
	{
		Paragraph paragraph = new();
		foreach (EPubRun run in runs)
		{
			switch (run.Kind)
			{
				case EPubRunKind.Text:
					paragraph.Children.Add(new Literal(run.Text));
					break;
				case EPubRunKind.Strong:
					paragraph.Children.Add(new Strong { Children = { new Literal(run.Text) } });
					break;
				case EPubRunKind.Emphasis:
					paragraph.Children.Add(new Emphasis { Children = { new Literal(run.Text) } });
					break;
				case EPubRunKind.LineBreak:
					paragraph.Children.Add(new Break(true, default));
					break;
				case EPubRunKind.Ruby:
					paragraph.Children.Add(new Literal(string.IsNullOrEmpty(run.Reading)
						? run.Text : $"{run.Text}（{run.Reading}）"));
					break;
			}
		}
		return paragraph;
	}
}
