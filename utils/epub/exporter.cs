#!/usr/bin/env -S dotnet --
#:include ../file.cs
#:include ../image.cs
#:include metadata.cs
#:include navigation.cs
#:include renderer.cs
#:package Cyjb.Markdown
#:package MimeMapping
#nullable enable

using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Cyjb.Markdown;

/// <summary>
/// 缩略图导航页中的一项。
/// </summary>
/// <param name="FilePath">缩略图的文件路径。</param>
/// <param name="Href">点击缩略图跳转到的页面。</param>
/// <param name="Label">缩略图下方的文字，为 <c>null</c> 时不显示。</param>
public sealed record ThumbnailItem(string FilePath, string Href, string? Label = null);

/// <summary>
/// ePub 电子书的导出器。
/// </summary>
public class EPubExporter : IEPubExporter
{
	/// <summary>
	/// 元数据的文件路径。
	/// </summary>
	private const string MetadataPath = "metadata.opf";
	/// <summary>
	/// 导航的文件路径。
	/// </summary>
	private const string NavigationPath = "toc.ncx";
	/// <summary>
	/// 主样式的文件路径。
	/// </summary>
	private const string MainStylePath = "css/main.css";
	/// <summary>
	/// 缩略图导航页的文件路径。
	/// </summary>
	private const string ThumbnailPagePath = "thumbs.xhtml";
	/// <summary>
	/// 缩略图样式的文件路径。
	/// </summary>
	private const string ThumbnailStylePath = "css/thumbs.css";
	/// <summary>
	/// 缩略图的目录。
	/// </summary>
	private const string ThumbnailFolder = "thumbs";
	/// <summary>
	/// XHTML 规范的命名空间。
	/// </summary>
	private const string XhtmlNamespace = "http://www.w3.org/1999/xhtml";

	/// <summary>
	/// 当前文档的唯一标识。
	/// </summary>
	private readonly string uuid = Guid.NewGuid().ToString();
	/// <summary>
	/// 电子书的标题。
	/// </summary>
	private readonly string title;
	/// <summary>
	/// 电子书的作者。
	/// </summary>
	private readonly string author;
	/// <summary>
	/// 文件路径。
	/// </summary>
	private readonly string filePath;
	/// <summary>
	/// 文件流。
	/// </summary>
	private readonly FileStream fileStream;
	/// <summary>
	/// ZIP 文档。
	/// </summary>
	private readonly ZipArchive archive;
	/// <summary>
	/// 元数据。
	/// </summary>
	private readonly EPubMetadata metadata;
	/// <summary>
	/// 导航。
	/// </summary>
	private readonly EPubNavigation navigation;
	/// <summary>
	/// 渲染器。
	/// </summary>
	private readonly EPubRenderer renderer;
	/// <summary>
	/// XML 序列化设置。
	/// </summary>
	private readonly XmlWriterSettings xmlWriterSettings = new()
	{
		CloseOutput = true,
		Indent = true,
		IndentChars = "  ",
		NewLineChars = "\n",
		Encoding = Encoding.UTF8,
		NamespaceHandling = NamespaceHandling.OmitDuplicates,
	};

	public EPubExporter(string filePath, string title, string author)
	{
		this.title = title;
		this.author = author;
		this.filePath = filePath;
		fileStream = new FileStream(filePath, FileMode.Create);
		archive = new ZipArchive(fileStream, ZipArchiveMode.Create);
		metadata = new EPubMetadata(uuid, title, author);
		navigation = new EPubNavigation(uuid, title, author);
		renderer = new EPubRenderer(this);

		// 写入基础文件。
		// mimetype 必须是第一个条目、不压缩、而且内容里不能有多余的空白（不能写换行）。
		using (StreamWriter writer = new(archive.CreateEntry("mimetype", CompressionLevel.NoCompression).Open()))
		{
			writer.Write("application/epub+zip");
		}
		using (StreamWriter writer = new(archive.CreateEntry("META-INF/container.xml").Open()))
		{
			writer.Write(File.ReadAllText(Path.Combine(FileUtils.GetScriptFolder(), "container.xml")));
		}
		using (StreamWriter writer = new(archive.CreateEntry(MainStylePath).Open()))
		{
			writer.Write(File.ReadAllText(Path.Combine(FileUtils.GetScriptFolder(), "main.css")));
		}
		metadata.AddManifest("css", MainStylePath, "text/css");
		metadata.AddManifest("ncx", NavigationPath, "application/x-dtbncx+xml");
	}

