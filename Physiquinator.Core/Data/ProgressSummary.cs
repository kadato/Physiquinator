using Physiquinator.Core.Models;

namespace Physiquinator.Core.Data;

/// <summary>One session's summarized point for deterministic progress reporting.</summary>
public sealed record ExerciseSessionPoint(
    string SessionId,
    DateTime CompletedAtUtc,
    double? BestWeightKg,
    int? BestReps,
    double? EstimatedOneRepMaxKg,
    double? RollingMedianE1rmKg,
    bool IsBaseline,
    bool IsHighRepExcluded,
    bool IsLiftedPr);

/// <summary>
/// Deterministic exercise progress summary consumed by charts and AI coaching
/// receipts so LLMs narrate verified numbers instead of doing mental math.
/// </summary>
public sealed record ExerciseProgressSummary(
    IReadOnlyList<ExerciseSessionPoint> Points,
    double? LatestE1rmKg,
    double? RollingMedianE1rmKg,
    double? NoiseBandLowKg,
    double? NoiseBandHighKg,
    double? MedianDeltaKg,
    bool IsWithinNoiseBand,
    bool ShowPlateauCheckIn,
    int LiftedPrCount);

/// <summary>One bodyweight reading paired with its 10-day EWMA trend.</summary>
public sealed record BodyweightTrendPoint(
    DateOnly Date,
    double RawKg,
    double EwmaKg,
    double BandLowKg,
    double BandHighKg);

/// <summary>Deterministic bodyweight trend summary using a 10-day EWMA and +/-0.5% band.</summary>
public sealed record BodyweightTrendSummary(
    IReadOnlyList<BodyweightTrendPoint> Points,
    double? LatestRawKg,
    double? LatestEwmaKg,
    double? SmoothedSevenDayDeltaKg);

/// <summary>
/// Computes smoothed strength and bodyweight summaries with noise bands and
/// gated plateau detection (1RM test-retest CV ~4.2%, so +/-5% is noise).
/// </summary>
public static class ProgressSummaryCalculator
{
    public const int RollingMedianWindow = 5;
    public const double NoiseBandFraction = 0.05;
    public const double BodyweightBandFraction = 0.005;
    public const double EwmaHalfLifeDays = 10.0;
    public const int MinPlateauFlatSessions = 5;
    public const double MinPlateauAdherence = 0.70;

