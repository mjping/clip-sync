using System.Drawing;
using System.Drawing.Drawing2D;
using ClipSync.Windows.Network;

namespace ClipSync.Windows.UI;

/// <summary>
/// Renders ClipSync's layered-cards brand icon for the Windows application
/// (ceramic white tile + mint/emerald dual cards) and the system tray
/// (full-color status badge + white dual cards for crisp contrast on both light and dark taskbars).
/// </summary>
internal static class ClipSyncIcon
{
    public static Bitmap RenderTray(int size, TrayStatusLevel level = TrayStatusLevel.LanDirect, bool hasUnreadBadge = false)
    {
        var (top, bottom) = level switch
        {
            TrayStatusLevel.LanDirect or TrayStatusLevel.RelayOnline => ("#10CE9E", "#008C6A"),
            TrayStatusLevel.Connecting => ("#FFB833", "#D96B08"),
            TrayStatusLevel.Error => ("#FF6B6B", "#C92A43"),
            TrayStatusLevel.Paused => ("#94A3B8", "#5B6B82"),
            _ => ("#778DA8", "#475A72")
        };

        var renderSize = Math.Max(size * 4, 64);
        using var hiRes = new Bitmap(renderSize, renderSize);
        using (var g = Graphics.FromImage(hiRes))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.Clear(Color.Transparent);
            g.ScaleTransform(renderSize / 16f, renderSize / 16f);

            var bgRect = new RectangleF(0.5f, 0.5f, 15f, 15f);
            using var bgPath = CreateRoundedRect(bgRect, 4.2f);
            using var bgBrush = new LinearGradientBrush(
                new PointF(0f, 0f),
                new PointF(16f, 16f),
                ColorTranslator.FromHtml(top),
                ColorTranslator.FromHtml(bottom));
            g.FillPath(bgBrush, bgPath);

            if (level == TrayStatusLevel.Error)
            {
                using var stem = CreateRoundedRect(new RectangleF(6.9f, 3.7f, 2.2f, 5.3f), 1.1f);
                g.FillPath(Brushes.White, stem);
                g.FillEllipse(Brushes.White, 6.75f, 10.15f, 2.5f, 2.5f);
            }
            else
            {
                // Back frosted card
                using var backCard = CreateRoundedRect(new RectangleF(2.9f, 2.6f, 6.6f, 8.0f), 1.7f);
                using var backBrush = new SolidBrush(Color.FromArgb(132, 255, 255, 255));
                g.FillPath(backBrush, backCard);

                // Subtle separation shadow beneath front card
                using var shadowCard = CreateRoundedRect(new RectangleF(6.2f, 5.7f, 6.6f, 8.0f), 1.7f);
                using var shadowBrush = new SolidBrush(Color.FromArgb(38, 0, 36, 28));
                g.FillPath(shadowBrush, shadowCard);

                // Front crisp white card
                using var frontCard = CreateRoundedRect(new RectangleF(6.5f, 5.4f, 6.6f, 8.0f), 1.7f);
                g.FillPath(Brushes.White, frontCard);
            }

            if (hasUnreadBadge)
            {
                g.FillEllipse(Brushes.White, 9.8f, 0.2f, 6.0f, 6.0f);
                using var badgeBrush = new SolidBrush(ColorTranslator.FromHtml("#EF4444"));
                g.FillEllipse(badgeBrush, 10.7f, 1.1f, 4.2f, 4.2f);
            }
        }