	/// <summary>
	/// 获取电子书的标题。
	/// </summary>
	public string Title => title;
	/// <summary>
	/// 获取电子书的作者。
	/// </summary>
	public string Author => author;
	/// <summary>
	/// 获取输出文件路径。
	/// </summary>
	public string FilePath => filePath;

	/// <summary>
	/// 添加标题页（书名 + 作者 + 简介 + 封面）。
	/// </summary>
	/// <param name="coverPath">封面图片路径，可以为 <c>null</c>。</param>
	/// <param name="summary">简介段落，可以为 <c>null</c>。</param>
	public void AddTitlePage(string? coverPath = null, IEnumerable<string>? summary = null)
	{
		string? coverHref = null;
		if (!string.IsNullOrEmpty(coverPath) && File.Exists(coverPath))
		{
			coverHref = AddImage(coverPath, "cover", title, true);
		}
		const string pageId = "title";
		const string pagePath = pageId + ".xhtml";
		using (Stream stream = archive.CreateEntry(pagePath).Open())
		{
			using XmlWriter writer = XmlWriter.Create(stream, xmlWriterSettings);
			writer.WriteStartDocument();
			writer.WriteStartElement("html", XhtmlNamespace);
			writer.WriteAttributeString("xml", "lang", null, "zh-CN");
			{
				writer.WriteStartElement("head", XhtmlNamespace);
				writer.WriteElementString("title", XhtmlNamespace, title);
				writer.WriteStartElement("link", XhtmlNamespace);
				writer.WriteAttributeString("rel", "stylesheet");
				writer.WriteAttributeString("type", "text/css");
				writer.WriteAttributeString("href", MainStylePath);
				writer.WriteEndElement();
				writer.WriteEndElement();
			}
			{
				writer.WriteStartElement("body", XhtmlNamespace);
				writer.WriteElementString("h1", XhtmlNamespace, title);
				if (!string.IsNullOrEmpty(author))
				{
					writer.WriteStartElement("p", XhtmlNamespace);
					writer.WriteAttributeString("class", "center");
					writer.WriteString("作者：" + author);
					writer.WriteEndElement();
				}
				if (summary != null)
				{
					bool first = true;
					foreach (string paragraph in summary)
					{
						if (string.IsNullOrWhiteSpace(paragraph))
						{
							continue;
						}
						// 第一段前面加上「简介：」，后面几段直接接在后面。
						writer.WriteElementString("p", XhtmlNamespace, first ? "简介：" + paragraph : paragraph);
						first = false;
					}
				}
				if (coverHref != null)
				{
					// 封面放在简介后面。
					writer.WriteStartElement("img", XhtmlNamespace);
					writer.WriteAttributeString("class", "cover");
					writer.WriteAttributeString("src", coverHref);
					writer.WriteEndElement();
				}
				writer.WriteEndElement();
			}
			writer.WriteEndElement();
			writer.WriteEndDocument();
		}
		AddPageMeta(pageId, pagePath, title);
	}

