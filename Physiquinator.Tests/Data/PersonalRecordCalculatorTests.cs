using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using Xunit;

namespace Physiquinator.Tests.Data;

public class PersonalRecordCalculatorTests
{
    private static ExerciseSetLogRow Row(
        string session,
        DateTime at,
        int? reps = null,
        double? weight = null,
        double? bodyweight = null) =>
        new(session, at, reps, weight, bodyweight);

    [Fact]
    public void Compute_WeightAndReps_FindsBestWeightRepsAndVolume()
    {
        var t1 = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 1, 8, 10, 0, 0, DateTimeKind.Utc);
        var t3 = new DateTime(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);
        ExerciseSetLogRow[] rows =
        [
            Row("s1", t1, reps: 10, weight: 60),   // volume 600
            Row("s2", t2, reps: 12, weight: 62.5), // volume 750
            Row("s3", t3, reps: 8, weight: 80),    // volume 640
        ];

        PersonalRecords records = PersonalRecordCalculator.Compute(rows, ExerciseLogType.WeightAndReps);

        Assert.Equal(3, records.Entries.Count);
        PersonalRecordEntry weight = Assert.Single(records.Entries, e => e.Kind == ExerciseRecordKind.BestWeight);
        Assert.Equal(80, weight.Value);
        Assert.Equal(t3, weight.CompletedAtUtc);
        Assert.Equal("s3", weight.SessionId);

        PersonalRecordEntry reps = Assert.Single(records.Entries, e => e.Kind == ExerciseRecordKind.MostReps);
        Assert.Equal(12, reps.Value);
        Assert.Equal(t2, reps.CompletedAtUtc);

