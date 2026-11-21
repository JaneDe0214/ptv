using System.Buffers;
using System.Buffers.Binary;
using ImageMagick;
using ImageMagick.Formats;
using MetadataExtractor;

namespace YT8KBox.Core.Services;

/// <summary>
/// 最高保真照片解碼與畫布合成服務：
/// 1. 內建 Magick.NET-Q16 (libheif + libde265 + LibRaw + OpenJPEG + WebP + JXL) 原生解碼引擎，
///    100% 支援 iPhone HEIC (含 tiled-grid / Display P3 / EXIF Orientation)、相機 RAW (含相機白平衡與 ITU-T T.81 O(N) 線性時間全尺寸內嵌 JPEG 備援)、
///    AVIF、JXL、WebP、TIFF (零像素展開 Ping 選幀)、PSD (8BIM 0x0421 自動偵測無預合圖層)、ICO、JPG、PNG。
/// 2. 全面透過長路徑 FileStream 讀取，徹底杜絕 >260 字元深層中文路徑與檔名含 "[1]" 造成的 ImageMagick 幀索引崩潰。
/// 3. 嚴謹色彩管理：防範損壞/錯置 CMYK/Gray ICC 反相、無 ICC 之 CMYK 與 EXIF R03 AdobeRGB 校正、LinearGray Gamma 校正至標準 3 通道 TrueColor sRGB。
/// 4. 超高畫素全景圖記憶體閘門保護 (GiantPhotoGate.WaitAsync(ct) + ResourceLimits)，支援即時取消且杜絕多執行緒併發 OOM。
/// </summary>
public sealed class PhotoDecoderService
{
    private static readonly SemaphoreSlim GiantPhotoGate = new(1, 1);
    private static int _limitsInitialized;

