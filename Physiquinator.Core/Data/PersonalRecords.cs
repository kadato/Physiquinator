using Physiquinator.Core.Models;

namespace Physiquinator.Core.Data;

/// <summary>One logged set for an exercise (raw metrics, for personal-record computation).</summary>
/// <param name="BodyweightKg">
/// Bodyweight in effect on the session's local day when known. Volume for
/// bodyweight-relative exercises uses this instead of today's profile value.
/// </param>
public sealed record ExerciseSetLogRow(
    string SessionId,
    DateTime CompletedAtUtc,
    int? Reps,
    double? WeightKg,
    double? BodyweightKg = null);

public enum ExerciseRecordKind
{
    BestWeight = 0,
    MostReps = 1,
    BestVolume = 2,
    LongestDuration = 3
}

/// <summary>A personal record: the value and the instant it was first achieved.</summary>
public sealed record PersonalRecordEntry(
    ExerciseRecordKind Kind,
    double Value,
    DateTime CompletedAtUtc,
    string SessionId);

/// <summary>All personal records for one exercise, ordered by kind.</summary>
public sealed record PersonalRecords(IReadOnlyList<PersonalRecordEntry> Entries);

/// <summary>
/// A record the current session beat, together with the set that achieved it.
/// <see cref="Value"/> is the record value in kilograms, reps, seconds, or
/// kilogram-volume. <see cref="Reps"/> and <see cref="WeightKg"/> describe that
/// same set so the UI can name what was lifted.
/// </summary>
public sealed record ExerciseRecordCandidate(
    ExerciseRecordKind Kind,
    double Value,
    int Reps,
    double? WeightKg);

/// <summary>
/// Computes personal records (PRs) for one exercise from raw set rows.
/// Weight-based records (BestWeight, BestVolume) only apply to weighted log
/// types. Duration exercises track the longest set instead.
/// </summary>
public static class PersonalRecordCalculator
{
    /// <summary>
    /// Finds the record the rows in <paramref name="sessionRows"/> beat,
    /// comparing each record kind against the best set of that kind in
    /// <paramref name="priorRows"/> rather than reusing one "best" set for all
    /// kinds. Session rows must already exclude warm-up sets.
    /// <para>
    /// A weight record needs a positive load. Bodyweight-only sets with null or
    /// zero added load never count as a weight record. A bodyweight exercise
    /// reports rep or volume records instead of a fake "BW" PR.
    /// </para>
    /// <para>
    /// Checks run in the same order as the record dialog: weight, then reps,
    /// then volume. Duration exercises only compare the longest set.
    /// </para>
    /// </summary>
    public static ExerciseRecordCandidate? FindNewSessionRecord(
        IEnumerable<ExerciseSetLogRow> priorRows,
        IEnumerable<ExerciseSetLogRow> sessionRows,
        ExerciseLogType logType,
        double? bodyweightKg = null,
        double? bodyweightPercent = null)
    {
        ArgumentNullException.ThrowIfNull(priorRows);
        ArgumentNullException.ThrowIfNull(sessionRows);

        var bestReps = 0;
        double? bestWeight = null;
        var bestWeightReps = 0;
        var bestVolume = 0.0;
        var bestVolumeReps = 0;
        double? bestVolumeWeight = null;

        foreach (ExerciseSetLogRow row in sessionRows)
        {
            if (row.Reps is { } reps && reps > bestReps)
                bestReps = reps;

            if (row.WeightKg is { } weight && weight > 0 && (bestWeight is null || weight > bestWeight.Value))
            {
                bestWeight = weight;
                bestWeightReps = row.Reps ?? 0;
            }

            var volume = ComputeVolume(row, logType, bodyweightKg, bodyweightPercent);
            if (volume > bestVolume)
            {
                bestVolume = volume;
                bestVolumeReps = row.Reps ?? 0;
                bestVolumeWeight = row.WeightKg;
            }
        }

        PersonalRecords prior = Compute(priorRows, logType, bodyweightKg, bodyweightPercent);

        if (logType == ExerciseLogType.Duration)
        {
            return bestReps > 0 && Beats(prior, ExerciseRecordKind.LongestDuration, bestReps)
                ? new ExerciseRecordCandidate(ExerciseRecordKind.LongestDuration, bestReps, bestReps, null)
                : null;
        }

        if (bestWeight is { } weightValue && Beats(prior, ExerciseRecordKind.BestWeight, weightValue))
        {
            return new ExerciseRecordCandidate(
                ExerciseRecordKind.BestWeight, weightValue, bestWeightReps, weightValue);
        }

        if (bestReps > 0 && Beats(prior, ExerciseRecordKind.MostReps, bestReps))
            return new ExerciseRecordCandidate(ExerciseRecordKind.MostReps, bestReps, bestReps, null);

        if (bestVolume > 0 && Beats(prior, ExerciseRecordKind.BestVolume, bestVolume))
        {
            return new ExerciseRecordCandidate(
                ExerciseRecordKind.BestVolume, bestVolume, bestVolumeReps, bestVolumeWeight);
        }

        return null;
    }

