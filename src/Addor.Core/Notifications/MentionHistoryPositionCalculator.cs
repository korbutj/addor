namespace Addor.Core.Notifications;

/// <summary>
/// Screen-coordinate rectangle for positioning the mention history popover window.
/// </summary>
public readonly record struct PopoverBounds(double Left, double Top, double Width, double Height);

/// <summary>
/// Pure helper for computing work-area-clamped popover bounds anchored near the system tray.
/// </summary>
public static class MentionHistoryPositionCalculator
{
    public const double DefaultWidth = 400;
    public const double DefaultHeight = 520;
    public const double DefaultMargin = 12;

    /// <summary>
    /// Calculates popover bounds anchored to the bottom-right corner of the supplied work area,
    /// shrinking and clamping as necessary so the popover never clips outside the work area.
    /// </summary>
    public static PopoverBounds CalculateBounds(
        double workAreaLeft,
        double workAreaTop,
        double workAreaWidth,
        double workAreaHeight,
        double desiredWidth = DefaultWidth,
        double desiredHeight = DefaultHeight,
        double margin = DefaultMargin)
    {
        var safeWorkWidth = double.IsFinite(workAreaWidth) ? Math.Max(0, workAreaWidth) : 0;
        var safeWorkHeight = double.IsFinite(workAreaHeight) ? Math.Max(0, workAreaHeight) : 0;
        var safeLeft = double.IsFinite(workAreaLeft) ? workAreaLeft : 0;
        var safeTop = double.IsFinite(workAreaTop) ? workAreaTop : 0;
        var safeDesiredWidth = double.IsFinite(desiredWidth) ? Math.Max(0, desiredWidth) : 0;
        var safeDesiredHeight = double.IsFinite(desiredHeight) ? Math.Max(0, desiredHeight) : 0;
        var safeMargin = double.IsFinite(margin) ? Math.Max(0, margin) : 0;

        var (left, width) = FitAxis(safeLeft, safeWorkWidth, safeDesiredWidth, safeMargin);
        var (top, height) = FitAxis(safeTop, safeWorkHeight, safeDesiredHeight, safeMargin);

        return new PopoverBounds(left, top, width, height);
    }

    private static (double Position, double Size) FitAxis(
        double areaStart,
        double areaSize,
        double desiredSize,
        double margin)
    {
        if (areaSize <= 0 || desiredSize <= 0)
        {
            return (areaStart, 0);
        }

        var maxUsableWithMargins = areaSize - (2 * margin);
        if (maxUsableWithMargins > 0)
        {
            var size = Math.Min(desiredSize, maxUsableWithMargins);
            var position = areaStart + areaSize - margin - size;
            return (Math.Max(areaStart, position), size);
        }

        // Work area is too small to preserve margins on both sides; fit cleanly inside bounds.
        var clampedSize = Math.Min(desiredSize, areaSize);
        var minPos = areaStart;
        var maxPos = areaStart + areaSize - clampedSize;
        var idealPos = areaStart + areaSize - margin - clampedSize;
        var clampedPos = Math.Clamp(idealPos, minPos, maxPos);
        return (clampedPos, clampedSize);
    }
}