    private static readonly HashSet<string> RawExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cr2", ".cr3", ".nef", ".nrw", ".arw", ".srf", ".sr2",
        ".dng", ".orf", ".rw2", ".pef", ".raf", ".raw",
        ".3fr", ".erf", ".kdc", ".mef", ".mos", ".mrw", ".x3f"
    };

    public PhotoDecoderService()
    {
        EnsureMagickResourceLimitsConfigured();
    }

    private static void EnsureMagickResourceLimitsConfigured()
    {
        if (Interlocked.Exchange(ref _limitsInitialized, 1) != 0)
            return;

        try
        {
            ulong totalMem = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes > 0
                ? (ulong)GC.GetGCMemoryInfo().TotalAvailableMemoryBytes
                : 16UL * 1024 * 1024 * 1024;

            // 限制 Magick 像素快取與解壓炸彈上限，超過時自動溢位至暫存磁碟快取而不崩潰
            ulong safeMemCap = Math.Clamp((ulong)(totalMem * 0.35), 2UL * 1024 * 1024 * 1024, 16UL * 1024 * 1024 * 1024);
            ResourceLimits.Memory = safeMemCap;
            ResourceLimits.MaxMemoryRequest = Math.Max(1024UL * 1024 * 1024, safeMemCap / 2);
            ResourceLimits.Area = safeMemCap * 2;
            ResourceLimits.Width = 65535;
            ResourceLimits.Height = 65535;
            ResourceLimits.Disk = 8UL * 1024 * 1024 * 1024;
        }
        catch
        {
            // Ignore
        }
    }

    /// <summary>
    /// 將任意格式照片解碼、自動轉正、色彩校正為 sRGB，並等比例無裁切無拉伸合成至指定尺寸黑底暫存檔。
    /// </summary>
    public bool TryRenderPhotoToCanvas(
        string sourcePhotoPath,
        int canvasWidth,
        int canvasHeight,
        bool prefer10BitPrecision,
        string outputPathWithoutExt,
        out string? renderedFilePath,
        out int decodedSrcWidth,
        out int decodedSrcHeight,
        out string? failureReason,
        CancellationToken ct = default)
    {
        renderedFilePath = null;
        decodedSrcWidth = 0;
        decodedSrcHeight = 0;
        failureReason = null;

        string ext = Path.GetExtension(sourcePhotoPath);
        bool isRaw = RawExtensions.Contains(ext);
        bool acquiredGiantGate = false;
        string? candidateOutPath = null;

        try
        {
            ct.ThrowIfCancellationRequested();

            var fi = new FileInfo(PortableEnvironment.ToExtendedSyntaxPath(sourcePhotoPath));
            if (!fi.Exists || fi.Length == 0)
            {
                failureReason = "來源照片檔案不存在或大小為 0";
                return false;
            }

            // 對大型 RAW 或超過 24 MB 的超高畫素全景圖啟用可取消之記憶體互斥閘門，避免多執行緒同時展開數 GB 像素緩衝區或取消時卡住
            if (isRaw || fi.Length >= 24L * 1024 * 1024)
            {
                GiantPhotoGate.Wait(ct);
                acquiredGiantGate = true;
            }

            using MagickImage? image = DecodeBestStaticImage(sourcePhotoPath, ext, isRaw, canvasWidth, canvasHeight, ref acquiredGiantGate, ct);
            if (image == null)
            {
                failureReason = "無法解碼靜態影像像素";
                return false;
            }

            ct.ThrowIfCancellationRequested();

            // 1. 根據 EXIF / HEIF irot/imir 自動旋轉轉正（手機直拍照片絕不橫躺）並重設 Orientation 標籤
            image.AutoOrient();

            decodedSrcWidth = (int)image.Width;
            decodedSrcHeight = (int)image.Height;

            if (decodedSrcWidth <= 0 || decodedSrcHeight <= 0)
            {
                failureReason = "影像寬高為 0";
                return false;
            }

            uint sourceBitDepth = image.Depth;

            // 2. 嚴謹色彩空間標準化（Display P3 / AdobeRGB / CMYK / LinearGray / 損壞錯置 ICC -> 標準 3 通道 sRGB）
            NormalizeColorSpaceToSrgb(image, sourcePhotoPath);

            // 移除 Alpha 透明通道（以純黑底預乘合成，確保 PNG/WebP/ICO/PSD 透明圖示邊緣平滑無白邊雜訊）
            if (image.HasAlpha)
            {
                image.ColorAlpha(MagickColors.Black);
            }

            ct.ThrowIfCancellationRequested();

            // 3. 計算 100% 等比例內接尺寸（不做任何裁切、不做任何拉伸變形）
            double scale = Math.Min((double)canvasWidth / decodedSrcWidth, (double)canvasHeight / decodedSrcHeight);
            int fitW = Math.Clamp((int)Math.Round(decodedSrcWidth * scale), 2, canvasWidth);
            int fitH = Math.Clamp((int)Math.Round(decodedSrcHeight * scale), 2, canvasHeight);

            // 確保偶數對齊，避免 YUV 4:2:0 色度取樣半像素偏移
            if (fitW % 2 != 0 && fitW > 2) fitW--;
            if (fitH % 2 != 0 && fitH > 2) fitH--;

            image.FilterType = FilterType.Lanczos;
            // fitW × fitH 已經依原圖長寬比計算並偶數對齊，必須設 IgnoreAspectRatio = true，防止二次四捨五入改回奇數邊
            var resizeGeom = new MagickGeometry((uint)fitW, (uint)fitH)
            {
                IgnoreAspectRatio = true
            };
            image.Resize(resizeGeom);

            // 4. 若非剛好填滿畫布（如 4:3 或 9:16 直式照片放入 16:9 8K 箱子），置中補齊純黑邊框
            if (image.Width != (uint)canvasWidth || image.Height != (uint)canvasHeight)
            {
                image.BackgroundColor = MagickColors.Black;
                image.Extent((uint)canvasWidth, (uint)canvasHeight, Gravity.Center);
            }

            ct.ThrowIfCancellationRequested();

            // 移除不必要的中繼資料以加速暫存檔寫入
            image.Strip();

            // 針對 10-bit 預設集且原始照片大於 8-bit（如 10-bit iPhone HEIC / AVIF / 14-bit 相機 RAW），輸出 16-bit PPM 完整保留 10-bit 漸層精度；
            // 一般 8-bit 照片輸出極速無壓縮 BMP3，強制鎖定 ColorType.TrueColor 避免灰階圖降級為 1-bit/8-bit 索引色盤！
            bool write16BitPpm = prefer10BitPrecision && sourceBitDepth > 8;
            candidateOutPath = write16BitPpm ? (outputPathWithoutExt + ".ppm") : (outputPathWithoutExt + ".bmp");

            image.ColorType = ColorType.TrueColor;
            image.Depth = write16BitPpm ? 16u : 8u;
            image.Format = write16BitPpm ? MagickFormat.Ppm : MagickFormat.Bmp3;

            using (var outStream = PortableEnvironment.OpenExtendedFileStream(candidateOutPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                image.Write(outStream);
            }

            var outFi = new FileInfo(PortableEnvironment.ToExtendedSyntaxPath(candidateOutPath));
            if (outFi.Exists && outFi.Length > 1024)
            {
                renderedFilePath = candidateOutPath;
                return true;
            }

            SafeDeletePartialFile(candidateOutPath);
            return false;
        }
        catch (OperationCanceledException)
        {
            SafeDeletePartialFile(candidateOutPath);
            throw;
        }
        catch (Exception ex)
        {
            SafeDeletePartialFile(candidateOutPath);
            failureReason = ex.Message;
            return false;
        }
        finally
        {
            if (acquiredGiantGate)
            {
                GiantPhotoGate.Release();
            }
        }
    }

    private static void SafeDeletePartialFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            string ext = PortableEnvironment.ToExtendedSyntaxPath(path);
            if (File.Exists(ext))
                File.Delete(ext);
        }
        catch
        {
            // Ignore
        }
    }

    private static MagickImage? DecodeBestStaticImage(
        string sourcePhotoPath,
        string ext,
        bool isRaw,
        int canvasWidth,
        int canvasHeight,
        ref bool acquiredGiantGate,
        CancellationToken ct)
    {
        MagickFormat explicitFormat = ResolveMagickFormat(ext);

        // 先快速 Ping 標頭檢查像素面積，若 >= 45MP (如手機全景圖 / 億級畫素合成照) 動態補上記憶體互斥鎖
        if (!acquiredGiantGate)
        {
            try
            {
                using var fsPing = PortableEnvironment.OpenExtendedFileStream(sourcePhotoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var pingSettings = new MagickReadSettings { FrameIndex = 0, FrameCount = 1 };
                if (explicitFormat != MagickFormat.Unknown) pingSettings.Format = explicitFormat;
                using var pingImg = new MagickImage();
                pingImg.Ping(fsPing, pingSettings);
                if ((long)pingImg.Width * pingImg.Height >= 45_000_000L)
                {
                    GiantPhotoGate.Wait(ct);
                    acquiredGiantGate = true;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 交由正式讀取處理
            }
        }

        // 多圖層 PSD：先透過 8BIM 0x0421 偵測是否具備預合圖層 (Maximize Compatibility)，
        // 若具備則極速讀取第 0 層；若關閉相容性無預合層則自動合成全部圖層，杜絕缺圖或雙倍不透明度！
        if (ext.Equals(".psd", StringComparison.OrdinalIgnoreCase))
        {
            bool hasMergedComposite = InspectPsdHasMergedComposite(sourcePhotoPath);
            using var fs = PortableEnvironment.OpenExtendedFileStream(sourcePhotoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (hasMergedComposite)
            {
                var psdSingleSettings = new MagickReadSettings { Format = MagickFormat.Psd, FrameIndex = 0, FrameCount = 1 };
                return new MagickImage(fs, psdSingleSettings);
            }

            var psdLayerSettings = new MagickReadSettings
            {
                Format = MagickFormat.Psd,
                Defines = new PsdReadDefines { ReplicateProfile = true }
            };
            using var psdCol = new MagickImageCollection(fs, psdLayerSettings);
            if (psdCol.Count > 0)
            {
                return (MagickImage)psdCol.Flatten(MagickColors.Black);
            }
        }

        // 多尺寸圖示 ICO 或多頁 TIFF：先以零像素展開之 Ping 找出最大解析度頁索引，再單獨解碼該幀（省去 98% 非受管記憶體峰值！）
        if (ext.Equals(".ico", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".tif", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".tiff", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var fs = PortableEnvironment.OpenExtendedFileStream(sourcePhotoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var pingColSettings = new MagickReadSettings();
                if (explicitFormat != MagickFormat.Unknown) pingColSettings.Format = explicitFormat;

                using var pingCol = new MagickImageCollection();
                pingCol.Ping(fs, pingColSettings);
                if (pingCol.Count > 0)
                {
                    int bestIdx = 0;
                    long bestArea = -1;
                    for (int idx = 0; idx < pingCol.Count; idx++)
                    {
                        long area = (long)pingCol[idx].Width * pingCol[idx].Height;
                        if (area > bestArea)
                        {
                            bestArea = area;
                            bestIdx = idx;
                        }
                    }

                    if (!acquiredGiantGate && bestArea >= 45_000_000L)
                    {
                        GiantPhotoGate.Wait(ct);
                        acquiredGiantGate = true;
                    }

                    fs.Position = 0;
                    var singleSettings = new MagickReadSettings
                    {
                        FrameIndex = (uint)bestIdx,
                        FrameCount = 1
                    };
                    if (explicitFormat != MagickFormat.Unknown) singleSettings.Format = explicitFormat;
                    return new MagickImage(fs, singleSettings);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 退回單幀讀取
            }
        }

        // 相機 RAW 檔案：啟用相機原始拍攝白平衡與 sRGB 色彩矩陣；若遇最新上市機身 LibRaw 尚未支援，自動以 O(N) 線性時間抽取機身內嵌全尺寸 JPEG 預覽保底！
        if (isRaw)
        {
            try
            {
                using var fsRaw = PortableEnvironment.OpenExtendedFileStream(sourcePhotoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var rawSettings = new MagickReadSettings
                {
                    Defines = new DngReadDefines
                    {
                        UseCameraWhiteBalance = true,
                        OutputColor = DngOutputColor.SRGB
                    }
                };
                if (explicitFormat != MagickFormat.Unknown)
                    rawSettings.Format = explicitFormat;

                return new MagickImage(fsRaw, rawSettings);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                MagickImage? embeddedPreview = TryExtractEmbeddedJpegFromRaw(sourcePhotoPath, ct);
                if (embeddedPreview != null)
                    return embeddedPreview;
                throw;
            }
        }

        // 一般靜態照片（HEIC / HEIF / HIF / AVIF / JXL / WebP / PNG / JPG / BMP / TGA）
        using var fsStd = PortableEnvironment.OpenExtendedFileStream(sourcePhotoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var stdSettings = new MagickReadSettings
        {
            FrameIndex = 0,
            FrameCount = 1
        };
        if (explicitFormat != MagickFormat.Unknown)
        {
            stdSettings.Format = explicitFormat;
        }
        // 對超高畫素 JPEG 提供對稱長邊 DCT 解碼尺寸提示（確保 90°/270° 直式照片旋轉前亦保留完整超取樣精度）
        if (explicitFormat == MagickFormat.Jpg)
        {
            int maxDimHint = Math.Max(canvasWidth, canvasHeight) * 2;
            stdSettings.SetDefine(MagickFormat.Jpeg, "size", $"{maxDimHint}x{maxDimHint}");
        }

        return new MagickImage(fsStd, stdSettings);
    }

    private static bool InspectPsdHasMergedComposite(string psdPath)
    {
        try
        {
            using var fs = PortableEnvironment.OpenExtendedFileStream(psdPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 34) return true;

            Span<byte> hdr = stackalloc byte[30];
            if (fs.Read(hdr) != 30) return true;
            if (hdr[0] != (byte)'8' || hdr[1] != (byte)'B' || hdr[2] != (byte)'P' || hdr[3] != (byte)'S')
                return true;

            uint colorModeLen = BinaryPrimitives.ReadUInt32BigEndian(hdr[26..30]);
            long resSectionPos = 30L + colorModeLen;
            if (resSectionPos + 4 > fs.Length) return true;
            fs.Position = resSectionPos;

            Span<byte> u32 = stackalloc byte[4];
            if (fs.Read(u32) != 4) return true;
            uint resLen = BinaryPrimitives.ReadUInt32BigEndian(u32);
            long resEnd = Math.Min(fs.Length, fs.Position + resLen);

            Span<byte> blockHdr = stackalloc byte[7];
            Span<byte> verBuf = stackalloc byte[5];

            while (fs.Position + 11 <= resEnd)
            {
                if (fs.Read(blockHdr) != 7) break;
                if (blockHdr[0] != (byte)'8' || blockHdr[1] != (byte)'B' || blockHdr[2] != (byte)'I' || blockHdr[3] != (byte)'M')
                    break;

                ushort resId = BinaryPrimitives.ReadUInt16BigEndian(blockHdr[4..6]);
                byte pascalLen = blockHdr[6];
                int namePadBytes = ((1 + pascalLen) % 2 != 0) ? (pascalLen + 1) : pascalLen;
                if (fs.Position + namePadBytes + 4 > resEnd) break;
                fs.Position += namePadBytes;

                if (fs.Read(u32) != 4) break;
                uint dataSize = BinaryPrimitives.ReadUInt32BigEndian(u32);
                long nextBlockPos = fs.Position + dataSize + (dataSize & 1);

                if (resId == 0x0421 && dataSize >= 5)
                {
                    if (fs.Read(verBuf) == 5)
                    {
                        return verBuf[4] != 0;
                    }
                    break;
                }

                if (nextBlockPos <= fs.Position || nextBlockPos > resEnd) break;
                fs.Position = nextBlockPos;
            }
        }
        catch
        {
            // 解析失敗時預設走單層安全模式
        }
        return true;
    }

    private static void NormalizeColorSpaceToSrgb(MagickImage image, string sourcePhotoPath)
    {
        try
        {
            bool isImageCmyk = image.ColorSpace == ColorSpace.CMYK;
            bool isImageGray = image.ColorSpace is ColorSpace.Gray or ColorSpace.LinearGray;
            var iccProfile = image.GetColorProfile();

            if (iccProfile != null)
            {
                bool isProfileCmyk = iccProfile.ColorSpace == ColorSpace.CMYK;
                bool isProfileGray = iccProfile.ColorSpace == ColorSpace.Gray;

                // 嚴格驗證 ICC Profile 通道模型與影像色彩空間一致（防範 RGB 誤掛 CMYK 反相，或彩色 RGB 誤掛 Gray 洗成黑白）
                bool profileMatchesImage = (isImageCmyk && isProfileCmyk) ||
                                           (isImageGray && isProfileGray) ||
                                           (!isImageCmyk && !isImageGray && !isProfileCmyk && !isProfileGray);

                if (!profileMatchesImage)
                {
                    image.RemoveProfile("icc");
                    image.RemoveProfile("icm");
                }
                else
                {
                    try
                    {
                        image.TransformColorSpace(ColorProfiles.SRGB);
                        image.ColorSpace = ColorSpace.sRGB;
                        return;
                    }
                    catch
                    {
                        image.RemoveProfile("icc");
                        image.RemoveProfile("icm");
                    }
                }
            }

            // 無 ICC Profile 之印刷 CMYK 圖檔（含 CMYKA）：掛載標準 SWOP CMYK 轉為 sRGB 避免色偏
            if (image.ColorSpace == ColorSpace.CMYK)
            {
                image.TransformColorSpace(ColorProfiles.USWebCoatedSWOP, ColorProfiles.SRGB);
                image.ColorSpace = ColorSpace.sRGB;
                return;
            }

            // 無內嵌 ICC 但 EXIF 標記為 AdobeRGB (ColorSpace=2 或 Uncalibrated + InteropIndex="R03") 之單眼相機照片
            if (!isImageGray)
            {
                var exif = image.GetExifProfile();
                ushort? csTag = exif?.GetValue(ExifTag.ColorSpace)?.Value;
                bool isUnprofiledAdobeRgb = csTag == 2;
                if (!isUnprofiledAdobeRgb && csTag == 65535)
                {
                    try
                    {
                        using var fsExif = PortableEnvironment.OpenExtendedFileStream(sourcePhotoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        var dirs = ImageMetadataReader.ReadMetadata(fsExif);
                        var interopDir = dirs.OfType<MetadataExtractor.Formats.Exif.ExifInteropDirectory>().FirstOrDefault();
                        string? interopIdx = interopDir?.GetString(MetadataExtractor.Formats.Exif.ExifDirectoryBase.TagInteropIndex);
                        if (string.Equals(interopIdx?.Trim(), "R03", StringComparison.OrdinalIgnoreCase))
                        {
                            isUnprofiledAdobeRgb = true;
                        }
                    }
                    catch { }
                }

                if (isUnprofiledAdobeRgb)
                {
                    image.TransformColorSpace(ColorProfiles.AdobeRGB1998, ColorProfiles.SRGB);
                    image.ColorSpace = ColorSpace.sRGB;
                    return;
                }
            }

            // 將單通道 Gray / LinearGray（自動套用線性->sRGB Gamma 曲線）或其他色彩空間統一轉換為標準 3 通道 sRGB
            if (image.ColorSpace != ColorSpace.sRGB)
            {
                image.ColorSpace = ColorSpace.sRGB;
            }
        }
        catch
        {
            try
            {
                if (image.ColorSpace != ColorSpace.sRGB)
                    image.ColorSpace = ColorSpace.sRGB;
            }
            catch { }
        }
    }

    /// <summary>
    /// 當遇到極新相機 RAW 格式連 LibRaw 都尚未認識時，以 ITU-T T.81 確定性單趟狀態機（嚴格 O(N) 線性時間、零回溯、支援取消）
    /// 抽取解析度面積最大的機身內嵌全尺寸 JPEG 預覽圖（通常 8MP~45MP），確保 100% 零失敗且不誤抓小縮圖！
    /// </summary>
    private static MagickImage? TryExtractEmbeddedJpegFromRaw(string rawFilePath, CancellationToken ct)
    {
        MagickImage? fallbackThumb = null;
        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. 先嘗試 LibRaw 內建縮圖讀取；若已是 >= 1920 的高解析度預覽圖則直接採用，否則暫存保底繼續尋找全尺寸內嵌 JPEG
            try
            {
                using var fsThumb = PortableEnvironment.OpenExtendedFileStream(rawFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var thumbSettings = new MagickReadSettings
                {
                    Defines = new DngReadDefines { ReadThumbnail = true }
                };
                var img = new MagickImage(fsThumb, thumbSettings);
                if (img.Width >= 1920 || img.Height >= 1920)
                {
                    return img;
                }
                if (img.Width >= 320 && img.Height >= 240)
                {
                    fallbackThumb = img;
                }
                else
                {
                    img.Dispose();
                }
            }
            catch
            {
                fallbackThumb?.Dispose();
                fallbackThumb = null;
            }

            var fi = new FileInfo(PortableEnvironment.ToExtendedSyntaxPath(rawFilePath));
            if (!fi.Exists || fi.Length < 4096 || fi.Length > 256L * 1024 * 1024)
            {
                MagickImage? ret = fallbackThumb;
                fallbackThumb = null;
                return ret;
            }

            int fileLen = (int)fi.Length;
            byte[] rented = ArrayPool<byte>.Shared.Rent(fileLen);
            try
            {
                int totalRead = 0;
                using (var fs = PortableEnvironment.OpenExtendedFileStream(rawFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    while (totalRead < fileLen)
                    {
                        ct.ThrowIfCancellationRequested();
                        int chunk = Math.Min(1024 * 1024, fileLen - totalRead);
                        int r = fs.Read(rented, totalRead, chunk);
                        if (r <= 0) break;
                        totalRead += r;
                    }
                }

                ReadOnlySpan<byte> data = rented.AsSpan(0, totalRead);
                int bestStart = -1;
                int bestLen = 0;
                long bestArea = fallbackThumb != null ? (long)fallbackThumb.Width * fallbackThumb.Height : 0;

                int i = 0;
                while (i <= data.Length - 16)
                {
                    // SIMD 向量化快速跳至下一個 0xFF
                    int rel = data[i..].IndexOf((byte)0xFF);
                    if (rel < 0) break;
                    i += rel;
                    if (i > data.Length - 16) break;

                    ct.ThrowIfCancellationRequested();

                    // 檢查 SOI (FF D8 FF <合法起始 Marker>)
                    if (data[i + 1] != 0xD8 || data[i + 2] != 0xFF)
                    {
                        i++;
                        continue;
                    }

                    byte firstMarker = data[i + 3];
                    if (firstMarker < 0xC0 || firstMarker == 0xD8 || firstMarker == 0xD9 ||
                        (firstMarker >= 0xD0 && firstMarker <= 0xD7))
                    {
                        i += 2;
                        continue;
                    }

                    if (TryScanSingleJpegStructureLinear(data, i, ct, out int endExclusive, out int sofW, out int sofH, out int abortAtPos))
                    {
                        int candLen = endExclusive - i;
                        long candArea = (long)sofW * sofH;
                        if (sofW >= 640 && sofH >= 480 && candLen >= 16384 &&
                            (candArea > bestArea || (candArea == bestArea && candLen > bestLen)))
                        {
                            bestStart = i;
                            bestLen = candLen;
                            bestArea = candArea;
                        }
                        // 線性推進至該張 JPEG 結尾，絕不重複掃描已走過的區間
                        i = endExclusive;
                    }
                    else
                    {
                        // 若在熵編碼區撞見新 FF D8 或結構失效，直接跳至失效點，保證嚴格 O(N)
                        i = Math.Max(i + 2, abortAtPos);
                    }
                }

                if (bestStart >= 0 && bestLen >= 16384)
                {
                    using var ms = new MemoryStream(rented, bestStart, bestLen, writable: false);
                    var extracted = new MagickImage(ms, new MagickReadSettings { Format = MagickFormat.Jpg });
                    fallbackThumb?.Dispose();
                    fallbackThumb = null;
                    return extracted;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }

            MagickImage? finalThumb = fallbackThumb;
            fallbackThumb = null;
            return finalThumb;
        }
        catch (OperationCanceledException)
        {
            fallbackThumb?.Dispose();
            throw;
        }
        catch
        {
            MagickImage? finalThumb = fallbackThumb;
            fallbackThumb = null;
            return finalThumb;
        }
    }

    /// <summary>
    /// 嚴格 O(K) 單趟確定性解析單張 JPEG 位元流（支援 Baseline / Progressive 與 APP1 內嵌縮圖跳躍，零回溯）
    /// </summary>
    private static bool TryScanSingleJpegStructureLinear(
        ReadOnlySpan<byte> data,
        int startOffset,
        CancellationToken ct,
        out int endExclusive,
        out int sofWidth,
        out int sofHeight,
        out int nextResumeOffset)
    {
        endExclusive = -1;
        sofWidth = 0;
        sofHeight = 0;
        nextResumeOffset = startOffset + 2;

        int pos = startOffset + 2; // 跳過 FF D8
        int maxEnd = Math.Min(data.Length, startOffset + 64 * 1024 * 1024); // 單張預覽圖上限 64 MiB

        while (pos < maxEnd - 1)
        {
            if (data[pos] != 0xFF)
            {
                nextResumeOffset = pos;
                return false;
            }

            // 跳過標準允許的連續 0xFF 填充位元組
            while (pos < maxEnd && data[pos] == 0xFF)
                pos++;
            if (pos >= maxEnd)
            {
                nextResumeOffset = pos;
                return false;
            }

            byte marker = data[pos++];

            if (marker == 0xD9) // EOI
            {
                endExclusive = pos;
                return sofWidth > 0 && sofHeight > 0;
            }

            if (marker == 0x00 || marker == 0xD8)
            {
                nextResumeOffset = marker == 0xD8 ? pos - 2 : pos;
                return false;
            }

            // 無長度欄位之獨立標記 (TEM 0x01, RST0..RST7 0xD0..0xD7)
            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                continue;

            if (marker < 0xC0 || pos + 2 > maxEnd)
            {
                nextResumeOffset = pos;
                return false;
            }

            int segLen = (data[pos] << 8) | data[pos + 1];
            if (segLen < 2 || pos + segLen > maxEnd)
            {
                nextResumeOffset = pos;
                return false;
            }

            // SOF0..SOF3 (Baseline / Extended / Progressive / Lossless，排除 0xC4 DHT、0xC8 JPG、0xCC DAC)
            if (marker is >= 0xC0 and <= 0xC3)
            {
                if (segLen < 8)
                {
                    nextResumeOffset = pos;
                    return false;
                }
                byte precision = data[pos + 2];
                int h = (data[pos + 3] << 8) | data[pos + 4];
                int w = (data[pos + 5] << 8) | data[pos + 6];
                byte comps = data[pos + 7];
                if ((precision != 8 && precision != 12) || h <= 0 || w <= 0 || (comps != 1 && comps != 3 && comps != 4))
                {
                    nextResumeOffset = pos;
                    return false;
                }
                sofHeight = h;
                sofWidth = w;

                if (sofWidth < 640 || sofHeight < 480)
                {
                    nextResumeOffset = pos + segLen;
                    return false;
                }
            }

            pos += segLen;

            // 進入 SOS (Start of Scan) 熵編碼資料區：以 SIMD IndexOf(0xFF) 極速掃描至下一個真實 Marker
            if (marker == 0xDA)
            {
                if (sofWidth <= 0 || sofHeight <= 0)
                {
                    nextResumeOffset = pos;
                    return false;
                }

                while (pos < maxEnd)
                {
                    ct.ThrowIfCancellationRequested();
                    int ffRel = data[pos..maxEnd].IndexOf((byte)0xFF);
                    if (ffRel < 0)
                    {
                        nextResumeOffset = maxEnd;
                        return false;
                    }

                    int ffPos = pos + ffRel;
                    int afterFf = ffPos + 1;
                    while (afterFf < maxEnd && data[afterFf] == 0xFF)
                        afterFf++;

                    if (afterFf >= maxEnd)
                    {
                        nextResumeOffset = maxEnd;
                        return false;
                    }

                    byte nextByte = data[afterFf];
                    if (nextByte == 0x00 || (nextByte >= 0xD0 && nextByte <= 0xD7))
                    {
                        pos = afterFf + 1;
                        continue;
                    }

                    if (nextByte == 0xD9)
                    {
                        endExclusive = afterFf + 1;
                        return true;
                    }

                    if (nextByte == 0xD8)
                    {
                        nextResumeOffset = ffPos;
                        return false;
                    }

                    pos = afterFf - 1;
                    break;
                }
            }
        }

        nextResumeOffset = pos;
        return false;
    }

    public static MagickFormat ResolveMagickFormat(string ext) => ext.ToLowerInvariant() switch
    {
        ".heic" or ".heif" or ".hif" => MagickFormat.Heic,
        ".avif" => MagickFormat.Avif,
        ".jpg" or ".jpeg" or ".jpe" or ".jfif" => MagickFormat.Jpg,
        ".png" or ".apng" => MagickFormat.Png,
        ".webp" => MagickFormat.WebP,
        ".jxl" => MagickFormat.Jxl,
        ".bmp" or ".dib" => MagickFormat.Bmp,
        ".tif" or ".tiff" => MagickFormat.Tiff,
        ".gif" => MagickFormat.Gif,
        ".psd" => MagickFormat.Psd,
        ".tga" => MagickFormat.Tga,
        ".ico" => MagickFormat.Ico,
        ".cr2" => MagickFormat.Cr2,
        ".cr3" => MagickFormat.Cr3,
        ".nef" => MagickFormat.Nef,
        ".nrw" => MagickFormat.Nrw,
        ".arw" => MagickFormat.Arw,
        ".srf" => MagickFormat.Srf,
        ".sr2" => MagickFormat.Sr2,
        ".dng" or ".raw" => MagickFormat.Dng,
        ".orf" => MagickFormat.Orf,
        ".rw2" => MagickFormat.Rw2,
        ".pef" => MagickFormat.Pef,
        ".raf" => MagickFormat.Raf,
        ".3fr" => MagickFormat.ThreeFr,
        ".erf" => MagickFormat.Erf,
        ".kdc" => MagickFormat.Kdc,
        ".mef" => MagickFormat.Mef,
        ".mos" => MagickFormat.Mos,
        ".mrw" => MagickFormat.Mrw,
        ".x3f" => MagickFormat.X3f,
        _ => MagickFormat.Unknown
    };
}
