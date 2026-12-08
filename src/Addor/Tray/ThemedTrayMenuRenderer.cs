using Addor.Core.Tray;
using System.Drawing;
using System.Windows.Forms;
using Addor.Themes;
using Addor.Core.Themes;

namespace Addor.Tray;

/// <summary>
/// Provides theme-aligned WinForms <see cref="ProfessionalColorTable"/> colors for the tray context menu.
/// </summary>
public sealed class ThemedTrayMenuColorTable : ProfessionalColorTable
{
    private readonly Color _dropDownBackground;
    private readonly Color _imageMarginBackground;
    private readonly Color _menuBorder;
    private readonly Color _menuItemBorder;
    private readonly Color _menuItemSelected;
    private readonly Color _menuItemPressed;
    private readonly Color _separatorDark;
    private readonly Color _separatorLight;
    private readonly Color _checkBackground;
    private readonly Color _checkSelectedBackground;
    private readonly Color _checkPressedBackground;

    public ThemedTrayMenuColorTable(EffectiveTheme theme)
    {
        Theme = theme;
        UseSystemColors = false;

        if (theme == EffectiveTheme.Dark)
        {
            _dropDownBackground = Color.FromArgb(0x22, 0x25, 0x2C);
            _imageMarginBackground = Color.FromArgb(0x1F, 0x22, 0x29);
            _menuBorder = Color.FromArgb(0x34, 0x39, 0x44);
            _menuItemBorder = Color.FromArgb(0x3C, 0x42, 0x50);
            _menuItemSelected = Color.FromArgb(0x2E, 0x33, 0x3D);
            _menuItemPressed = Color.FromArgb(0x38, 0x3E, 0x4A);
            _separatorDark = Color.FromArgb(0x30, 0x35, 0x40);
            _separatorLight = Color.FromArgb(0x22, 0x25, 0x2C);
            _checkBackground = Color.FromArgb(0x1E, 0x2E, 0x47);
            _checkSelectedBackground = Color.FromArgb(0x25, 0x3B, 0x5C);
            _checkPressedBackground = Color.FromArgb(0x2E, 0x4D, 0x78);
            MenuTextColor = Color.FromArgb(0xF8, 0xFA, 0xFC);
            DisabledMenuTextColor = Color.FromArgb(0x64, 0x74, 0x8B);
        }
        else
        {
            _dropDownBackground = Color.FromArgb(0xFF, 0xFF, 0xFF);
            _imageMarginBackground = Color.FromArgb(0xF6, 0xF8, 0xFA);
            _menuBorder = Color.FromArgb(0xCB, 0xD5, 0xE1);
            _menuItemBorder = Color.FromArgb(0xCB, 0xD5, 0xE1);
            _menuItemSelected = Color.FromArgb(0xF1, 0xF5, 0xF9);
            _menuItemPressed = Color.FromArgb(0xE2, 0xE8, 0xF0);
            _separatorDark = Color.FromArgb(0xE2, 0xE8, 0xF0);
            _separatorLight = Color.FromArgb(0xFF, 0xFF, 0xFF);
            _checkBackground = Color.FromArgb(0xEF, 0xF6, 0xFF);
            _checkSelectedBackground = Color.FromArgb(0xDB, 0xEA, 0xFE);
            _checkPressedBackground = Color.FromArgb(0xBF, 0xDB, 0xFE);
            MenuTextColor = Color.FromArgb(0x0F, 0x17, 0x2A);
            DisabledMenuTextColor = Color.FromArgb(0x94, 0xA3, 0xB8);
        }
    }

    public EffectiveTheme Theme { get; }

    public Color MenuTextColor { get; }

    public Color DisabledMenuTextColor { get; }

    public override Color ToolStripDropDownBackground => _dropDownBackground;

    public override Color ImageMarginGradientBegin => _imageMarginBackground;

    public override Color ImageMarginGradientMiddle => _imageMarginBackground;

    public override Color ImageMarginGradientEnd => _imageMarginBackground;

    public override Color MenuBorder => _menuBorder;

    public override Color MenuItemBorder => _menuItemBorder;

    public override Color MenuItemSelected => _menuItemSelected;

    public override Color MenuItemSelectedGradientBegin => _menuItemSelected;

    public override Color MenuItemSelectedGradientEnd => _menuItemSelected;

    public override Color MenuItemPressedGradientBegin => _menuItemPressed;

    public override Color MenuItemPressedGradientMiddle => _menuItemPressed;

    public override Color MenuItemPressedGradientEnd => _menuItemPressed;

    public override Color SeparatorDark => _separatorDark;

    public override Color SeparatorLight => _separatorLight;

    public override Color CheckBackground => _checkBackground;

    public override Color CheckSelectedBackground => _checkSelectedBackground;

    public override Color CheckPressedBackground => _checkPressedBackground;
}

/// <summary>
/// Renders the WinForms system tray context menu using Light or Dark theme colors.
/// </summary>
public sealed class ThemedTrayMenuRenderer : ToolStripProfessionalRenderer
{
    public ThemedTrayMenuRenderer(EffectiveTheme theme)
        : this(new ThemedTrayMenuColorTable(theme))
    {
    }

    private ThemedTrayMenuRenderer(ThemedTrayMenuColorTable colorTable)
        : base(colorTable)
    {
        Theme = colorTable.Theme;
        ColorTable = colorTable;
        RoundedEdges = false;
    }

    public EffectiveTheme Theme { get; }

    public new ThemedTrayMenuColorTable ColorTable { get; }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item is { Enabled: false }
            ? ColorTable.DisabledMenuTextColor
            : ColorTable.MenuTextColor;

        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = e.Item is { Enabled: false }
            ? ColorTable.DisabledMenuTextColor
            : ColorTable.MenuTextColor;

        base.OnRenderArrow(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        if (e.Vertical)
        {
            base.OnRenderSeparator(e);
            return;
        }

        var y = e.Item.Height / 2;
        var left = Math.Min(28, e.Item.Width);
        var right = Math.Max(left, e.Item.Width - 6);

        using var pen = new Pen(ColorTable.SeparatorDark);
        e.Graphics.DrawLine(pen, left, y, right, y);
    }
}
