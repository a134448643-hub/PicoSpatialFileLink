using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace PicoSpatialFileLink.Platform
{
    public static class ImageThumb
    {
        public static byte[] CreateJpegThumbnail(string filePath, int maxEdge, long quality)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return null;
            try
            {
                var fi = new FileInfo(filePath);
                if (fi.Length <= 0 || fi.Length > 40 * 1024 * 1024) return null;

                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var img = Image.FromStream(fs, false, false))
                {
                    int w = img.Width;
                    int h = img.Height;
                    if (w <= 0 || h <= 0) return null;

                    int tw = w;
                    int th = h;
                    if (w > maxEdge || h > maxEdge)
                    {
                        double scale = Math.Min((double)maxEdge / w, (double)maxEdge / h);
                        tw = Math.Max(1, (int)Math.Round(w * scale));
                        th = Math.Max(1, (int)Math.Round(h * scale));
                    }

                    using (var bmp = new Bitmap(tw, th, PixelFormat.Format24bppRgb))
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.FromArgb(18, 22, 30));
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.DrawImage(img, 0, 0, tw, th);

                        using (var ms = new MemoryStream())
                        {
                            var encoder = FindJpegEncoder();
                            if (encoder != null)
                            {
                                using (var ep = new EncoderParameters(1))
                                {
                                    ep.Param[0] = new EncoderParameter(Encoder.Quality, quality);
                                    bmp.Save(ms, encoder, ep);
                                }
                            }
                            else
                            {
                                bmp.Save(ms, ImageFormat.Jpeg);
                            }
                            return ms.ToArray();
                        }
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        private static ImageCodecInfo FindJpegEncoder()
        {
            var codecs = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < codecs.Length; i++)
            {
                if (codecs[i].FormatID == ImageFormat.Jpeg.Guid) return codecs[i];
            }
            return null;
        }
    }
}
