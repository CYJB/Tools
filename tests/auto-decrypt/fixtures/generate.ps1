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

	Write-Host '生成完成：'
	Get-ChildItem $here -Recurse -File | Sort-Object FullName | ForEach-Object {
		Write-Host ('  {0,-40} {1,8} 字节' -f $_.FullName.Replace($here + [IO.Path]::DirectorySeparatorChar, ''), $_.Length)
	}
}
finally {
	Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
