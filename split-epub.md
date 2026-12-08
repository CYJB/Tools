# 拆分合订 epub

一个 epub 里装了好几本书（例如各卷合订的轻小说）时，按 epub 自己的目录把它拆成每卷一个 epub。
生成的 epub 与 [pack-epub](./pack-epub.md) 打包出来的**结构、样式完全一致**：同一个 `EPubExporter`、
同一份 [`utils/epub/main.css`](utils/epub/main.css)，`title.xhtml` / `page_01.xhtml` / `metadata.opf` /
`toc.ncx` 的写法都一样。

```powershell
dotnet run split-epub.cs -- "[西尾维新]戏言系列.epub" -o "D:\Downloads\EPUB"
```

输出文件名沿用 pack-epub 的规则：`[作者] 卷名.epub`（作者取 epub 的 `dc:creator`，可以用 `--author` 覆盖）。

## 卷是怎么切出来的

全部信息都来自标准 epub 的目录，不依赖具体的下载工具：

- **顶层目录项就是一卷**（`toc.ncx` 里 `navMap` 的第一层，或 EPUB 3 导航文档里顶层 `<ol>` 的 `<li>`），卷名用它自己的标题。
- 顶层项指向的页面如果**有子项、而且只有标题没有正文**（分卷页 / 扉页），只用来分组，不单独成页。
- 更深一层的条目递归展开，同样跳过「有子项 + 只有标题」的中间页，所以「卷 → 部 → 章」也能拆。
- 同一个页面在目录里出现多次只取第一次。
- **顶层项都没有子项**（普通单本 epub）时，整本当一本书，顶层项就是章节；书脊最前面、标题等于书名的页面（pack-epub 生成的 `title.xhtml`）不会再重复成一章。
- 完全**没有目录**时，按书脊（`spine`）顺序整本处理。
- `--force-split`：即使顶层项都没有子项，也把每个顶层项当作一本书（给目录平铺的合订本用）。

只有目录里出现的页面会进新 epub，封面页、版权页、书脊里的目录页这类不在目录里的页面不会带进来（每本书会重新生成首页和目录）。

## 每本书的内容

| 项目 | 来源 |
|:----:|------|
| 书名 | 卷名（顶层目录标题）；单本时用 `dc:title` |
| 作者 | `dc:creator`，`--author` 可覆盖 |
| 封面 | 该卷第一张图（合订本里每卷「插图」章的第一张就是封面）；单本时优先用 epub 元数据指定的封面 |
| 简介 | 卷首章里标题是「简介」/「内容简介」的那一段之后连续的几段（最多 10 段），移到首页写成 `简介：…`，正文里删掉 |
| 章节 | 目录里的每个条目一页，页首 `<h2>` 是目录标题 |

简介标题可以用 `--summary-heading` 改，例如 `--summary-heading "内容简介,作品简介"`。只在卷首章的前 40 个块里找，避免正文中间的「简介」被误当成书的简介。

## 正文怎么转换

内容文档按 XHTML（合法 XML）解析，块级结构映射到 epub 的页面：

| 源 XHTML | 输出 |
|:--------:|------|
| `<h1>`–`<h6>` | 页首的标题作为页面标题（`<h2>`），正文中间的标题按原层级输出 |
| `<p>` | `<p>`（首行缩进 2em 由 CSS 负责） |
| `<strong>` / `<b>`、`<em>` / `<i>` | `<strong>`、`<em>` |
| `<br/>`（段落内） | `<br/>` |
| `<br/>`（块级，例如 `<div><br/><br/></div>`、`<strong><br/></strong>`） | `<p><br/></p>` 空行 |
| `<img>` | `<figure><img/></figure>`，一页只有一张图时用 `<img class="cover"/>` |
| `<hr/>` | `<hr/>` |
| `<ruby><rb>词</rb><rt>reading</rt></ruby>` | 文本「词（reading）」 |
| `<div>` / `<section>` / `<blockquote>` / `<ol>` / `<ul>` / `<li>` / `<table>` … | 展开成其中的块 |
| `<a>` / `<span>` / `<sup>` / `<sub>` / `<u>` / `<small>` … | 只保留文字 |
| `<script>` / `<style>` / `<ins>` | 丢掉 |

- 图片按原来出现的位置内联，`<img>` 的 `alt` 会写进图片的标题。同一张图在多个页面出现时，每处各存一份（`EPubExporter.AddImage` 不合并重复图片，和 pack-epub 一致）。
- 找不到的图片会跳过，输出里会提示缺了几张。
- 源码里的换行加缩进：中日韩文字和全角标点之间直接去掉，西文之间换成一个空格。

