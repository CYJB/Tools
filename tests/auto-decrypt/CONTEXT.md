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
（需要 PATH 上有 `7z`）。ZIP 的 AES 信封由 7-Zip 的 `-tzip -mem=AESxxx` 生成，是独立实现，
不是拿被测代码自己造数据；脚本再按需要平移 ZIP 内部偏移，模拟三种真实布局。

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

## 几个不明显的地方

**`AesKeySize` 是盐长度的两倍。** AES-128/192/256 的盐分别是 8/12/16 字节，PBKDF2 要派生出
`2 * 密钥长度 + 2` 字节（密钥 + MAC 密钥 + 2 字节口令校验）。写成「盐 + 8」会得到 24 字节密钥，
口令校验必然对不上——`ZipEnvelopeTests.DerivesAesKeySizeFromSalt` 就是钉这个的。

**偏移修正量统一按「实际中央目录位置 - EOCD 记录的位置」算。** 为 0 说明记的是绝对偏移，
不为 0 说明记的是相对偏移；两者都对不上时（旧工具只给 EOCD 打了补丁）才退回按
`PK\x03\x04` + 文件名字节物理扫描，`FallsBackToPhysicalScan` 覆盖这条兜底路径。

**需要 7z 的用例用 `[SevenZFact]`。** 没装 7z 时它把 `Skip` 写上而不是失败——分卷、RAR 的
解压本来就是调外部 7z 完成的，缺工具不是代码的问题。

**命令行用例只构建一次。** `ToolBuilder` 用锁 + 静态缓存，`dotnet build` 的耗时只付一次；
构建失败时把编译器输出拼进断言消息，方便区分「代码挂了」和「SDK 太旧」。
