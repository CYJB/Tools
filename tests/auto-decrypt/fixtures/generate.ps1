# 生成 auto-decrypt 的回归测试夹具。
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File tests/auto-decrypt/fixtures/generate.ps1
#
# 夹具都是几 KB 的小文件，跟着仓库一起提交；这里的脚本保证「按文档里的原理」可以重新生成。
# 前提：PATH 上有 7z（与 pack-epub / calibre-backup 相同的前提）。ZIP 的 AES 信封用
# `7z a -tzip -mem=AESxxx` 生成——是 7-Zip 的独立实现，不是拿被测代码自己造数据。
#
# 覆盖的布局：
#   envelope/aes256.pdf   宿主 + AES-256 信封，偏移打成「文件绝对偏移」，EOCD 之后还有一段 PDF 尾巴
#   envelope/aes128.jpg   宿主 + AES-128 信封，偏移保持「ZIP 内部相对偏移」，成员是 DEFLATE 压缩的
#   envelope/plain.pdf    宿主 + 未加密信封
#   envelope/mixed.pdf    宿主 + AES-256 信封，只给 EOCD 打了补丁、条目偏移没打（旧工具 bug 的形态）
#   envelope/nested.pdf   宿主 + AES-256 信封，信封里装着一个加密 7z（级联解密用）
#   volumes/              7z 分卷（标准命名，未加密 / 加密 + 加密文件名）
#   renamed/              同一组加密分卷改名成 folder.001.txt / folder.002.txt
#   tar/                  第一层无密码的 tar，里面装着加密的 7z 分卷（级联解）；v7.tar 没有 ustar magic
#   compressed/           纯压缩外壳：zstd（里层是名字误导的加密 7z）、lz4（里层是 tar，tar 里是加密分卷）
#   disguise/             伪装成 mp4 的容器：ZIP64 的 ZIP、各装一卷的两份 mp4、尾部拼接的 RAR
#   spanned/              PKZIP 老式分卷：名字.z01 / .z02 / .zip（中央目录按卷号 + 卷内偏移）
#   apate/                Apate v1.x 伪装：面具头 + 主体 + 反序原文件头 + 长度（含原文件比面具短、以及三层套娃）

$ErrorActionPreference = 'Stop'

$sevenZip = (Get-Command 7z -ErrorAction SilentlyContinue).Source
if (-not $sevenZip) {
	throw '找不到 7z，请把 7-Zip 加进 PATH。'
}