## 生成的 epub 结构（标准 epub 2）

和 pack-epub 完全一样，可以当作「这个仓库产出的 epub 长什么样」的参考：

```
mimetype                 # 第一个条目、不压缩，内容是 application/epub+zip
META-INF/container.xml   # 指向 metadata.opf
metadata.opf             # dc:title / dc:creator / dc:identifier(uuid) / dc:language + manifest + spine
toc.ncx                  # 目录：先书名，再各章
css/main.css             # 样式（utils/epub/main.css）
title.xhtml              # 首页：<h1>书名、作者：…、简介：…、<img class="cover"/>
page_01.xhtml …          # 每章一页，页首 <h2> 章节标题，正文每段一个 <p>，空行是 <p><br/></p>
images/cover.jpeg        # 封面
images/img001.jpeg …     # 正文插图
```

细节：

- 页面 id 是两位序号（`page_01`、`page_02`…），与章节顺序一致；目录是平铺的（一本书一层）。
- `metadata.opf` 用 EPUB 2 的写法（`version="2.0"`、`<spine toc="ncx">`），但现代阅读器都按 EPUB 3 兼容处理。
- 模板 `META-INF/container.xml` 和样式 `css/main.css` 是运行时从 [`utils/epub/`](utils/epub/) 按源码路径读取的，所以发布出来的 exe 仍需要仓库里的这两个文件。

## 输入要求

- zip，且第一个条目是**不压缩**的 `mimetype`，内容是 `application/epub+zip`；
- `META-INF/container.xml` 里有 `rootfile`（EPUB 2 / EPUB 3 都可以）；
- 目录在 `toc.ncx`（`spine@toc` 或 `media-type="application/x-dtbncx+xml"`）里，或者 EPUB 3 的 `properties="nav"` 导航文档里；
- 内容文档是合法的 XHTML：用 `System.Xml.Linq` 解析，`&nbsp;` 这类 HTML 命名实体会先还原成字符（不认识的实体会被丢掉）。

不是这种结构的 epub（例如 `mimetype` 缺失、XHTML 不闭合）会直接报错，不做猜测性修复。

## 用法

`dotnet run split-epub.cs -- <path> [OPTIONS]`

参数：

- `path`：要拆分的 epub 路径。

选项：

- `-o, --output`：输出目录，默认为 epub 所在的目录。
- `--author`：覆盖 epub 里的作者。
- `--summary-heading`：把哪些段落当作简介标题，逗号分隔，默认 `简介,内容简介`。
- `--force-split`：顶层目录项都没有子项时也强制每个顶层项一本书。
- `-s, --silent`：只打印生成的文件路径。

常见用法：

```powershell
# 拆到原 epub 所在目录
dotnet run split-epub.cs -- "戏言系列.epub"

# 拆到指定目录，并覆盖作者
dotnet run split-epub.cs -- "戏言系列.epub" -o "D:\Downloads\EPUB" --author "西尾维新"

# 单个 epub 重新打包（整理结构、重写首页和目录）
dotnet run split-epub.cs -- "某本书.epub" -o out
```

输出会逐本打印章节数、图片数，缺图时会提示：

```
正在拆分 D:\Downloads\EPUB\[西尾维新]戏言系列.epub：11 本
  已生成 ...\[西尾维新] 戏言系列 1 斩首循环—蓝色学者与戏言跟班.epub（13 章，27 图）
```

## 相关模块

- [`utils/epub/exporter.cs`](utils/epub/exporter.cs)：epub 导出器（和 pack-epub 共用）。
- [`utils/epub/importer.cs`](utils/epub/importer.cs)：标准 epub 的读取与页面转换，`EPubReader`（容器、元数据、清单、书脊、`toc.ncx` / 导航文档）、`EPubPage`（页面里的段落 / 图片 / 空行 / 标题）、`EPubImageStore`（把图片解到临时目录）、`EPubPageBuilder`（`EPubPage` → `Cyjb.Markdown.Document`）。以后要从别的 epub 取内容再打包，直接 `#:include utils/epub/importer.cs` 即可。

## 发布为 exe

```powershell
dotnet publish split-epub.cs
```

发布配置写在文件顶部（与 pack-epub 相同：单文件、依赖本机 .NET 10 运行时、Magick.NET 原生库打进包内），默认输出 `artifacts/split-epub/split-epub.exe`。工作区目录带「低完整性」标签，直接在当前目录里发布出来的 exe 可能启动失败或写不了文件，用仓库根目录的 `publish-exe.cmd` 发布到 `%USERPROFILE%\bin` 即可，详见 [AGENTS.md](AGENTS.md)。
