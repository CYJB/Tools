# tests/novel — 小说解析与 pack-epub 的测试

[`utils/novel/`](../../utils/CONTEXT.md) 的单元测试，加上 `pack-epub.cs` 的命令行端到端测试。

## 运行

```powershell
dotnet test tests/novel/Novel.Tests.csproj
```

全部用例构建之后几秒钟跑完，不需要 ImageMagick 运行时（端到端只走 txt → epub，不处理图片）。

> ⚠️ 在本机工作区里直接跑可能会遇到 testhost 崩溃（`OpenProcess` 报「拒绝访问」）：工作区目录带 Windows「低完整性」标签，`tests/novel/bin` 里的 testhost 也是低完整性，无法打开父进程的句柄。把输出目录挪到工作区外面即可：
>
> ```powershell
> dotnet test tests/novel/Novel.Tests.csproj -p:OutputPath="$env:TEMP\novel-test-out\"
> ```
>
> CI 上没有这个限制。

## 两层测试

- **单元测试**（`TextTests` / `ChapterTests` / `ReaderTests`）：把 `utils/novel/*.cs` 直接编进测试程序集，纯函数直接断言。需要手工列 `<Compile Include>`，因为 `<Features>FileBasedProgram</Features>` 只放开 `#!` / `#:` 指令，**`#:include` 在普通工程里不展开**。
- **命令行端到端**（`CliTests` / `FormatTests`）：`PackEnv` 用 `dotnet build pack-epub.cs -o <临时目录>` 构建出真实的 exe 再调用，然后按 ZIP 打开生成的 epub，断言 `mimetype`、`metadata.opf`、`toc.ncx`、`title.xhtml` 和章节页的内容；`novel-format.cs` 同样构建成 exe 调用，断言改写后的 txt 文本。`PackCollection` 保证整个测试进程只构建一次 exe。

## 文件

| 文件 | 说明 |
|:----:|------|
| `TextTests.cs` | `NovelText.Normalize` / `Clean` / 本地词表：全半角、HTML 实体、广告、垃圾行、分隔线、标点、空白、整词替换（字母整词边界、`words` 先于 `rules`）、规则学习与落盘 |
| `ChapterTests.cs` | `NovelParser.Parse`：章节/卷/章-节两级容器/序/终章/后日谈、简介（同一行和单独标记）、缩进启发式、目录行的空章节、重复标题、数字编号兜底（包括只有序号的 `一 示例`/`十三`/`1`/`1.`）、章节内空行保留规则、强制分行、警告、`NovelBookInfo`（书名/作者/封面查找） |
| `ReaderTests.cs` | `NovelReader.Read`：UTF-8（有无 BOM）、GB18030 兜底、UTF-16 BOM、强制编码 |
| `PackEnv.cs` | 构建一次 `pack-epub.cs` 和 `novel-format.cs`、临时工作目录、带超时的进程调用（避免交互提示让测试挂住） |
| `CliTests.cs` | 单个 txt、批量（不加 `--silent` 也不询问）、`--output` 用于多个任务时报错、`--lexicon` 自定义词表、无章节短篇不显示 h2、分隔线转 `<hr/>`、空行转 `<p><br/></p>`、封面和简介出现在首页 |
| `FormatTests.cs` | `novel-format` 端到端：原地改写的完整文本、`.bak` 备份、章节标题带完整卷名、真空行写成一个空行、`<img src alt>` 转成 `![](...)`、markdown 链接原样保留、`--dry-run` 不动文件、重复运行结果不变 |

## 两个不明显的地方

**端到端测试不加 `--silent` 跑批量**，是为了验证「一次处理多个 txt 时只走确定性规则」——如果实现里误加了交互提示，进程会等输入，`Proc.Run` 的超时会把它判失败，而不是让 `dotnet test` 永远挂着。

**测试不依赖仓库里的 `lexicon.json`**（它被 `.gitignore` 忽略，CI 上没有）。夹具只用普通中文，不触发任何只有本地词表才会处理的混淆写法；广告规则（行内广告和整行垃圾）也在词表里，所以涉及广告的用例自己用 `NovelLexicon.FromConfig` 造一个带 `Ads` 的词表（见 `TextTests.AdLexicon`、`ChapterTests.Parse_RemovesAdsFromChapterTitle`）。