        PersonalRecordEntry volume = Assert.Single(records.Entries, e => e.Kind == ExerciseRecordKind.BestVolume);
        Assert.Equal(750, volume.Value);
        Assert.Equal(t2, volume.CompletedAtUtc);
    }

    [Fact]
    public void Compute_TiesKeepFirstOccurrence()
    {
        var t1 = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 2, 8, 10, 0, 0, DateTimeKind.Utc);
        ExerciseSetLogRow[] rows =
        [
            Row("s1", t1, reps: 10, weight: 70),
            Row("s2", t2, reps: 10, weight: 70),
        ];

        PersonalRecords records = PersonalRecordCalculator.Compute(rows, ExerciseLogType.WeightAndReps);

        PersonalRecordEntry weight = Assert.Single(records.Entries, e => e.Kind == ExerciseRecordKind.BestWeight);
        Assert.Equal(t1, weight.CompletedAtUtc);
        Assert.Equal("s1", weight.SessionId);
    }

    [Fact]
    public void Compute_Duration_TracksLongestSetOnly()
    {
        var t1 = new DateTime(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 3, 8, 10, 0, 0, DateTimeKind.Utc);
        ExerciseSetLogRow[] rows =
        [
            Row("s1", t1, reps: 45),
            Row("s2", t2, reps: 90),
        ];

        PersonalRecords records = PersonalRecordCalculator.Compute(rows, ExerciseLogType.Duration);

        Assert.Single(records.Entries);
        PersonalRecordEntry longest = Assert.Single(records.Entries, e => e.Kind == ExerciseRecordKind.LongestDuration);
        Assert.Equal(90, longest.Value);
        Assert.Equal(t2, longest.CompletedAtUtc);
    }

    [Fact]
    public void Compute_BodyweightReps_UsesBodyweightForVolume()
    {
        var t1 = new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc);
        ExerciseSetLogRow[] rows =
        [
            Row("s1", t1, reps: 10, weight: 5), // volume 10 * (80 + 5) = 850
        ];

        PersonalRecords records = PersonalRecordCalculator.Compute(rows, ExerciseLogType.BodyweightReps, bodyweightKg: 80);

        PersonalRecordEntry volume = Assert.Single(records.Entries, e => e.Kind == ExerciseRecordKind.BestVolume);
        Assert.Equal(850, volume.Value);
        PersonalRecordEntry weight = Assert.Single(records.Entries, e => e.Kind == ExerciseRecordKind.BestWeight);
        Assert.Equal(5, weight.Value);
    }

    [Fact]
    public void Compute_EmptyRows_YieldsNoEntries()
    {
        PersonalRecords records = PersonalRecordCalculator.Compute([], ExerciseLogType.WeightAndReps);

        Assert.Empty(records.Entries);
    }

    [Fact]
    public void Compute_SkipsRowsWithoutTheRelevantMetric()
    {
        var t1 = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc);
        ExerciseSetLogRow[] rows =
        [
            Row("s1", t1, reps: 10, weight: null), // reps only
        ];

        PersonalRecords records = PersonalRecordCalculator.Compute(rows, ExerciseLogType.WeightAndReps);

        Assert.Null(records.Entries.FirstOrDefault(e => e.Kind == ExerciseRecordKind.BestWeight));
        PersonalRecordEntry reps = Assert.Single(records.Entries, e => e.Kind == ExerciseRecordKind.MostReps);
        Assert.Equal(10, reps.Value);
        // Volume needs both metrics. A reps-only set has no tonnage.
        Assert.DoesNotContain(records.Entries, e => e.Kind == ExerciseRecordKind.BestVolume);
    }

    [Fact]
    public void ComputeVolume_RequiresBothMetrics()
    {
        Assert.Equal(0, PersonalRecordCalculator.ComputeVolume(reps: 10, weightKg: null, ExerciseLogType.WeightAndReps));
        Assert.Equal(0, PersonalRecordCalculator.ComputeVolume(reps: null, weightKg: 40, ExerciseLogType.WeightAndReps));
        Assert.Equal(0, PersonalRecordCalculator.ComputeVolume(reps: null, weightKg: null, ExerciseLogType.WeightAndReps));
        Assert.Equal(300, PersonalRecordCalculator.ComputeVolume(reps: 10, weightKg: 30, ExerciseLogType.WeightAndReps));
    }

    [Fact]
    public void ComputeVolume_BodyweightReps_UsesBodyweightWhenKnown()
    {
        Assert.Equal(800, PersonalRecordCalculator.ComputeVolume(reps: 10, weightKg: null, ExerciseLogType.BodyweightReps, bodyweightKg: 80));
        Assert.Equal(850, PersonalRecordCalculator.ComputeVolume(reps: 10, weightKg: 5, ExerciseLogType.BodyweightReps, bodyweightKg: 80));
        // Without a known bodyweight there is no tonnage to compute.
        Assert.Equal(0, PersonalRecordCalculator.ComputeVolume(reps: 10, weightKg: null, ExerciseLogType.BodyweightReps));
    }

    [Fact]
    public void ComputeVolume_WeightedExercises_IgnoreBodyweight()
    {
        // The profile bodyweight must never be folded into a weighted exercise's volume.
        Assert.Equal(300, PersonalRecordCalculator.ComputeVolume(reps: 10, weightKg: 30, ExerciseLogType.WeightAndReps, bodyweightKg: 80));
        Assert.Equal(300, PersonalRecordCalculator.ComputeVolume(reps: 10, weightKg: 30, ExerciseLogType.WeightAndReps, bodyweightKg: 80, bodyweightPercent: 65));
    }

    [Fact]
    public void ComputeVolume_BodyweightReps_AppliesBodyweightShare()
    {
        // 10 reps × (80 kg × 65% + 0) = 520
        Assert.Equal(520, PersonalRecordCalculator.ComputeVolume(reps: 10, weightKg: null, ExerciseLogType.BodyweightReps, bodyweightKg: 80, bodyweightPercent: 65));
        // Offset still adds on top of the share: 10 × (80 × 65% + 5) = 570
        Assert.Equal(570, PersonalRecordCalculator.ComputeVolume(reps: 10, weightKg: 5, ExerciseLogType.BodyweightReps, bodyweightKg: 80, bodyweightPercent: 65));
    }

    [Fact]
    public void ComputeVolume_BodyweightReps_NullShareMeansFullBodyweight()
    {
        Assert.Equal(800, PersonalRecordCalculator.ComputeVolume(reps: 10, weightKg: null, ExerciseLogType.BodyweightReps, bodyweightKg: 80, bodyweightPercent: null));
        Assert.Equal(800, PersonalRecordCalculator.ComputeVolume(reps: 10, weightKg: null, ExerciseLogType.BodyweightReps, bodyweightKg: 80));
    }

    [Fact]
    public void Compute_BodyweightReps_UsesShareForVolume()
    {
        var t1 = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc);
        ExerciseSetLogRow[] rows =
        [
            Row("s1", t1, reps: 10, weight: null), // volume 10 × (80 × 65%) = 520
        ];

        PersonalRecords records = PersonalRecordCalculator.Compute(rows, ExerciseLogType.BodyweightReps, bodyweightKg: 80, bodyweightPercent: 65);

        PersonalRecordEntry volume = Assert.Single(records.Entries, e => e.Kind == ExerciseRecordKind.BestVolume);
        Assert.Equal(520, volume.Value);
    }

    [Fact]
    public void FindNewSessionRecord_BodyweightOnly_ReportsRepsNotFakeWeight()
    {
        var t1 = new DateTime(2026, 7, 1, 10, 0, 0, DateTimeKind.Utc);
        var prior = new[] { Row("s1", t1, reps: 10, weight: null) };
        var session = new[] { Row("s2", t1, reps: 12, weight: null) };

        ExerciseRecordCandidate? record = PersonalRecordCalculator.FindNewSessionRecord(
            prior, session, ExerciseLogType.BodyweightReps, bodyweightKg: 80, bodyweightPercent: 65);

        Assert.NotNull(record);
        Assert.Equal(ExerciseRecordKind.MostReps, record.Kind);
        Assert.Equal(12, record.Value);
        Assert.Equal(12, record.Reps);
        Assert.Null(record.WeightKg);
    }

    [Fact]
    public void FindNewSessionRecord_BodyweightOnly_NoRecordWhenRepsDoNotGrow()
    {
        var t1 = new DateTime(2026, 7, 1, 10, 0, 0, DateTimeKind.Utc);
        var prior = new[] { Row("s1", t1, reps: 12, weight: null) };
        var session = new[] { Row("s2", t1, reps: 12, weight: null) };

        ExerciseRecordCandidate? record = PersonalRecordCalculator.FindNewSessionRecord(
            prior, session, ExerciseLogType.BodyweightReps, bodyweightKg: 80);

        Assert.Null(record);
    }

    [Fact]
    public void FindNewSessionRecord_BodyweightWithAddedLoad_ReportsWeightRecord()
    {
        var t1 = new DateTime(2026, 7, 1, 10, 0, 0, DateTimeKind.Utc);
        var prior = new[] { Row("s1", t1, reps: 8, weight: null) };
        var session = new[] { Row("s2", t1, reps: 6, weight: 5) };

        ExerciseRecordCandidate? record = PersonalRecordCalculator.FindNewSessionRecord(
            prior, session, ExerciseLogType.BodyweightReps, bodyweightKg: 80, bodyweightPercent: 100);

        Assert.NotNull(record);
        Assert.Equal(ExerciseRecordKind.BestWeight, record.Kind);
        Assert.Equal(5, record.Value);
        Assert.Equal(6, record.Reps);
        Assert.Equal(5, record.WeightKg);
    }

    [Fact]
    public void FindNewSessionRecord_Weighted_UsesTheVolumeSetWhenWeightAndRepsDoNotGrow()
    {
        var t1 = new DateTime(2026, 8, 1, 10, 0, 0, DateTimeKind.Utc);
        var prior = new[]
        {
            Row("s1", t1, reps: 5, weight: 120),  // best weight 120
            Row("s1", t1, reps: 20, weight: 75),  // best reps 20, best volume 1500
        };
        var session = new[]
        {
            Row("s2", t1, reps: 15, weight: 110), // volume 1650: only the volume record grows
        };

        ExerciseRecordCandidate? record = PersonalRecordCalculator.FindNewSessionRecord(
            prior, session, ExerciseLogType.WeightAndReps);

        Assert.NotNull(record);
        Assert.Equal(ExerciseRecordKind.BestVolume, record.Kind);
        Assert.Equal(1650, record.Value);
        Assert.Equal(15, record.Reps);
        Assert.Equal(110, record.WeightKg);
    }

    [Fact]
    public void FindNewSessionRecord_Weighted_WeightRecordKeepsItsOwnSetReps()
    {
        var t1 = new DateTime(2026, 8, 1, 10, 0, 0, DateTimeKind.Utc);
        var prior = new[] { Row("s1", t1, reps: 10, weight: 100) };
        var session = new[]
        {
            Row("s2", t1, reps: 15, weight: 95),  // rep record
            Row("s2", t1, reps: 3, weight: 105),   // weight record
        };

        ExerciseRecordCandidate? record = PersonalRecordCalculator.FindNewSessionRecord(
            prior, session, ExerciseLogType.WeightAndReps);

        Assert.NotNull(record);
        Assert.Equal(ExerciseRecordKind.BestWeight, record.Kind);
        Assert.Equal(105, record.Value);
        Assert.Equal(3, record.Reps);
    }

    [Fact]
    public void FindNewSessionRecord_Duration_UsesTheLongestSet()
    {
        var t1 = new DateTime(2026, 9, 1, 10, 0, 0, DateTimeKind.Utc);
        var prior = new[] { Row("s1", t1, reps: 60) };
        var session = new[]
        {
            Row("s2", t1, reps: 45),
            Row("s2", t1, reps: 90),
        };

        ExerciseRecordCandidate? record = PersonalRecordCalculator.FindNewSessionRecord(
            prior, session, ExerciseLogType.Duration);

        Assert.NotNull(record);
        Assert.Equal(ExerciseRecordKind.LongestDuration, record.Kind);
        Assert.Equal(90, record.Value);
        Assert.Equal(90, record.Reps);
    }

    [Fact]
    public void FindNewSessionRecord_Duration_EqualTimeIsNotANewRecord()
    {
        var t1 = new DateTime(2026, 9, 1, 10, 0, 0, DateTimeKind.Utc);
        var prior = new[] { Row("s1", t1, reps: 90) };
        var session = new[] { Row("s2", t1, reps: 90) };

        ExerciseRecordCandidate? record = PersonalRecordCalculator.FindNewSessionRecord(
            prior, session, ExerciseLogType.Duration);

        Assert.Null(record);
    }

    [Fact]
    public void FindNewSessionRecord_ZeroLoadNeverBecomesAWeightRecord()
    {
        var t1 = new DateTime(2026, 10, 1, 10, 0, 0, DateTimeKind.Utc);
        var session = new[] { Row("s1", t1, reps: 10, weight: 0) };

        ExerciseRecordCandidate? record = PersonalRecordCalculator.FindNewSessionRecord(
            [], session, ExerciseLogType.WeightAndReps);

        Assert.NotNull(record);
        Assert.Equal(ExerciseRecordKind.MostReps, record.Kind);
        Assert.Equal(10, record.Value);
    }

    [Fact]
    public void FindRecordSessionIds_Weighted_MarksTheSetThatGrewARecord()
    {
        var t = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);
        ExerciseSetLogRow[] rows =
        [
            Row("s1", t, reps: 5, weight: 100),
            Row("s2", t, reps: 5, weight: 100),
            Row("s3", t, reps: 3, weight: 105),
        ];

        IReadOnlySet<string> sessions = PersonalRecordCalculator.FindRecordSessionIds(
            rows, ExerciseLogType.WeightAndReps);

        Assert.Equal(new[] { "s1", "s3" }, sessions.OrderBy(s => s, StringComparer.Ordinal));
    }

    [Fact]
    public void FindRecordSessionIds_Duration_MarksTheLongestSetSessions()
    {
        var t = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);
        ExerciseSetLogRow[] rows =
        [
            Row("s1", t, reps: 60),
            Row("s2", t, reps: 45),
            Row("s3", t, reps: 90),
            Row("s4", t, reps: 90),
        ];

        IReadOnlySet<string> sessions = PersonalRecordCalculator.FindRecordSessionIds(
            rows, ExerciseLogType.Duration);

        Assert.Equal(new[] { "s1", "s3" }, sessions.OrderBy(s => s, StringComparer.Ordinal));
    }

    [Fact]
    public void FindRecordSessionIds_Bodyweight_UsesRepsAndVolumeButNotWeight()
    {
        var t = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);
        ExerciseSetLogRow[] rows =
        [
            Row("s1", t, reps: 10, weight: null),
            Row("s2", t, reps: 10, weight: null),
            Row("s3", t, reps: 10, weight: 5),
        ];

        IReadOnlySet<string> sessions = PersonalRecordCalculator.FindRecordSessionIds(
            rows, ExerciseLogType.BodyweightReps, bodyweightKg: 80, bodyweightPercent: 65);

        // s1 sets reps and volume. s2 ties both. s3 adds load, which is a weight record.
        Assert.Equal(new[] { "s1", "s3" }, sessions.OrderBy(s => s, StringComparer.Ordinal));
    }

    [Fact]
    public void FindRecordSessionIds_Bodyweight_UsesEachSessionsOwnBodyweight()
    {
        var t1 = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 11, 8, 10, 0, 0, DateTimeKind.Utc);
        ExerciseSetLogRow[] rows =
        [
            Row("s1", t1, reps: 10, bodyweight: 80),
            Row("s2", t2, reps: 10, bodyweight: 90),
        ];

        // Today's profile bodyweight is deliberately the same as the older row.
        // The newer session still sets a volume record from its own bodyweight.
        IReadOnlySet<string> sessions = PersonalRecordCalculator.FindRecordSessionIds(
            rows, ExerciseLogType.BodyweightReps, bodyweightKg: 80);

        Assert.Equal(new[] { "s1", "s2" }, sessions.OrderBy(s => s, StringComparer.Ordinal));
    }
}
