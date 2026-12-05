using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

namespace WinPilot.App.Services;

/// <summary>
/// Captures the active Windows virtual desktop as a scaled PNG byte array for remote inspection.
/// </summary>
public static class ScreenCaptureHelper
{
    private const int MaxWidth = 1920;

    public static byte[]? CaptureScreenPng()
    {
        try
        {
            var bounds = SystemInformation.VirtualScreen;
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                bounds = Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
            }

            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                return null;
            }

            using var raw = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(raw))
            {
                g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
            }

            using var ms = new MemoryStream();
            if (raw.Width > MaxWidth)
            {
                int targetHeight = Math.Max(1, (int)Math.Round(raw.Height * ((double)MaxWidth / raw.Width)));
                using var scaled = new Bitmap(MaxWidth, targetHeight, PixelFormat.Format24bppRgb);
                using (var sg = Graphics.FromImage(scaled))
                {
                    sg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    sg.DrawImage(raw, 0, 0, MaxWidth, targetHeight);
                }
                scaled.Save(ms, ImageFormat.Png);
            }
            else
            {
                raw.Save(ms, ImageFormat.Png);
            }

            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }
}