        return Downsample(hiRes, size);
    }

    public static Bitmap RenderApp(int size)
    {
        var renderSize = Math.Max(size * 2, 128);
        using var hiRes = new Bitmap(renderSize, renderSize);
        using (var g = Graphics.FromImage(hiRes))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.Clear(Color.Transparent);
            g.ScaleTransform(renderSize / 128f, renderSize / 128f);

            // Ceramic white rounded tile
            var tileRect = new RectangleF(4f, 4f, 120f, 120f);
            using var tilePath = CreateRoundedRect(tileRect, 28f);
            using var tileBrush = new LinearGradientBrush(
                new PointF(0f, 4f),
                new PointF(0f, 124f),
                ColorTranslator.FromHtml("#FFFFFF"),
                ColorTranslator.FromHtml("#E9EFF7"))
            {
                WrapMode = WrapMode.TileFlipXY
            };
            g.FillPath(tileBrush, tilePath);

            using var tileBorderPath = CreateRoundedRect(new RectangleF(4.8f, 4.8f, 118.4f, 118.4f), 27.2f);
            using var tileBorderPen = new Pen(ColorTranslator.FromHtml("#D2DFEE"), 1.6f);
            g.DrawPath(tileBorderPen, tileBorderPath);

            // Back soft mint card
            var backRect = new RectangleF(25f, 23f, 56f, 66f);
            using var backPath = CreateRoundedRect(backRect, 13.5f);
            using var backBrush = new LinearGradientBrush(
                new PointF(25f, 23f),
                new PointF(81f, 89f),
                ColorTranslator.FromHtml("#B3F4E2"),
                ColorTranslator.FromHtml("#7EE5C9"))
            {
                WrapMode = WrapMode.TileFlipXY
            };
            g.FillPath(backBrush, backPath);
            using var backRim = new Pen(Color.FromArgb(180, 255, 255, 255), 1.2f);
            g.DrawPath(backRim, backPath);

            // Soft layered emerald shadow behind front card
            for (var i = 5; i >= 1; i--)
            {
                var spread = i * 1.4f;
                var shadowRect = new RectangleF(47f - spread * 0.45f, 39f + i * 1.35f, 56f + spread * 0.9f, 66f + spread * 0.55f);
                using var shadowPath = CreateRoundedRect(shadowRect, 13.8f + i * 0.55f);
                using var shadowBrush = new SolidBrush(Color.FromArgb(8 + (6 - i) * 4, 0, 122, 92));
                g.FillPath(shadowBrush, shadowPath);
            }

            // Front Termius emerald card
            var frontRect = new RectangleF(47f, 39f, 56f, 66f);
            using var frontPath = CreateRoundedRect(frontRect, 13.5f);
            using var frontBrush = new LinearGradientBrush(
                new PointF(47f, 39f),
                new PointF(103f, 105f),
                ColorTranslator.FromHtml("#14D6A5"),
                ColorTranslator.FromHtml("#008565"))
            {
                WrapMode = WrapMode.TileFlipXY
            };
            g.FillPath(frontBrush, frontPath);

            using var frontRimPath = CreateRoundedRect(new RectangleF(47.7f, 39.7f, 54.6f, 64.6f), 12.8f);
            using var frontRimPen = new Pen(Color.FromArgb(64, 255, 255, 255), 1.2f);
            g.DrawPath(frontRimPen, frontRimPath);

            // Crisp white two-way sync arrows
            using var arrowPen = new Pen(Color.White, 4.8f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawLine(arrowPen, 61f, 63f, 87.5f, 63f);
            g.DrawLines(arrowPen, new[]
            {
                new PointF(81f, 56.6f),
                new PointF(87.5f, 63f),
                new PointF(81f, 69.4f)
            });

            g.DrawLine(arrowPen, 89f, 81f, 62.5f, 81f);
            g.DrawLines(arrowPen, new[]
            {
                new PointF(69f, 74.6f),
                new PointF(62.5f, 81f),
                new PointF(69f, 87.4f)
            });
        }

        return size == renderSize ? (Bitmap)hiRes.Clone() : Downsample(hiRes, size);
    }

    private static Bitmap Downsample(Bitmap source, int targetSize)
    {
        var result = new Bitmap(targetSize, targetSize);
        using var g = Graphics.FromImage(result);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.Clear(Color.Transparent);
        g.DrawImage(source, new Rectangle(0, 0, targetSize, targetSize), new Rectangle(0, 0, source.Width, source.Height), GraphicsUnit.Pixel);
        return result;
    }

    private static GraphicsPath CreateRoundedRect(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));
        if (d <= 0f)
        {
            path.AddRectangle(rect);
            return path;
        }
        path.AddArc(rect.X, rect.Y, d, d, 180f, 90f);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270f, 90f);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0f, 90f);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }
}
