using Avalonia;
using Avalonia.Media;
using Lumio.Core.Theming;

namespace Lumio.App.Avalonia.Theming;

/// <summary>Applies a <see cref="BoothTheme"/> to the Avalonia application resource dictionary at runtime.</summary>
public static class AvaloniaThemeApplier
{
    public static BoothTheme Current { get; private set; } = ThemeCatalog.Get(ThemeCatalog.DefaultId);

    public static BoothTheme Apply(string? themeId) => Apply(ThemeCatalog.Get(themeId));

    public static BoothTheme Apply(BoothTheme theme)
    {
        Current = theme;
        if (Application.Current?.Resources is not { } resources)
            return theme;

        void SetColor(string key, string hex) => resources[key] = Color.Parse(hex);
        void SetBrush(string key, string hex) => resources[key] = Solid(hex);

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
        SetColor("BorderSubtleColor", theme.Border);
        SetColor("GoldBorderColor", theme.DeepAccent);
        SetColor("SeparatorColor", theme.DeepAccent);
        SetColor("TextDisabledColor", theme.TextMuted);

        // Fluent native controls (scrollbars, switches, selection) follow the active theme accent.
        SetColor("SystemAccentColor", theme.Accent);
        SetColor("SystemAccentColorLight1", theme.AccentOrange);
        SetColor("SystemAccentColorLight2", theme.AccentOrange);
        SetColor("SystemAccentColorLight3", theme.AccentLight);
        SetColor("SystemAccentColorDark1", theme.DeepAccent);
        SetColor("SystemAccentColorDark2", theme.DeepAccent);
        SetColor("SystemAccentColorDark3", theme.TextSecondary);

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

    private static SolidColorBrush Solid(string hex) => new(Color.Parse(hex));

    private static LinearGradientBrush MakeVerticalGradient(string start, string end) =>
        Gradient(
            new RelativePoint(0, 0, RelativeUnit.Relative),
            new RelativePoint(0, 1, RelativeUnit.Relative),
            (Color.Parse(start), 0), (Color.Parse(end), 1));

    private static LinearGradientBrush Gradient(RelativePoint start, RelativePoint end,
        params (Color Color, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = start,
            EndPoint = end,
        };
        foreach (var (color, offset) in stops)
            brush.GradientStops.Add(new GradientStop(color, offset));
        return brush;
    }

    private static string WithAlpha(string hex, byte alpha)
    {
        var c = Color.Parse(hex);
        return $"#{alpha:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
    }
}
