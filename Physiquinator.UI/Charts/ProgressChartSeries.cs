namespace Physiquinator.UI.Charts;

/// <summary>One plotted series for <see cref="Physiquinator.UI.Components.Shared.ProgressLineChart"/>.</summary>
public sealed record ProgressChartSeries(
    string Name,
    IReadOnlyList<double> Values,
    bool IsSecondary = false);
