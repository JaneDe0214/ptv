# YT8KBox — YouTube 8K 極致保真影音典藏箱

專為 Windows 平台打造的最高效能 **YouTube 8K (7680×4320) 影音封裝與時間導航備份工具**。可將大量珍貴的照片與影片，以**零裁切、零拉伸、最高保真畫質與頂規音質**依照拍攝時間順序封裝成符合 YouTube 上傳規範（單檔 `<= 256 GB` 且 `<= 12 小時`）的 8K 典藏箱，並自動產生 `5,000 字` 限制內的 YouTube 時間導航說明目錄。

---

## 核心功能與架構亮點

1. **開啟預設最高畫質、依序列出次選項**
   - 首選預設：**8K 60P 極致高流量典藏箱 (`7680×4320 @ 60fps · 10-bit · 240~280Mbps 最高流量 · 48kHz 512kbps 頂規音訊 · .mp4`)**。
   - 次選項依序涵蓋：**8K 60P 無損音訊母帶箱 (`240~280Mbps + PCM 24-bit/48kHz · .mov`)**、**8K 30P 相簿高流量箱 (`160~200Mbps`)**、**4K 60P 超高流量極速箱 (`85~120Mbps`)**、**2K 雲端箱**、**1080p 高清預覽箱**。

2. **全廠牌 GPU 晶片硬體加速（針對 Intel Core Ultra 255H 與 i7-14700K 深度最佳化）**
   - 啟動時自動對本機硬體進行實機 8K / 4K 編碼探測：
     - **Intel Core Ultra 255H (Arc GPU)**：自動支援雙媒體引擎 `hevc_qsv` / `av1_qsv` 8K 10-bit `-low_power 1` (VDENC) 超高速硬體編碼。
     - **Intel Core i7-14700K (UHD Graphics 770)**：自動鎖定雙媒體引擎 `hevc_qsv` 8K 10-bit (`Main10`) `-low_power 1` 與 `vpp_qsv` 零拷貝硬體管線。
     - **NVIDIA / AMD / DirectX 12**：自動支援 `hevc_nvenc`、`av1_nvenc`、`hevc_amf`、`av1_amf`、`hevc_mf`。
     - **CPU 保底**：若目標電腦無支援之 GPU，自動無縫切換為多核心 `libx265` / `libsvtav1` 軟體編解碼。

3. **照片極速 GOP 種子封裝技術（12 倍以上效能提升）**
   - 單張超高畫素照片（如 40MP / 50MP）僅透過內建原生解碼器進行 **1 次** 高精度 Lanczos 等比例縮放，硬體編碼 1 秒基準 GOP 後以無損封包複製擴展秒數，同時維持純正 60fps CFR 時間軸，確保 YouTube 正確識別為 `4320p60`。

4. **HEIC 照片與 HEVC 影片 100% 零失敗雙保險管線**
   - 內建捆綁 `Magick.NET-Q16-x64`（含原生 `libheif`、`libde265`、`LibRaw`、`WebP`、`JXL`）與靜態編譯版 `FFmpeg 9.0`，不依賴 Windows 商店付費 HEVC/HEIF 外掛。
   - 自動處理 EXIF Orientation 直拍轉正、Display P3 廣色域轉 sRGB、iPhone HDR HLG/PQ 色彩空間對齊、Android VFR 變動幀率轉 CFR，以及無聲影片自動補齊對齊音軌。
   - 智慧校正 MP4 QuickTime UTC `creation_time` 與照片本地 EXIF `DateTimeOriginal` 時區差異，確保照片與影片時間穿插分秒不差。

5. **YouTube 256GB / 12 小時自動分 Part 與 5,000 字內時間導航目錄**
   - 依據已完成切片的實際位元組大小與精確秒數自動分卷（`Part01`、`Part02`...）。
   - 各 Part 自動產出獨立的 `YouTube說明導航.txt`（嚴格 `<= 5,000` 字元，並自動淨化 YouTube 禁用的 `<` `>` 尖括號）：
     - 若根目錄下有子資料夾：自動依時間順序產生**子資料夾時間導航目錄**。
     - 若根目錄下無子資料夾：自動依時間順序產生**整個範圍的子檔案時間導航目錄**（檔案極多超過 5,000 字時自動執行二分搜尋等距時間抽樣濃縮）。

6. **支援隨時暫停、關機重開接續與多工作佇列**
   - 採用原子化切片提交（`.tmp` 完成後原子改名）與即時 JSON 狀態持久化，無論手動暫停、關閉程式或電腦重開機，下次開啟皆直接從未完成切片處無損接續。

7. **綠色免安裝隨身封裝（雙擊即用、免管理員權限、防智慧封鎖）**
   - 內嵌 `asInvoker` 與 `longPathAware` Manifest，不彈出 UAC 權限視窗；啟動時自動清除附屬工具的 `Zone.Identifier` 網路下載標記。

---

## 建置與打包綠色免安裝版

```powershell
# 編譯並執行端到端真實硬體測試
dotnet build -c Release
dotnet run --project tests/YT8KBox.Verify/YT8KBox.Verify.csproj -c Release

# 一鍵打包完整 Self-Contained 綠色免安裝資料夾至 dist\YT8KBox
powershell -ExecutionPolicy Bypass -File .\build_portable.ps1
```
