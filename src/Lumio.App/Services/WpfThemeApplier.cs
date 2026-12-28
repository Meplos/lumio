using System.Windows;
using System.Windows.Media;
using Lumio.Core.Theming;

namespace Lumio.App.Services;

/// <summary>Applies a <see cref="BoothTheme"/> to the WPF application resource dictionary at runtime.</summary>
public static class WpfThemeApplier
{
    public static BoothTheme Current { get; private set; } = ThemeCatalog.Get(ThemeCatalog.DefaultId);

    public static BoothTheme Apply(string? themeId) => Apply(ThemeCatalog.Get(themeId));

    public static BoothTheme Apply(BoothTheme theme)
    {
        Current = theme;
        if (Application.Current?.Resources is not { } resources)
            return theme;

        void SetColor(string key, string hex) => resources[key] = Parse(hex);
        void SetBrush(string key, string hex) => resources[key] = Brush(hex);

        SetColor("BackgroundColor", theme.Background);
        SetColor("SurfaceColor", theme.Surface);
        SetColor("SurfaceElevatedColor", theme.SurfaceElevated);
        SetColor("SurfaceHoverColor", theme.SurfaceHover);
        SetColor("BorderColor", theme.Border);
        SetColor("TextPrimaryColor", theme.TextPrimary);
        SetColor("TextSecondaryColor", theme.TextSecondary);
        SetColor("TextMutedColor", theme.TextMuted);
        SetColor("AccentColor", theme.Accent);
        SetColor("AccentVioletColor", theme.DeepAccent);
        SetColor("AccentPinkColor", theme.Accent);
        SetColor("AccentOrangeColor", theme.AccentOrange);
        SetColor("AccentLightColor", theme.AccentLight);
        SetColor("GoldDeepColor", theme.DeepAccent);
        SetColor("SuccessColor", theme.Success);
        SetColor("WarningColor", theme.Warning);
        SetColor("DangerColor", theme.Danger);
        SetColor("InformationColor", theme.Information);

        resources["BackgroundBrush"] = Solid(theme.Background);
        resources["SurfaceBrush"] = Solid(theme.Surface);
        resources["SurfaceElevatedBrush"] = Solid(theme.SurfaceElevated);
        resources["SurfaceHoverBrush"] = Solid(theme.SurfaceHover);
        resources["BorderBrush"] = Solid(theme.Border);
        resources["BorderSubtleBrush"] = Solid(theme.Border);
        resources["GoldBorderBrush"] = Solid(theme.DeepAccent);
        resources["SeparatorBrush"] = Solid(theme.DeepAccent);
        resources["GlassBrush"] = Solid(theme.Glass);
        resources["GlassBorderBrush"] = Solid(theme.GlassBorder);

        SetBrush("AccentBrush", theme.Accent);
        SetBrush("AccentPinkBrush", theme.Accent);
        SetBrush("AccentOrangeBrush", theme.AccentOrange);
        SetBrush("AccentLightBrush", theme.AccentLight);
        SetBrush("AccentVioletBrush", theme.DeepAccent);
        SetBrush("GoldDeepBrush", theme.DeepAccent);
        SetBrush("SuccessBrush", theme.Success);
        SetBrush("WarningBrush", theme.Warning);
        SetBrush("DangerBrush", theme.Danger);
        SetBrush("ErrorBrush", theme.Danger);
        SetBrush("InformationBrush", theme.Information);
        SetBrush("InfoBrush", theme.Information);
        SetBrush("TextPrimaryBrush", theme.TextPrimary);
        SetBrush("TextSecondaryBrush", theme.TextSecondary);
        SetBrush("TextMutedBrush", theme.TextMuted);
        SetBrush("MutedBrush", theme.TextMuted);

        resources["AccentGradientBrush"] = Solid(theme.Accent);
        resources["AccentGradientHorizontalBrush"] = Solid(theme.Accent);
        resources["StartButtonGradientBrush"] = Solid(theme.Accent);
        resources["GoldFrameBrush"] = Solid(theme.DeepAccent);
        resources["GoldTintBrush"] = Solid(WithAlpha(theme.Accent, 0x1F));
        resources["OverlayBrush"] = Solid(WithAlpha(theme.Background, 0xD9));
        resources["CardGradientBrush"] = Solid(theme.SurfaceElevated);
        resources["BottomFadeBrush"] = MakeVerticalGradient("#00000000", WithAlpha(theme.Background, 0xE6));
        resources["TopFadeBrush"] = MakeVerticalGradient(WithAlpha(theme.Background, 0xB3), "#00000000");

        return theme;
    }

    public static string GlowColor(BoothTheme theme, byte alpha) => WithAlpha(theme.Accent, alpha);

    private static SolidColorBrush Brush(string hex) => Solid(hex);

    private static SolidColorBrush Solid(string hex)
    {
        var brush = new SolidColorBrush(Parse(hex));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush MakeVerticalGradient(string start, string end)
    {
        var brush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new(Parse(start), 0),
                new(Parse(end), 1),
            },
            new Point(0, 0), new Point(0, 1));
        brush.Freeze();
        return brush;
    }

    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static string WithAlpha(string hex, byte alpha)
    {
        var c = Parse(hex);
        return $"#{alpha:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
    }
}
