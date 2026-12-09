using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using GoXLR.Core;
using GoXLR.Core.Profiles;

namespace GoXLR.Service;

/// <summary>
/// Builds the 128x64 1-bit images for the four fader screens.
/// Default: the profile's own scribbleN.png preview (written by the official app; black + alpha).
/// Custom: any picture the user picks, stored in the profile as "gxc_scribbleN.png".
/// </summary>
public static class ScribbleImages
{
    public const int W = 128, H = 64;
    public static string CustomEntry(int fader) => $"gxc_scribble{fader + 1}.png";
    static string PreviewEntry(int fader) => $"scribble{fader + 1}.png";

    /// <summary>The bitmap to send for a fader, or null if the profile has nothing for it.</summary>
    public static byte[]? ForFader(ProfileArchive p, int fader)
    {
        try
        {
            if (p.Extras.TryGetValue(CustomEntry(fader), out var custom)) return FromMonoPng(custom);
            if (p.Extras.TryGetValue(PreviewEntry(fader), out var preview))
            {
                var bmp = FromPreview(preview);
                // scribbleNinverted="1": the official app sends the screen inverted (capture: Sleep -> all 0x00).
                if (p.Get("scribble" + (fader + 1), $"scribble{fader + 1}inverted") == "1")
                    for (int i = 0; i < bmp.Length; i++) bmp[i] ^= 0xFF;
                return bmp;
            }
        }
        catch (Exception ex) { Log.Write($"scribble {fader + 1} image unreadable: {ex.Message}"); }
        return null;
    }

    public static bool HasCustom(ProfileArchive p, int fader) => p.Extras.ContainsKey(CustomEntry(fader));

    /// <summary>
    /// Converts an uploaded picture: fit inside 128x64 on white, greyscale, then dither or threshold.
    /// Returns the PNG to store in the profile (128x64, black on white).
    /// </summary>
    public static byte[] ConvertPicture(byte[] image, bool dither, bool invert, bool fill)
    {
        using var src = LoadBitmap(image);
        using var canvas = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(canvas))
        {
            g.Clear(Color.White);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            double scale = fill ? Math.Max((double)W / src.Width, (double)H / src.Height)
                                : Math.Min((double)W / src.Width, (double)H / src.Height);
            int w = (int)Math.Round(src.Width * scale), h = (int)Math.Round(src.Height * scale);
            g.DrawImage(src, (W - w) / 2, (H - h) / 2, w, h);
        }

        // Luminance with transparency treated as white.
        var lum = new double[W, H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                var c = canvas.GetPixel(x, y);
                double l = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
                l = l * c.A / 255.0 + (1 - c.A / 255.0);
                lum[x, y] = invert ? 1 - l : l;
            }

        using var mono = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                double old = lum[x, y];
                bool dark = old < 0.5;
                mono.SetPixel(x, y, dark ? Color.Black : Color.White);
                if (!dither) continue;
                // Floyd-Steinberg error diffusion.
                double err = old - (dark ? 0 : 1);
                if (x + 1 < W) lum[x + 1, y] += err * 7 / 16;
                if (y + 1 < H)
                {
                    if (x > 0) lum[x - 1, y + 1] += err * 3 / 16;
                    lum[x, y + 1] += err * 5 / 16;
                    if (x + 1 < W) lum[x + 1, y + 1] += err * 1 / 16;
                }
            }
        using var ms = new MemoryStream();
        mono.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    /// <summary>Stored custom image (black on white) -> device bitmap.</summary>
    public static byte[] FromMonoPng(byte[] png)
    {
        using var bmp = LoadBitmap(png);
        return Pack((x, y) =>
        {
            var c = bmp.GetPixel(x * bmp.Width / W, y * bmp.Height / H);
            return c.A > 127 && (c.R + c.G + c.B) / 3 < 128;
        });
    }

    /// <summary>The official preview (256x128, ink in the alpha channel) -> device bitmap.</summary>
    public static byte[] FromPreview(byte[] png)
    {
        using var bmp = LoadBitmap(png);
        int sx = Math.Max(1, bmp.Width / W), sy = Math.Max(1, bmp.Height / H);
        return Pack((x, y) =>
        {
            int alpha = 0;
            for (int dy = 0; dy < sy; dy++)
                for (int dx = 0; dx < sx; dx++)
                    alpha = Math.Max(alpha, bmp.GetPixel(Math.Min(bmp.Width - 1, x * sx + dx), Math.Min(bmp.Height - 1, y * sy + dy)).A);
            return alpha >= 128;
        });
    }

    /// <summary>8 pages x 128 columns; bit n = row n within the page; 0 = dark.</summary>
    static byte[] Pack(Func<int, int, bool> dark)
    {
        var buf = new byte[GoXlrController.ScribbleBytes];
        for (int page = 0; page < H / 8; page++)
            for (int x = 0; x < W; x++)
            {
                byte b = 0;
                for (int bit = 0; bit < 8; bit++)
                    if (!dark(x, page * 8 + bit)) b |= (byte)(1 << bit);
                buf[page * W + x] = b;
            }
        return buf;
    }

    /// <summary>Device bitmap -> PNG (black on white, scaled x2) for the control panel preview.</summary>
    public static byte[] ToPreviewPng(byte[] bitmap)
    {
        using var bmp = new Bitmap(W * 2, H * 2, PixelFormat.Format32bppArgb);
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                bool dark = (bitmap[(y / 8) * W + x] >> (y % 8) & 1) == 0;
                var c = dark ? Color.Black : Color.White;
                bmp.SetPixel(2 * x, 2 * y, c); bmp.SetPixel(2 * x + 1, 2 * y, c);
                bmp.SetPixel(2 * x, 2 * y + 1, c); bmp.SetPixel(2 * x + 1, 2 * y + 1, c);
            }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    static Bitmap LoadBitmap(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var img = Image.FromStream(ms);
        return new Bitmap(img);   // detach from the stream
    }
}
