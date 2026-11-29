param(
    [string]$CertThumbprint = "",
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

$projRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$distDir  = if ([string]::IsNullOrWhiteSpace($OutputDir)) { Join-Path $projRoot "dist\YT8KBox" } else {
    if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $projRoot $OutputDir }
}
$toolsDir = Join-Path $distDir "tools"

# 僅檢查目標輸出目錄內是否正在執行 YT8KBox.exe（不干擾其他目錄中的實例，並保護使用者佇列資料不被覆寫）
$normDistDir = [System.IO.Path]::GetFullPath($distDir).TrimEnd('\')
$runningApp = Get-Process -Name "YT8KBox" -ErrorAction SilentlyContinue | Where-Object {
    try {
        $p = $_.Path
        $p -and ([System.IO.Path]::GetFullPath((Split-Path -Parent $p)).TrimEnd('\') -ieq $normDistDir)
    } catch { $true }
}
if ($runningApp) {
    throw "偵測到目標目錄內的 YT8KBox.exe 正在執行中 ($normDistDir)，請先關閉程式後再執行原地升級打包，以免檔案鎖定！"
}

# 先預備既有隨附的 ffmpeg.exe / ffprobe.exe 與伴隨 DLL（避免清理舊執行檔時把唯一的工具來源刪掉）
$tempToolsBackup = Join-Path $env:TEMP ("yt8k_tools_bak_" + [Guid]::NewGuid().ToString("N").Substring(0,8))
$existingDistFfmpeg = Join-Path $toolsDir "ffmpeg.exe"
$existingDistFfprobe = Join-Path $toolsDir "ffprobe.exe"
if ((Test-Path -LiteralPath $existingDistFfmpeg) -and (Test-Path -LiteralPath $existingDistFfprobe)) {
    New-Item -ItemType Directory -Force -Path $tempToolsBackup | Out-Null
    Get-ChildItem -LiteralPath $toolsDir -File -ErrorAction SilentlyContinue | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $tempToolsBackup $_.Name) -Force
    }
}

$toolsRestored = $false
try {
    Write-Host "[1/5] 準備可攜版發佈目錄（自動保留既有 data\\ 與 work_cache\\ 使用者佇列資料）: $distDir" -ForegroundColor Cyan
    if (Test-Path -LiteralPath $distDir) {
        Get-ChildItem -LiteralPath $distDir -Force -ErrorAction SilentlyContinue | Where-Object {
            $_.Name -notin @("data", "work_cache")
        } | ForEach-Object {
            Remove-Item -LiteralPath $_.FullName -Recurse -Force
        }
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
    $ffmpegPath = $null
    $ffprobePath = $null

    # 優先順序：既有完整版備份 -> 專案 tools/ 快取 -> 系統 PATH (需同級同時具備) -> WinGet Packages (優先挑選同目錄兼備 ffprobe 之完整版)
    $bakFfmpeg = Join-Path $tempToolsBackup "ffmpeg.exe"
    $bakFfprobe = Join-Path $tempToolsBackup "ffprobe.exe"
    $repoToolsFfmpeg = Join-Path $projRoot "tools\ffmpeg.exe"
    $repoToolsFfprobe = Join-Path $projRoot "tools\ffprobe.exe"

    $ffmpegCmd = Get-Command ffmpeg.exe -CommandType Application -ErrorAction SilentlyContinue
    $ffprobeCmd = Get-Command ffprobe.exe -CommandType Application -ErrorAction SilentlyContinue
    if ((Test-Path -LiteralPath $bakFfmpeg) -and (Test-Path -LiteralPath $bakFfprobe)) {
        $ffmpegPath = $bakFfmpeg
        $ffprobePath = $bakFfprobe
    } elseif ((Test-Path -LiteralPath $repoToolsFfmpeg) -and (Test-Path -LiteralPath $repoToolsFfprobe)) {
        $ffmpegPath = $repoToolsFfmpeg
        $ffprobePath = $repoToolsFfprobe
    } elseif ($ffmpegCmd -and $ffprobeCmd -and -not [string]::IsNullOrWhiteSpace($ffmpegCmd.Source) -and -not [string]::IsNullOrWhiteSpace($ffprobeCmd.Source) -and (Test-Path -LiteralPath $ffmpegCmd.Source) -and (Test-Path -LiteralPath $ffprobeCmd.Source)) {
        $ffmpegPath = $ffmpegCmd.Source
        $ffprobePath = $ffprobeCmd.Source
    } else {
        $wingetPkg = Join-Path $env:LOCALAPPDATA "Microsoft\WinGet\Packages"
        if (Test-Path -LiteralPath $wingetPkg) {
            $allFfmpeg = Get-ChildItem -LiteralPath $wingetPkg -Filter "ffmpeg.exe" -Recurse -File -ErrorAction SilentlyContinue
            foreach ($cand in $allFfmpeg) {
                $pairProbe = Join-Path (Split-Path -Parent $cand.FullName) "ffprobe.exe"
                if (Test-Path -LiteralPath $pairProbe) {
                    $ffmpegPath = $cand.FullName
                    $ffprobePath = $pairProbe
                    break
                }
            }
            if (-not $ffmpegPath -and $allFfmpeg) {
                $ffmpegPath = ($allFfmpeg | Select-Object -First 1).FullName
            }
            if (-not $ffprobePath) {
                $ffprobePath = Get-ChildItem -LiteralPath $wingetPkg -Filter "ffprobe.exe" -Recurse -File -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
            }
        }
    }

    if (-not $ffmpegPath -or -not (Test-Path -LiteralPath $ffmpegPath)) {
        throw "找不到 ffmpeg.exe 可供封裝！"
    }
    if (-not $ffprobePath -or -not (Test-Path -LiteralPath $ffprobePath)) {
        throw "找不到 ffprobe.exe 可供封裝！"
    }

    Copy-Item -LiteralPath $ffmpegPath -Destination (Join-Path $toolsDir "ffmpeg.exe") -Force
    Copy-Item -LiteralPath $ffprobePath -Destination (Join-Path $toolsDir "ffprobe.exe") -Force

    # 若來源為 shared 版 FFmpeg/FFprobe，同時從兩者所在目錄複製隨附 .dll
    $ffDirs = @((Split-Path -Parent $ffmpegPath), (Split-Path -Parent $ffprobePath)) | Select-Object -Unique
    foreach ($dirItem in $ffDirs) {
        if (Test-Path -LiteralPath $dirItem) {
            Get-ChildItem -LiteralPath $dirItem -Filter "*.dll" -File -ErrorAction SilentlyContinue | ForEach-Object {
                Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $toolsDir $_.Name) -Force
            }
        }
    }
    $toolsRestored = $true

    Write-Host "[4/5] 執行隨附 FFmpeg 與 FFprobe 引擎完整性與版本自檢..." -ForegroundColor Cyan
    $ffmpegVerLines = & (Join-Path $toolsDir "ffmpeg.exe") -version
    if ($LASTEXITCODE -ne 0) {
        throw "隨附 ffmpeg.exe 自檢失敗（ExitCode=$LASTEXITCODE）！"
    }
    $verOutFfmpeg = $ffmpegVerLines | Select-Object -First 1
    $ffprobeVerLines = & (Join-Path $toolsDir "ffprobe.exe") -version
    if ($LASTEXITCODE -ne 0) {
        throw "隨附 ffprobe.exe 自檢失敗（ExitCode=$LASTEXITCODE）！"
    }
    $verOutFfprobe = $ffprobeVerLines | Select-Object -First 1
    Write-Host "  -> 隨附 FFmpeg  驗證通過: $verOutFfmpeg" -ForegroundColor Green
    Write-Host "  -> 隨附 FFprobe 驗證通過: $verOutFfprobe" -ForegroundColor Green

    Write-Host "[5/5] 移除 Zone.Identifier 智慧封鎖標記並寫入隨身使用說明..." -ForegroundColor Cyan
    Get-ChildItem -LiteralPath $distDir -Recurse -File | ForEach-Object {
        Unblock-File -LiteralPath $_.FullName -ErrorAction SilentlyContinue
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
            (Join-Path $distDir "YT8KBox.Core.dll"),
            (Join-Path $distDir "Magick.Native-Q16-x64.dll"),
            (Join-Path $distDir "Magick.NET-Q16-x64.dll"),
            (Join-Path $distDir "Magick.NET.Core.dll"),
            (Join-Path $distDir "MetadataExtractor.dll"),
            (Join-Path $distDir "XmpCore.dll"),
            (Join-Path $toolsDir "ffmpeg.exe"),
            (Join-Path $toolsDir "ffprobe.exe")
        )
        foreach ($t in $targetsToSign) {
            if (Test-Path -LiteralPath $t) {
                $sig = Set-AuthenticodeSignature -LiteralPath $t -Certificate $cert -HashAlgorithm SHA256 -TimestampServer "http://timestamp.digicert.com"
                if ($sig.Status -ne "Valid" -and $sig.Status -ne "UnknownError") {
                    Write-Warning "數位簽章警告 ($t): $($sig.StatusMessage)"
                }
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
- 內建 180+ 全格式解碼：已隨附封裝 libheif / LibRaw / FFmpeg，完整支援 iPhone HEIC/ProRAW、HEVC 10-bit、
  各廠相機 RAW、AVIF、JXL、動態 GIF/WebP/APNG、傳統光碟 .VOB/.DAT、光碟映像檔 .ISO/.IMG/.UDF 免掛載零複製直讀、
  以及 38+ 種手機通話錄音/語音備忘錄/無損音訊（MP3/M4A/WAV/AMR/OPUS/OGG/FLAC/AAC/WMA/CAF 等）極速典藏卡封裝。
- 自動分 Part、彈性空間調度（每 Part 自動暫停／刪檔續作／隨時提前成卷）、SRT 字幕備註與完整清單：嚴格依照 YouTube 十進位 256 GB 與 12 小時上限自動切分 Part，
  支援「每合併完 1 個 Part 即時刪除該卷暫存切片」與「每完成 1 個 Part 自動暫停」；使用者將完成的 Part 上傳雲端後可安全刪除本機影片檔釋放硬碟空間，
  再點「繼續」直接接續製作下一卷（絕不重做已刪 Part），亦支援暫停期間手動一鍵「提前封裝已轉切片」與低空間自動提前成卷防死鎖；
  每卷同步自動產出 5,000 字內 YouTube 說明導航、同名 .srt 字幕備註檔與完整時間軸清單 (.txt 與 Excel 專用 UTF-8 BOM .csv)。
- 內建 YouTube Data API v3 極速斷點續傳引擎：支援 Google OAuth 2.0 PKCE 一次性授權（Windows DPAPI 加密保存免重複登入）、
  64/128 MB HTTP/2 大區塊串流與多卷並行上傳吃滿光纖頻寬、斷線／重開機 308 精準斷點續傳，自動填寫標題、時間軸說明、
  預設「私人 (Private)」隱私權，並可自動上傳同名 .srt 成為 YouTube CC 字幕備註軌！
- 支援隨時暫停、多工作佇列、防系統睡眠保護、磁碟空間安全守護，以及關機後下次開機自動從斷點接續。
"@

    [System.IO.File]::WriteAllText((Join-Path $distDir "使用說明.txt"), $guideText, $utf8NoBom)
    Write-Host "可攜版封裝完成！路徑: $distDir" -ForegroundColor Green
}
finally {
    if ((-not $toolsRestored) -and (Test-Path -LiteralPath $tempToolsBackup)) {
        $bakCheck = Join-Path $tempToolsBackup "ffmpeg.exe"
        if (Test-Path -LiteralPath $bakCheck) {
            New-Item -ItemType Directory -Force -Path $toolsDir | Out-Null
            Get-ChildItem -LiteralPath $tempToolsBackup -File -ErrorAction SilentlyContinue | ForEach-Object {
                Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $toolsDir $_.Name) -Force
            }
            Write-Host "打包中斷：已自動還原既有 tools\ 內的 FFmpeg / FFprobe，避免工具遺失。" -ForegroundColor Yellow
        }
    }
    if (Test-Path -LiteralPath $tempToolsBackup) {
        Remove-Item -LiteralPath $tempToolsBackup -Recurse -Force -ErrorAction SilentlyContinue
    }
}