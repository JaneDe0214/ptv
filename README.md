# YT8KBox — YouTube 8K 極致保真影音典藏箱

專為 Windows 平台打造的最高效能 **YouTube 8K (7680×4320) 影音封裝與時間導航備份工具**。可將大量珍貴的照片與影片，以**零裁切、零拉伸、最高保真畫質與頂規音質**依照拍攝時間順序封裝成符合 YouTube 上傳規範（單檔嚴格小於十進位 `256 GB` 且小於 `12 小時`）的 8K 典藏箱，並自動產生 `5,000 字` 限制內的 YouTube 時間導航說明目錄。

---

## 核心功能與架構亮點

1. **開啟預設最高畫質、依序列出次選項**
   - 首選預設：**8K 60P 極致高流量典藏箱 (`7680×4320 @ 60fps · 10-bit · 240~280Mbps 最高流量 · 48kHz 512kbps 頂規音訊 · .mp4`)**。
   - 次選項依序涵蓋：**8K 60P 無損音訊母帶箱 (`240~280Mbps + PCM 24-bit/48kHz · .mov`)**、**8K 30P 相簿高流量箱 (`160~200Mbps`)**、**4K 60P 超高流量極速箱 (`85~120Mbps`)**、**2K 雲端箱**、**1080p 高清預覽箱**。

2. **全廠牌 GPU 晶片硬體加速（針對 Intel Core Ultra 255H 與 i7-14700K 深度最佳化）**
   - 啟動時自動對本機硬體進行實機 8K / 4K 編碼探測（含驅動版本指紋快取與嚴格像素格式檢驗）：
     - **Intel Core Ultra 255H (Arc GPU)**：自動支援雙媒體引擎 `hevc_qsv` / `av1_qsv` 8K 10-bit `-low_power 1` (VDENC) 超高速硬體編碼。
     - **Intel Core i7-14700K (UHD Graphics 770)**：自動鎖定雙媒體引擎 `hevc_qsv` 8K 10-bit (`Main10`) `-low_power 1` 與 `vpp_qsv` 零拷貝硬體管線。
     - **NVIDIA / AMD / DirectX 12**：自動支援 `hevc_nvenc` (`High Tier`)、`av1_nvenc`、`hevc_amf` (`High Tier`)、`av1_amf`、`hevc_mf`。
     - **CPU 保底**：若目標電腦無支援之 GPU，自動無縫切換為多核心 `libx265` / `libsvtav1` 軟體編解碼（跨電腦續傳亦自動鎖定相同串流編碼家族）。

3. **CPU / GPU 有界雙階段解耦流水線與 0.25 秒 Micro-GOP 極速照片封裝**
   - 背景多核心預先解碼超高畫素照片（40MP / 50MP / RAW / HEIC）並以精確 `BT.709` 色彩矩陣渲染，GPU 雙媒體引擎僅需硬體編碼 `0.25 秒 (15 幀)` Micro-GOP 種子，再以精確整數影格雙無損 Stream-Copy 擴展秒數，將使用者等待時間壓縮至極限。

4. **HEIC 照片、相機 RAW、動態圖片與 HEVC/HDR 影片 100% 零失敗管線**
   - 內建捆綁 `Magick.NET-Q16-x64`（含原生 `libheif`、`libde265`、`LibRaw`、`WebP`、`JXL`）與靜態編譯版 `FFmpeg 9.0`，不依賴 Windows 商店付費外掛。
   - 完整支援 EXIF Orientation 轉正、Display P3 / AdobeRGB / CMYK 色彩空間校正、動態 `GIF / WebP / APNG` 動畫保留、非方形像素（如 AVCHD `1440×1080 SAR 4:3`）比例還原，以及缺失色彩標籤之 HDR (`HLG / PQ`) Hable 色調映射。
   - 內建相簿主時區對齊（Two-Pass Album TimeZone Alignment）、Apple `creationdate` 與相機錄影結束時間回推起點，跨時區旅遊照片與影片穿插分秒不差。

5. **YouTube 十進位 256GB / 12 小時自動分 Part 與 5,000 字內時間導航目錄**
   - 嚴格對齊 YouTube 十進位 `256 GB (256,000,000,000 Bytes ≈ 238.4 GiB)` 與 `12 小時 (43,200 秒)` 硬上限，內建 Post-Merge Gatekeeper 合併後守門員與 `-f segment` 單趟無損關鍵幀切分。
   - 各 Part 自動產出獨立的 `YouTube說明導航.txt`（嚴格 `<= 5,000` 字元，支援線性時長漂移校正、YouTube `>=10 秒` 章節自動聚合與 Emoji 字素叢集無損截斷）：
     - 若根目錄下有子資料夾：自動依時間順序產生**子資料夾時間導航目錄**（單一子資料夾自動展開內部項目）。
     - 若根目錄下無子資料夾：自動依時間順序產生**整個範圍的子檔案時間導航目錄**。

6. **支援隨時暫停、關機重開接續、防系統睡眠與多工作佇列**
   - 內建 Windows 電源防休眠守衛（阻止 S3 睡眠與 S0ix 現代待命，允許螢幕關閉）、輸出磁碟專屬快取（`.yt8kbox_cache` 避免塞爆 C 槽）、磁碟空間安全斷路器與外接硬碟代號自動重定位。

7. **深淺色系智慧主題與綠色免安裝隨身封裝（雙擊即用、免管理員權限、支援 >260 超長路徑）**
   - 支援**深色 / 淺色雙主題切換**：開啟預設**自動跟隨 Windows 裝置主題**（系統切換深淺色時即時無縫同步，連同視窗標題列一併切換），亦可隨時手動鎖定深色或淺色模式；全介面文字皆通過 WCAG 2.1 高對比度調校，淺色與深色下皆清晰銳利零死角。
   - 內嵌 `asInvoker` 與 `longPathAware` Manifest，單一執行個體 Mutex 防雙開衝突，並全程透過 `file:\\?\` 長路徑協議呼叫外部編碼器，突破 Windows `260` 字元路徑限制。

---

## 建置與打包綠色免安裝版

```powershell
# 編譯專案 (Debug / Release)
dotnet build -c Debug
dotnet build -c Release

# 一鍵打包完整 Self-Contained 綠色免安裝資料夾至 dist\YT8KBox
powershell -ExecutionPolicy Bypass -File .\build_portable.ps1
```