    private static bool Beats(PersonalRecords prior, ExerciseRecordKind kind, double value)
    {
        if (value <= 0) return false;
        PersonalRecordEntry? existing = prior.Entries.FirstOrDefault(e => e.Kind == kind);
        return existing is null || value > existing.Value;
    }

    /// <summary>
    /// Session ids where at least one set first beat every earlier set for one
    /// of the exercise's record kinds. Rows are consumed in the given order,
    /// so callers pass them chronologically. Used for history badges, which
    /// must not follow whichever chart metric happens to be selected.
    /// </summary>
    public static IReadOnlySet<string> FindRecordSessionIds(
        IEnumerable<ExerciseSetLogRow> rows,
        ExerciseLogType logType,
        double? bodyweightKg = null,
        double? bodyweightPercent = null)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var bestByKind = new Dictionary<ExerciseRecordKind, double>();
        var sessions = new HashSet<string>(StringComparer.Ordinal);

        foreach (ExerciseSetLogRow row in rows)
        {
            if (logType == ExerciseLogType.Duration)
            {
                if (row.Reps is { } seconds)
                    Consider(ExerciseRecordKind.LongestDuration, seconds, row.SessionId);
                continue;
            }

            if (row.WeightKg is { } weight)
                Consider(ExerciseRecordKind.BestWeight, weight, row.SessionId);

            if (row.Reps is { } reps)
            {
                Consider(ExerciseRecordKind.MostReps, reps, row.SessionId);
                Consider(
                    ExerciseRecordKind.BestVolume,
                    ComputeVolume(row, logType, bodyweightKg, bodyweightPercent),
                    row.SessionId);
            }
        }

        return sessions;

