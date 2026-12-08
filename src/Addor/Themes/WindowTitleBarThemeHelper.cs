using Addor.Core.Themes;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Addor.Themes;

/// <summary>
/// Applies the DWM immersive dark mode attribute to native Win32 window title bars.
/// </summary>
public static class WindowTitleBarThemeHelper
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;

    public static bool TryApplyTitleBarTheme(IntPtr hwnd, EffectiveTheme theme)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var useImmersiveDarkMode = theme == EffectiveTheme.Dark ? 1 : 0;
            var result = DwmSetWindowAttribute(
                hwnd,
                DwmwaUseImmersiveDarkMode,
                ref useImmersiveDarkMode,
                sizeof(int));

            if (result == 0)
            {
                return true;
            }

            result = DwmSetWindowAttribute(
                hwnd,
                DwmwaUseImmersiveDarkModeBefore20H1,
                ref useImmersiveDarkMode,
                sizeof(int));

            return result == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryApplyTitleBarTheme(Window window, EffectiveTheme theme)
    {
        if (window is null)
        {
            return false;
        }

        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            return TryApplyTitleBarTheme(hwnd, theme);
        }
        catch
        {
            return false;
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int attr,
        ref int attrValue,
        int attrSize);
}
