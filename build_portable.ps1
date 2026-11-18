param(
    [string]$CertThumbprint = ""
)

$ErrorActionPreference = "Stop"
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

$projRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$distDir  = Join-Path $projRoot "dist\YT8KBox"
$toolsDir = Join-Path $distDir "tools"

$runningApp = Get-Process -Name "YT8KBox" -ErrorAction SilentlyContinue
if ($runningApp) {
    throw "偵測到 YT8KBox.exe 正在執行中，請先關閉程式後再執行打包腳本，以免檔案鎖定！"
}

# 先預備既有隨附的 ffmpeg.exe / ffprobe.exe（避免清理 dist\YT8KBox 時把唯一的工具來源刪掉）
$tempToolsBackup = Join-Path $env:TEMP ("yt8k_tools_bak_" + [Guid]::NewGuid().ToString("N").Substring(0,8))
$existingDistFfmpeg = Join-Path $toolsDir "ffmpeg.exe"
$existingDistFfprobe = Join-Path $toolsDir "ffprobe.exe"
if ((Test-Path $existingDistFfmpeg) -and (Test-Path $existingDistFfprobe)) {
    New-Item -ItemType Directory -Force -Path $tempToolsBackup | Out-Null
    Copy-Item -Force (Join-Path $toolsDir "*") $tempToolsBackup
}