	/// <summary>
	/// 添加缩略图导航页，把全部图片的缩略图按顺序列出来，点击缩略图跳转到对应的页面。
	/// </summary>
	/// <remarks>
	/// 需要在添加页面之前调用，导航页会排在书脊的最前面。页面只由缩略图组成（漫画模式），
	/// 样式使用单独的 <c>css/thumbs.css</c>，缩略图放在 <c>thumbs/</c> 目录下。
	/// </remarks>
	/// <param name="items">缩略图列表。</param>
	public void AddThumbnailPage(IReadOnlyList<ThumbnailItem> items)
	{
		if (items.Count == 0)
		{
			return;
		}
		// 样式和缩略图只在需要导航页时才写入。
		using (StreamWriter writer = new(archive.CreateEntry(ThumbnailStylePath).Open()))
		{
			writer.Write(File.ReadAllText(Path.Combine(FileUtils.GetScriptFolder(), "thumbs.css")));
		}
		metadata.AddManifest("css_thumbs", ThumbnailStylePath, "text/css");
		// ZIP 同时只能有一个打开的条目，所以先把缩略图全部写完，再写页面。
		string?[] thumbPaths = new string?[items.Count];
		for (int i = 0; i < items.Count; i++)
		{
			thumbPaths[i] = AddThumbnail(items[i].FilePath, i + 1);
		}

		using (Stream stream = archive.CreateEntry(ThumbnailPagePath).Open())
		{
			using XmlWriter writer = XmlWriter.Create(stream, xmlWriterSettings);
			writer.WriteStartDocument();
			writer.WriteStartElement("html", XhtmlNamespace);
			writer.WriteAttributeString("xml", "lang", null, "zh-CN");
			{
				writer.WriteStartElement("head", XhtmlNamespace);
				writer.WriteElementString("title", XhtmlNamespace, "目录");
				writer.WriteStartElement("link", XhtmlNamespace);
				writer.WriteAttributeString("rel", "stylesheet");
				writer.WriteAttributeString("type", "text/css");
				writer.WriteAttributeString("href", ThumbnailStylePath);
				writer.WriteEndElement();
				writer.WriteEndElement();
			}
			{
				writer.WriteStartElement("body", XhtmlNamespace);
				writer.WriteElementString("h1", XhtmlNamespace, title);
				writer.WriteStartElement("p", XhtmlNamespace);
				writer.WriteAttributeString("class", "meta");
				writer.WriteString(string.IsNullOrEmpty(author) ? $"共 {items.Count} 页" : $"{author} · 共 {items.Count} 页");
				writer.WriteEndElement();
				writer.WriteElementString("hr", XhtmlNamespace, null);
				writer.WriteStartElement("div", XhtmlNamespace);
				writer.WriteAttributeString("class", "grid");
				for (int i = 0; i < items.Count; i++)
				{
					if (thumbPaths[i] == null)
					{
						// 缩略图没有生成出来，跳过这一页。
						continue;
					}
					ThumbnailItem item = items[i];
					writer.WriteStartElement("a", XhtmlNamespace);
					writer.WriteAttributeString("class", "thumb");
					writer.WriteAttributeString("href", item.Href);
					// 图片放在固定高度的 span 里，才能按原图比例居中显示、行列对齐。
					writer.WriteStartElement("span", XhtmlNamespace);
					writer.WriteAttributeString("class", "pic");
					writer.WriteStartElement("img", XhtmlNamespace);
					writer.WriteAttributeString("src", thumbPaths[i]);
					writer.WriteAttributeString("alt", item.Label ?? "");
					writer.WriteEndElement();
					writer.WriteEndElement();
					if (!string.IsNullOrEmpty(item.Label))
					{
						writer.WriteStartElement("span", XhtmlNamespace);
						writer.WriteAttributeString("class", "num");
						writer.WriteString(item.Label);
						writer.WriteEndElement();
					}
					writer.WriteEndElement();
				}
				writer.WriteEndElement();
				writer.WriteEndElement();
			}
			writer.WriteEndElement();
			writer.WriteEndDocument();
		}
		AddPageMeta("thumbs", ThumbnailPagePath, "目录");
	}

	/// <summary>
	/// 添加指定的页面。
	/// </summary>
	public void AddPage(string id, string title, string? navTitle, Document document, string[]? chapter = null)
	{
		// 需要先渲染再写入。
		renderer.Render(document, title);
		var pageId = $"page_{id}";
		var pagePath = pageId + ".xhtml";
		{
			using Stream stream = archive.CreateEntry(pagePath).Open();
			using XmlWriter writer = XmlWriter.Create(stream, xmlWriterSettings);
			renderer.WriteTo(writer);
		}
		AddPageMeta(pageId, pagePath, navTitle, chapter);
	}

