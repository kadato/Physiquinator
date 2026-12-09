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
    public static readonly MudTheme Default = new()
    {
        PaletteLight = new PaletteLight()
        {
            Primary = DesignTokens.TokyoNightLight.VoltFill,
            PrimaryContrastText = DesignTokens.TokyoNightLight.VoltFg,
            Secondary = DesignTokens.TokyoNightLight.Purple,
            Tertiary = DesignTokens.TokyoNightLight.Magenta,
            Success = DesignTokens.TokyoNightLight.Success,
            Info = DesignTokens.TokyoNightLight.Cyan,
            Warning = DesignTokens.TokyoNightLight.Yellow,
            Error = DesignTokens.TokyoNightLight.Error,
            Background = DesignTokens.TokyoNightLight.Paper,
            Surface = DesignTokens.TokyoNightLight.Chip2,
            AppbarBackground = DesignTokens.TokyoNightLight.Paper,
            TextPrimary = DesignTokens.TokyoNightLight.Ink,
            TextSecondary = DesignTokens.TokyoNightLight.Stone,
            LinesDefault = DesignTokens.TokyoNightLight.HairlineStrong,
            Divider = DesignTokens.TokyoNightLight.Hairline,
        },
        PaletteDark = new PaletteDark()
        {
            Primary = DesignTokens.TokyoNight.VoltFill,
            PrimaryContrastText = DesignTokens.TokyoNight.VoltFg,
            Secondary = DesignTokens.TokyoNight.Cyan,
            Tertiary = DesignTokens.TokyoNight.Purple,
            Success = DesignTokens.TokyoNight.Success,
            Info = DesignTokens.TokyoNight.Cyan,
            Warning = DesignTokens.TokyoNight.Yellow,
            Error = DesignTokens.TokyoNight.Error,
            Background = DesignTokens.TokyoNight.Paper,
            Surface = DesignTokens.TokyoNight.Chip2,
            AppbarBackground = DesignTokens.TokyoNight.Paper,
            TextPrimary = DesignTokens.TokyoNight.Ink,
            TextSecondary = DesignTokens.TokyoNight.Stone,
            LinesDefault = DesignTokens.TokyoNight.HairlineStrong,
            Divider = DesignTokens.TokyoNight.Hairline,
        },
        LayoutProperties = new LayoutProperties()
        {
            DefaultBorderRadius = "0px"
        }
    };

    /// <summary>Builds a MudTheme whose palettes follow the resolved CSS tokens for the effective theme.</summary>
    public static MudTheme ForTheme(string? effectiveTheme)
    {
        var p = DesignTokens.Resolve(effectiveTheme);

        // Build fresh theme so CSS variables and Mud palettes stay aligned per theme.
        return new MudTheme
        {
            PaletteLight = new PaletteLight
            {
                Primary = p.VoltFill,
                PrimaryContrastText = p.VoltFg,
                Secondary = p.Purple,
                Tertiary = p.Magenta,
                Success = p.Success,
                Info = p.Cyan,
                Warning = p.Yellow,
                Error = p.Error,
                Background = p.Paper,
                Surface = p.Chip2,
                AppbarBackground = p.Paper,
                TextPrimary = p.Ink,
                TextSecondary = p.Stone,
                LinesDefault = p.HairlineStrong,
                Divider = p.Hairline,
            },
            PaletteDark = new PaletteDark
            {
                Primary = p.VoltFill,
                PrimaryContrastText = p.VoltFg,
                Secondary = p.Cyan,
                Tertiary = p.Purple,
                Success = p.Success,
                Info = p.Cyan,
                Warning = p.Yellow,
                Error = p.Error,
                Background = p.Paper,
                Surface = p.Chip2,
                AppbarBackground = p.Paper,
                TextPrimary = p.Ink,
                TextSecondary = p.Stone,
                LinesDefault = p.HairlineStrong,
                Divider = p.Hairline,
            },
            LayoutProperties = new LayoutProperties { DefaultBorderRadius = "0px" }
        };
    }
}
