namespace Addor.Core.Notifications;

/// <summary>
/// Persisted layout state for the full-size Notification Workspace window.
/// </summary>
public sealed record WorkspaceWindowState
{
    public double? Left { get; init; }

    public double? Top { get; init; }

    public double Width { get; init; } = WorkspaceWindowLayoutCalculator.DefaultWidth;

    public double Height { get; init; } = WorkspaceWindowLayoutCalculator.DefaultHeight;

    public bool IsMaximized { get; init; }

    public double ListPaneWidth { get; init; } = WorkspaceWindowLayoutCalculator.DefaultListPaneWidth;
}

/// <summary>
/// Clamped screen-coordinate bounds and splitter width for the Notification Workspace window.
/// </summary>
public readonly record struct WorkspaceWindowBounds(
    double Left,
    double Top,
    double Width,
    double Height,
    double ListPaneWidth);

/// <summary>
/// Pure helper for computing work-area-clamped bounds and splitter widths for the Notification Workspace window.
/// </summary>
public static class WorkspaceWindowLayoutCalculator
{
    public const double DefaultWidth = 1100;
    public const double DefaultHeight = 720;
    public const double MinWidth = 720;
    public const double MinHeight = 480;
    public const double DefaultListPaneWidth = 380;
    public const double MinListPaneWidth = 260;
    public const double MinDetailPaneWidth = 320;

    /// <summary>
    /// Computes clamped window bounds and list-pane width within the supplied work area.
    /// Centers the window at default size when no valid saved position is provided.
    /// </summary>
    public static WorkspaceWindowBounds CalculateBounds(
        double workAreaLeft,
        double workAreaTop,
        double workAreaWidth,
        double workAreaHeight,
        WorkspaceWindowState? savedState = null)
    {
        var safeWorkLeft = double.IsFinite(workAreaLeft) ? workAreaLeft : 0;
        var safeWorkTop = double.IsFinite(workAreaTop) ? workAreaTop : 0;
        var safeWorkWidth = double.IsFinite(workAreaWidth) ? Math.Max(0, workAreaWidth) : 0;
        var safeWorkHeight = double.IsFinite(workAreaHeight) ? Math.Max(0, workAreaHeight) : 0;

        var requestedWidth = savedState is not null && double.IsFinite(savedState.Width) && savedState.Width > 0
            ? savedState.Width
            : DefaultWidth;
        var requestedHeight = savedState is not null && double.IsFinite(savedState.Height) && savedState.Height > 0
            ? savedState.Height
            : DefaultHeight;

        var effectiveMinWidth = Math.Min(MinWidth, safeWorkWidth);
        var effectiveMinHeight = Math.Min(MinHeight, safeWorkHeight);
        var width = Math.Clamp(requestedWidth, effectiveMinWidth, safeWorkWidth);
        var height = Math.Clamp(requestedHeight, effectiveMinHeight, safeWorkHeight);

        double left;
        if (savedState?.Left is { } savedLeft && double.IsFinite(savedLeft))
        {
            var maxLeft = safeWorkLeft + Math.Max(0, safeWorkWidth - width);
            left = Math.Clamp(savedLeft, safeWorkLeft, maxLeft);
        }
        else
        {
            left = safeWorkLeft + Math.Max(0, (safeWorkWidth - width) / 2.0);
        }

        double top;
        if (savedState?.Top is { } savedTop && double.IsFinite(savedTop))
        {
            var maxTop = safeWorkTop + Math.Max(0, safeWorkHeight - height);
            top = Math.Clamp(savedTop, safeWorkTop, maxTop);
        }
        else
        {
            top = safeWorkTop + Math.Max(0, (safeWorkHeight - height) / 2.0);
        }

        var listPaneWidth = ClampListPaneWidth(
            savedState?.ListPaneWidth ?? DefaultListPaneWidth,
            width);

        return new WorkspaceWindowBounds(left, top, width, height, listPaneWidth);
    }

    /// <summary>
    /// Clamps the master list pane width so neither the list pane nor detail pane collapses below minimum usable width.
    /// </summary>
    public static double ClampListPaneWidth(double desiredListPaneWidth, double windowWidth)
    {
        var requested = double.IsFinite(desiredListPaneWidth) && desiredListPaneWidth > 0
            ? desiredListPaneWidth
            : DefaultListPaneWidth;

        if (!double.IsFinite(windowWidth) || windowWidth <= 0)
        {
            return DefaultListPaneWidth;
        }

        var effectiveMin = Math.Min(MinListPaneWidth, windowWidth * 0.45);
        var effectiveMax = Math.Max(effectiveMin, windowWidth - MinDetailPaneWidth);
        return Math.Clamp(requested, effectiveMin, effectiveMax);
    }
}
