# BiliDesk 原生 FFmpeg x64 动态库拉取脚本
#
# 固定使用 Flyleaf 子模块 third_party/Flyleaf/Download-FFmpeg.bat 指定的官方构建，
# 解压并部署全部 *.dll（及许可证文件，若有）到 BiliDesk\FFmpeg\win-x64\。
#
# 用法:
#   powershell -ExecutionPolicy Bypass -File scripts\Download-FFmpeg.ps1
#   powershell -ExecutionPolicy Bypass -File scripts\Download-FFmpeg.ps1 -Force
param([switch]$Force)

$ErrorActionPreference = "Stop"

$Url = "https://github.com/SuRGeoNix/FFmpeg/releases/download/flyleaf-20261122/ffmpeg-flyleaf-53b08558ea-win64-lgpl-shared.zip"
$Root = Split-Path -Parent $PSScriptRoot
$DestDir = Join-Path $Root "BiliDesk\FFmpeg\win-x64"
$RequiredPatterns = @("avcodec*.dll", "avformat*.dll", "avutil*.dll", "swresample*.dll", "swscale*.dll")

function Get-MissingCoreDllPatterns {
    param([string]$Dir)
    if (-not (Test-Path -LiteralPath $Dir)) {
        return @($RequiredPatterns)
    }
    $missing = @()
    foreach ($pat in $RequiredPatterns) {
        if (-not (Get-ChildItem -LiteralPath $Dir -Filter $pat -File -ErrorAction SilentlyContinue | Select-Object -First 1)) {
            $missing += $pat
        }
    }
    return @($missing)
}

if (-not $Force) {
    $existingMissing = Get-MissingCoreDllPatterns -Dir $DestDir
    if ($existingMissing.Count -eq 0) {
        $existingCount = (Get-ChildItem -LiteralPath $DestDir -Filter "*.dll" -File -ErrorAction SilentlyContinue).Count
        Write-Host ("FFmpeg OK: {0} 已存在 ({1} 个 DLL，5 个核心库齐全)，跳过下载。如需重下请加 -Force。" -f $DestDir, $existingCount)
        exit 0
    }
}

$TempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("bilidesk-ffmpeg-" + [Guid]::NewGuid().ToString("N"))
$ZipPath = Join-Path $TempDir "ffmpeg.zip"
$ExtractDir = Join-Path $TempDir "extract"

try {
    New-Item -ItemType Directory -Path $ExtractDir -Force | Out-Null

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

    # 先校验源目录已具备全部 5 个核心库，避免校验失败前清空既有目标目录
    $sourceMissing = Get-MissingCoreDllPatterns -Dir $DllSourceDir
    if ($sourceMissing.Count -gt 0) {
        throw ("FFmpeg 压缩包目录 {0} 缺少核心动态库: {1}" -f $DllSourceDir, ($sourceMissing -join ", "))
    }

    # 重建目标目录，避免残留旧版本 ABI DLL 与新版本混放
    if (Test-Path -LiteralPath $DestDir) {
        Remove-Item -LiteralPath $DestDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $DestDir -Force | Out-Null

    $dllFiles = Get-ChildItem -LiteralPath $DllSourceDir -Filter "*.dll" -File
    foreach ($dll in $dllFiles) {
        Copy-Item -LiteralPath $dll.FullName -Destination (Join-Path $DestDir $dll.Name) -Force
    }

    # 同步复制压缩包内携带的许可证文件（若有）
    $licenseFiles = Get-ChildItem -LiteralPath $ExtractDir -Recurse -File |
        Where-Object { $_.Name -match '^(LICENSE|COPYING)(\..+)?$' }
    foreach ($lic in $licenseFiles) {
        Copy-Item -LiteralPath $lic.FullName -Destination (Join-Path $DestDir $lic.Name) -Force
    }

    $destMissing = Get-MissingCoreDllPatterns -Dir $DestDir
    if ($destMissing.Count -gt 0) {
        throw ("复制完成但目标目录 {0} 仍缺少核心动态库: {1}" -f $DestDir, ($destMissing -join ", "))
    }

    $finalCount = (Get-ChildItem -LiteralPath $DestDir -Filter "*.dll" -File).Count
    Write-Host ("FFmpeg OK: 已部署 {0} 个 DLL 到 {1}。" -f $finalCount, $DestDir)
    if ($licenseFiles -and $licenseFiles.Count -gt 0) {
        Write-Host ("  许可证文件: {0}" -f (($licenseFiles | Select-Object -ExpandProperty Name -Unique) -join ", "))
    }
}
finally {
    if (Test-Path -LiteralPath $TempDir) {
        Remove-Item -LiteralPath $TempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
exit 0
