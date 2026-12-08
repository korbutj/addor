using Addor.Core.Tray;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Addor.Tray;

/// <summary>
/// Generates and caches distinct tray icons for each <see cref="TrayStatus"/> and unread badge bucket.
/// </summary>
internal sealed class TrayIconSet : IDisposable
{
    private const int IconSize = 32;
    private const int MaxBadgedBucket = 10;

    private readonly Dictionary<TrayStatus, Icon> _icons;
    private readonly Dictionary<(TrayStatus Status, int Bucket), Icon> _badgedIcons = [];
    private readonly object _syncRoot = new();
    private bool _disposed;

    public TrayIconSet()
    {
        _icons = new Dictionary<TrayStatus, Icon>
        {
            [TrayStatus.Healthy] = CreateStatusIcon(TrayStatus.Healthy),
            [TrayStatus.Polling] = CreateStatusIcon(TrayStatus.Polling),
            [TrayStatus.Paused] = CreateStatusIcon(TrayStatus.Paused),
            [TrayStatus.AuthExpired] = CreateStatusIcon(TrayStatus.AuthExpired),
            [TrayStatus.Degraded] = CreateStatusIcon(TrayStatus.Degraded)
        };
    }

    public Icon GetIcon(TrayStatus status, int unreadCount = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (unreadCount <= 0)
        {
            return _icons[status];
        }

        var bucket = Math.Min(unreadCount, MaxBadgedBucket);
        lock (_syncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var key = (status, bucket);
            if (!_badgedIcons.TryGetValue(key, out var icon))
            {
                icon = CreateBadgedIcon(status, bucket);
                _badgedIcons[key] = icon;
            }

            return icon;
        }
    }

    internal static string FormatBadgeText(int unreadCount)
    {
        if (unreadCount <= 0)
        {
            return string.Empty;
        }

        return unreadCount >= MaxBadgedBucket
            ? "9+"
            : unreadCount.ToString(CultureInfo.InvariantCulture);
    }

    internal static Icon CreateBadgedIcon(TrayStatus status, int unreadCount)
    {
        using var bitmap = CreateStatusBitmap(status);
        var badgeText = FormatBadgeText(unreadCount);
        if (!string.IsNullOrEmpty(badgeText))
        {
            using var graphics = Graphics.FromImage(bitmap);
            DrawUnreadBadge(graphics, badgeText);
        }

        return BitmapToIcon(bitmap);
    }

    public void Dispose()
    {
        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var icon in _icons.Values)
            {
                icon.Dispose();
            }

            foreach (var icon in _badgedIcons.Values)
            {
                icon.Dispose();
            }

