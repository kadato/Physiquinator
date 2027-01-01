using System.Text.RegularExpressions;
using Xunit;

namespace Physiquinator.Tests;

/// <summary>
/// Automated WCAG 2.2 contrast gate for <c>tokens.css</c>. Parses every
/// theme block (<c>:root</c> and <c>html[data-theme="..."]</c>) and checks
/// text pairs against <c>--pl-paper</c> (4.5:1) and strong boundaries (3.0:1).
/// </summary>
public class DesignTokenContrastTests
{
    private static readonly Regex BlockRegex = new(
        @"(html\[data-theme=""[^""]+""\]|:root)\s*\{([^}]*)\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex VarRegex = new(
        @"(--[a-z0-9-]+)\s*:\s*(#[0-9a-fA-F]{6})\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [Fact]
    public void TokensCss_AllThemes_MeetWcagContrastFloors()
    {
        var tokensPath = FindTokensCss();
        var content = File.ReadAllText(tokensPath);

        MatchCollection blocks = BlockRegex.Matches(content);
        Assert.NotEmpty(blocks);

        var checkedThemes = 0;
        var failures = new List<string>();

        foreach (Match block in blocks)
        {
            var selector = block.Groups[1].Value;
            var vars = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match m in VarRegex.Matches(block.Groups[2].Value))
                vars[m.Groups[1].Value] = m.Groups[2].Value;

            if (!vars.TryGetValue("--pl-paper", out var bg))
                continue;

            checkedThemes++;

            CheckPair(selector, vars, "--pl-ink", bg, 4.5, failures);
            CheckPair(selector, vars, "--pl-ink-2", bg, 4.5, failures);
            CheckPair(selector, vars, "--pl-ok-text", bg, 4.5, failures);
            CheckPair(selector, vars, "--pl-warn-text", bg, 4.5, failures);
            CheckPair(selector, vars, "--pl-err-text", bg, 4.5, failures);
            CheckPair(selector, vars, "--pl-danger", bg, 4.5, failures);
            CheckPair(selector, vars, "--pl-hairline-strong", bg, 3.0, failures);
        }

        Assert.True(checkedThemes >= 2, "Expected :root and at least one themed palette block in tokens.css.");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static void CheckPair(
        string selector,
        Dictionary<string, string> vars,
        string token,
        string bg,
        double floor,
        List<string> failures)
    {
        if (!vars.TryGetValue(token, out var fg))
            return;

        var ratio = ContrastRatio(fg, bg);
        if (ratio < floor)
            failures.Add($"{selector}: {token} ({fg}) on --pl-paper ({bg}) = {ratio:F2}:1 < {floor:F1}:1");
    }

    private static string FindTokensCss()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "Physiquinator.UI", "wwwroot", "css", "tokens.css");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not find Physiquinator.UI/wwwroot/css/tokens.css.");
    }

    private static double ContrastRatio(string hex1, string hex2)
    {
        var l1 = RelativeLuminance(hex1);
        var l2 = RelativeLuminance(hex2);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(string hex)
    {
        var r = Linearize(Convert.ToInt32(hex.Substring(1, 2), 16) / 255.0);
        var g = Linearize(Convert.ToInt32(hex.Substring(3, 2), 16) / 255.0);
        var b = Linearize(Convert.ToInt32(hex.Substring(5, 2), 16) / 255.0);
        return (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
    }

    private static double Linearize(double channel) =>
        channel <= 0.03928 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
}
