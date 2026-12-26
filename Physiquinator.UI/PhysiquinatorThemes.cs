using MudBlazor;
using Physiquinator.UI.Styles;

namespace Physiquinator.UI;

/// <summary>
/// MudBlazor theme that mirrors tokens.css. Keep values in sync with
/// Styles/DesignTokens.cs and wwwroot/css/tokens.css, which are the source for CSS variables.
/// Change the palette in tokens.css and DesignTokens together.
/// </summary>
public static class PhysiquinatorThemes
{
    public static readonly MudTheme Default = BuildTheme(
        DesignTokens.Resolve("tokyo-night-light"),
        DesignTokens.Resolve("tokyo-night"));

    /// <summary>Builds a MudTheme whose palettes follow the resolved CSS tokens for the effective theme.</summary>
    public static MudTheme ForTheme(string? effectiveTheme)
    {
        var p = DesignTokens.Resolve(effectiveTheme);

        // Build fresh theme so CSS variables and Mud palettes stay aligned per theme.
        return BuildTheme(p, p);
    }

    private static MudTheme BuildTheme(DesignTokens.ThemePalette light, DesignTokens.ThemePalette dark) => new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = light.VoltFill,
            PrimaryContrastText = light.VoltFg,
            Secondary = light.Purple,
            Tertiary = light.Magenta,
            Success = light.Success,
            Info = light.Cyan,
            Warning = light.Yellow,
            Error = light.Error,
            Background = light.Paper,
            Surface = light.Chip2,
            AppbarBackground = light.Paper,
            TextPrimary = light.Ink,
            TextSecondary = light.Stone,
            LinesDefault = light.HairlineStrong,
            Divider = light.Hairline,
        },
        PaletteDark = new PaletteDark
        {
            Primary = dark.VoltFill,
            PrimaryContrastText = dark.VoltFg,
            Secondary = dark.Cyan,
            Tertiary = dark.Purple,
            Success = dark.Success,
            Info = dark.Cyan,
            Warning = dark.Yellow,
            Error = dark.Error,
            Background = dark.Paper,
            Surface = dark.Chip2,
            AppbarBackground = dark.Paper,
            TextPrimary = dark.Ink,
            TextSecondary = dark.Stone,
            LinesDefault = dark.HairlineStrong,
            Divider = dark.Hairline,
        },
        LayoutProperties = new LayoutProperties { DefaultBorderRadius = "0px" }
    };
}