	// /// <summary>
	// /// 添加指定的封面章节。
	// /// </summary>
	// /// <param name="chapter">要添加的封面章节。</param>
	// public void AddCoverChapter(Chapter chapter)
	// {
	// 	// 从当前封面复制封面图片。
	// 	Document coverDoc = (Document)chapter.Document.Clone();
	// 	// 添加标题和作者。
	// 	coverDoc.Children.Add(new Heading(1)
	// 	{
	// 		Children = {
	// 			new Literal(title),
	// 		}
	// 	});
	// 	coverDoc.Children.Add(new Paragraph()
	// 	{
	// 		Children = {
	// 			new Literal(author),
	// 		}
	// 	});

	// 	var pageId = "cover";
	// 	var pagePath = pageId + ".xhtml";
	// 	renderer.Render(pagePath, title, true, coverDoc);
	// 	AddPageMeta(pageId, pagePath, chapter);
	// }

	/// <summary>
	/// 添加指定页面的元数据。
	/// </summary>
	/// <param name="id">页面的 id。</param>
	/// <param name="pageName">页面的名称。</param>
	/// <param name="title">页面的标题。</param>
	/// <param name="chapter">页面的章节。</param>
	private void AddPageMeta(string id, string pageName, string? title = null, string[]? chapter = null)
	{
		metadata.AddManifest(id, pageName, "application/xhtml+xml", true);
		if (title != null)
		{
			navigation.AddNav(pageName, title, chapter);
		}
	}

	/// <summary>
	/// 添加一幅图片。
	/// </summary>
	/// <param name="filePath">图片的文件路径。</param>
	/// <param name="id">图片的标识符。</param>
	/// <param name="title">图片的标题。</param>
	/// <param name="isCover">图片是否是封面。</param>
	/// <returns>图片的路径。</returns>
	public string AddImage(string filePath, string? id, string? title = null, bool isCover = false)
	{
		string imgId = $"image_{id}";
		string extension = Path.GetExtension(filePath).ToLowerInvariant();
		string imgPath = $"images/{id}{extension}";
		if (isCover)
		{
			metadata.AddCover(imgId);
		}
		// 写入元数据。
		metadata.AddManifest(imgId, imgPath, MimeMapping.MimeUtility.GetMimeMapping(filePath));
		// 将图片写入 ZIP 文档。
		using Stream outputStream = archive.CreateEntry(imgPath).Open();
		using FileStream inputStream = new(filePath, FileMode.Open, FileAccess.Read);
		inputStream.CopyTo(outputStream);
		return imgPath;
	}

	/// <summary>
	/// 添加一幅缩略图。
	/// </summary>
	/// <param name="filePath">缩略图的文件路径。</param>
	/// <param name="index">缩略图的序号，用于生成标识符和文件名。</param>
	/// <returns>缩略图在 epub 中的路径；缩略图不存在时返回 <c>null</c>。</returns>
	private string? AddThumbnail(string filePath, int index)
	{
		if (!File.Exists(filePath))
		{
			return null;
		}
		string name = index.ToString("D2", CultureInfo.InvariantCulture);
		string imgPath = $"{ThumbnailFolder}/{name}.jpg";
		string imgId = $"thumb_{name}";
		metadata.AddManifest(imgId, imgPath, "image/jpeg");
		using Stream outputStream = archive.CreateEntry(imgPath).Open();
		using FileStream inputStream = new(filePath, FileMode.Open, FileAccess.Read);
		inputStream.CopyTo(outputStream);
		return imgPath;
	}

	/// <summary>
	/// 完成章节添加。
	/// </summary>
	public void Finish()
	{
		using (var writer = XmlWriter.Create(archive.CreateEntry(MetadataPath).Open(), xmlWriterSettings))
		{
			metadata.WriteTo(writer);
		}
		using (var writer = XmlWriter.Create(archive.CreateEntry(NavigationPath).Open(), xmlWriterSettings))
		{
			navigation.WriteTo(writer);
		}
		archive.Dispose();
		fileStream.Dispose();
	}
}
