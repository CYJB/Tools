日常小工具合集。命令行工具基于 .NET 10 的[基于文件的应用](https://learn.microsoft.com/zh-cn/dotnet/core/sdk/file-based-apps)（`.cs`），Web 工具基于 React + Vite。

## 技术栈

| 层        | 技术 |
|:---------:|------|
| 脚本运行  | [基于文件的应用](https://learn.microsoft.com/zh-cn/dotnet/core/sdk/file-based-apps)（.NET 10, C# `.cs`，`dotnet run <file>`） |
| CLI 框架  | [Spectre.Console.Cli](https://spectreconsole.net/) |
| NuGet 包  | Spectre.Console, Cyjb, OllamaSharp 等（`#:package` 声明，版本由 `Directory.Packages.props` 集中管理） |
| 图片压缩  | ImageMagick（Magick.NET） |
| 视频压缩  | [ffmpeg](https://ffmpeg.org/)（`utils/ffmpeg/` 内自带二进制） |
| Web 前端  | React 19 + TypeScript + Vite + [Shineout](https://sheinsight.github.io/shineout-next/) UI |
| CI/CD     | GitHub Actions → GitHub Pages（`.github/workflows/deploy-web.yml`） |

## 项目结构

```
.
├── audiobook.cs / .md          # 有声书合并成带章节的 m4b，也可编辑元数据和章节
├── auto-decrypt.cs / .md       # 批量解密伪装容器（宿主 + ZIP 信封 / 伪装 mp4 / Apate 伪装）和加密压缩包（7z/RAR 分卷、ZIP 分卷、tar / zstd / LZ4 外壳）
├── calibre-backup.cs / .md     # calibre 书库备份（→百度网盘）
├── compress-media.cs / .md     # 图片/视频压缩
├── convert-media.cs            # 音频转 mp3、图片转 png/jpg
├── convert2utf8.cs             # 文本文件转 UTF-8
├── novel-format.cs / .md       # 按 pack-epub 的规则整理 txt（原地改写，备份为 .bak）
├── novel-text.md               # 小说 txt 的文本规范（清洗、章节划分、词表，两个工具共用）
├── pack-epub.cs / .md          # 漫画 / txt 小说打包 epub
├── split-epub.cs / .md         # 合订 epub 按目录拆成多本
├── pg.cs                       # 按站点生成固定密码
├── recognize-contents.cs / .md # 图片识别书籍目录（ollama）
├── rename.cs                   # 重命名图片/视频
├── Directory.Packages.props    # 中央包管理
├── utils/                      # 共享工具库 → utils/CONTEXT.md
├── web/                        # Web 工具 → web/CONTEXT.md
├── project/                    # .csproj（仅用于 IDE 智能提示）
├── tests/                      # 测试（audiobook/lrc/auto-decrypt/novel）→ tests/*/CONTEXT.md
├── images/                     # 文档图片
├── Tools.sln                   # VS 解决方案
└── omnisharp.json              # OmniSharp 配置
```

## 命令行工具

用 `dotnet run <脚本名>.cs -- [参数]` 运行：文件顶部用 `#:include` 引用 `utils/` 下的共享模块、用 `#:package` 声明 NuGet 包（版本由 `Directory.Packages.props` 集中管理）。每个入口都定义一个继承 `AsyncCommand<T>`（或同步的 `Command<T>`）的 Spectre.Console.Cli 命令类。

| 脚本 | 说明 | 依赖的 utils 模块 |
|:----:|------|:------------------:|
| `pack-epub.cs` | 漫画 / txt 小说打包 epub，小说支持章节划分、格式化、去广告、混淆文本还原，漫画支持压缩、缩略图导航页和自动添加到 Calibre | 7z, calibre, compress, config-holder, epub, file, novel, task, video |
| `novel-format.cs` | 按 pack-epub 处理单个 txt 时的同一套逻辑整理 txt（编码识别、去广告、混淆还原、章节划分），输出「书名 / 作者 / 简介 / 带完整卷名的顶格章节标题 / 两个全角空格缩进的正文」，图片统一成 `![](...)`，原地改写并备份为 `.bak`；词表与 pack-epub 共用 `lexicon.json` | file, novel |
| `split-epub.cs` | 合订 epub 按目录拆成多本（顶层目录项 = 一卷），生成的 epub 与 pack-epub 的格式、样式一致；单本 epub 也可以按同样规则重新打包 | epub, file, image |
| `recognize-contents.cs` | 通过 ollama 大模型识别图片中的目录并重命名文件 | config-holder |
| `rename.cs` | 重命名目录里的图片和视频，可选把文件数、总大小加到目录名后 | image, video |
| `convert-media.cs` | 把 flac/wav/wv 转成 320Kbps mp3，jp2/heic/webp 转成 png（`--image-format jpg` 可转 jpg） | file, task, video |
| `convert2utf8.cs` | 把 txt 文本转换成 UTF-8 编码 | file, task |
| `pg.cs` | 按「主密码 + 站点」生成固定密码，站点配置在 `pg.config.json` | config-holder |
| `calibre-backup.cs` | 将 calibre 书库加密压缩并备份到百度网盘（`restore` 恢复书库、`clear-history` 清理历史记录） | 7z, baidu-pan, config-holder, md5, string |
| `compress-media.cs` | 根据分辨率压缩图片和视频 | compress, console, task |
| `audiobook.cs` | 把目录下的音频合并成带章节的 m4b（`merge`，同名 lrc 一起写进容器），也可以查看（`info`）、导出（`export`）和修改（`apply`）元数据与章节 | console, file, lrc, process, task, video |
| `auto-decrypt.cs` | 扫描目录，按结构挑解密方式（ZIP 信封/伪装 mp4 的 WinZip AES、ZipCrypto、ZIP 分卷/`.z01` 老式分卷、Apate 伪装还原、7z/RAR 及分卷、tar 外壳），用命令行或历史密码猜；解出来的内层容器可按 `-d` 级联，解完一层就删掉中间产物（源文件不动），结果目录会压平（单目录结果直接提到 `_decrypted` 下）；历史密码带成功使用次数，超过 `MaxPasswords`（默认 100）按 LRU 淘汰 | 7z, file, config-holder + `utils/auto-decrypt/` |

入口只需要 `#:include` 直接依赖的模块，间接依赖由各模块自己 `#:include`（因此同一个文件可能被多次引入，编译时的 CS2002 警告属正常现象）。详见 [utils/CONTEXT.md](utils/CONTEXT.md)。

`#:include` 需要 **.NET SDK 10.0.300 或更高版本**。该指令本身从 10.0.300 起已转正，但被引用的模块自己开头也写着 `#!` / `#:package`，这类「传递指令」仍是实验特性，要靠 `ExperimentalFileBasedProgramEnableTransitiveDirectives` 打开——这里已经配在 `Directory.Packages.props` 里了，SDK 10.0.302 实测不打开会报「这是一项实验性功能」。SDK 太旧时会报 `错误: 无法识别的指令 'include'`。

各入口的 `#:property RuntimeIdentifier=$(NETCoreSdkRuntimeIdentifier)` 取当前 SDK 自带的 RID（win-x64 的 SDK 就是 `win-x64`，osx-arm64 的就是 `osx-arm64`），所以 Windows 上的发布产物与写死 `win-x64` 时完全一致，而在 mac 上可以直接 `dotnet run <脚本>.cs -- [参数]` 跑起来做开发调试，不用再加 `-p:RuntimeIdentifier=`。注意用了 `Magick.NET-Q8-x64` 的工具（`compress-media`、`convert-media`、`pack-epub`）在非 Windows 上只能编译、不能真正处理图片，因为那个包只带 win-x64 的原生库。

`project/` 下的 `.csproj` 只用于 IDE 智能提示，不参与 `dotnet run`：用 `<Features>FileBasedProgram</Features>` 放开 `#!` / `#:` 指令，包版本交给 `Directory.Packages.props` 集中管理。

## 测试

四个 xUnit 测试工程：

```powershell
dotnet test tests/audiobook/Audiobook.Tests.csproj     # audiobook 端到端，需要 ffmpeg，约 1 分半
dotnet test tests/lrc/Lrc.Tests.csproj                 # utils/lrc.cs 单元测试，不需要 ffmpeg，不到 1 秒
dotnet test tests/auto-decrypt/AutoDecrypt.Tests.csproj # 解密逻辑（夹具） + 命令行，需要 7z 和 SDK 10.0.300+
dotnet test tests/novel/Novel.Tests.csproj             # 小说章节划分/文本清洗单元测试 + pack-epub / novel-format 命令行端到端，约 15 秒
```

**在本机这样直接跑会失败**（testhost 一启动就崩，连用例都没跑到），原因是工作区的低完整性标签，绕法见下面「在工作区里跑 `dotnet test` 的坑」。上面的命令在 CI 和普通目录里是对的。

`tests/audiobook` 是**端到端**测试：夹具用 `dotnet build audiobook.cs -o <临时目录>` 构建出真实的可执行文件再调用，而不是把源码编进测试程序集（`audiobook.cs` 有顶层语句，一个程序集里只能有一份）。ffmpeg 优先用 `utils/ffmpeg/` 下自带的，找不到时回退到 PATH，所以在 Windows 和 macOS 上都能跑。详见 [tests/audiobook/CONTEXT.md](tests/audiobook/CONTEXT.md)。

`tests/lrc` 简单得多：`utils/lrc.cs` 直接编进测试程序集（靠 `<Features>FileBasedProgram</Features>` 放开文件顶部那些 `#!` / `#:` 指令，`#:include` 不展开，所以 `code-pages.cs` 也要手工列出来），纯函数直接断言。详见 [tests/lrc/CONTEXT.md](tests/lrc/CONTEXT.md)。

`tests/auto-decrypt` 两层都有：结构解析、AES 解密、分卷分组直接编进测试程序集，对着提交进仓库的小夹具断言；参数解析、退出码、配置落盘则用 `dotnet build auto-decrypt.cs` 出来的真实 exe 验证。夹具由 `fixtures/generate.ps1` 用 7z 生成（`-tzip -mem=AESxxx` 产出 WinZip AES），不需要手工维护二进制。详见 [tests/auto-decrypt/CONTEXT.md](tests/auto-decrypt/CONTEXT.md)。

给这个仓库写测试时有三个坑：

- **断言消息内容要先折叠空白**。Spectre 会按控制台宽度折行，输出被重定向时同样会折，于是「不是 m4b 容器」这种短语可能被拆到两行，直接 `Assert.Contains` 就匹配不上。用 `Text.Flat()` 或 `ProcessResult.FlatOutput`。反过来，`info --json` 那种机器可读的输出绝不能走 `AnsiConsole.WriteLine`（它还会把 JSON 里的 `[ ]` 当 markup 解析），必须走原始 stdout。
- **输出编码**。.NET 在没有控制台（输出被重定向）时会退回系统 ANSI 代码页，简体中文下是 GBK，于是子进程写出的中文和测试按 UTF-8 解码的结果对不上，所有断言中文的用例都会失败。`audiobook.cs` 因此在 `Console.IsOutputRedirected` 时显式把 `Console.OutputEncoding` 设成 UTF-8（交互式终端里保持系统代码页），测试侧固定按 UTF-8 解码。
- **测试不能并行**。它们共享一个工作区目录，合并产物就放在素材目录旁边。`TestEnv.cs` 顶部有 `[assembly: CollectionBehavior(DisableTestParallelization = true)]`。

## 在工作区里跑 `dotnet test` 的坑（重要）

**症状**：`dotnet test` 连用例都没跑到就报

```text
源"…\bin\Debug\net10.0\X.Tests.dll"的 Testhost 进程已退出，但出现错误: Process path: …\testhost.exe
Unhandled exception. System.ComponentModel.Win32Exception (5): 拒绝访问。
   at System.Diagnostics.ProcessManager.OpenProcess(Int32 processId, Int32 access, Boolean throwIfExited)
   at System.Diagnostics.Process.GetOrOpenProcessHandle()
   at System.Diagnostics.Process.EnsureWatchingForExit()
   at System.Diagnostics.Process.set_EnableRaisingEvents(Boolean value)
   at Microsoft.VisualStudio.TestPlatform.PlatformAbstractions.ProcessHelper.SetExitCallback(Int32 processId, Action`1 callbackAction)
   at Microsoft.VisualStudio.TestPlatform.TestHost.DefaultEngineInvoker.SetParentProcessExitCallback(...)
```

**原因**：跟测试工程、包版本、SDK 版本都无关，是工作区那个「低完整性」标签的连锁反应（标签的来源见下一节）。

1. `bin/` 里的 `testhost.exe` 是新建文件，继承了工作区的低标签（`icacls` 里是 `Mandatory Label\Low Mandatory Level:(I)(NW)`），于是 **testhost 以低完整性启动**；
2. testhost 的 `Main` 第一件事是 `Process.GetProcessById(parentPid).EnableRaisingEvents = true`，也就是用 `PROCESS_QUERY_INFORMATION` 打开**父进程** `vstest.console`（由 shell 启动的 `dotnet.exe`，中完整性）；
3. 按 Windows 的强制完整性策略，低完整性进程对更高完整性的进程**要不来 `PROCESS_QUERY_INFORMATION`**，`OpenProcess` 直接返回 `ERROR_ACCESS_DENIED`（5），异常没人接，testhost 在发现/执行任何用例之前就死掉。

所以**四个测试工程、包括一行都没改的，都会这样**。同一次探针实测，低完整性进程对中完整性父进程：`SYNCHRONIZE` 能开、`PROCESS_QUERY_LIMITED_INFORMATION` 能开，**只有 `PROCESS_QUERY_INFORMATION` 报 5**。

**绕法**（实测有效）：让 `testhost.exe` 生成在工作区之外，`obj/` 留在原地不影响：

```powershell
$out = "$env:TEMP\dsh-test\bin\"
dotnet test tests/lrc/Lrc.Tests.csproj "-p:BaseOutputPath=$out"
```

换成普通目录（如 `"$env:USERPROFILE\dsh-test\bin\"`）也行；把整个仓库复制到 `%TEMP%` 之类的普通目录再跑同样有效（同一份工程复制过去 39/39 通过）。**不要**为了这个去改测试代码。

想一劳永逸地把工作区改回中完整性，需要**管理员**终端（普通 token 里 Administrators 是 deny-only，也没有 `SeRelabelPrivilege`）：

```powershell
icacls "<工作区根目录>" /setintegritylevel "(OI)(CI)Medium" /T
```

`(OI)(CI)Medium` 这个参数**必须加引号**：PowerShell 会把没加引号的 `(OI)` 当成子表达式去解析，直接报 `无法将"OI"项识别为 cmdlet`（用反引号转义成 `` `(OI`)(CI)Medium `` 也行，但引号更好读）。

但下次会话沙箱对这个目录做 `workspace-write` 授权时，会检查标签是不是它要的那个 Low ACE，不是就**再打回 Low**，所以这只对「不跑沙箱的时段」有效——下一节那些发布 exe 的现象也是同一个标签，会一起好转、一起复发。

## 在工作区发布 exe 的坑（重要）

当前工作区目录带 Windows「低完整性」标签（`Mandatory Label\Low Mandatory Level`，`(OI)(CI)` 向下继承），这是会话沙箱在 `workspace-write` 授权时给整个可写根打的（`dotnet test` 的 testhost 崩在同一个标签上，见上一节）。**在工作区目录里 `dotnet publish` 出来的 exe 会继承该标签，不管是谁发布的**，Windows 会据此把进程按低完整性启动，于是：

- 去改名/删除工作区之外的普通目录（例如下载目录）里的文件会失败，报 `Access to the path is denied`（ProcMon 里是 `CreateFile ... Desired Access: <含 Delete> ...` → `ACCESS DENIED`），即使那些文件的 ACL 完全正常。
- 发布成单文件、并且把原生库打进包里的 exe（如 `pack-epub.cs` 的 `IncludeNativeLibrariesForSelfExtract=true`）会**直接启动失败**：它启动时要把原生库解压到 `%TEMP%\.net\<exe 名>\<hash>`，而 `%TEMP%\.net` 是普通（中完整性）目录，低完整性的进程在里面建目录会被拒绝，报 `Failed to create directory [...\.net\<exe 名>\<hash>] for extracting bundled files. Error code: 5`（5 = 拒绝访问）。

所以：

- **首选**：用工作区根目录的 `publish-exe.cmd`（内部转 `publish-exe.ps1`）发布，它默认输出到 `$env:USERPROFILE\bin`，发布后逐个用 `icacls` 检查 exe 的完整性级别，级别不对就打印需要手动执行的命令（脚本不自己提权）：
  ```powershell
  .\publish-exe.cmd                 # 发布所有 .cs 到 %USERPROFILE%\bin
  .\publish-exe.cmd -SkipPublish    # 只检查已有 exe
  .\publish-exe.cmd -Name calibre-backup -OutDir "<输出目录>"
  ```
  本机对未签名脚本限制较严：直接 `.\publish-exe.ps1` 会报「未对文件进行数字签名」（`Get-ExecutionPolicy` 显示 RemoteSigned 也会被拒，传 `-ExecutionPolicy Unrestricted` 同样不行，**只有 `Bypass` 能跑**），所以用 `.cmd` 包一层；手动等价写法是 `powershell -NoProfile -ExecutionPolicy Bypass -File .\publish-exe.ps1`。
  想把 exe 放回工作区直接运行：脚本**默认会把 exe 复制回当前目录**（覆盖同名文件），复制完重新检查完整性。规律是：覆盖已存在的同名文件会保留它原有的标签（Medium 还是 Medium，因为 `CopyFile` 是截断写入不是删除重建）；**当前目录原本没有同名 exe 时属于新建，会继承工作区的低标签变成 Low**，这时脚本会打印 `icacls "<路径>" /setintegritylevel Medium`（需管理员终端手动执行）。只发布到 `%USERPROFILE%\bin`、不复制回来时加 `-NoCopyBack`：
  ```powershell
  .\publish-exe.cmd                  # 发布到 %USERPROFILE%\bin 并复制回当前目录
  .\publish-exe.cmd -NoCopyBack      # 只发布，不复制回来
  .\publish-exe.cmd -SkipPublish     # 不重新编译，只复制/检查
  ```
- 或者**发布完手工去掉标签**（把标签从低改回中需要提升的权限，用管理员终端）：
  ```powershell
  icacls "<exe 路径>" /setintegritylevel Medium
  ```
- 或者把发布输出放到工作区之外，在普通目录里新建/复制的文件不会带这个标签：
  ```powershell
  dotnet publish pack-epub.cs -o "$env:USERPROFILE\bin"
  ```
- 注意新文件的标签是 `min(发布进程的完整性, 输出目录的完整性)`：在受限/沙箱终端里发布，即使输出到普通目录，产物也是 Low。
- 没有管理员权限时的临时绕法：用 `$env:DOTNET_BUNDLE_EXTRACT_BASE_DIR` 把单文件 exe 的解压目录指到可写位置，但那不解决写 epub 到普通目录的问题，标签最终还是得改。

自查：`icacls <文件>` 里出现 `Mandatory Label\Low Mandatory Level` 就是中招（正常的 exe 是 `Medium Mandatory Level`）；`whoami /groups | findstr Mandatory` 可以看当前进程自己的完整性级别。
