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
| `image` | ImageMagick 封装、图片扩展名与 MagickFormat 映射（`ImageUtils`） |
| `task` | 多线程任务执行与取消辅助（`TaskRun.RunAsync`；没有交互式终端时自动退化成逐行输出） |
| `process` | 外部进程执行（`ProcessRun.RunAsync`），事件式读取输出以支持逐行解析进度，非 0 退出码抛异常，取消时杀掉进程树；可选工作目录和输出编码（7z 走 GBK）。`audiobook`、`convert-media`、`7z`、`calibre` 都走它 |
| `file` | 文件操作工具（封面判断、安全删除、脚本目录、相对路径，`FileUtils`） |
| `console` | 控制台辅助（`ConsoleApp.RunAsyncWithCancellation`，把 Ctrl+C 转换成取消；有单一默认命令和多个子命令两个重载） |
| `http` | HTTP 请求辅助（`HttpUtils.BuildUriQuery` / `GetJsonAsync` / `PostJsonAsync`） |
| `md5` | MD5 计算（`Md5Utils`） |
| `string` | 字符串辅助（`StringUtils.RandomString`） |
| `code-pages` | 字符编码支持（`CodePages.RegisterGBK`） |
| `lrc` | lrc 歌词的解析、时间轴平移与序列化（`Lrc.Parse` / `Lrc.BuildCues` / `Lrc.ToLrc` / `Lrc.ToSrt` / `Lrc.FindSidecarFiles`，`audiobook` 用它把同名 lrc 合进 m4b；单元测试在 [tests/lrc](../tests/lrc/CONTEXT.md)） |
| `auto-decrypt` | 批量解密引擎（`AutoDecryptEngine`：扫描、分卷分组、结构探测、密码猜测、级联），具体实现在子目录 `auto-decrypt/` |

## 子目录

### `epub/` — epub 文件生成

| 文件 | 说明 |
|:----:|------|
| `exporter.cs` | epub 导出器（组装整本书），`EPubExporter` |
| `metadata.cs` | epub 元数据（标题、作者等），`EPubMetadata` |
| `navigation.cs` | epub 导航/目录 |
| `renderer.cs` | epub 页面渲染（HTML 生成） |
| `xml.cs` | XML 工具函数，`EPubXml` |
| `container.xml` | epub 容器模板（静态，运行时按源码路径读取） |
| `main.css` | epub 样式（静态，运行时按源码路径读取） |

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
| `zip-envelope.cs` | ZIP 结构解析（EOCD / 中央目录 / 三种偏移布局）与 WinZip AES 解密（`ZipProbe` / `ZipExtractor` / `CtrDecryptStream`） |
| `units.cs` | 分卷分组、容器签名探测（`UnitScanner` / `ArchiveProber`） |
| `decryptors.cs` | 各种解密手段与注册表（`IDecryptor` / `ZipEnvelopeDecryptor` / `SevenZipDecryptor` / `RarDecryptor`） |
| `passwords.cs` | 密码候选与历史（`PasswordBook`）、配置模型（`AutoDecryptConfig`） |

新增一种加密方式：实现 `IDecryptor` 并加进 `Decryptors.All`，扫描、密码猜测、报告都不用改。
