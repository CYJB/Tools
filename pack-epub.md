# 打包 epub

支持两种输入：

- **漫画**：目录里只有图片时，按图片顺序打包；大图会压缩（原图备份为 `.7z`），也可以自动添加到 Calibre。
- **txt 小说**：把 txt 清洗、按章节拆分成页面后打包，支持去广告、混淆文本还原和交互式优化。

> 反过来，把合订成一个 epub 的多本书拆开用 [split-epub](./split-epub.md)，它生成的 epub 结构和下面说的一样（同一个导出器、同一份样式）。

## 把 txt 打包成 epub

```powershell
dotnet run pack-epub.cs -- "我的小说 - 某作者.txt"
```

会生成同名的 `我的小说 - 某作者.epub`（书名和作者从文件名/正文里识别，写进元数据）。默认会询问书名、作者等，确认后生成。

> 文本清洗、去广告、空行判定、章节识别、书名/作者/简介识别和词表格式都和 `novel-format` 共用，统一写在 [小说 txt 的文本规范](./novel-text.md)，改规则时只改那一份。

### epub 标准格式

和漫画一样复用同一套导出器（[`utils/epub/`](utils/epub/exporter.cs)），`split-epub` 生成的 epub 也是这个结构，改导出器时按这份规范来。生成的 epub 是 **EPUB 2.0**：

```text
mimetype                 # 第一个条目、不压缩，内容只有 application/epub+zip
META-INF/container.xml   # rootfile 指向 metadata.opf
metadata.opf             # 包信息：metadata + manifest + spine
toc.ncx                  # 目录（EPUB 2 的 NCX）
css/main.css             # 主样式，取自 utils/epub/main.css
title.xhtml              # 第一页：书名 / 作者 / 简介 / 封面
page_01.xhtml            # 每个章节一页，编号从 01 起
page_02.xhtml
images/…                 # 封面等图片（有封面时）
thumbs.xhtml             # 漫画的缩略图导航页（只有 --thumbs 时才有），见下文
thumbs/…                 # 缩略图（只有 --thumbs 时才有）
```

| 文件 | 内容 |
|:--|:--|
| `metadata.opf` | `<dc:title>` 书名、`<dc:creator opf:role="aut">` 作者、`<dc:identifier>` 随机 UUID、`<dc:language>zh`；`manifest` 列全部资源（css / ncx / title / 各页 / 图片），`spine toc="ncx"` 按「标题页 → 正文页」排序 |
| `toc.ncx` | `<docTitle>` 书名、`<docAuthor>` 作者；`navMap` 先放书名（指向 `title.xhtml`），再放各章节（指向 `page_NN.xhtml`），有分卷时章节嵌套在卷的 `navPoint` 下面；`dtb:depth` 是实际层级 |
| `title.xhtml` | `<h1>` 书名、`<p class="center">作者：xxx</p>`（没有作者时省略）、简介段落（**只有第一段**带 `简介：` 前缀，后面的直接写 `<p>`）、`<img class="cover" src="images/…">`（没有封面时省略） |
| `page_NN.xhtml` | `<h2>` 章节标题（没有章节标题的短篇不写 `<h2>`，只在 `<title>` 里保留）、每行正文一个 `<p>`、章节内的空行是 `<p><br/></p>`、分隔线是 `<hr/>` |
| `css/main.css` | 正文 `text-indent: 2em`、两端对齐；`h1`/`h2` 居中；`.center` / `.cover` 等辅助类 |
| `thumbs.xhtml` | 缩略图导航页：`<h1>` 书名、`<p class="meta">作者 · 共 N 页</p>`、`<hr/>`、`<div class="grid">` 里每张缩略图是一个 `<a class="thumb" href="page_NN.xhtml">`，只引用 `css/thumbs.css` |
| `css/thumbs.css` | 缩略图导航页专用的样式（网格、等高拼贴），只在生成导航页时打包 |

几点约定：

- 正文里的 `<`、`&` 等会转义，**markdown 不会渲染**——`**粗体**`、`![图](…)` 在书里是原样文本。
- 页面标题（`<title>`）和目录里的文字用**完整标题**（有父级时是「卷名 章名」），目录里显示的是本章自己的标题。
- 章节没有内容时会被丢掉（打一条「忽略空章节」警告），不会生成空页面。

### 简介和封面

