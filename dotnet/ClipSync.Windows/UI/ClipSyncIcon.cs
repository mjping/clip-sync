using System.Drawing;
using System.Drawing.Drawing2D;
using ClipSync.Windows.Network;

namespace ClipSync.Windows.UI;

internal static class ClipSyncIcon
{
    public static Bitmap Render(int size, TrayStatusLevel level = TrayStatusLevel.LanDirect)
    {
        var (top, bottom) = level switch
        {
            TrayStatusLevel.LanDirect => ("#12CBA4", "#008569"),
            TrayStatusLevel.RelayOnline => ("#499DFF", "#204BCC"),
            TrayStatusLevel.Connecting => ("#FFB933", "#D36608"),
            TrayStatusLevel.Error => ("#FF6860", "#CC2644"),
            TrayStatusLevel.Paused => ("#9CAABD", "#5D6A81"),
            _ => ("#778DA8", "#354861")
        };

        var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.ScaleTransform(size / 32f, size / 32f);
        using var tint = new LinearGradientBrush(new Point(-1, -1), new Point(33, 33),
            ColorTranslator.FromHtml(top), ColorTranslator.FromHtml(bottom));
        g.FillRoundedRectangle(tint, new Rectangle(0, 0, 32, 32), new Size(16, 16));

        // Leave a clear gap around the clip even when the tray is only 16 pixels wide.
        g.FillRoundedRectangle(Brushes.White, new Rectangle(5, 6, 22, 22), new Size(8, 8));
        g.FillRoundedRectangle(tint, new Rectangle(9, 3, 14, 7), new Size(6, 6));
        g.FillRoundedRectangle(Brushes.White, new Rectangle(11, 3, 10, 5), new Size(4, 4));

        if (level == TrayStatusLevel.Paused)
        {
            g.FillRoundedRectangle(tint, new Rectangle(11, 13, 4, 11), new Size(3, 3));
            g.FillRoundedRectangle(tint, new Rectangle(17, 13, 4, 11), new Size(3, 3));
        }
        else if (level == TrayStatusLevel.Error)
        {
            g.FillRoundedRectangle(tint, new Rectangle(14, 12, 4, 8), new Size(4, 4));
            g.FillEllipse(tint, 14, 21, 4, 4);
        }
        else
        {
            // Two opposed arrows with a gap between their heads and the other shaft.
            g.FillRoundedRectangle(tint, new RectangleF(8.5f, 12.5f, 11, 3), new SizeF(3, 3));
            g.FillPolygon(tint, new Point[] { new(18, 10), new(24, 14), new(18, 18) });
            g.FillRoundedRectangle(tint, new RectangleF(12.5f, 20.5f, 11, 3), new SizeF(3, 3));
            g.FillPolygon(tint, new Point[] { new(14, 18), new(8, 22), new(14, 26) });
        }
        return bitmap;
    }
}
