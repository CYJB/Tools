# tests/auto-decrypt — auto-decrypt 的单元 / 命令行测试

[xUnit](https://xunit.net/) 测试。分两层：

- **单元层**把 `utils/auto-decrypt/*.cs` 直接编进测试程序集（和 [tests/lrc](../lrc/CONTEXT.md) 一样），
  对着夹具断言 ZIP 结构、偏移布局、AES 解密、分卷分组；
- **命令行层**用 `dotnet build auto-decrypt.cs` 构建出真实的可执行文件再调用（和 [tests/audiobook](../audiobook/CONTEXT.md) 一样），
  验证参数解析、退出码和配置落盘。

```powershell
dotnet test tests/auto-decrypt/AutoDecrypt.Tests.csproj
```

## 夹具

`fixtures/` 下都是几 KB 的小文件，跟着仓库提交，用 `fixtures/generate.ps1` 可以重新生成
（需要 PATH 上有 `7z`；`disguise/mp4-rar.mp4` 还需要 WinRAR 的 `Rar.exe`，没有就跳过那一个）。
ZIP 的 AES 信封由 7-Zip 的 `-tzip -mem=AESxxx` 生成，是独立实现，不是拿被测代码自己造数据；
脚本再按需要平移 ZIP 内部偏移，模拟三种真实布局。`disguise/` 下的伪装 mp4 是脚本把 7-Zip 生成的
普通 ZIP 改写成 ZIP64 形态（占位大小 + ZIP64 扩展字段 + ZIP64 记录/定位器）、再拼上假 mp4 宿主和
尾部垃圾，这样几 KB 就能覆盖真实文件里那些「中央目录不在 `EOCD - cdSize` 上」的坑。
`tar/volumes.tar` 就是 `7z a -ttar` 把 `volumes/secret.7z.00N` 打进去，对应「tar 外壳 + 加密分卷」的资源；
`tar/v7.tar` 是把 `7z a -ttar` 的结果**抹掉 magic、按 V7 规则重算校验和**之后的样子——老式工具打出来的包
257 字节处全是 0，探测只能靠校验和。`compressed/` 下是纯压缩外壳：`001.jpg.zst` 由 `7z a -tzstd` 把加密 7z
压成（名字故意叫 jpg，对应真实资源里那种误导），`volumes.tar.lz4` 由 `7z a -tlz4` 压 `tar/volumes.tar`。
这两段需要带 zstd / LZ4 编码的 7z（官方从 24.01 起有 zstd，LZ4 要 7-Zip ZS / NanaZip），没有就跳过；
另外 7-Zip ZS 22.01 给这两种格式传 `-mtm=off` 会报「参数错误」，所以生成时没带 $stamp。
`apate/` 夹具由脚本按 Apate 的布局直接拼出来（面具头 + 主体 + 反序原文件头 + 4 字节长度）；
`spanned/` 夹具是把 7-Zip 生成的普通 ZIP 改写成老式分卷：首卷补 4 字节分卷标记、按成员局部头边界切卷、
中央目录每条写上「起始卷号 + 相对该卷的偏移」、EOCD 的中央目录偏移改成相对该卷。

| 夹具 | 覆盖点 |
|:----:|--------|
| `envelope/aes256.pdf` | 宿主 + AES-256 信封，偏移是文件绝对偏移，EOCD 之后还有 PDF 尾巴 |
| `envelope/aes128.jpg` | 宿主 + AES-128 信封，偏移是 ZIP 内部相对偏移，成员是 DEFLATE |
| `envelope/plain.pdf` | 未加密信封（不需要密码） |
| `envelope/mixed.pdf` | 只给 EOCD 打了补丁，条目偏移对不上 → 走物理扫描兜底 |
| `envelope/nested.pdf` | 信封里装着一个加密 7z → 级联解密 |
| `volumes/plain.7z.001..002` | 未加密 7z 分卷（标准命名） |
| `volumes/secret.7z.001..002` | 加密 + 加密文件名的 7z 分卷 |
| `renamed/folder.001.txt..002.txt` | 改名后的分卷，必须先拼接才能解 |
| `disguise/mp4-zip64.mp4` | 伪装 mp4 + ZIP64 的 ZIP：条目大小是占位值、EOCD 前有 76 字节的 ZIP64 尾巴 |
| `disguise/split-001.mp4` / `split-002.mp4` | 两个伪装 mp4 各装一卷，解出来是同一个 7z 的 `231867.7z.00山1` / `231867.7z.002` |
| `disguise/mp4-rar.mp4` | 伪装 mp4 + 尾部拼接的 RAR（签名后面还有垃圾） |
| `tar/volumes.tar` | 第一层无密码的 tar，里面是加密的 7z 分卷（`553.tar` 那种资源的形态） |
| `tar/v7.tar` | 老式 V7 tar（257 字节处没有 ustar magic，只能靠头部校验和认） |
| `compressed/001.jpg.zst` | zstd 外壳，摊开是名字骗人的加密 7z（`001.jpg` 其实是 7z） |
| `compressed/volumes.tar.lz4` | LZ4 外壳，摊开是 tar、tar 里是加密的 7z 分卷（级联三层） |
| `zipcrypto/zipcrypto.zip` | 传统 ZipCrypto：一个 STORED、一个 DEFLATE 成员 |
| `splitzip/outer.zip` | ZipCrypto 外壳里装着「被切成两段的 zip」（外壳 + ZIP 分卷两级套） |
| `spanned/archive.z01` / `.z02` / `.zip` | PKZIP 老式分卷：首卷带 4 字节标记，中央目录按「卷号 + 卷内偏移」记录 |
| `apate/disguised.mp4` | Apate 伪装的自定义面具（原文件是 ZipCrypto ZIP） |
| `apate/short.mp4` | Apate 伪装且原文件比面具短（整个原文件反序贴在面具后） |
| `apate/chain.mp4` | Apate → ZipCrypto ZIP → PKZIP 老式分卷 的三层套娃 |

## 几个不明显的地方

**`AesKeySize` 是盐长度的两倍。** AES-128/192/256 的盐分别是 8/12/16 字节，PBKDF2 要派生出
`2 * 密钥长度 + 2` 字节（密钥 + MAC 密钥 + 2 字节口令校验）。写成「盐 + 8」会得到 24 字节密钥，
口令校验必然对不上——`ZipEnvelopeTests.DerivesAesKeySizeFromSalt` 就是钉这个的。

**ZipCrypto 的密钥更新走的是「不做取反」的 CRC32 查表。** `Crc32.Update` 是算文件完整性用的
（先取反、算完再取反），ZipCrypto 要的是 `table[(key ^ value) & 0xFF] ^ (key >> 8)`，所以单独有个
`Crc32.UpdateKey`；写错的话口令校验字节永远对不上。

**偏移修正量统一按「实际中央目录位置 - EOCD 记录的位置」算。** 为 0 说明记的是绝对偏移，
不为 0 说明记的是相对偏移；两者都对不上时（旧工具只给 EOCD 打了补丁）才退回按
`PK\x03\x04` + 文件名字节物理扫描，`FallsBackToPhysicalScan` 覆盖这条兜底路径。

**ZIP 分卷不落临时文件。** `ConcatenatedStream`（`RandomAccess` 按偏移读）把几卷接成一条可定位的流，
`ZipProbe.TryRead(Stream, length)` + `ZipExtractor.Extract(envelope, Stream, ...)` 直接在流上解析解密；
测 `outer.zip` 的那条用例同时覆盖了「外壳解密 → 跨层分组 → 分卷拼接 → 再解一层」。

**ZIP64 的中央目录不在 `EOCD - cdSize` 上。** 56 字节的 ZIP64 记录 + 20 字节的定位器夹在中央目录和
EOCD 之间，所以候选位置多了一个 `EOCD - 76 - cdSize`；记录本身先按「就在定位器前面」找，再退回定位器
里记的偏移（那个偏移可能是相对 ZIP 起点的）。`ReadsZip64DisguisedMp4` 钉的是这条路径。

**级联要按层分组，不能一个单位解完就往下解。** 伪装 mp4 各装一卷时，两卷解出来落在两个不同的输出
目录里，只有把这一层的产物都收齐、跨目录成组（`Group(..., crossDirectories: true)`）才能拼回完整的
7z；`MergesVolumePartsFromSeparateDisguisedMp4` 覆盖这个场景。

**tar 的 magic 在文件头第 257 字节处，而且它不试密码。** POSIX ustar 和 GNU tar 的 `ustar` 都在 257，
所以探测要读整个 512 字节的头；`ProbesTarShell` 钉的就是「装着 7z 的 tar 不能被当成尾部拼接的 7z」。
**老式 V7 tar 没有 magic**（257 字节处全是 0），下载站用老工具打包的资源里很常见，只能靠头部校验和认：
148..156 这 8 字节按空格算、整个 512 字节头求和，等于头里记的八进制校验和，外加 typeflag / size 也要像 tar。
认不出来的话 7z 解出来的 tar 就停在原地，整条级联断在这一层——`ProbesOldStyleTarWithoutMagic`
（`tar/v7.tar`，生成脚本把 7-Zip 的 ustar 抹掉再重算校验和）和 `CascadesThroughOldStyleTarInsideSevenZip` 钉这条。
tar 没有加密字段，`TarDecryptor` 把 `CanBeEncrypted` 关掉，只解一次、报告里写「（无需密码）」，
密码留给里层的 7z 分卷；`CascadesThroughTarIntoEncryptedVolumes` 走完整链路，
`CascadesThroughZipIntoTar` 覆盖「外层 ZIP 里套 tar」时 `ProbablyContainer` 也要认得出 tar。

**首卷可以伪装成 `名字.7z.exe`。** 站点把 `.7z.001` 改成 `.7z.exe` 骗下载工具，后续卷仍是 `.7z.002`。
`UnitScanner` 去掉最后一层扩展名之后看剩下的部分是不是以 `.7z` / `.zip` 结尾，再靠首卷的压缩包签名
把「真的自解压 exe（`MZ` 头）」挡回去；`ExtractsVolumesWithExeDisguisedFirstPart` 走完整链路。
这种名字 7z 不认（它会先按 PE 去认，报「不是 PE 包」），`IsCanonicalVolume` 只认 `.7z.001` 且各卷同目录，
所以它们要拼成临时 `.7z` 才能解——测试里顺带断言临时文件清干净了。

**zstd / LZ4 的帧头前面可能夹着「跳过帧」。** `lz4` 命令行工具会在真帧前补一个跳过帧记原始大小
（真实资源的 `夕三31.tar.lz4` 头 12 字节是 `50 2A 4D 18 04 00 00 00 3A F9 00 00`，真帧从偏移 12 开始），
zstd 也允许（放嵌入字典）；只看头 4 字节会认不出来，级联就停在压缩这一层。`SkipSkippableFrames`
按 `0x184D2A50`~`0x184D2A5F` + 4 字节长度跳过它们（头部读 64 KB、最多跳 8 个），
`ProbesCompressedShells` 钉类型与解密器选择，`DoesNotTakePlainFilesForCompressedShells` 钉误判。
帧里不存原始文件名，摊开后的名字来自外壳文件名，所以 `001.jpg.zst` 摊出来叫 `001.jpg`、实际是 7z：
`CascadesThroughZstdIntoLyingNamedSevenZip` 走完整链路。

**同名外壳目录要顶替，不能硬搬。** 外壳目录跟压缩包里的顶层文件夹同名时
（`A.tar` → `A.7z` → `A/`，真实资源里的 `001.jpg.zst` → `001.jpg` → `001/`），`MoveContents` 会撞上
目标路径直接放弃，于是留下 `A/A/A/`；`CollapseSameNamedSubdirectory` 把同名的那层子目录挪出来顶替自己
（路径不变）。报告里的内层输出位置也要跟着改：`MapPath` 先按「整条路径正好等于被移动目录」替换、
再按前缀替换，否则父目录的前缀规则会先把它改成 `A/A`；`CollapsesSameNamedWrapperDirectory` 钉这两条。

**删中间产物是按「这一层解成功就删它自己的输入」实现的，而且是默认行为。** 深度 > 0 的单位一成功
就删掉 `unit.Files`（它就是这一层的容器；各层单位对文件是划分关系，不会误删别人还要用的），
失败的单位不删，所以换密码能原地重试；源文件所在的第 0 层永远不碰。
`DeletesIntermediatesAfterNextLayerSucceeds`、`KeepsIntermediatesWhenNextLayerFails`、
`DeletesSplitZipPartsAfterMerging` 分别钉这三条。

**Apate 伪装的识别必须有「还原出来的原文件头」这道关。** 尾巴 4 字节的合法长度很好凑（几 GB 的普通文件
接近必然），真实 mp4 又常带着和面具相似的 `ftyp` 头，所以不能拿面具头当正面证据；`ApateDetector` 把反序头
翻回来后要求它匹配已知文件签名，认不出来就不当 Apate（`RejectsPlainFileWithLengthLikeTail` 钉这条）。
原文件比面具短时布局不同：整个原文件反序贴在面具后面，没有中间那段主体，`apate/short.mp4` 和
`RevealsApateWithShortOriginal` 覆盖它。Apate 这层没有密码，报告里写「（无需密码）」，也不能把密码记进历史。

**PKZIP 老式分卷的偏移是「相对所在卷」的。** `.z01`…`.zip` 和 `.001` 那套不同：中央目录每条记录有
起始卷号（CD+34）和卷内局部头偏移，EOCD 的中央目录偏移也是相对中央目录起始卷的，首卷开头还可能有
4 字节 `PK\x07\x08` 分卷标记。`UnitScanner` 把序号连续的一组和同名 `.zip` 合成 `IsSpannedZip` 单位，
`ZipProbe` 通过 `ConcatenatedStream.TryGetVolumeStart` 换算物理偏移（`Layout = "volume"`），
`GroupsSpannedZipVolumes` / `ResolvesSpannedZipMemberOffsets` / `DecryptsSpannedZipVolumes` 分别钉分组、
偏移和端到端；`apate/chain.mp4` 走的就是真实资源那种三层套娃（`CascadesThroughApateIntoZipCryptoIntoSpanningVolumes`）。

**历史密码的 LRU 是自己写的，不是 Cyjb 的 `LruCache`。** Cyjb 那个缓存按容量淘汰，但既不暴露枚举、
也没有「使用次数」，既排不出候选顺序、也没法整份写回配置（而且它是热/冷两段淘汰的改进 LRU）。
`PasswordBook` 直接用列表维护「最近成功用过的在前」，末尾就是 LRU 该淘汰的那个，`Trim(max)` 一裁了之；
`PasswordBookTests` 钉了次数累加、复用后挪到最前、超上限淘汰末尾、以及老配置纯字符串数组的兼容读取。

**跑完还会把多余目录压平。** `Flatten` 只动 `CreateOutputDirectory` 建出来的目录（记在 `createdDirs` 里）：
先把「父目录里只剩它自己」的中间层内容上提一层，再把顶层目录里唯一的那一个子目录提到输出根目录下。
散文件不动、压缩包内部的目录结构（`2019/0001.jpg`）也不动；压缩包里的文件夹跟源目录同名时先给源目录
改名腾位置，所以 `title.7z` 里是 `title/` 时结果就是 `_out/title/`，不会变成 `title (2)`。
`report.Rows[].Output` 会按移动记录（`MapPath`）改到新位置，`LiftsSingleTopDirectoryToRoot`、
`FlattensTarCascadeIntoTitleDirectory` 覆盖这两步。

**成员名不带 UTF-8 标志位时要按 GBK 解。** 中文 Windows / 老工具打的 ZIP，名字是本地代码页的字节
（「宝石之国」= `b1 a6 ca af d6 ae b9 fa`），而 .NET 默认没有 GBK 解码器，`Encoding.GetEncoding(936)`
会抛 `NotSupportedException` 掉到 Latin-1 兜底，落盘就是 `±¦Ê¯Ö®¹ú` 这种「解压后目录名乱码」。
`CliTests.DecodesGbkMemberNames` 在**命令行层**跑这条：代码页是进程级的，同一个测试进程里前面的用例
（7z 那条路会 `CodePages.RegisterGBK()`）已经把解码器注册上了，单元层再断言就抓不到「ZIP 这条路径忘了注册」。
夹里的 zip 是测试里手写的（`BuildStoredZip`，成员名直接写 GBK 字节、标志位为 0），因为
`System.IO.Compression` 只会老老实实写 UTF-8 名字。

**需要 7z 的用例用 `[SevenZFact]`。** 没装 7z 时它把 `Skip` 写上而不是失败——分卷、RAR 的
解压本来就是调外部 7z 完成的，缺工具不是代码的问题。

**命令行用例只构建一次。** `ToolBuilder` 用锁 + 静态缓存，`dotnet build` 的耗时只付一次；
构建失败时把编译器输出拼进断言消息，方便区分「代码挂了」和「SDK 太旧」。

**工作区带低完整性标签时，测试产物要放到工作区外。** 否则 `bin/` 里的 `testhost.exe` 会继承低完整性
标签，启动时打不开父进程句柄（`Win32Exception (5): 拒绝访问`），整个测试运行中止。用：

```powershell
dotnet test tests/auto-decrypt/AutoDecrypt.Tests.csproj --artifacts-path "$env:TEMP\auto-decrypt-artifacts"
```