    /// <summary>
    /// Builds a deterministic <see cref="ExerciseProgressSummary"/> from chronological
    /// working sets (warm-ups already excluded).
    /// </summary>
    public static ExerciseProgressSummary ComputeExerciseSummary(
        IEnumerable<ExerciseSetLogRow> chronologicalRows,
        ExerciseLogType logType,
        double adherenceFraction = 1.0,
        bool isDeloadActive = false)
    {
        ArgumentNullException.ThrowIfNull(chronologicalRows);

        var rows = chronologicalRows as IReadOnlyList<ExerciseSetLogRow> ?? chronologicalRows.ToList();
        if (rows.Count == 0)
            return new ExerciseProgressSummary([], null, null, null, null, null, true, false, 0);

        IReadOnlySet<string> prSessions = PersonalRecordCalculator.FindRecordSessionIdsExcludingBaseline(rows, logType);

        var grouped = rows
            .GroupBy(r => r.SessionId, StringComparer.Ordinal)
            .OrderBy(g => g.Min(r => r.CompletedAtUtc))
            .ToList();

        var e1rmWindow = new List<double>();
        var points = new List<ExerciseSessionPoint>(grouped.Count);

        for (var i = 0; i < grouped.Count; i++)
        {
            var g = grouped[i];
            var sessionId = g.Key;
            var completedAt = g.Max(r => r.CompletedAtUtc);
            double? bestWeight = null;
            int? bestReps = null;
            double? bestE1rm = null;
            var hasHighRep = false;

            foreach (var row in g)
            {
                if (row.WeightKg is { } w && w > 0 && (bestWeight is null || w > bestWeight.Value))
                    bestWeight = w;
                if (row.Reps is { } r && r > 0 && (bestReps is null || r > bestReps.Value))
                    bestReps = r;

                if (row.Reps is > 10)
                    hasHighRep = true;

                var e1rm = PersonalRecordCalculator.EstimateOneRepMaxEpley(row.WeightKg, row.Reps);
                if (e1rm.HasValue && (bestE1rm is null || e1rm.Value > bestE1rm.Value))
                    bestE1rm = e1rm.Value;
            }

            double? median = null;
            if (bestE1rm.HasValue)
            {
                e1rmWindow.Add(bestE1rm.Value);
                var sliceStart = Math.Max(0, e1rmWindow.Count - RollingMedianWindow);
                median = ComputeMedian(e1rmWindow.GetRange(sliceStart, e1rmWindow.Count - sliceStart));
            }

            points.Add(new ExerciseSessionPoint(
                sessionId,
                completedAt,
                bestWeight,
                bestReps,
                bestE1rm.HasValue ? Math.Round(bestE1rm.Value) : null,
                median.HasValue ? Math.Round(median.Value, 1) : null,
                IsBaseline: i == 0,
                IsHighRepExcluded: hasHighRep && !bestE1rm.HasValue,
                IsLiftedPr: prSessions.Contains(sessionId)));
        }

        var withE1rm = points.Where(p => p.EstimatedOneRepMaxKg.HasValue).ToList();
        var latestE1rm = withE1rm.Count > 0 ? withE1rm[^1].EstimatedOneRepMaxKg : null;
        var latestMedian = withE1rm.Count > 0 ? withE1rm[^1].RollingMedianE1rmKg : null;
        var firstMedian = withE1rm.Count > 0 ? withE1rm[0].RollingMedianE1rmKg : null;
        double? medianDelta = latestMedian.HasValue && firstMedian.HasValue
            ? Math.Round(latestMedian.Value - firstMedian.Value, 1)
            : null;

        double? bandLow = latestMedian.HasValue ? Math.Round(latestMedian.Value * (1.0 - NoiseBandFraction), 1) : null;
        double? bandHigh = latestMedian.HasValue ? Math.Round(latestMedian.Value * (1.0 + NoiseBandFraction), 1) : null;

        var withinNoise = false;
        if (latestE1rm.HasValue && bandLow.HasValue && bandHigh.HasValue)
            withinNoise = latestE1rm.Value >= bandLow.Value && latestE1rm.Value <= bandHigh.Value;

        // Plateau gate: at least 5 consecutive sessions with e1RM inside +/-5% of their median,
        // adherence >= 70%, and no active deload.
        var showPlateau = false;
        if (!isDeloadActive && adherenceFraction >= MinPlateauAdherence && withE1rm.Count >= MinPlateauFlatSessions)
        {
            var recent = withE1rm.GetRange(withE1rm.Count - MinPlateauFlatSessions, MinPlateauFlatSessions);
            var recentMedian = ComputeMedian(recent.Select(p => p.EstimatedOneRepMaxKg!.Value).ToList());
            if (recentMedian > 0)
            {
                showPlateau = recent.All(p =>
                    Math.Abs(p.EstimatedOneRepMaxKg!.Value - recentMedian) / recentMedian <= NoiseBandFraction);
            }
        }

        return new ExerciseProgressSummary(
            points,
            latestE1rm,
            latestMedian,
            bandLow,
            bandHigh,
            medianDelta,
            withinNoise,
            showPlateau,
            prSessions.Count);
    }

    /// <summary>
    /// Computes a 10-day EWMA trend with a +/-0.5% band and smoothed 7-day delta.
    /// Daily bodyweight noise is ~0.53% SD, so EWMA outperforms single-day deltas.
    /// </summary>
    public static BodyweightTrendSummary ComputeBodyweightSummary(
        IEnumerable<(DateOnly Date, double WeightKg)> chronologicalReadings)
    {
        ArgumentNullException.ThrowIfNull(chronologicalReadings);

        var ordered = chronologicalReadings
            .Where(r => r.WeightKg > 0)
            .OrderBy(r => r.Date)
            .ToList();

        if (ordered.Count == 0)
            return new BodyweightTrendSummary([], null, null, null);

        var points = new List<BodyweightTrendPoint>(ordered.Count);
        var ewma = ordered[0].WeightKg;
        DateOnly prevDate = ordered[0].Date;

        for (var i = 0; i < ordered.Count; i++)
        {
            var (date, raw) = ordered[i];
            if (i > 0)
            {
                var days = Math.Max(1, date.DayNumber - prevDate.DayNumber);
                var alpha = 1.0 - Math.Exp(-Math.Log(2.0) * days / EwmaHalfLifeDays);
                ewma = (alpha * raw) + ((1.0 - alpha) * ewma);
            }

            prevDate = date;
            points.Add(new BodyweightTrendPoint(
                date,
                raw,
                Math.Round(ewma, 2),
                Math.Round(ewma * (1.0 - BodyweightBandFraction), 2),
                Math.Round(ewma * (1.0 + BodyweightBandFraction), 2)));
        }

        var latest = points[^1];
        var weekAgoTarget = latest.Date.AddDays(-7);
        var priorPoint = points.LastOrDefault(p => p.Date <= weekAgoTarget);
        double? sevenDayDelta = priorPoint != null
            ? Math.Round(latest.EwmaKg - priorPoint.EwmaKg, 2)
            : null;

        return new BodyweightTrendSummary(
            points,
            latest.RawKg,
            latest.EwmaKg,
            sevenDayDelta);
    }

    private static double ComputeMedian(List<double> values)
    {
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1
            ? values[mid]
            : (values[mid - 1] + values[mid]) / 2.0;
    }
}
