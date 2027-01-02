# BiliDesk 原生 FFmpeg x64 动态库拉取脚本
#
# 固定使用 Flyleaf 子模块 third_party/Flyleaf/Download-FFmpeg.bat 指定的官方构建，
# 解压并部署全部 *.dll（及许可证文件，若有）到 BiliDesk\FFmpeg\win-x64\。
#
# 用法:
#   powershell -ExecutionPolicy Bypass -File scripts\Download-FFmpeg.ps1
#   powershell -ExecutionPolicy Bypass -File scripts\Download-FFmpeg.ps1 -Force
#   powershell -ExecutionPolicy Bypass -File scripts\Download-FFmpeg.ps1 -Force -ExpectedSha256 <SHA256>
param(
    [switch]$Force,
    [string]$ExpectedSha256 = "1AE79CBE67C969CB0BC8547DE2DF22DE023BC7727A67A176BA1D65B851CDE826",
    [string]$DestDir = "",
    [string]$LocalArchivePath = ""
)

$ErrorActionPreference = "Stop"

$Url = "https://github.com/SuRGeoNix/FFmpeg/releases/download/flyleaf-20261122/ffmpeg-flyleaf-53b08558ea-win64-lgpl-shared.zip"
$Root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($DestDir)) {
    $DestDir = Join-Path $Root "BiliDesk\FFmpeg\win-x64"
}
$DestDir = [System.IO.Path]::GetFullPath($DestDir)
$RequiredPatterns = @("avcodec*.dll", "avformat*.dll", "avutil*.dll", "swresample*.dll", "swscale*.dll", "avdevice*.dll", "avfilter*.dll")

$NormalizedExpectedSha256 = ($ExpectedSha256 -replace '\s+', '').ToUpperInvariant()
if ($NormalizedExpectedSha256 -notmatch '^[0-9A-F]{64}$') {
    throw ("期望的 SHA-256 格式无效: '{0}'（需为 64 位十六进制字符串）" -f $ExpectedSha256)
}

function Get-MissingCoreDllPatterns {
    param([string]$Dir)
    if (-not (Test-Path -LiteralPath $Dir)) {
        return @($RequiredPatterns)
    }
    $missing = @()
    foreach ($pat in $RequiredPatterns) {
        $hit = Get-ChildItem -LiteralPath $Dir -Filter $pat -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Length -gt 0 } |
            Select-Object -First 1
        if (-not $hit) {
            $missing += $pat
        }
    }
    return @($missing)
}

function Test-LicenseFilePresent {
    param([string]$Dir)
    $licPath = Join-Path $Dir "LICENSE.txt"
    if (-not (Test-Path -LiteralPath $licPath -PathType Leaf)) {
        return $false
    }
    return ((Get-Item -LiteralPath $licPath).Length -gt 0)
}