        void Consider(ExerciseRecordKind kind, double value, string sessionId)
        {
            if (value <= 0) return;
            if (bestByKind.TryGetValue(kind, out var current) && value <= current) return;
            bestByKind[kind] = value;
            sessions.Add(sessionId);
        }
    }

    /// <summary>
    /// Rows are consumed in the given order and ties keep the first occurrence,
    /// so callers pass rows chronologically to date a record from its first set.
    /// </summary>
    public static PersonalRecords Compute(
        IEnumerable<ExerciseSetLogRow> rows,
        ExerciseLogType logType,
        double? bodyweightKg = null,
        double? bodyweightPercent = null)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var entries = new List<PersonalRecordEntry>(4);
        if (logType == ExerciseLogType.Duration)
        {
            AppendBest(entries, ExerciseRecordKind.LongestDuration, rows, r => r.Reps is { } reps ? (double?)reps : null);
        }
        else
        {
            AppendBest(entries, ExerciseRecordKind.BestWeight, rows, r => r.WeightKg);
            AppendBest(entries, ExerciseRecordKind.MostReps, rows, r => r.Reps is { } reps ? (double?)reps : null);
            AppendBest(entries, ExerciseRecordKind.BestVolume, rows, r => ComputeVolume(r, logType, bodyweightKg, bodyweightPercent));
        }

        return new PersonalRecords(entries);
    }

    /// <summary>
    /// Volume of a single set: reps × weight. Both metrics must be logged.
    /// A set missing either contributes 0 (no tonnage can be attributed).
    /// Bodyweight-relative exercises include the bodyweight share of the
    /// user's bodyweight when known (100% when no share is set).
    /// </summary>
    public static double ComputeVolume(
        int? reps,
        double? weightKg,
        ExerciseLogType logType,
        double? bodyweightKg = null,
        double? bodyweightPercent = null)
    {
        if (reps is not { } r) return 0;
        if (logType == ExerciseLogType.BodyweightReps && bodyweightKg is > 0)
            return r * ((bodyweightKg.Value * (bodyweightPercent ?? 100) / 100.0) + (weightKg ?? 0));
        if (weightKg is not { } w) return 0;
        return r * w;
    }

    private static double ComputeVolume(ExerciseSetLogRow row, ExerciseLogType logType, double? bodyweightKg, double? bodyweightPercent) =>
        ComputeVolume(row.Reps, row.WeightKg, logType, row.BodyweightKg ?? bodyweightKg, bodyweightPercent);

    private static void AppendBest(
        List<PersonalRecordEntry> entries,
        ExerciseRecordKind kind,
        IEnumerable<ExerciseSetLogRow> rows,
        Func<ExerciseSetLogRow, double?> valueOf)
    {
        PersonalRecordEntry? best = null;
        foreach (ExerciseSetLogRow row in rows)
        {
            if (valueOf(row) is not { } value || value <= 0) continue;
            if (best == null || value > best.Value)
                best = new PersonalRecordEntry(kind, value, row.CompletedAtUtc, row.SessionId);
        }

        if (best != null)
            entries.Add(best);
    }

    /// <summary>
    /// Epley estimated 1RM formula (<c>weight * (1 + reps / 30)</c>), capped at
    /// 1-10 reps because accuracy degrades sharply above 10 reps. Returns
    /// <c>null</c> outside 1-10 reps or for non-positive weights.
    /// </summary>
    public static double? EstimateOneRepMaxEpley(double? weightKg, int? reps)
    {
        if (weightKg is not > 0 || reps is not > 0 or > 10)
            return null;

        return reps.Value == 1
            ? weightKg.Value
            : weightKg.Value * (1.0 + (reps.Value / 30.0));
    }

    /// <summary>
    /// Live-set PR check for the active workout loop. Enforces two research rules:
    /// session 1 is always a baseline (no prior rows means no PR), and volume PRs
    /// are excluded from the live loop so only actual lifted weight, rep, or
    /// duration records fire mid-workout.
    /// </summary>
    public static ExerciseRecordCandidate? FindLiveSetRecord(
        IEnumerable<ExerciseSetLogRow> priorRows,
        ExerciseSetLogRow newSet,
        ExerciseLogType logType)
    {
        ArgumentNullException.ThrowIfNull(priorRows);
        ArgumentNullException.ThrowIfNull(newSet);

        var priorList = priorRows as IReadOnlyCollection<ExerciseSetLogRow> ?? priorRows.ToList();
        if (priorList.Count == 0)
            return null; // Session 1 is always a baseline.

        PersonalRecords prior = Compute(priorList, logType);

        if (logType == ExerciseLogType.Duration)
        {
            return newSet.Reps is { } seconds && seconds > 0 && Beats(prior, ExerciseRecordKind.LongestDuration, seconds)
                ? new ExerciseRecordCandidate(ExerciseRecordKind.LongestDuration, seconds, seconds, null)
                : null;
        }

        if (newSet.WeightKg is { } weight && weight > 0 && Beats(prior, ExerciseRecordKind.BestWeight, weight))
        {
            return new ExerciseRecordCandidate(
                ExerciseRecordKind.BestWeight, weight, newSet.Reps ?? 0, weight);
        }

        if (newSet.Reps is { } reps && reps > 0 && Beats(prior, ExerciseRecordKind.MostReps, reps))
        {
            return new ExerciseRecordCandidate(
                ExerciseRecordKind.MostReps, reps, reps, null);
        }

        return null;
    }

    /// <summary>
    /// Session ids where at least one set beat an earlier session's lifted best,
    /// treating the chronologically first session as a baseline (never a PR).
    /// Excludes volume PRs so stars reflect actual weight, reps, or duration.
    /// </summary>
    public static IReadOnlySet<string> FindRecordSessionIdsExcludingBaseline(
        IEnumerable<ExerciseSetLogRow> rows,
        ExerciseLogType logType)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var bestByKind = new Dictionary<ExerciseRecordKind, double>();
        var sessions = new HashSet<string>(StringComparer.Ordinal);
        string? baselineSessionId = null;

        foreach (ExerciseSetLogRow row in rows)
        {
            baselineSessionId ??= row.SessionId;
            var isBaseline = string.Equals(row.SessionId, baselineSessionId, StringComparison.Ordinal);

            if (logType == ExerciseLogType.Duration)
            {
                if (row.Reps is { } seconds)
                    Consider(ExerciseRecordKind.LongestDuration, seconds, row.SessionId, isBaseline);
                continue;
            }

            if (row.WeightKg is { } weight)
                Consider(ExerciseRecordKind.BestWeight, weight, row.SessionId, isBaseline);

            if (row.Reps is { } reps)
                Consider(ExerciseRecordKind.MostReps, reps, row.SessionId, isBaseline);
        }

        return sessions;

        void Consider(ExerciseRecordKind kind, double value, string sessionId, bool isBaseline)
        {
            if (value <= 0) return;
            if (bestByKind.TryGetValue(kind, out var current) && value <= current) return;
            bestByKind[kind] = value;
            if (!isBaseline)
                sessions.Add(sessionId);
        }
    }
}