简介的写法（`简介：…` 一行，或 `内容简介` 单独一行再跟几段）和识别规则见 [小说 txt 的文本规范](./novel-text.md#书名作者简介)，识别出来放在 epub 首页、和作者在一起，第一段带 `简介：` 前缀。

- **封面**：txt 同目录下，与 txt 同名（`书名 - 作者.jpg`）、与书名同名（`书名.png`），或者叫 `cover.*` / `封面.*` 的图片（`.jpg`、`.jpeg`、`.png`、`.webp`、`.gif`、`.bmp`）会自动作为封面加进 epub，首页里用 `<img class="cover" src="images/cover.jpg" />` 显示（放在简介后面），同时写入 epub 的封面元数据。

### 交互模式与批量模式

- **单个 txt**（且没加 `--silent`）：交互式。
  - 编码不是 UTF-8 时确认编码（可以改选 UTF-8 / GB18030 / GBK / Big5 / UTF-16LE）；
  - 有未还原的拼音时逐行询问（←→ 选择跳过/忽略，回车确认，默认跳过）；
  - 没检测到章节、但发现可疑的标题行时，列出几行问是否按这些行拆分；
  - 确认书名和作者（默认用检测到的值）；
  - 输出文件已存在时确认是否覆盖。
- **批量**（一次处理多个 txt）或加了 `--silent`：只使用确定性规则，不询问任何问题。
- 输出被重定向（例如在脚本/CI 里跑）时终端不算交互式，也会自动退回确定性模式，不会卡在输入上。

### 书名、作者和输出文件名

书名的识别规则（文件名 `[作者] 标题`、`标题 - 作者`、正文第一行书名 / `作者：` 等）见 [小说 txt 的文本规范](./novel-text.md#书名作者简介)。打包这边只关心输出：

- 输出默认**与 txt 同名**（`小说.txt` → `小说.epub`），这也方便和已有的 epub 对照；书名和作者只影响 epub 元数据和标题页。用 `-o/--output` 可以指定完整路径（只能用于单个任务）。
- 同名 epub 已存在时：交互模式会问是否覆盖，批量模式和 `--silent` 直接覆盖。

## 漫画

支持将漫画打包为 epub，并支持将过大的图片压缩到合适大小（原图会备份为 .7z 文件），压缩时使用[压缩图片和视频](./compress-media.md)时的默认配置。

打包漫画时，目录中的非图片文件（例如视频、说明文本）会保持原样，不会被压缩或添加到 epub 中。如果设置自动添加到 Calibre，它们会作为数据文件添加到相应书籍的数据目录内。

### 缩略图导航页（`--thumbs`）

```powershell
dotnet run pack-epub.cs -- myComic --thumbs
```

加上 `--thumbs` 会给漫画生成一个缩略图导航页，列全书所有图片的缩略图，点击缩略图跳到对应页面：

```text
thumbs.xhtml            # 导航页：书名 / 作者·页数 / 缩略图网格，点击跳转
css/thumbs.css          # 导航页专用的样式，只有生成导航页时才打包
thumbs/01.jpg           # 缩略图（原图比例，最长边 320px，没有 EXIF 等附加信息）
thumbs/02.jpg …
```

- 导航页排在**书脊最前面**，打开书先看到全部图片；`toc.ncx` 里也会多一条「目录」指向它。
- 页面是**漫画模式**（只包含图片），因此只对「目录里只有图片」的漫画有效——txt 小说加 `--thumbs` 只会提示一句然后忽略。
- 缩略图只缩小不放大（原图小于 320px 时按原尺寸），JPEG 质量 82，全书 20 页大约 0.5 MB。
- 样式是独立的 `css/thumbs.css`，不影响正文的 `css/main.css`；缩略图按原图比例缩放**到固定大小的格子里**（不裁切），横竖图会在格子里两侧或上下留白，行、列都是对齐的。

## 添加到 Calibre 时的自定义元数据

> 只对漫画设置；txt 小说的 epub 只会作为普通书籍添加。

添加到 Calibre 时，会先添加 epub 拿到书籍 ID，紧接着用 `calibredb set_metadata` 写入下面几个自定义列，**之后**才添加 7z 备份和 data 目录里的其它文件——后两步可能因为超出 Calibre 的大小限制而失败，元数据必须先写进去：

| 列名 | 类型 | 含义 | 不设置的情况 |
|:----:|:----:|------|:------------:|
| `#image_count` | 整数 | epub 中包含的图片数（含封面） | 没有图片，或只有封面 |
| `#video_count` | 整数 | 添加到 data 目录的视频个数 | 没有视频 |
| `#original_size` | 浮点数 | 本书的原始大小，包含所有原始文件（文本、图片、视频以及其它 data 资源），单位 KB（按 1000 计算） | 既没有图片（只有封面）也没有视频 |

`#original_size` 统计的是压缩前的原始大小，并且只在 `#image_count` 或 `#video_count` 有值时才会设置。

> ⚠️ 这三个列需要事先在 Calibre 里创建（首选项 → 界面外观 → 添加自定义列，列名分别填 `image_count`、`video_count`、`original_size`，类型如上表）。列不存在时 `set_metadata` 会失败，此时程序不打印警告、直接继续添加 7z 和 data 文件。

## 用法

`dotnet run pack-epub.cs -- [path] [OPTIONS]`

这是 .NET 10 的[基于文件的应用](https://learn.microsoft.com/zh-cn/dotnet/core/sdk/file-based-apps)，不需要 `.csproj`：文件顶部的 `#:include` 引入 `utils/` 下的共享模块，`#:package` 声明 NuGet 包，包版本由 `Directory.Packages.props` 集中管理。首次运行会还原依赖并编译（几秒钟），之后走构建缓存。

参数：

- `path`：要处理的文件、目录或 txt 文件，默认为当前目录。

选项：

- `-s, --silent`：静默打包，不询问作者和标题，也不做其它交互式优化。
- `-c, --compress`：压缩漫画，减少 epub 尺寸；原图片会压缩为 7z。
- `-t, --thumbs`：给漫画生成缩略图导航页（见[缩略图导航页](#缩略图导航页---thumbs)），只对只包含图片的漫画有效。
- `-a, --auto-add`：自动添加到之前指定的 Calibre 数据库中。
- `--calibre-library`：将 epub 直接添加到指定 calibre 库，支持本地数据库路径，或内容服务器地址。
- `--encoding`：强制 txt 的编码，例如 `utf-8`、`gb18030`、`gbk`、`big5`。不指定时自动识别（BOM → 严格 UTF-8 → GB18030 兜底）。
- `-o, --output`：指定输出的 epub 路径，只在只处理一个文件时有效。
- `--lexicon`：本地词表路径，默认为脚本目录下的 `lexicon.json`（格式见 [小说 txt 的文本规范](./novel-text.md#本地词表)）。

常见用法：

1. 打包单个漫画

```powershell
dotnet run pack-epub.cs -- myComic
```

```
myComic/
├── 01.jpg
├── 02.jpg
└── 03.jpg
```

会将目录内的图片作为漫画页打包，并支持以下特殊用法：

- 支持将 `cover*.jpg`、`0.jpg` 或 `0_*.jpg` 识别为封面，并在目录中添加封面作为标题。
  如 `cover.jpg`，`cover_1B.png`，`0.jpg`, `000.jpg`，`0_1B.jpg` 等均为有效名称。
- 支持将文件名空格后的部分识别为目录标题。
  如 `01 目录.jpg` 会将`目录`作为页面的标题。
- 目录名形如 `[作者] 标题` 时会自动作为 epub 的作者和标题，不用再手工输入。

2. 打包多个漫画 / 多个 txt

```powershell
dotnet run pack-epub.cs -- myBooks
```

```
myBooks/
├── 小说一/
│   └── 小说一 - 作者甲.txt
├── 小说二.txt
└── myComic/
    ├── 01.jpg
    ├── 02.jpg
    └── 03.jpg
```

会分别打包成 `小说一 - 作者甲.epub`、`小说二.epub` 和漫画的 epub。目录里同时有 txt 时优先只打包 txt。

3. 静默打包（不询问作者和标题，配合 `[作者] 标题` 的目录名使用）

```powershell
dotnet run pack-epub.cs -- "[作者] 标题" --silent
```

4. 给单个 txt 指定输出路径（调试时很方便）

```powershell
dotnet run pack-epub.cs -- "小说.txt" --silent --output "D:\out\小说.epub"
```

## 发布为 exe

需要可执行文件时用 `publish`：

```powershell
dotnet publish pack-epub.cs
```

发布配置已经写在文件顶部，所以不用带任何参数：

```csharp
#:property PublishAot=false                            // 反射式 JSON 序列化需要；AOT 会把它关掉
#:property PublishSingleFile=true                      // 打成单文件
#:property SelfContained=false                         // 依赖本机安装的 .NET 10 运行时
#:property RuntimeIdentifier=$(NETCoreSdkRuntimeIdentifier)   // 取当前 SDK 自带的 RID，Windows 上就是 win-x64
#:property IncludeNativeLibrariesForSelfExtract=true   // Magick.NET 的原生库也打进单文件，运行时自解压
#:property DebugType=embedded                          // pdb 内嵌，不产生额外的 .pdb
```

默认输出到 `artifacts/pack-epub/pack-epub.exe`，**就一个文件**，约 28 MB。想换输出目录加 `-o <目录>`。

> ⚠️ 发布到当前工作区目录里（不管是谁发布的），exe 会继承该目录的 Windows「低完整性」标签，会有两种表现：
>
> - 启动阶段直接失败：单文件 exe 启动时要把 Magick.NET 的原生库解压到 `%TEMP%\.net\pack-epub\<hash>`，低完整性进程在里面建不了目录，报 `Failed to create directory [...\.net\pack-epub\<hash>] for extracting bundled files. Error code: 5`。
> - 跑起来之后去改名/删除普通目录里的文件会报 `Access to the path is denied`。
>
> 用管理员终端去掉标签即可（`icacls` 里应该显示 `Medium Mandatory Level`）：
>
> ```powershell
> icacls "<exe 路径>" /setintegritylevel Medium
> ```
>
> 或者把输出目录放到仓库外（如 `-o "$env:USERPROFILE\bin"`）。详见 [AGENTS.md](AGENTS.md)。

> ⚠️ epub 的模板（`utils/epub/container.xml`）、样式（`utils/epub/main.css`）和默认词表（`lexicon.json`）都是按源码路径读取的，所以发布出来的 exe 仍需要能访问仓库里的这些文件，不能只把 exe 拷到别的机器上。

## 测试

```powershell
dotnet test tests/novel/Novel.Tests.csproj
```

覆盖章节划分、文本清洗、编码识别、本地词表的单元测试，以及构建并运行 `pack-epub` 的命令行端到端测试。详见 [tests/novel/CONTEXT.md](tests/novel/CONTEXT.md)。
