using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace Mura_Converter;

/// <summary>
/// Light or dark like Windows' app mode. The accent is always Mura's own red, not the Windows accent.
/// The window's brushes are looked up as dynamic resources, so applying again recolors it live.
/// </summary>
internal static class Theme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    // Mura red: buttons, checked boxes, progress and the trim range.
    private static readonly Color MuraRed = Color.FromRgb(0xC9, 0x58, 0x58);

    // Key: (dark, light)
    private static readonly Dictionary<string, (uint Dark, uint Light)> Palette = new()
    {
        ["SurfaceBrush"] = (0x111111, 0xF3F3F3),
        ["SurfaceBorderBrush"] = (0x2A2A2A, 0xDCDCDC),
        ["InputBrush"] = (0x171717, 0xFFFFFF),
        ["InputBorderBrush"] = (0x3A3A3A, 0xCFCFCF),
        ["InputHoverBorderBrush"] = (0x4A4A4A, 0xA8A8A8),
        ["InputFocusBorderBrush"] = (0x5A5A5A, 0x8A8A8A),
        ["PrimaryBrush"] = (0x2D2D2D, 0xE6E6E6),
        ["PrimaryHoverBrush"] = (0x3A3A3A, 0xDADADA),
        ["SecondaryBrush"] = (0x1F1F1F, 0xFBFBFB),
        ["SecondaryHoverBrush"] = (0x2A2A2A, 0xEDEDED),
        ["SecondaryBorderBrush"] = (0x3E3E3E, 0xD0D0D0),
        ["StatusBrush"] = (0x191919, 0xFBFBFB),
        ["HoverBrush"] = (0x2A2A2A, 0xE8E8E8),
        ["SelectedBrush"] = (0x353535, 0xDDDDDD),
        ["SegmentHoverBrush"] = (0x222222, 0xF0F0F0),
        ["SegmentCheckedBrush"] = (0x333333, 0xE3E3E3),
        ["TrackBrush"] = (0x242424, 0xE0E0E0),
        ["ThumbnailBrush"] = (0x222222, 0xE5E5E5),
        ["SliderThumbBrush"] = (0xF2F2F2, 0xFFFFFF),
        ["TextPrimaryBrush"] = (0xF2F2F2, 0x1B1B1B),
        ["TextSecondaryBrush"] = (0xB8B8B8, 0x5F5F5F),
        ["ErrorTextBrush"] = (0xF2A0A3, 0xC42B1C),
        ["CloseHoverBrush"] = (0xC42B1C, 0xC42B1C),
    };

    public static bool IsDark => ReadDword(PersonalizeKey, "AppsUseLightTheme") == 0;

    public static void Apply(ResourceDictionary resources)
    {
        var dark = IsDark;
        foreach (var (key, colors) in Palette)
            resources[key] = Brush(FromRgb(dark ? colors.Dark : colors.Light));

        resources["AccentBrush"] = Brush(MuraRed);
        resources["AccentHoverBrush"] = Brush(Mix(MuraRed, Colors.White, 0.12));
        resources["OnAccentBrush"] = Brush(Colors.White);
    }

    private static int? ReadDword(string path, string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(path);
            return key?.GetValue(name) is int value ? value : null;
        }
        catch
        {
            return null;
        }
    }

    private static Color FromRgb(uint rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static Color Mix(Color a, Color b, double amount) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * amount),
        (byte)(a.G + (b.G - a.G) * amount),
        (byte)(a.B + (b.B - a.B) * amount));

    private static SolidColorBrush Brush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
