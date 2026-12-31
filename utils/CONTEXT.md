# utils/ — 共享工具库

各命令行工具都是 .NET 10 的[基于文件的应用](https://learn.microsoft.com/zh-cn/dotnet/core/sdk/file-based-apps)，通过 `#:include` 引用此目录下的共享模块。

每个 `.cs` 文件都是独立的编译单元，会 `#:include` 自己依赖的模块，所以入口只需要引用直接依赖的模块。成员都放在静态类里（如 `SevenZ`、`Compress`、`FileUtils`、`ImageUtils`、`TaskRun`、`ProcessRun`、`VideoUtils`、`ConsoleApp`、`CodePages`、`Lrc`、`BaiduPan`）。

## 模块列表

| 模块 | 说明 |
|:----:|------|
| `config-holder` | JSON 配置文件持久化（`ConfigHolder<T>`），默认读写同名 `.config.json` |
| `compress` | 图片和视频压缩核心逻辑（`Compress.GetTasksAsync`，被 `compress-media` 和 `pack-epub` 共用） |
| `7z` | 7z 命令行封装（`SevenZ.Compress`，加密压缩/分卷） |
| `calibre` | Calibre 数据库和内容服务器交互 |
| `baidu-pan` | 百度网盘接入（`BaiduPan`，具体实现在子目录） |
| `video` / `ffmpeg` | [Xabe.FFmpeg](https://github.com/tomaszzmuda/Xabe.FFmpeg) 封装、视频扩展名、ffmpeg/ffprobe 路径（`VideoUtils.FFmpegPath`，按平台选择 `ffmpeg.exe` 或 `ffmpeg`） |
| `image` | ImageMagick 封装、图片扩展名与 MagickFormat 映射、缩略图生成（`ImageUtils`） |
| `task` | 多线程任务执行与取消辅助（`TaskRun.RunAsync`；没有交互式终端时自动退化成逐行输出） |
| `process` | 外部进程执行（`ProcessRun.RunAsync`），事件式读取输出以支持逐行解析进度，非 0 退出码抛异常，取消时杀掉进程树；可选工作目录和输出编码（7z 走 GBK）。`audiobook`、`convert-media`、`7z`、`calibre` 都走它 |
| `file` | 文件操作工具（封面判断、安全删除、脚本目录、相对路径，`FileUtils`） |
| `console` | 控制台辅助（`ConsoleApp.RunAsyncWithCancellation`，把 Ctrl+C 转换成取消；有单一默认命令和多个子命令两个重载） |
| `http` | HTTP 请求辅助（`HttpUtils.BuildUriQuery` / `GetJsonAsync` / `PostJsonAsync`） |
| `md5` | MD5 计算（`Md5Utils`） |
| `string` | 字符串辅助（`StringUtils.RandomString`） |
| `code-pages` | 字符编码支持（`CodePages.RegisterGBK`） |
| `lrc` | lrc 歌词的解析、时间轴平移与序列化（`Lrc.Parse` / `Lrc.BuildCues` / `Lrc.ToLrc` / `Lrc.ToSrt` / `Lrc.FindSidecarFiles`，`audiobook` 用它把同名 lrc 合进 m4b；单元测试在 [tests/lrc](../tests/lrc/CONTEXT.md)） |
| `novel` | txt 小说的编码识别、文本清洗、章节划分和本地词表（`NovelReader` / `NovelText` / `NovelParser` / `NovelLexicon`），具体实现在子目录 `novel/`，`pack-epub` 用它把 txt 打包成 epub，`novel-format` 用它原地整理 txt；规则说明统一写在根目录的 [novel-text.md](../novel-text.md) |
| `auto-decrypt` | 批量解密引擎（`AutoDecryptEngine`：扫描、分卷分组、结构探测、密码猜测、级联），具体实现在子目录 `auto-decrypt/` |

## 子目录

### `epub/` — epub 文件的读写

`pack-epub`（只写）、`split-epub`（读 + 写）的子目录实现。写出来的结构和样式就是本仓库的「标准 epub」：
`mimetype` → `META-INF/container.xml` → `metadata.opf` / `toc.ncx` / `css/main.css` / `title.xhtml` /
`page_01.xhtml`… / `images/`，有缩略图导航页时再加 `thumbs.xhtml` / `css/thumbs.css` / `thumbs/`，细节见 [split-epub.md](../split-epub.md)。

| 文件 | 说明 |
|:----:|------|
| `exporter.cs` | epub 导出器（组装整本书），`EPubExporter`、`ThumbnailItem` |
| `importer.cs` | 标准 epub（EPUB 2/3）的读取与页面转换：`EPubReader` 解析容器 / 元数据 / 清单 / 书脊 / `toc.ncx` 或导航文档，`EPubPage` + `EPubBlock` 是页面里的段落 / 图片 / 空行 / 标题，`EPubImageStore` 把图片解到临时目录，`EPubPageBuilder` 把页面转成 `Cyjb.Markdown.Document` 交给 `EPubExporter` |
| `metadata.cs` | epub 元数据（标题、作者等），`EPubMetadata` |
| `navigation.cs` | epub 导航/目录 |
| `renderer.cs` | epub 页面渲染（HTML 生成） |
| `xml.cs` | XML 工具函数，`EPubXml` |
| `container.xml` | epub 容器模板（静态，运行时按源码路径读取） |
| `main.css` | epub 样式（静态，运行时按源码路径读取） |
| `thumbs.css` | 缩略图导航页的样式：固定格子的缩略图网格（静态，只在 `EPubExporter.AddThumbnailPage` 时读取并打包） |

`importer.cs` 自己 `#:include exporter.cs`（`Cyjb.Markdown` 由后者声明），所以引用它时不要再声明这个包。

### `novel/` — txt 小说解析

`pack-epub` 的子目录实现。

| 文件 | 说明 |
|:----:|------|
| `lexicon.cs` | 本地词表（混淆文本还原规则、整词替换表、忽略列表、广告规则），`NovelLexicon`；词表文件在仓库根目录的 `lexicon.json`，不进 git |
| `text.cs` | 单行文本清洗：全半角、HTML 实体、标点、空白，`NovelText`（广告——行内片段和整行垃圾——按词表的 `ads` 删，没词表就不删） |
| `chapters.cs` | 章节划分、书名/作者检测，`NovelParser` / `NovelBookInfo` |
| `reader.cs` | 编码识别（BOM / 严格 UTF-8 / GB18030 兜底）与按行拆分，`NovelReader` |

### `baidu-pan/` — 百度网盘 API

入口为 `baidu-pan.cs`，子目录存放具体实现。

| 文件 | 说明 |
|:----:|------|
| `access-token.cs` | OAuth 设备码授权与 token 刷新（`BaiduPanAuth`） |
| `defines.cs` | API 常量与数据结构（`BaiduPanFileInfo` 等） |
| `error.cs` | errno 到异常的转换（`BaiduPanError`） |
| `list-query.cs` | 文件列表查询参数（`BaiduPanListQuery`） |
| `upload-context.cs` | 分块上传（`UploadContext`） |

### `ffmpeg/` — ffmpeg 二进制及参考

包含 `ffmpeg.exe`、`ffprobe.exe`（Windows 二进制）、`ffmpeg`、`ffprobe`（macOS arm64 二进制，供本机开发测试）和 `ffmpeg.md`（常用命令速查）。`VideoUtils` 按平台选择带不带 `.exe` 后缀的那一组。

### `json/` — JSON 辅助

| 文件 | 说明 |
|:----:|------|
| `bool-converter.cs` | 把 null、字符串、数字都当作 bool 读取的转换器（`BooleanJsonConverter`） |

### `auto-decrypt/` — 批量解密

入口为 `auto-decrypt.cs`，子目录存放具体实现。

| 文件 | 说明 |
|:----:|------|
| `zip-envelope.cs` | ZIP 结构解析（EOCD / 中央目录 / 绝对·相对·混合偏移，以及 ZIP64 的「记录 + 定位器」）、WinZip AES 与 ZipCrypto 解密、分卷拼接流（`ZipProbe` / `ZipExtractor` / `CtrDecryptStream` / `ConcatenatedStream`，PKZIP 老式分卷按中央目录里的卷号 + 卷内偏移定位）、成员名编码（UTF-8 标志位优先，否则 GBK / GB18030） |
| `apate.cs` | Apate v1.x 伪装文件的识别与还原（`ApateDetector`：尾巴 4 字节面具长度 + 反序原文件头翻回来，按已知文件签名确认、猜扩展名，流式还原，不需要密码） |
| `units.cs` | 分卷分组（序号段可夹别的字符、级联时允许跨目录成组，以及 `.z01`…`.zip` 的 PKZIP 老式分卷）、容器签名探测（`UnitScanner` / `ArchiveProber`；7z / RAR / ZIP 看文件头，tar 的 magic 在第 257 字节处，zstd / LZ4 看帧头并先跳过跳过帧，Apate 看尾巴） |
| `decryptors.cs` | 各种解密手段与注册表（`IDecryptor` / `ZipEnvelopeDecryptor` / `SplitZipDecryptor` / `SpannedZipDecryptor` / `ApateDecryptor` / `SevenZipDecryptor` / `RarDecryptor`，以及本身不加密的外壳 `UnencryptedShellDecryptor`：`TarDecryptor` / `ZstdDecryptor` / `Lz4Decryptor`） |
| `passwords.cs` | 密码候选与历史（`PasswordBook`：最近成功用过的在前，带使用次数，超上限按 LRU 淘汰）、配置模型（`AutoDecryptConfig` / `PasswordUsage` 及其 JSON 转换器，兼容老配置的纯字符串数组） |

新增一种加密方式：实现 `IDecryptor` 并加进 `Decryptors.All`，扫描、密码猜测、报告都不用改。

引擎按层推进（见 `AutoDecryptEngine.RunAsync`）：一层全解完再把产物重新分组、挑出容器当下一层，
这样「两个伪装 mp4 各装一卷」才能跨目录凑成一组；临时文件写在输出目录的上一层，不占系统盘的 `%TEMP%`。
跑完还有一遍 `Flatten`：把套娃留下、只剩一个子目录的中间层压掉，最终内容是一层目录时直接提到输出根目录下
（重名加序号），报告里的输出路径跟着改；只动本次运行建出来的目录，压缩包自己的目录结构不碰。
ZIP 分卷（`SplitZipDecryptor` / `SpannedZipDecryptor`）连临时文件都不用：`ConcatenatedStream` 把几卷接成
一条可定位的流直接解；PKZIP 老式分卷（`.z01`…`.zip`）的成员偏移是相对各自卷的，靠 `ConcatenatedStream`
给出的卷起点换算，Apate 伪装（`ApateDecryptor`）还原出来的文件照常交给下一层探测。
