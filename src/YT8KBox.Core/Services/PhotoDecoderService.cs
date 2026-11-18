using ImageMagick;

namespace YT8KBox.Core.Services;

/// <summary>
/// 最高保真照片解碼與畫布合成服務：
/// 內建 Magick.NET (libheif + libde265 + LibRaw + OpenJPEG + WebP + JXL) 原生解碼引擎，
/// 100% 支援 iPhone HEIC (含 tiled-grid / Display P3 / EXIF Orientation)、RAW、AVIF、JXL、WebP、TIFF、JPG、PNG，
/// 嚴格遵守「不做任何裁切與拉伸」，以 Lanczos 高精度演算法等比例內接置中於目標 8K/4K 黑底畫布。
/// </summary>
public sealed class PhotoDecoderService
{
    /// <summary>
    /// 將任意格式照片解碼、自動轉正、色彩校正為 sRGB，並等比例無裁切無拉伸合成至指定尺寸黑底 BMP 暫存檔。
    /// 若成功回傳 true；若遇特殊動態影像或極端格式則回傳 false 交由 FFmpeg 備援管線處理。
    /// </summary>
    public bool TryRenderPhotoToCanvasBmp(
        string sourcePhotoPath,
        int canvasWidth,
        int canvasHeight,
        string outputBmpPath,
        out int decodedSrcWidth,
        out int decodedSrcHeight,
        out string? failureReason)
    {
        decodedSrcWidth = 0;
        decodedSrcHeight = 0;
        failureReason = null;

        try
        {
            var readSettings = new MagickReadSettings();
            // 針對多圖層檔案（如 GIF/TIFF/PSD/Burst HEIC）僅讀取主影像第 0 幀，大幅節省記憶體並加速
            readSettings.FrameIndex = 0;
            readSettings.FrameCount = 1;

            using var image = new MagickImage(sourcePhotoPath, readSettings);

            // 1. 根據 EXIF / HEIF irot/imir 自動旋轉轉正（手機直拍照片絕不橫躺）
            image.AutoOrient();

            decodedSrcWidth = (int)image.Width;
            decodedSrcHeight = (int)image.Height;

            if (decodedSrcWidth <= 0 || decodedSrcHeight <= 0)
            {
                failureReason = "影像寬高為 0";
                return false;
            }

            // 2. 將 Apple Display P3 / AdobeRGB 等廣色域 ICC Profile 準確轉換至標準 sRGB，避免色彩失真發灰
            try
            {
                if (image.GetColorProfile() != null)
                {
                    image.TransformColorSpace(ColorProfiles.SRGB);
                }
                image.ColorSpace = ColorSpace.sRGB;
            }
            catch
            {
                // 若原始檔案內嵌了非標準損壞 ICC Profile，忽略轉換以維持原始像素可用
            }

            // 移除 Alpha 透明通道（以純黑底合成，確保 PNG/WebP 透明圖示乾淨無雜邊）
            if (image.HasAlpha)
            {
                image.ColorAlpha(MagickColors.Black);
            }

            // 3. 計算 100% 等比例內接尺寸（不做任何裁切、不做任何拉伸變形）
            double scale = Math.Min((double)canvasWidth / decodedSrcWidth, (double)canvasHeight / decodedSrcHeight);
            int fitW = Math.Clamp((int)Math.Round(decodedSrcWidth * scale), 2, canvasWidth);
            int fitH = Math.Clamp((int)Math.Round(decodedSrcHeight * scale), 2, canvasHeight);

            // 確保偶數對齊，避免 YUV 4:2:0 色度取樣半像素色偏
            if (fitW % 2 != 0 && fitW > 2) fitW--;
            if (fitH % 2 != 0 && fitH > 2) fitH--;

            image.FilterType = FilterType.Lanczos;
            var resizeGeom = new MagickGeometry((uint)fitW, (uint)fitH)
            {
                IgnoreAspectRatio = false
            };
            image.Resize(resizeGeom);

            // 4. 若非剛好填滿畫布（如 4:3 或 9:16 直式照片放入 16:9 8K 箱子），置中補齊純黑邊框
            if (image.Width != (uint)canvasWidth || image.Height != (uint)canvasHeight)
            {
                image.BackgroundColor = MagickColors.Black;
                image.Extent((uint)canvasWidth, (uint)canvasHeight, Gravity.Center);
            }

            image.Depth = 8;
            image.Format = MagickFormat.Bmp3;
            image.Write(outputBmpPath);
            return File.Exists(outputBmpPath) && new FileInfo(outputBmpPath).Length > 1024;
        }
        catch (Exception ex)
        {
            failureReason = ex.Message;
            return false;
        }
    }
}