$here = $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) ('auto-decrypt-fixtures-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $work | Out-Null
# 关掉时间戳，重新生成时字节稳定一些（7z 会把时间写进中央目录和扩展字段）。
$stamp = @('-mtm=off', '-mtc=off', '-mta=off')

function New-Dir([string]$path) {
	New-Item -ItemType Directory -Force -Path $path | Out-Null
}

function Write-Text([string]$path, [string]$text) {
	New-Dir (Split-Path -Parent $path)
	[IO.File]::WriteAllText($path, $text, (New-Object System.Text.UTF8Encoding($false)))
}

function Invoke-SevenZip {
	param([string[]]$Arguments)
	& $sevenZip @Arguments | Out-Null
	if ($LASTEXITCODE -ne 0) {
		throw "7z 失败（退出码 $LASTEXITCODE）：$sevenZip $($Arguments -join ' ')"
	}
}

# 宿主 + ZIP：按需要平移 ZIP 内部偏移，模拟不同的合并实现。
function Write-Polyglot {
	param(
		[byte[]]$HostBytes,
		[string]$ZipPath,
		[string]$OutPath,
		[switch]$PatchEocd,
		[switch]$PatchEntries,
		[string]$Trailer = ''
	)
	[byte[]]$zip = [IO.File]::ReadAllBytes($ZipPath)
	[int]$hostLength = $HostBytes.Length
	# 找 EOCD（PK\x05\x06）
	[int]$eocd = -1
	for ([int]$i = $zip.Length - 22; $i -ge 0; $i--) {
		if ($zip[$i] -eq 0x50 -and $zip[$i + 1] -eq 0x4B -and $zip[$i + 2] -eq 5 -and $zip[$i + 3] -eq 6) {
			$eocd = $i
			break
		}
	}
	if ($eocd -lt 0) { throw "找不到 EOCD：$ZipPath" }
	[int]$cdOffset = [BitConverter]::ToUInt32($zip, $eocd + 16)
	if ($PatchEocd) {
		[Array]::Copy([BitConverter]::GetBytes([uint32]($cdOffset + $hostLength)), 0, $zip, $eocd + 16, 4)
	}
	if ($PatchEntries) {
		[int]$p = $cdOffset
		while ($p + 46 -le $zip.Length -and $zip[$p] -eq 0x50 -and $zip[$p + 1] -eq 0x4B -and
			$zip[$p + 2] -eq 1 -and $zip[$p + 3] -eq 2) {
			[int]$localOffset = [BitConverter]::ToUInt32($zip, $p + 42)
			[Array]::Copy([BitConverter]::GetBytes([uint32]($localOffset + $hostLength)), 0, $zip, $p + 42, 4)
			[int]$nameLength = [BitConverter]::ToUInt16($zip, $p + 28)
			[int]$extraLength = [BitConverter]::ToUInt16($zip, $p + 30)
			[int]$commentLength = [BitConverter]::ToUInt16($zip, $p + 32)
			$p += 46 + $nameLength + $extraLength + $commentLength
		}
	}
	[byte[]]$trailer = [Text.Encoding]::UTF8.GetBytes($Trailer)
	[byte[]]$output = New-Object byte[] ($hostLength + $zip.Length + $trailer.Length)
	[Array]::Copy($HostBytes, 0, $output, 0, $hostLength)
	[Array]::Copy($zip, 0, $output, $hostLength, $zip.Length)
	[Array]::Copy($trailer, 0, $output, $hostLength + $zip.Length, $trailer.Length)
	New-Dir (Split-Path -Parent $OutPath)
	[IO.File]::WriteAllBytes($OutPath, $output)
}

# ── 伪装成 mp4 的工具函数 ────────────────────────────────────────────────────
# 下载站把压缩包伪装成视频的做法：mp4 的 box 结构完整（播放器能解析），压缩包接在 box 后面，
# 包尾再补一段垃圾和一个空的 mdat box。这样 WinRAR / 7-Zip 能找到包，播放器也不至于报错。

# 一个「像 mp4」的宿主：ftyp + free + 一段 mdat（4 KB 的假视频数据）。
function New-Mp4Host {
	$stream = New-Object System.IO.MemoryStream
	[byte[]]$ftyp = [Text.Encoding]::ASCII.GetBytes('ftypisom') + [byte[]](0, 0, 2, 0) +
		[Text.Encoding]::ASCII.GetBytes('isomiso2avc1mp41')
	[byte[]]$ftypBox = [BitConverter]::GetBytes([uint32](8 + $ftyp.Length)) + $ftyp
	[byte[]]$freeBox = [BitConverter]::GetBytes([uint32]8) + [Text.Encoding]::ASCII.GetBytes('free')
	[byte[]]$video = New-Object byte[] 4096
	[byte[]]$mdatBox = [BitConverter]::GetBytes([uint32](8 + $video.Length)) + [Text.Encoding]::ASCII.GetBytes('mdat')
	foreach ($box in @($ftypBox, $freeBox, $mdatBox, $video)) {
		$stream.Write($box, 0, $box.Length)
	}
	[byte[]]$result = $stream.ToArray()
	$stream.Dispose()
	return $result
}

# 包尾的垃圾 + 空的 mdat box（真的文件里是十几 KB 的哈希说明，这里用小一点）。
function New-DisguiseTrailer {
	[byte[]]$junk = New-Object byte[] 64
	[byte[]]$emptyMdat = [byte[]](0, 0, 0, 8) + [Text.Encoding]::ASCII.GetBytes('mdat')
	return [byte[]]($junk + $emptyMdat)
}

# 把中央目录改写成 ZIP64 形态：条目大小换占位值 0xFFFFFFFF，真实大小放进 ZIP64 扩展字段。
function New-Zip64CentralDirectory {
	param([byte[]]$Zip, [int]$Count, [int]$Offset)
	$stream = New-Object System.IO.MemoryStream
	[int]$p = $Offset
	for ([int]$n = 0; $n -lt $Count; $n++) {
		if (-not ($Zip[$p] -eq 0x50 -and $Zip[$p + 1] -eq 0x4B -and $Zip[$p + 2] -eq 1 -and $Zip[$p + 3] -eq 2)) {
			throw "中央目录结构不对（偏移 $p）"
		}
		[uint32]$uncompressed = [BitConverter]::ToUInt32($Zip, $p + 24)
		[uint32]$compressed = [BitConverter]::ToUInt32($Zip, $p + 20)
		[int]$nameLength = [BitConverter]::ToUInt16($Zip, $p + 28)
		[int]$extraLength = [BitConverter]::ToUInt16($Zip, $p + 30)
		[int]$entryComment = [BitConverter]::ToUInt16($Zip, $p + 32)
		[byte[]]$header = New-Object byte[] 46
		[Array]::Copy($Zip, $p, $header, 0, 46)
		[Array]::Copy([BitConverter]::GetBytes([uint32]::MaxValue), 0, $header, 20, 4)
		[Array]::Copy([BitConverter]::GetBytes([uint32]::MaxValue), 0, $header, 24, 4)
		[Array]::Copy([BitConverter]::GetBytes([uint16]($extraLength + 20)), 0, $header, 30, 2)
		$stream.Write($header, 0, 46)
		$stream.Write($Zip, $p + 46, $nameLength + $extraLength + $entryComment)
		# ZIP64 扩展字段：未压缩大小 + 压缩后大小（顺序按 ZIP 规范）
		[byte[]]$extra = [BitConverter]::GetBytes([uint16]1) + [BitConverter]::GetBytes([uint16]16) +
			[BitConverter]::GetBytes([uint64]$uncompressed) + [BitConverter]::GetBytes([uint64]$compressed)
		$stream.Write($extra, 0, $extra.Length)
		$p += 46 + $nameLength + $extraLength + $entryComment
	}
	[byte[]]$result = $stream.ToArray()
	$stream.Dispose()
	return $result
}

# ZIP64 的「记录 + 定位器 + 经典 EOCD + 注释」：经典 EOCD 里的条目数/大小/偏移全是占位值，
# 真正的值在 76 字节前的 ZIP64 记录里，而且记录里的偏移也是 ZIP 内部相对偏移。
function New-Zip64Tail {
	param([byte[]]$Comment, [int]$Entries, [int]$CdSize, [int]$CdOffset)
	[byte[]]$record = New-Object byte[] 56
	[Array]::Copy([BitConverter]::GetBytes([uint32]0x06064B50), 0, $record, 0, 4)
	[Array]::Copy([BitConverter]::GetBytes([uint64]44), 0, $record, 4, 8)
	[Array]::Copy([BitConverter]::GetBytes([uint16]45), 0, $record, 12, 2)
	[Array]::Copy([BitConverter]::GetBytes([uint16]45), 0, $record, 14, 2)
	[Array]::Copy([BitConverter]::GetBytes([uint64]$Entries), 0, $record, 24, 8)
	[Array]::Copy([BitConverter]::GetBytes([uint64]$Entries), 0, $record, 32, 8)
	[Array]::Copy([BitConverter]::GetBytes([uint64]$CdSize), 0, $record, 40, 8)
	[Array]::Copy([BitConverter]::GetBytes([uint64]$CdOffset), 0, $record, 48, 8)
	[byte[]]$locator = New-Object byte[] 20
	[Array]::Copy([BitConverter]::GetBytes([uint32]0x07064B50), 0, $locator, 0, 4)
	[Array]::Copy([BitConverter]::GetBytes([uint64]($CdOffset + $CdSize)), 0, $locator, 8, 8)
	[Array]::Copy([BitConverter]::GetBytes([uint32]1), 0, $locator, 16, 4)
	[byte[]]$eocd = New-Object byte[] 22
	[Array]::Copy([BitConverter]::GetBytes([uint32]0x06054B50), 0, $eocd, 0, 4)
	[Array]::Copy([BitConverter]::GetBytes([uint16]0xFFFF), 0, $eocd, 8, 2)
	[Array]::Copy([BitConverter]::GetBytes([uint16]0xFFFF), 0, $eocd, 10, 2)
	[Array]::Copy([BitConverter]::GetBytes([uint32]::MaxValue), 0, $eocd, 12, 4)
	[Array]::Copy([BitConverter]::GetBytes([uint32]::MaxValue), 0, $eocd, 16, 4)
	[Array]::Copy([BitConverter]::GetBytes([uint16]$Comment.Length), 0, $eocd, 20, 2)
	return [byte[]]($record + $locator + $eocd + $Comment)
}

# 宿主 mp4 + ZIP64 的 ZIP + 尾部垃圾，拼成一个伪装 mp4。
function Write-Zip64Disguise {
	param([string]$ZipPath, [string]$OutPath, [byte[]]$Trailer, [string]$Comment = 'zip64 disguise fixture')
	[byte[]]$zip = [IO.File]::ReadAllBytes($ZipPath)
	[int]$eocd = -1
	for ([int]$i = $zip.Length - 22; $i -ge 0; $i--) {
		if ($zip[$i] -eq 0x50 -and $zip[$i + 1] -eq 0x4B -and $zip[$i + 2] -eq 5 -and $zip[$i + 3] -eq 6) {
			$eocd = $i
			break
		}
	}
	if ($eocd -lt 0) { throw "找不到 EOCD：$ZipPath" }
	[int]$count = [BitConverter]::ToUInt16($zip, $eocd + 10)
	[int]$cdOffset = [BitConverter]::ToUInt32($zip, $eocd + 16)
	[byte[]]$cd = New-Zip64CentralDirectory -Zip $zip -Count $count -Offset $cdOffset
	[byte[]]$tail = New-Zip64Tail -Comment ([Text.Encoding]::UTF8.GetBytes($Comment)) -Entries $count `
		-CdSize $cd.Length -CdOffset $cdOffset
	[byte[]]$mp4 = New-Mp4Host
	$stream = New-Object System.IO.MemoryStream
	$stream.Write($mp4, 0, $mp4.Length)
	$stream.Write($zip, 0, $cdOffset)
	$stream.Write($cd, 0, $cd.Length)
	$stream.Write($tail, 0, $tail.Length)
	$stream.Write($Trailer, 0, $Trailer.Length)
	[byte[]]$output = $stream.ToArray()
	$stream.Dispose()
	New-Dir (Split-Path -Parent $OutPath)
	[IO.File]::WriteAllBytes($OutPath, $output)
}

function New-PdfHost {
	param([string]$Note)
	$text = "%PDF-1.7`r`n% $Note`r`n1 0 obj`r`n<</Type/Catalog/Pages 2 0 R>>`r`nendobj`r`n" +
		"2 0 obj`r`n<</Type/Pages/Count 0/Kids[]>>`r`nendobj`r`ntrailer`r`n" +
		"<</Root 1 0 R/Size 3>>`r`nstartxref`r`n0`r`n%%EOF`r`n"
	return [Text.Encoding]::UTF8.GetBytes($text)
}

function New-JpegHost {
	[byte[]]$header = 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01
	[byte[]]$text = [Text.Encoding]::UTF8.GetBytes('fixture jpeg host, not a real image')
	return $header + $text
}

# 把 7-Zip 生成的 tar 改写成老式 V7 形态：magic（257..262）和 version（263..264）清 0，
# 再按 V7 的约定重算头部校验和（148..156 这 8 字节按空格算，结果写成 6 位八进制）。
# 真实的下载站资源里就有这种没有 ustar magic 的 tar，auto-decrypt 只能靠校验和认出来。
function Write-V7Tar {
	param([string]$SourcePath, [string]$OutPath)
	[byte[]]$bytes = [IO.File]::ReadAllBytes($SourcePath)
	[Text.Encoding]$ascii = [Text.Encoding]::ASCII
	[int]$offset = 0
	while ($offset + 512 -le $bytes.Length) {
		[bool]$empty = $true
		for ([int]$i = 0; $i -lt 512; $i++) {
			if ($bytes[$offset + $i] -ne 0) { $empty = $false; break }
		}
		# 全 0 的块是 tar 的结尾标记，后面不用再改。
		if ($empty) { break }
		for ([int]$i = 257; $i -lt 265; $i++) { $bytes[$offset + $i] = 0 }
		[int]$sum = 0
		for ([int]$i = 0; $i -lt 512; $i++) {
			$sum += $(if ($i -ge 148 -and $i -lt 156) { 32 } else { $bytes[$offset + $i] })
		}
		[string]$checksumText = [Convert]::ToString($sum, 8).PadLeft(6, '0')
		[byte[]]$checksum = $ascii.GetBytes($checksumText + [char]0 + ' ')
		[Array]::Copy($checksum, 0, $bytes, $offset + 148, 8)
		# 按 size 字段跳过数据块，下一个头才在正确的位置上。
		[string]$sizeText = $ascii.GetString($bytes, $offset + 124, 12).Trim([char]0, ' ')
		[int]$size = 0
		if ($sizeText.Length -gt 0) { $size = [Convert]::ToInt32($sizeText, 8) }
		$offset += 512 + [int]([Math]::Ceiling($size / 512.0) * 512)
	}
	[IO.File]::WriteAllBytes($OutPath, $bytes)
}

# ── Apate 伪装 ───────────────────────────────────────────────────────────────
# Apate（v1.x）不改文件主体：把开头 L 字节换成「面具」文件头，末尾补上反序的原文件头和 4 字节小端 L。
# 原文件比面具短时，面具后面直接跟反序头（没有中间那段主体）。这里按它的实现复现，生成小夹具。
function Write-ApateDisguise {
	param([string]$SourcePath, [string]$OutPath, [byte[]]$MaskHead)
	[byte[]]$original = [IO.File]::ReadAllBytes($SourcePath)
	[int]$maskLength = $MaskHead.Length
	[int]$headLength = [Math]::Min($original.Length, $maskLength)
	[byte[]]$reversedHead = New-Object byte[] $headLength
	[Array]::Copy($original, 0, $reversedHead, 0, $headLength)
	[Array]::Reverse($reversedHead)
	$stream = New-Object System.IO.MemoryStream
	$stream.Write($MaskHead, 0, $maskLength)
	if ($original.Length -gt $maskLength) {
		$stream.Write($original, $maskLength, $original.Length - $maskLength)
	}
	$stream.Write($reversedHead, 0, $reversedHead.Length)
	[byte[]]$lengthBytes = [BitConverter]::GetBytes([int]$maskLength)
	$stream.Write($lengthBytes, 0, 4)
	[byte[]]$output = $stream.ToArray()
	$stream.Dispose()
	New-Dir (Split-Path -Parent $OutPath)
	[IO.File]::WriteAllBytes($OutPath, $output)
}

# ── PKZIP 老式分卷 ───────────────────────────────────────────────────────────
# 把普通 ZIP 改写成 .z01 / .z02 / .zip：首卷前补 4 字节分卷标记，流按字节切段，
# 中央目录的每条记录写上「所在卷号 + 相对该卷的局部头偏移」，EOCD 的中央目录偏移也改成相对卷起点。
function Write-SpannedZip {
	param([string]$ZipPath, [string]$OutDir, [string]$BaseName, [int]$Volumes = 3)
	[byte[]]$zip = [IO.File]::ReadAllBytes($ZipPath)
	[byte[]]$marker = [byte[]](0x50, 0x4B, 0x07, 0x08)
	[byte[]]$stream = New-Object byte[] ($zip.Length + 4)
	[Array]::Copy($marker, 0, $stream, 0, 4)
	[Array]::Copy($zip, 0, $stream, 4, $zip.Length)
	[int]$eocd = -1
	for ([int]$i = $stream.Length - 22; $i -ge 0; $i--) {
		if ($stream[$i] -eq 0x50 -and $stream[$i + 1] -eq 0x4B -and $stream[$i + 2] -eq 5 -and $stream[$i + 3] -eq 6) {
			$eocd = $i
			break
		}
	}
	if ($eocd -lt 0) { throw "找不到 EOCD：$ZipPath" }
	[int]$count = [BitConverter]::ToUInt16($stream, $eocd + 10)
	[int]$cdOffset = [int][BitConverter]::ToUInt32($stream, $eocd + 16) + 4
	[int]$total = $stream.Length
	[int]$lastDisk = $Volumes - 1
	# 先读一遍中央目录，收下每条记录的局部头偏移（流前面补了标记，偏移统一 +4）。
	[int]$p = $cdOffset
	[int[]]$recordOffsets = New-Object int[] $count
	[int[]]$localOffsets = New-Object int[] $count
	for ([int]$n = 0; $n -lt $count; $n++) {
		if (-not ($stream[$p] -eq 0x50 -and $stream[$p + 1] -eq 0x4B -and $stream[$p + 2] -eq 1 -and $stream[$p + 3] -eq 2)) {
			throw "中央目录结构不对（偏移 $p）"
		}
		[int]$recordOffsets[$n] = $p
		[int]$localOffsets[$n] = [int][BitConverter]::ToUInt32($stream, $p + 42) + 4
		[int]$nameLength = [BitConverter]::ToUInt16($stream, $p + 28)
		[int]$extraLength = [BitConverter]::ToUInt16($stream, $p + 30)
		[int]$commentLength = [BitConverter]::ToUInt16($stream, $p + 32)
		$p += 46 + $nameLength + $extraLength + $commentLength
	}
	# 切点放在某条记录的局部头处：每卷装完整的成员，也不把中央目录切开（否则就是残缺包）。
	[int[]]$sortedOffsets = @($localOffsets | Sort-Object)
	[int[]]$starts = @(0)
	for ([int]$v = 1; $v -lt $Volumes; $v++) {
		[int]$index = [int][Math]::Floor($sortedOffsets.Count * $v / $Volumes)
		if ($index -ge $sortedOffsets.Count) { $index = $sortedOffsets.Count - 1 }
		[int]$start = $sortedOffsets[$index]
		if ($start -le $starts[$starts.Count - 1] -or $start -ge $cdOffset) {
			throw "分卷切点不合适（偏移 $start，成员数 $count）"
		}
		$starts += $start
	}
	# 再把中央目录改写成「起始卷号 + 相对该卷的局部头偏移」。
	for ([int]$n = 0; $n -lt $count; $n++) {
		[int]$p = $recordOffsets[$n]
		[int]$localOffset = $localOffsets[$n]
		[int]$disk = 0
		for ([int]$d = 1; $d -lt $Volumes; $d++) {
			if ($localOffset -ge $starts[$d]) { $disk = $d } else { break }
		}
		[Array]::Copy([BitConverter]::GetBytes([uint32]($localOffset - $starts[$disk])), 0, $stream, $p + 42, 4)
		[Array]::Copy([BitConverter]::GetBytes([uint16]$disk), 0, $stream, $p + 34, 2)
	}
	[int]$cdDisk = 0
	for ([int]$d = 1; $d -lt $Volumes; $d++) {
		if ($cdOffset -ge $starts[$d]) { $cdDisk = $d } else { break }
	}
	[Array]::Copy([BitConverter]::GetBytes([uint16]$lastDisk), 0, $stream, $eocd + 4, 2)
	[Array]::Copy([BitConverter]::GetBytes([uint16]$cdDisk), 0, $stream, $eocd + 6, 2)
	[Array]::Copy([BitConverter]::GetBytes([uint32]($cdOffset - $starts[$cdDisk])), 0, $stream, $eocd + 16, 4)
	New-Dir $OutDir
	for ([int]$v = 0; $v -lt $Volumes; $v++) {
		[int]$start = $starts[$v]
		[int]$end = if ($v -eq $Volumes - 1) { $total } else { $starts[$v + 1] }
		[byte[]]$part = New-Object byte[] ($end - $start)
		[Array]::Copy($stream, $start, $part, 0, $part.Length)
		[string]$name = if ($v -eq $Volumes - 1) { "$BaseName.zip" } else { "$BaseName.z" + ($v + 1).ToString('00') }
		[IO.File]::WriteAllBytes((Join-Path $OutDir $name), $part)
	}
}

try {
	# ── 素材 ────────────────────────────────────────────────────────────────
	[string]$src = Join-Path $work 'src'
	Write-Text (Join-Path $src 'readme.txt') 'auto-decrypt fixture payload v1'
	Write-Text (Join-Path $src 'docs/second.txt') 'second member'
	Write-Text (Join-Path $src 'docs/big.txt') ('A' * 2000)

	[string]$vol = Join-Path $work 'vol'
	Write-Text (Join-Path $vol 'readme.txt') 'volume payload one'
	Write-Text (Join-Path $vol 'notes.txt') ('volume notes ' + ('x' * 3000))
	Write-Text (Join-Path $vol 'extra.txt') ('extra ' + ('y' * 3000))

	[string]$inner = Join-Path $work 'inner'
	Write-Text (Join-Path $inner 'inner.txt') 'nested inner payload'

	# ── ZIP 信封（7-Zip 生成 WinZip AES）────────────────────────────────────
	[string]$zip256 = Join-Path $work 'env256.zip'
	Push-Location $src
	try {
		Invoke-SevenZip -Arguments (@('a', '-tzip', '-mx=0', '-mem=AES256', '-pAes256-Fix', $zip256,
			'readme.txt', 'docs\second.txt') + $stamp)
	}
	finally { Pop-Location }

	[string]$zip128 = Join-Path $work 'env128.zip'
	Push-Location $src
	try {
		Invoke-SevenZip -Arguments (@('a', '-tzip', '-mx=9', '-mem=AES128', '-pAes128-Fix', $zip128,
			'docs\big.txt') + $stamp)
	}
	finally { Pop-Location }

	[string]$zipPlain = Join-Path $work 'envplain.zip'
	Push-Location $src
	try {
		Invoke-SevenZip -Arguments (@('a', '-tzip', '-mx=0', $zipPlain, 'readme.txt', 'docs\second.txt') + $stamp)
	}
	finally { Pop-Location }

	# ── 级联用的加密 7z ────────────────────────────────────────────────────
	[string]$payload = Join-Path $work 'payload.7z'
	Push-Location $inner
	try {
		Invoke-SevenZip -Arguments (@('a', '-t7z', '-mx=0', '-pSevenZip-Fix', '-mhe=on', $payload, 'inner.txt') + $stamp)
	}
	finally { Pop-Location }

	[string]$zipNested = Join-Path $work 'envnested.zip'
	Push-Location $work
	try {
		Invoke-SevenZip -Arguments (@('a', '-tzip', '-mx=0', '-mem=AES256', '-pAes256-Fix', $zipNested, 'payload.7z') + $stamp)
	}
	finally { Pop-Location }

	# ── 宿主 + ZIP ─────────────────────────────────────────────────────────
	[byte[]]$pdfHost = New-PdfHost 'polyglot fixture'
	[byte[]]$jpegHost = New-JpegHost
	[string]$trailer = "startxref`n0`n%%EOF`n"

	Write-Polyglot -HostBytes $pdfHost -ZipPath $zip256 -OutPath (Join-Path $here 'envelope/aes256.pdf') `
		-PatchEocd -PatchEntries -Trailer $trailer
	Write-Polyglot -HostBytes $jpegHost -ZipPath $zip128 -OutPath (Join-Path $here 'envelope/aes128.jpg')
	Write-Polyglot -HostBytes $pdfHost -ZipPath $zipPlain -OutPath (Join-Path $here 'envelope/plain.pdf')
	Write-Polyglot -HostBytes $pdfHost -ZipPath $zip256 -OutPath (Join-Path $here 'envelope/mixed.pdf') -PatchEocd
	Write-Polyglot -HostBytes $pdfHost -ZipPath $zipNested -OutPath (Join-Path $here 'envelope/nested.pdf') `
		-PatchEocd -PatchEntries

	# ── 7z 分卷 ────────────────────────────────────────────────────────────
	New-Dir (Join-Path $here 'volumes')
	Get-ChildItem (Join-Path $here 'volumes') -File -ErrorAction SilentlyContinue | Remove-Item -Force
	Push-Location $vol
	try {
		Invoke-SevenZip -Arguments (@('a', '-t7z', '-mx=0', '-v4k', (Join-Path $here 'volumes/plain.7z'),
			'readme.txt', 'notes.txt', 'extra.txt') + $stamp)
		Invoke-SevenZip -Arguments (@('a', '-t7z', '-mx=0', '-v4k', '-pSevenZip-Fix', '-mhe=on',
			(Join-Path $here 'volumes/secret.7z'), 'readme.txt', 'notes.txt', 'extra.txt') + $stamp)
	}
	finally { Pop-Location }

	# ── 改名后的分卷（同一份加密分卷，扩展名换成 .txt）─────────────────────
	[string]$renamed = Join-Path $here 'renamed'
	if (Test-Path $renamed) { Remove-Item $renamed -Recurse -Force }
	New-Dir $renamed
	Get-ChildItem (Join-Path $here 'volumes') -Filter 'secret.7z.*' | Sort-Object Name | ForEach-Object {
		[string]$index = $_.Name.Split('.')[-1]
		Copy-Item $_.FullName (Join-Path $renamed "folder.$index.txt")
	}

	# ── tar 外壳：第一层无密码，里层是加密的 7z 分卷 ────────────────────────
	# 站点用 tar 打包分卷（下载器见到 .tar 就不会按 .001 / .002 自动拼卷），打开后才是加密的 7z，
	# 正好是「第一层无密码、第二层要密码」的形态；级联解应该一路解到文件。
	[string]$tarDir = Join-Path $here 'tar'
	if (Test-Path $tarDir) { Remove-Item $tarDir -Recurse -Force }
	New-Dir $tarDir
	Push-Location (Join-Path $here 'volumes')
	try {
		Invoke-SevenZip -Arguments (@('a', '-ttar', (Join-Path $tarDir 'volumes.tar'),
			'secret.7z.001', 'secret.7z.002') + $stamp)
	}
	finally { Pop-Location }

	# 老式 V7 tar（没有 ustar magic）：7-Zip 只会写 ustar，这里再把 magic 抹掉、重算校验和，
	# 让 auto-decrypt 只能靠校验和认出它——真实的下载站资源里这种 tar 很常见。
	[string]$v7Source = Join-Path $work 'v7'
	Write-Text (Join-Path $v7Source 'title/readme.txt') 'old style tar payload'
	Push-Location $v7Source
	try {
		Invoke-SevenZip -Arguments (@('a', '-ttar', (Join-Path $work 'v7.tar'), 'title') + $stamp)
	}
	finally { Pop-Location }
	Write-V7Tar -SourcePath (Join-Path $work 'v7.tar') -OutPath (Join-Path $tarDir 'v7.tar')

	# ── zstd / lz4 外壳：纯压缩，没有加密字段，里层才是真容器 ────────────────
	# 真实资源里两种都常见：`001.jpg.zst`（摊开其实是加密 7z，名字故意误导，而 zstd 帧里根本不存原始
	# 文件名）、`夕三31.tar.lz4`（tar 外面再 lz4 一遍）。7-Zip 官方 24.01+ 能解 zstd，LZ4 要 mcmilk 的
	# 7-Zip ZS 或 NanaZip；不支持时跳过这一段（已提交的夹具不受影响）。
	# 注意：7-Zip ZS 22.01 给 zstd / lz4 传 -mtm=off 这类时间戳开关会报「参数错误」，这两种格式本身
	# 也不存时间戳，所以这里不传 $stamp。
	[string]$compressedDir = Join-Path $here 'compressed'
	if (Test-Path $compressedDir) { Remove-Item $compressedDir -Recurse -Force }
	New-Dir $compressedDir
	foreach ($item in @(
		@{ Format = 'zstd'; Folder = $work; Member = 'payload.7z'; Out = '001.jpg.zst' },
		@{ Format = 'lz4'; Folder = $tarDir; Member = 'volumes.tar'; Out = 'volumes.tar.lz4' }
	)) {
		try {
			Push-Location $item.Folder
			try {
				Invoke-SevenZip -Arguments (@('a', "-t$($item.Format)", (Join-Path $compressedDir $item.Out),
					$item.Member))
			}
			finally { Pop-Location }
		}
		catch {
			Write-Host "这个 7z 不支持 $($item.Format) 压缩，跳过 compressed/$($item.Out)（已提交的夹具不受影响）"
		}
	}

	# ── 伪装成 mp4 的容器 ──────────────────────────────────────────────────
	[string]$disguise = Join-Path $here 'disguise'
	if (Test-Path $disguise) { Remove-Item $disguise -Recurse -Force }
	New-Dir $disguise
	[byte[]]$disguiseTrailer = New-DisguiseTrailer
	[string]$comment = "SHA-256 Hash of 'readme.txt':`n5c5c5c5c5c5c5c5c5c5c5c5c5c5c5c5c5c5c`nTimestamp '2026-11-24 02:42:45'"

	# 一个 ZIP64 的 ZIP：成员是 DEFLATE 压缩的，偏移保持 ZIP 内部相对偏移
	[string]$zip64 = Join-Path $work 'env64.zip'
	Push-Location $src
	try {
		Invoke-SevenZip -Arguments (@('a', '-tzip', '-mx=9', $zip64, 'readme.txt', 'docs\second.txt') + $stamp)
	}
	finally { Pop-Location }
	Write-Zip64Disguise -ZipPath $zip64 -OutPath (Join-Path $disguise 'mp4-zip64.mp4') `
		-Trailer $disguiseTrailer -Comment $comment

	# 两份 mp4 各装一卷：解出来的两个文件是同一个 7z 的 001 / 002，
	# 其中 001 的名字被改成了 231867.7z.00<山>1（站点防止下载器按扩展名拼卷的写法）
	[string]$splitSource = Join-Path $work 'split'
	New-Dir $splitSource
	Push-Location $vol
	try {
		Invoke-SevenZip -Arguments (@('a', '-t7z', '-mx=0', '-v4k', (Join-Path $splitSource '231867.7z'),
			'readme.txt', 'notes.txt', 'extra.txt') + $stamp)
	}
	finally { Pop-Location }
	[string[]]$parts = @(Get-ChildItem $splitSource -Filter '231867.7z.*' | Sort-Object Name | ForEach-Object { $_.FullName })
	if ($parts.Count -ne 2) {
		throw "分卷数量不是 2（$($parts.Count)），-v4k 的切分结果变了"
	}
	[string]$disguisedName = '231867.7z.00' + [char]0x5C71 + '1'
	Copy-Item $parts[0] (Join-Path $work $disguisedName)
	Copy-Item $parts[1] (Join-Path $work '231867.7z.002')
	foreach ($item in @(
		@{ Member = $disguisedName; Out = 'split-001.mp4' },
		@{ Member = '231867.7z.002'; Out = 'split-002.mp4' }
	)) {
		[string]$zipPath = Join-Path $work ($item.Out + '.zip')
		Push-Location $work
		try {
			Invoke-SevenZip -Arguments (@('a', '-tzip', '-mx=9', $zipPath, $item.Member) + $stamp)
		}
		finally { Pop-Location }
		Write-Zip64Disguise -ZipPath $zipPath -OutPath (Join-Path $disguise $item.Out) `
			-Trailer $disguiseTrailer -Comment $comment
	}

	# ── 伪装成 mp4 的 RAR（需要 WinRAR 的 Rar.exe，找不到就跳过）────────────────
	[string]$rar = @(
		(Get-Command Rar.exe -ErrorAction SilentlyContinue).Source,
		'C:\Program Files\WinRAR\Rar.exe'
	) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
	if ($rar) {
		[string]$rarSource = Join-Path $work 'rar'
		New-Dir $rarSource
		Write-Text (Join-Path $rarSource 'note.txt') 'rar payload text'
		Push-Location $rarSource
		try {
			& $rar a -idq -ma5 -tsm- -tsc- -tsa- 'payload.rar' 'note.txt'
			if ($LASTEXITCODE -ne 0) { throw "Rar 失败（退出码 $LASTEXITCODE）" }
		}
		finally { Pop-Location }
		[byte[]]$rarBytes = [IO.File]::ReadAllBytes((Join-Path $rarSource 'payload.rar'))
		[IO.File]::WriteAllBytes((Join-Path $disguise 'mp4-rar.mp4'),
			[byte[]]((New-Mp4Host) + $rarBytes + $disguiseTrailer))
	}
	else {
		Write-Host '没找到 Rar.exe，跳过 disguise/mp4-rar.mp4（已提交的夹具不受影响）'
	}

	# ── ZipCrypto（传统 PKZIP 加密）────────────────────────────────────────
	# 第一个成员 STORED，第二个成员 DEFLATE（ZipCrypto 只是换掉数据的加密方式，压缩方法照旧）。
	[string]$cryptoPassword = 'ZipCrypto-Fix'
	[string]$cryptoZip = Join-Path $work 'crypto.zip'
	Push-Location $src
	try {
		Invoke-SevenZip -Arguments (@('a', '-tzip', '-mx=0', '-mem=ZipCrypto', "-p$cryptoPassword", $cryptoZip,
			'readme.txt') + $stamp)
		Invoke-SevenZip -Arguments (@('a', '-tzip', '-mx=9', '-mem=ZipCrypto', "-p$cryptoPassword", $cryptoZip,
			'docs\big.txt') + $stamp)
	}
	finally { Pop-Location }
	[string]$cryptoDir = Join-Path $here 'zipcrypto'
	if (Test-Path $cryptoDir) { Remove-Item $cryptoDir -Recurse -Force }
	New-Dir $cryptoDir
	Copy-Item $cryptoZip (Join-Path $cryptoDir 'zipcrypto.zip') -Force

	# ── ZIP 分卷：外壳是 ZipCrypto，里面装的是「被切成两段的 zip」──────────────
	# 真实来源就是这样：一个 zip 切成 .001 / .002，再各塞进一个加密外壳里。
	[string]$innerZip = Join-Path $work 'inner.zip'
	Push-Location $src
	try {
		Invoke-SevenZip -Arguments (@('a', '-tzip', '-mx=9', '-mem=ZipCrypto', "-p$cryptoPassword", $innerZip,
			'readme.txt', 'docs\second.txt') + $stamp)
	}
	finally { Pop-Location }
	[string]$splitZipDir = Join-Path $work 'splitzip'
	New-Dir $splitZipDir
	[byte[]]$innerBytes = [IO.File]::ReadAllBytes($innerZip)
	[int]$half = [int][Math]::Floor($innerBytes.Length / 2)
	[byte[]]$firstHalf = New-Object byte[] $half
	[byte[]]$secondHalf = New-Object byte[] ($innerBytes.Length - $half)
	[Array]::Copy($innerBytes, 0, $firstHalf, 0, $half)
	[Array]::Copy($innerBytes, $half, $secondHalf, 0, $secondHalf.Length)
	[IO.File]::WriteAllBytes((Join-Path $splitZipDir 'parts.zip.001'), $firstHalf)
	[IO.File]::WriteAllBytes((Join-Path $splitZipDir 'parts.zip.002'), $secondHalf)
	[string]$outerZip = Join-Path $splitZipDir 'outer.zip'
	Push-Location $splitZipDir
	try {
		Invoke-SevenZip -Arguments (@('a', '-tzip', '-mx=0', '-mem=ZipCrypto', "-p$cryptoPassword", $outerZip,
			'parts.zip.001', 'parts.zip.002') + $stamp)
	}
	finally { Pop-Location }
	[string]$splitZipOut = Join-Path $here 'splitzip'
	if (Test-Path $splitZipOut) { Remove-Item $splitZipOut -Recurse -Force }
	New-Dir $splitZipOut
	Copy-Item $outerZip (Join-Path $splitZipOut 'outer.zip') -Force

	# ── PKZIP 老式分卷（.z01 / .z02 / .zip）─────────────────────────────────
	# 真实资源里这种分卷的中央目录记录「起始卷 + 相对该卷的偏移」，首卷还常带 4 字节分卷标记。
	[string]$spannedZip = Join-Path $work 'spanned.zip'
	Push-Location $src
	try {
		Invoke-SevenZip -Arguments (@('a', '-tzip', '-mx=9', '-mem=ZipCrypto', "-p$cryptoPassword", $spannedZip,
			'readme.txt', 'docs\second.txt', 'docs\big.txt') + $stamp)
	}
	finally { Pop-Location }
	[string]$spannedDir = Join-Path $here 'spanned'
	if (Test-Path $spannedDir) { Remove-Item $spannedDir -Recurse -Force }
	Write-SpannedZip -ZipPath $spannedZip -OutDir $spannedDir -BaseName 'archive' -Volumes 3

	# ── Apate 伪装 ─────────────────────────────────────────────────────────
	[string]$apateDir = Join-Path $here 'apate'
	if (Test-Path $apateDir) { Remove-Item $apateDir -Recurse -Force }
	New-Dir $apateDir
	# 自定义 mp4 面具（和 Apate 内置的 mp4 简易面具不同）：识别只能靠「还原出来的原文件头」
	[byte[]]$mp4Mask = [byte[]](0x00, 0x00, 0x00, 0x20) + [Text.Encoding]::ASCII.GetBytes('ftypisom') +
		[byte[]](0, 0, 2, 0) + [Text.Encoding]::ASCII.GetBytes('isomav01iso2mp41')
	Write-ApateDisguise -SourcePath (Join-Path $here 'zipcrypto/zipcrypto.zip') `
		-OutPath (Join-Path $apateDir 'disguised.mp4') -MaskHead $mp4Mask
	# 原文件比面具短：Apate 会把整个原文件反序贴在面具后面
	[byte[]]$builtinMask = [byte[]](0x00, 0x00, 0x00, 0x20) + [Text.Encoding]::ASCII.GetBytes('ftypisom') +
		[byte[]](0, 0, 2, 0) + [Text.Encoding]::ASCII.GetBytes('isomiso2avc1mp41')
	[string]$tiny = Join-Path $work 'tiny.txt'
	# 原文件要能被还原头的文件签名认出来（这里是 GIF 的 magic），而且长度比面具短。
	Write-Text $tiny 'GIF89a'
	Write-ApateDisguise -SourcePath $tiny -OutPath (Join-Path $apateDir 'short.mp4') -MaskHead $builtinMask
	# 套娃：外层面具 → ZipCrypto ZIP → PKZIP 老式分卷 → 文件（和真实资源的层次一致）
	[string]$chainDir = Join-Path $work 'chain'
	New-Dir $chainDir
	Get-ChildItem $spannedDir -File | Copy-Item -Destination $chainDir
	[string]$chainZip = Join-Path $work 'chain.zip'
	Push-Location $chainDir
	try {
		Invoke-SevenZip -Arguments (@('a', '-tzip', '-mx=0', '-mem=ZipCrypto', "-p$cryptoPassword", $chainZip,
			'archive.z01', 'archive.z02', 'archive.zip') + $stamp)
	}
	finally { Pop-Location }
	Write-ApateDisguise -SourcePath $chainZip -OutPath (Join-Path $apateDir 'chain.mp4') -MaskHead $mp4Mask

	Write-Host '生成完成：'
	Get-ChildItem $here -Recurse -File | Sort-Object FullName | ForEach-Object {
		Write-Host ('  {0,-40} {1,8} 字节' -f $_.FullName.Replace($here + [IO.Path]::DirectorySeparatorChar, ''), $_.Length)
	}
}
finally {
	Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