            _icons.Clear();
            _badgedIcons.Clear();
        }
    }

    private static Icon CreateStatusIcon(TrayStatus status)
    {
        using var bitmap = CreateStatusBitmap(status);
        return BitmapToIcon(bitmap);
    }

    private static Bitmap CreateStatusBitmap(TrayStatus status)
    {
        var bitmap = new Bitmap(IconSize, IconSize);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.Clear(Color.Transparent);

        var fillColor = status switch
        {
            TrayStatus.Healthy => Color.FromArgb(22, 163, 74),     // Green
            TrayStatus.Polling => Color.FromArgb(37, 99, 235),     // Blue
            TrayStatus.Paused => Color.FromArgb(217, 119, 6),      // Amber
            TrayStatus.AuthExpired => Color.FromArgb(220, 38, 38), // Red
            TrayStatus.Degraded => Color.FromArgb(234, 88, 12),    // Orange
            _ => Color.FromArgb(100, 116, 139)
        };

        using var badgeBrush = new SolidBrush(fillColor);
        using var borderPen = new Pen(Color.FromArgb(220, 255, 255, 255), 2f);
        graphics.FillEllipse(badgeBrush, 2, 2, IconSize - 4, IconSize - 4);
        graphics.DrawEllipse(borderPen, 2, 2, IconSize - 4, IconSize - 4);

        DrawGlyph(graphics, status);
        return bitmap;
    }

    private static void DrawUnreadBadge(Graphics graphics, string badgeText)
    {
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        bool isOverflow = badgeText.Length > 1;
        RectangleF badgeRect = isOverflow
            ? new RectangleF(8.5f, 13.5f, 21.5f, 16.5f)
            : new RectangleF(13.5f, 13.5f, 16.5f, 16.5f);

        // Dark outer halo + crisp white border keeps the #DC2626 badge legible on both light and dark taskbars.
        using var outerHaloPen = new Pen(Color.FromArgb(150, 15, 23, 42), 3.2f);
        using var badgeFill = new SolidBrush(Color.FromArgb(220, 38, 38)); // #DC2626
        using var whiteBorderPen = new Pen(Color.White, 1.8f);
        using var textBrush = new SolidBrush(Color.White);
        using var font = new Font("Segoe UI", isOverflow ? 10.5f : 12f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoClip | StringFormatFlags.NoWrap
        };

        if (isOverflow)
        {
            using var pillPath = CreatePillPath(badgeRect);
            graphics.DrawPath(outerHaloPen, pillPath);
            graphics.FillPath(badgeFill, pillPath);
            graphics.DrawPath(whiteBorderPen, pillPath);
        }
        else
        {
            graphics.DrawEllipse(outerHaloPen, badgeRect);
            graphics.FillEllipse(badgeFill, badgeRect);
            graphics.DrawEllipse(whiteBorderPen, badgeRect);
        }

        var textRect = new RectangleF(badgeRect.X, badgeRect.Y + 0.5f, badgeRect.Width, badgeRect.Height);
        graphics.DrawString(badgeText, font, textBrush, textRect, format);
    }

    private static GraphicsPath CreatePillPath(RectangleF rect)
    {
        float diameter = rect.Height;
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, diameter, diameter, 90f, 180f);
        path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270f, 180f);
        path.CloseFigure();
        return path;
    }

    private static Icon BitmapToIcon(Bitmap bitmap)
    {
        IntPtr hIcon = bitmap.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static void DrawGlyph(Graphics graphics, TrayStatus status)
    {
        using var whitePen = new Pen(Color.White, 3f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        using var whiteBrush = new SolidBrush(Color.White);

        switch (status)
        {
            case TrayStatus.Healthy:
                graphics.DrawLines(
                    whitePen,
                    [
                        new PointF(9f, 16.5f),
                        new PointF(14f, 21.5f),
                        new PointF(23f, 11f)
                    ]);
                break;

            case TrayStatus.Polling:
                // Three horizontal sync dots representing active polling.
                graphics.FillEllipse(whiteBrush, 7.5f, 13.5f, 4.5f, 4.5f);
                graphics.FillEllipse(whiteBrush, 13.75f, 13.5f, 4.5f, 4.5f);
                graphics.FillEllipse(whiteBrush, 20f, 13.5f, 4.5f, 4.5f);
                break;

            case TrayStatus.Paused:
                graphics.FillRectangle(whiteBrush, 10.5f, 9.5f, 4f, 13f);
                graphics.FillRectangle(whiteBrush, 17.5f, 9.5f, 4f, 13f);
                break;

            case TrayStatus.AuthExpired:
                graphics.FillRectangle(whiteBrush, 14.25f, 8f, 3.5f, 10f);
                graphics.FillEllipse(whiteBrush, 14f, 20.5f, 4f, 4f);
                break;

            case TrayStatus.Degraded:
                using (var thinPen = new Pen(Color.White, 2.5f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round
                })
                {
                    graphics.DrawArc(thinPen, 9f, 9f, 14f, 14f, 0f, 360f);
                }

                graphics.DrawLine(whitePen, 9.5f, 22.5f, 22.5f, 9.5f);
                break;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