function Get-RelativePathCompat {
    param(
        [string]$BaseDir,
        [string]$FullPath
    )
    $base = $BaseDir.TrimEnd('\', '/')
    if ($FullPath.StartsWith($base + '\', [System.StringComparison]::OrdinalIgnoreCase) -or
        $FullPath.StartsWith($base + '/', [System.StringComparison]::OrdinalIgnoreCase)) {
        return $FullPath.Substring($base.Length + 1).TrimStart('\', '/')
    }
    return [System.IO.Path]::GetFileName($FullPath)
}

if (-not $Force) {
    $existingMissing = Get-MissingCoreDllPatterns -Dir $DestDir
    $hasLicense = Test-LicenseFilePresent -Dir $DestDir
    if ($existingMissing.Count -eq 0 -and $hasLicense) {
        $existingCount = (Get-ChildItem -LiteralPath $DestDir -Filter "*.dll" -File -ErrorAction SilentlyContinue).Count
        Write-Host ("FFmpeg OK: {0} 已存在 ({1} 个 DLL，{2} 个核心库与 LICENSE.txt 齐全)，跳过下载。如需重下请加 -Force。" -f $DestDir, $existingCount, $RequiredPatterns.Count)
        return
    }
}

$TempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("bilidesk-ffmpeg-" + [Guid]::NewGuid().ToString("N"))
$ZipPath = Join-Path $TempDir "ffmpeg.zip"
$ExtractDir = Join-Path $TempDir "extract"
$DestParent = Split-Path -Parent $DestDir
$StagingDir = Join-Path $DestParent (".ffmpeg-staging-" + [Guid]::NewGuid().ToString("N"))
$BackupDir = Join-Path $DestParent (".ffmpeg-backup-" + [Guid]::NewGuid().ToString("N"))
$BackupCreated = $false

try {
    New-Item -ItemType Directory -Path $ExtractDir -Force | Out-Null

    if (-not [string]::IsNullOrWhiteSpace($LocalArchivePath)) {
        if (-not (Test-Path -LiteralPath $LocalArchivePath)) {
            throw ("指定的本地 FFmpeg 压缩包不存在: {0}" -f $LocalArchivePath)
        }
        Write-Host ("使用本地 FFmpeg 压缩包: {0}" -f $LocalArchivePath)
        Copy-Item -LiteralPath $LocalArchivePath -Destination $ZipPath -Force
    }
    else {
        Write-Host ("正在下载 Flyleaf 官方 FFmpeg 构建: {0}" -f $Url)
        $curlCmd = Get-Command curl.exe -ErrorAction SilentlyContinue
        if ($curlCmd) {
            & $curlCmd.Source -fL --retry 3 -o $ZipPath $Url
            if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $ZipPath)) {
                throw ("curl 下载 FFmpeg 失败 (exit={0})" -f $LASTEXITCODE)
            }
        }
        else {
            [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.ServicePointManager]::SecurityProtocol -bor [System.Net.SecurityProtocolType]::Tls12
            Invoke-WebRequest -Uri $Url -OutFile $ZipPath -UseBasicParsing
        }
    }

    Write-Host "正在校验 FFmpeg 压缩包 SHA-256..."
    $actualSha256 = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToUpperInvariant()
    if ($actualSha256 -ne $NormalizedExpectedSha256) {
        throw ("FFmpeg 压缩包 SHA-256 校验失败: 期望 {0}，实际 {1}。已中止部署，原有目录保持不变。" -f $NormalizedExpectedSha256, $actualSha256)
    }
    Write-Host ("  SHA-256 校验通过: {0}" -f $actualSha256)

    Write-Host "正在解压 FFmpeg 压缩包..."
    Expand-Archive -LiteralPath $ZipPath -DestinationPath $ExtractDir -Force

    # 兼容压缩包根目录直放 DLL 或在 bin\ 子目录下放 DLL 两种结构
    $avcodecHit = Get-ChildItem -LiteralPath $ExtractDir -Recurse -Filter "avcodec*.dll" -File |
        Sort-Object { $_.DirectoryName.Length } |
        Select-Object -First 1
    if (-not $avcodecHit) {
        throw "解压后的 FFmpeg 压缩包中未找到 avcodec*.dll，无法定位原生动态库目录。"
    }
    $DllSourceDir = $avcodecHit.DirectoryName
    Write-Host ("已定位原生 DLL 目录: {0}" -f $DllSourceDir)

    # 先校验源目录已具备全部 7 个非空核心库
    $sourceMissing = Get-MissingCoreDllPatterns -Dir $DllSourceDir
    if ($sourceMissing.Count -gt 0) {
        throw ("FFmpeg 压缩包目录 {0} 缺少核心动态库(或为空文件): {1}" -f $DllSourceDir, ($sourceMissing -join ", "))
    }

    # 先拷入同级临时 staging 目录并完成校验，再原子替换目标目录（失败回滚保留旧目录）
    New-Item -ItemType Directory -Path $DestParent -Force | Out-Null
    New-Item -ItemType Directory -Path $StagingDir -Force | Out-Null

    $dllFiles = Get-ChildItem -LiteralPath $DllSourceDir -Filter "*.dll" -File
    foreach ($dll in $dllFiles) {
        Copy-Item -LiteralPath $dll.FullName -Destination (Join-Path $StagingDir $dll.Name) -Force
    }

    # 同步复制压缩包内携带的许可证文件：优先保留顶层/最浅层主 FFmpeg 的 LICENSE.txt，
    # 子目录同名许可文件按相对路径前缀区分，禁止扁平覆盖。
    $licenseEntries = @(Get-ChildItem -LiteralPath $ExtractDir -Recurse -File |
        Where-Object { $_.Name -match '^(LICENSE|COPYING)(\..+)?$' } |
        ForEach-Object {
            $rel = Get-RelativePathCompat -BaseDir $ExtractDir -FullPath $_.FullName
            $relDir = [System.IO.Path]::GetDirectoryName($rel)
            if ($null -eq $relDir) { $relDir = "" }
            $depth = if ([string]::IsNullOrEmpty($relDir)) { 0 } else { @($relDir -split '[\\/]' | Where-Object { $_ }).Count }
            [pscustomobject]@{
                File = $_
                RelPath = $rel
                RelDir = $relDir
                Depth = $depth
                IsPrimaryName = if ($_.Name -ieq "LICENSE.txt") { 0 } else { 1 }
            }
        } |
        Sort-Object IsPrimaryName, Depth, @{ Expression = { $_.RelPath.Length } }, RelPath)

    $primaryLicense = $licenseEntries | Where-Object { $_.IsPrimaryName -eq 0 } | Select-Object -First 1
    $copiedLicenseNames = New-Object 'System.Collections.Generic.List[string]'
    $usedTargets = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

    foreach ($entry in $licenseEntries) {
        $lic = $entry.File
        if ($primaryLicense -and $lic.FullName -eq $primaryLicense.File.FullName) {
            $destName = "LICENSE.txt"
        }
        elseif ([string]::IsNullOrEmpty($entry.RelDir)) {
            $destName = $lic.Name
        }
        else {
            $prefix = ($entry.RelDir -replace '[\\/]+', '-').Trim('-')
            $destName = "{0}-{1}" -f $prefix, $lic.Name
        }

        $candidateName = $destName
        $suffix = 1
        while (-not $usedTargets.Add($candidateName)) {
            $baseName = [System.IO.Path]::GetFileNameWithoutExtension($destName)
            $ext = [System.IO.Path]::GetExtension($destName)
            $candidateName = "{0}-{1}{2}" -f $baseName, $suffix, $ext
            $suffix++
        }

        Copy-Item -LiteralPath $lic.FullName -Destination (Join-Path $StagingDir $candidateName) -Force
        $copiedLicenseNames.Add($candidateName)
    }

    $stagingMissing = Get-MissingCoreDllPatterns -Dir $StagingDir
    if ($stagingMissing.Count -gt 0) {
        throw ("Staging 目录 {0} 缺少核心动态库(或为空文件): {1}，已中止替换并保留旧目录。" -f $StagingDir, ($stagingMissing -join ", "))
    }
    if (-not (Test-LicenseFilePresent -Dir $StagingDir)) {
        throw ("Staging 目录 {0} 缺少非空的 LICENSE.txt 许可文件，已中止替换并保留旧目录。" -f $StagingDir)
    }

    $hadExisting = Test-Path -LiteralPath $DestDir
    try {
        if ($hadExisting) {
            Move-Item -LiteralPath $DestDir -Destination $BackupDir
            $BackupCreated = $true
        }
        Move-Item -LiteralPath $StagingDir -Destination $DestDir
    }
    catch {
        if ($BackupCreated -and -not (Test-Path -LiteralPath $DestDir) -and (Test-Path -LiteralPath $BackupDir)) {
            Move-Item -LiteralPath $BackupDir -Destination $DestDir
            $BackupCreated = $false
        }
        throw
    }

    if ($BackupCreated -and (Test-Path -LiteralPath $BackupDir)) {
        Remove-Item -LiteralPath $BackupDir -Recurse -Force -ErrorAction SilentlyContinue
        $BackupCreated = $false
    }

    $finalCount = (Get-ChildItem -LiteralPath $DestDir -Filter "*.dll" -File).Count
    Write-Host ("FFmpeg OK: 已部署 {0} 个 DLL 到 {1}。" -f $finalCount, $DestDir)
    if ($copiedLicenseNames.Count -gt 0) {
        Write-Host ("  许可证文件: {0}" -f ($copiedLicenseNames -join ", "))
    }
}
finally {
    if (Test-Path -LiteralPath $StagingDir) {
        Remove-Item -LiteralPath $StagingDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($BackupCreated -and -not (Test-Path -LiteralPath $DestDir) -and (Test-Path -LiteralPath $BackupDir)) {
        Move-Item -LiteralPath $BackupDir -Destination $DestDir -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $TempDir) {
        Remove-Item -LiteralPath $TempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
return