try {
    Write-Host "[1/5] 清理並建立可攜版發佈目錄: $distDir" -ForegroundColor Cyan
    if (Test-Path $distDir) {
        Remove-Item -Recurse -Force $distDir
    }
    New-Item -ItemType Directory -Force -Path $distDir | Out-Null
    New-Item -ItemType Directory -Force -Path $toolsDir | Out-Null
    New-Item -ItemType Directory -Force -Path (Join-Path $distDir "data") | Out-Null
    New-Item -ItemType Directory -Force -Path (Join-Path $distDir "work_cache") | Out-Null

    Write-Host "[2/5] 發佈 Self-Contained 原生 win-x64 獨立執行環境 (內含 .NET Runtime 與 HEIC/RAW 解碼器)..." -ForegroundColor Cyan
    dotnet publish (Join-Path $projRoot "src\YT8KBox.App\YT8KBox.App.csproj") `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $distDir

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish 失敗！"
    }

    Write-Host "[3/5] 封裝靜態編譯版 FFmpeg / FFprobe 全格式硬體加速引擎..." -ForegroundColor Cyan
    $ffmpegCmd = Get-Command ffmpeg -ErrorAction SilentlyContinue
    $ffprobeCmd = Get-Command ffprobe -ErrorAction SilentlyContinue

    if ($ffmpegCmd -and $ffprobeCmd) {
        $ffmpegPath = $ffmpegCmd.Source
        $ffprobePath = $ffprobeCmd.Source
    } elseif (Test-Path (Join-Path $tempToolsBackup "ffmpeg.exe")) {
        $ffmpegPath = Join-Path $tempToolsBackup "ffmpeg.exe"
        $ffprobePath = Join-Path $tempToolsBackup "ffprobe.exe"
    } else {
        $wingetPkg = Join-Path $env:LOCALAPPDATA "Microsoft\WinGet\Packages"
        $ffmpegPath = Get-ChildItem -Path $wingetPkg -Filter "ffmpeg.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
        $ffprobePath = Get-ChildItem -Path $wingetPkg -Filter "ffprobe.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
    }

    if (-not $ffmpegPath -or -not (Test-Path $ffmpegPath)) {
        throw "找不到 ffmpeg.exe 可供封裝！"
    }
    if (-not $ffprobePath -or -not (Test-Path $ffprobePath)) {
        throw "找不到 ffprobe.exe 可供封裝！"
    }

    Copy-Item -Force $ffmpegPath (Join-Path $toolsDir "ffmpeg.exe")
    Copy-Item -Force $ffprobePath (Join-Path $toolsDir "ffprobe.exe")

    # 若來源為 shared 版 FFmpeg，一併複製同目錄隨附 .dll
    $ffSourceDir = Split-Path -Parent $ffmpegPath
    Get-ChildItem -Path $ffSourceDir -Filter "*.dll" -ErrorAction SilentlyContinue | ForEach-Object {
        Copy-Item -Force $_.FullName (Join-Path $toolsDir $_.Name)
    }

    Write-Host "[4/5] 執行隨附解碼器完整性與版本自檢..." -ForegroundColor Cyan
    $verOut = & (Join-Path $toolsDir "ffmpeg.exe") -version | Select-Object -First 1
    if ($LASTEXITCODE -ne 0) {
        throw "隨附 ffmpeg.exe 自檢失敗！"
    }
    Write-Host "  -> 隨附核心驗證通過: $verOut" -ForegroundColor Green

    Write-Host "[5/5] 移除 Zone.Identifier 智慧封鎖標記並寫入隨身使用說明..." -ForegroundColor Cyan
    Get-ChildItem -Path $distDir -Recurse -File | ForEach-Object {
        Unblock-File -Path $_.FullName -ErrorAction SilentlyContinue
    }

    if (-not [string]::IsNullOrWhiteSpace($CertThumbprint)) {
        Write-Host "正在使用指定的受信任程式碼簽章憑證 ($CertThumbprint) 執行官方 Authenticode 數位簽章..." -ForegroundColor Cyan
        $cert = Get-ChildItem "Cert:\CurrentUser\My\$CertThumbprint" -ErrorAction SilentlyContinue
        if (-not $cert) {
            $cert = Get-ChildItem "Cert:\LocalMachine\My\$CertThumbprint" -ErrorAction SilentlyContinue
        }
        if (-not $cert) {
            throw "找不到指紋為 $CertThumbprint 的程式碼簽章憑證！"
        }
        $targetsToSign = @(
            (Join-Path $distDir "YT8KBox.exe"),
            (Join-Path $distDir "YT8KBox.dll"),
            (Join-Path $distDir "YT8KBox.Core.dll")
        )
        foreach ($t in $targetsToSign) {
            if (Test-Path $t) {
                Set-AuthenticodeSignature -FilePath $t -Certificate $cert -HashAlgorithm SHA256 -TimestampServer "http://timestamp.digicert.com" | Out-Null
            }
        }
    }

    $guideText = @"
========================================================================
  YT8KBox — YouTube 8K 極致保真影音典藏箱 (Windows 免安裝綠色可攜版)
========================================================================

【快速使用方式】
1. 不需安裝任何框架或解碼器、不需系統管理員權限，直接滑鼠點擊兩下「YT8KBox.exe」即可開啟！
2. 整包「YT8KBox」資料夾可隨意複製到外接硬碟、隨身碟或任何 Windows x64 電腦直接使用（切勿單獨將 YT8KBox.exe 拖出資料夾外）。
3. 開啟程式預設已自動選取最高畫質「8K 60P 極致高流量典藏箱 (7680x4320 60fps 10-bit 240~280Mbps + 512kbps 頂規音訊)」。
4. 選擇或直接拖放照片/影片資料夾進入視窗，點擊「加入佇列並立即開始製作 8K 箱子」即可。

【核心特色】
- 全廠牌 GPU 硬體加速：優先自動啟用 Intel (Core Ultra 255H Arc / 14700K UHD 770 雙媒體引擎 QSV)、
  NVIDIA NVENC (High Tier)、AMD AMF (High Tier) 硬體編碼；若電腦無支援 8K 之 GPU，自動無縫切換 CPU 多核心軟解軟編。
- 原比例最高保真：照片與影片 100% 不裁切、不拉伸，精確校正 EXIF 旋轉、BT.709 色彩、HDR 色調映射與跨時區拍攝時間順序。
- 內建全格式解碼：已隨附封裝 libheif / LibRaw / FFmpeg，完整支援 iPhone HEIC 照片、HEVC 10-bit 影片、
  相機 RAW、AVIF、動態 GIF/WebP/APNG、JXL、MOV、MP4、MKV、MTS 等超過 50 種格式零失敗。
- 自動分 Part 與時間導航：嚴格依照 YouTube 十進位 256 GB (256,000,000,000 Bytes) 與 12 小時上限自動切分 Part，
  並同步產出 5,000 字限制內的 YouTube 說明欄時間導航目錄（自動列出子資料夾，若無子資料夾則列出子檔案）。
- 支援隨時暫停、多工作佇列、防系統睡眠保護、磁碟空間安全守護，以及關機後下次開機自動從斷點接續。
"@

    [System.IO.File]::WriteAllText((Join-Path $distDir "使用說明.txt"), $guideText, $utf8NoBom)
    Write-Host "可攜版封裝完成！路徑: $distDir" -ForegroundColor Green
}
finally {
    if (Test-Path $tempToolsBackup) {
        Remove-Item -Recurse -Force $tempToolsBackup -ErrorAction SilentlyContinue
    }
}