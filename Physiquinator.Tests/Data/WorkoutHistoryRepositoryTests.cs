using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using System.Globalization;
using Xunit;

namespace Physiquinator.Tests.Data;

public class WorkoutHistoryRepositoryTests : IAsyncLifetime
{
    private AppDatabase _db = null!;
    private WorkoutHistoryRepository _sut = null!;

    static WorkoutHistoryRepositoryTests() => SQLitePCL.Batteries_V2.Init();

    public async Task InitializeAsync()
    {
        _db = new AppDatabase(":memory:");
        await _db.EnsureInitializedAsync();
        _sut = new WorkoutHistoryRepository(_db, TimeProvider.System);
    }

    public async Task DisposeAsync() => await _db.Database.CloseAsync();

    [Fact]
    public async Task GetRecentSessionsAsync_ReturnsEmpty_WhenNoSessions()
    {
        IReadOnlyList<WorkoutSessionLogEntity> result = await _sut.GetRecentSessionsAsync();

        Assert.Empty(result);
    }

    [Fact]
    public async Task Begin_Log_End_GetRecent_GetSets_RoundTrip()
    {
        var planId = Guid.NewGuid();
        const string snapshot = """{"name":"P"}""";

        var sessionId = await _sut.BeginSessionAsync(planId, "Leg day", snapshot);
        Assert.False(string.IsNullOrWhiteSpace(sessionId));

        await _sut.LogSetAsync(sessionId, 0, "Squat", 0, reps: 8, weightKg: 100);
        await _sut.LogSetAsync(sessionId, 0, "Squat", 1, reps: 8, weightKg: 100);
        await _sut.EndSessionAsync(sessionId);

        IReadOnlyList<WorkoutSessionLogEntity> sessions = await _sut.GetRecentSessionsAsync();
        Assert.Single(sessions);
        Assert.Equal("Leg day", sessions[0].PlanName);
        Assert.Equal(planId.ToString(), sessions[0].WorkoutPlanId);
        Assert.Equal(snapshot, sessions[0].PlanSnapshotJson);
        Assert.NotNull(sessions[0].EndedAtUtc);

        IReadOnlyList<WorkoutSetLogEntity> sets = await _sut.GetSetsForSessionAsync(sessionId);
        Assert.Equal(2, sets.Count);
        Assert.Equal([0, 1], sets.Select(s => s.SetIndex));
        Assert.Equal(8, sets[0].Reps);
        Assert.Equal(100, sets[0].WeightKg);
    }

    [Fact]
    public async Task GetSetsForSessionAsync_OrdersByCompletedTime_Chronological()
    {
        var sessionId = await _sut.BeginSessionAsync(Guid.NewGuid(), "Test", null);
        await _sut.LogSetAsync(sessionId, 1, "B", 0);
        await _sut.LogSetAsync(sessionId, 0, "A", 0);

        IReadOnlyList<WorkoutSetLogEntity> sets = await _sut.GetSetsForSessionAsync(sessionId);

        Assert.Equal(["B", "A"], sets.Select(s => s.ExerciseName));
    }

    [Fact]
    public async Task TryDeleteLastSetLogAsync_RemovesLatestOnly()
    {
        var sessionId = await _sut.BeginSessionAsync(Guid.NewGuid(), "Test", null);
        await _sut.LogSetAsync(sessionId, 0, "A", 0);
        await _sut.LogSetAsync(sessionId, 0, "A", 1);

        Assert.True(await _sut.TryDeleteLastSetLogAsync(sessionId));
        IReadOnlyList<WorkoutSetLogEntity> sets = await _sut.GetSetsForSessionAsync(sessionId);
        Assert.Single(sets);
        Assert.Equal(0, sets[0].SetIndex);

        Assert.False(await _sut.TryDeleteLastSetLogAsync("nonexistent"));
    }

    [Fact]
    public async Task DeleteSessionAsync_RemovesSessionAndSets()
    {
        var sessionId = await _sut.BeginSessionAsync(Guid.NewGuid(), "X", null);
        await _sut.LogSetAsync(sessionId, 0, "A", 0);

        await _sut.DeleteSessionAsync(sessionId);

        Assert.Null(await _sut.GetSessionAsync(sessionId));
        Assert.Empty(await _sut.GetSetsForSessionAsync(sessionId));
    }

    [Fact]
    public async Task RemapSetLogExerciseIndexesAsync_swaps_exercise_indices_across_permutation()
    {
        var sessionId = await _sut.BeginSessionAsync(Guid.NewGuid(), "X", null);
        await _sut.LogSetAsync(sessionId, 0, "Squat", 0);
        await _sut.LogSetAsync(sessionId, 1, "Bench", 0);

        // Swap old 0 <-> 1 (a permutation, not a one-way rename).
        await _sut.RemapSetLogExerciseIndexesAsync(sessionId, new Dictionary<int, int> { [0] = 1, [1] = 0 });

        IReadOnlyList<WorkoutSetLogEntity> sets = await _sut.GetSetsForSessionAsync(sessionId);
        Assert.Equal(2, sets.Count);
        Assert.Contains(sets, s => s.ExerciseIndex == 1 && s.ExerciseName == "Squat");
        Assert.Contains(sets, s => s.ExerciseIndex == 0 && s.ExerciseName == "Bench");
    }

    [Fact]
    public async Task RemapSetLogExerciseIndexesAsync_is_noop_for_empty_mapping_or_unknown_session()
    {
        var sessionId = await _sut.BeginSessionAsync(Guid.NewGuid(), "X", null);
        await _sut.LogSetAsync(sessionId, 0, "A", 0);

        await _sut.RemapSetLogExerciseIndexesAsync(sessionId, new Dictionary<int, int>());
        Assert.Equal(0, (await _sut.GetSetsForSessionAsync(sessionId))[0].ExerciseIndex);

        await _sut.RemapSetLogExerciseIndexesAsync("nonexistent", new Dictionary<int, int> { [0] = 1 });
        Assert.Equal(0, (await _sut.GetSetsForSessionAsync(sessionId))[0].ExerciseIndex);
    }

    [Fact]
    public async Task GetExerciseSetLogRowsAsync_ReturnsChronologicalRows_ScopedByPlanAndName()
    {
        var p1 = Guid.NewGuid();
        var p2 = Guid.NewGuid();
        var s1 = await _sut.BeginSessionAsync(p1, "A", null);
        await _sut.LogSetAsync(s1, 0, "Bench", 0, reps: 8, weightKg: 50);
        var s2 = await _sut.BeginSessionAsync(p1, "B", null);
        await _sut.LogSetAsync(s2, 0, "Bench", 0, reps: 6, weightKg: 55);
        await _sut.LogSetAsync(s2, 0, "Squat", 0, reps: 5, weightKg: 100);
        var s3 = await _sut.BeginSessionAsync(p2, "Other", null);
        await _sut.LogSetAsync(s3, 0, "Bench", 0, reps: 1, weightKg: 200);

        IReadOnlyList<ExerciseSetLogRow> rows = await _sut.GetExerciseSetLogRowsAsync(p1, "Bench");

        Assert.Equal(2, rows.Count);
        Assert.Equal(s1, rows[0].SessionId);
        Assert.Equal(8, rows[0].Reps);
        Assert.Equal(50, rows[0].WeightKg);
        Assert.Equal(s2, rows[1].SessionId);
        Assert.Equal(6, rows[1].Reps);
        Assert.Equal(55, rows[1].WeightKg);
    }

    [Fact]
    public async Task GetExerciseSetLogRowsAsync_ReturnsEmpty_WhenNoMatches() => Assert.Empty(await _sut.GetExerciseSetLogRowsAsync(Guid.NewGuid(), "Anything"));

    [Fact]
    public async Task GetExerciseSetLogRowsAsync_AttachesSessionBodyweight()
    {
        var planId = Guid.NewGuid();
        TimeZoneInfo tz = TimeZoneInfo.Local;
        var day = new DateOnly(2024, 4, 1);
        DateTime startedAtUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue).AddHours(9), DateTimeKind.Unspecified),
            tz);
        var sessionId = await InsertSessionAtUtcAsync(planId, "Bodyweight", startedAtUtc);
        await _sut.LogSetAsync(sessionId, 0, "Pull-Up", 0, reps: 8, weightKg: null);
        await _sut.UpsertBodyweightLogAsync(day.AddDays(-1), 80);
        await _sut.UpsertBodyweightLogAsync(day.AddDays(3), 95);

        IReadOnlyList<ExerciseSetLogRow> rows = await _sut.GetExerciseSetLogRowsAsync(planId, "Pull-Up");

        Assert.Equal(80, Assert.Single(rows).BodyweightKg);
    }

    [Fact]
    public async Task GetLatestSetMetricsForExerciseAsync_UsesMostRecentAcrossSessionsForSamePlan()
    {
        var planId = Guid.NewGuid();
        var s1 = await _sut.BeginSessionAsync(planId, "Day1", null);
        await _sut.LogSetAsync(s1, 0, "Squat", 0, reps: 10, weightKg: 60);
        await _sut.EndSessionAsync(s1);

        LastSetMetrics? m = await _sut.GetLatestSetMetricsForExerciseAsync(planId, "Squat");
        Assert.NotNull(m);
        Assert.Equal(10, m.Reps);
        Assert.Equal(60, m.WeightKg);

        var s2 = await _sut.BeginSessionAsync(planId, "Day2", null);
        await _sut.LogSetAsync(s2, 0, "Squat", 0, reps: 12, weightKg: 62.5);
        m = await _sut.GetLatestSetMetricsForExerciseAsync(planId, "Squat");
        Assert.Equal(12, m!.Reps);
        Assert.Equal(62.5, m.WeightKg);
    }

    [Fact]
    public async Task GetLatestSetMetricsForExerciseAsync_ReturnsNull_WhenNoMatchingLogs() => Assert.Null(await _sut.GetLatestSetMetricsForExerciseAsync(Guid.NewGuid(), "Anything"));

    [Fact]
    public async Task GetLatestSetMetricsForExerciseAsync_ScopesByPlanId()
    {
        var p1 = Guid.NewGuid();
        var p2 = Guid.NewGuid();
        var s1 = await _sut.BeginSessionAsync(p1, "A", null);
        await _sut.LogSetAsync(s1, 0, "Lift", 0, reps: 5, weightKg: 40);

        Assert.Null(await _sut.GetLatestSetMetricsForExerciseAsync(p2, "Lift"));
        Assert.NotNull(await _sut.GetLatestSetMetricsForExerciseAsync(p1, "Lift"));
    }

    [Fact]
    public async Task GetLatestSetMetricsByExerciseAsync_ReturnsLatestPerExercise()
    {
        var planId = Guid.NewGuid();
        var s1 = await _sut.BeginSessionAsync(planId, "Day1", null);
        await _sut.LogSetAsync(s1, 0, "Squat", 0, reps: 10, weightKg: 60);
        await _sut.LogSetAsync(s1, 1, "Bench", 0, reps: 8, weightKg: 50);
        await _sut.EndSessionAsync(s1);

        var s2 = await _sut.BeginSessionAsync(planId, "Day2", null);
        await _sut.LogSetAsync(s2, 0, "Squat", 0, reps: 12, weightKg: 62.5);

        IReadOnlyDictionary<string, LastSetMetrics> map = await _sut.GetLatestSetMetricsByExerciseAsync(planId);

        Assert.Equal(2, map.Count);
        Assert.Equal(12, map["Squat"].Reps);
        Assert.Equal(62.5, map["Squat"].WeightKg);
        Assert.Equal(8, map["Bench"].Reps);
        Assert.Equal(50, map["Bench"].WeightKg);
    }

    [Fact]
    public async Task GetLatestSetMetricsByExerciseAsync_ScopesByPlanId()
    {
        var p1 = Guid.NewGuid();
        var p2 = Guid.NewGuid();
        var s1 = await _sut.BeginSessionAsync(p1, "A", null);
        await _sut.LogSetAsync(s1, 0, "Lift", 0, reps: 5, weightKg: 40);
        var s2 = await _sut.BeginSessionAsync(p2, "B", null);
        await _sut.LogSetAsync(s2, 0, "Lift", 0, reps: 1, weightKg: 1);

        IReadOnlyDictionary<string, LastSetMetrics> map = await _sut.GetLatestSetMetricsByExerciseAsync(p1);

        Assert.Single(map);
        Assert.Equal(5, map["Lift"].Reps);
        Assert.Equal(40, map["Lift"].WeightKg);
    }

    [Fact]
    public async Task GetLatestSetMetricsByExerciseAsync_ReturnsEmpty_WhenNoLogs()
    {
        IReadOnlyDictionary<string, LastSetMetrics> map = await _sut.GetLatestSetMetricsByExerciseAsync(Guid.NewGuid());

        Assert.Empty(map);
    }

    [Fact]
    public async Task GetLastSessionSetMetricsByExerciseAsync_ReturnsPerSetMetricsFromLatestSession()
    {
        var planId = Guid.NewGuid();
        var s1 = await _sut.BeginSessionAsync(planId, "Day1", null);
        await _sut.LogSetAsync(s1, 0, "Squat", 0, reps: 10, weightKg: 60);
        await _sut.LogSetAsync(s1, 0, "Squat", 1, reps: 8, weightKg: 65);
        await _sut.LogSetAsync(s1, 1, "Bench", 0, reps: 8, weightKg: 50);
        await _sut.EndSessionAsync(s1);

        var s2 = await _sut.BeginSessionAsync(planId, "Day2", null);
        await _sut.LogSetAsync(s2, 0, "Squat", 0, reps: 12, weightKg: 62.5);
        await _sut.LogSetAsync(s2, 0, "Squat", 1, reps: 10, weightKg: 65);
        await _sut.LogSetAsync(s2, 1, "Bench", 0, reps: 9, weightKg: 52.5);

        IReadOnlyDictionary<string, IReadOnlyDictionary<int, LastSetMetrics>> map =
            await _sut.GetLastSessionSetMetricsByExerciseAsync(planId);

        Assert.Equal(2, map.Count);
        Assert.Equal(12, map["Squat"][0].Reps);
        Assert.Equal(62.5, map["Squat"][0].WeightKg);
        Assert.Equal(10, map["Squat"][1].Reps);
        Assert.Equal(65, map["Squat"][1].WeightKg);
        Assert.Equal(9, map["Bench"][0].Reps);
        Assert.Equal(52.5, map["Bench"][0].WeightKg);
    }

    [Fact]
    public async Task GetLastSessionSetMetricsByExerciseAsync_ScopesByPlanId()
    {
        var p1 = Guid.NewGuid();
        var p2 = Guid.NewGuid();
        var s1 = await _sut.BeginSessionAsync(p1, "A", null);
        await _sut.LogSetAsync(s1, 0, "Lift", 0, reps: 5, weightKg: 40);
        await _sut.LogSetAsync(s1, 0, "Lift", 1, reps: 5, weightKg: 45);
        var s2 = await _sut.BeginSessionAsync(p2, "B", null);
        await _sut.LogSetAsync(s2, 0, "Lift", 0, reps: 1, weightKg: 1);

        IReadOnlyDictionary<string, IReadOnlyDictionary<int, LastSetMetrics>> map =
            await _sut.GetLastSessionSetMetricsByExerciseAsync(p1);

        Assert.Single(map);
        Assert.Equal(5, map["Lift"][0].Reps);
        Assert.Equal(40, map["Lift"][0].WeightKg);
        Assert.Equal(45, map["Lift"][1].WeightKg);
    }

    [Fact]
    public async Task GetLastSessionSetMetricsByExerciseAsync_ExcludesCurrentSession()
    {
        var planId = Guid.NewGuid();
        var s1 = await _sut.BeginSessionAsync(planId, "Day1", null);
        await _sut.LogSetAsync(s1, 0, "Squat", 0, reps: 10, weightKg: 60);
        await _sut.LogSetAsync(s1, 0, "Squat", 1, reps: 8, weightKg: 65);
        await _sut.EndSessionAsync(s1);

        var s2 = await _sut.BeginSessionAsync(planId, "Day2", null);
        await _sut.LogSetAsync(s2, 0, "Squat", 0, reps: 12, weightKg: 70);

        IReadOnlyDictionary<string, IReadOnlyDictionary<int, LastSetMetrics>> map =
            await _sut.GetLastSessionSetMetricsByExerciseAsync(planId, s2);

        Assert.Single(map);
        Assert.Equal(2, map["Squat"].Count);
        Assert.Equal(10, map["Squat"][0].Reps);
        Assert.Equal(60, map["Squat"][0].WeightKg);
        Assert.Equal(8, map["Squat"][1].Reps);
        Assert.Equal(65, map["Squat"][1].WeightKg);
    }

    [Fact]
    public async Task GetLastSessionSetMetricsByExerciseAsync_ReturnsEmpty_WhenNoEarlierLogs()
    {
        var planId = Guid.NewGuid();
        var sessionId = await _sut.BeginSessionAsync(planId, "Day1", null);
        await _sut.LogSetAsync(sessionId, 0, "Squat", 0, reps: 10, weightKg: 60);

        IReadOnlyDictionary<string, IReadOnlyDictionary<int, LastSetMetrics>> map =
            await _sut.GetLastSessionSetMetricsByExerciseAsync(planId, sessionId);

        Assert.Empty(map);
        Assert.Empty(await _sut.GetLastSessionSetMetricsByExerciseAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task GetLastCompletedSessionSetMetricsByExerciseAsync_IgnoresUnendedAndPartialSessions()
    {
        var plan = new WorkoutPlan
        {
            Id = Guid.NewGuid(),
            Name = "Push",
            Exercises =
            [
                new ExercisePlan { Name = "Bench", SetCount = 2, Order = 0, DefaultReps = 8, DefaultWeightKg = 60 },
                new ExercisePlan { Name = "Press", SetCount = 2, Order = 1, DefaultReps = 10, DefaultWeightKg = 40 }
            ]
        };
        var snapshot = System.Text.Json.JsonSerializer.Serialize(plan);

        // Ended but incomplete. The session never logs Press set 1.
        var partialId = await _sut.BeginSessionAsync(plan.Id, plan.Name, snapshot);
        await _sut.LogSetAsync(partialId, 0, "Bench", 0, reps: 8, weightKg: 70);
        await _sut.LogSetAsync(partialId, 0, "Bench", 1, reps: 8, weightKg: 70);
        await _sut.LogSetAsync(partialId, 1, "Press", 0, reps: 10, weightKg: 45);
        await _sut.EndSessionAsync(partialId);

        // Unended session even if all sets were logged
        var openId = await _sut.BeginSessionAsync(plan.Id, plan.Name, snapshot);
        await _sut.LogSetAsync(openId, 0, "Bench", 0, reps: 9, weightKg: 72.5);
        await _sut.LogSetAsync(openId, 0, "Bench", 1, reps: 9, weightKg: 72.5);
        await _sut.LogSetAsync(openId, 1, "Press", 0, reps: 10, weightKg: 47.5);
        await _sut.LogSetAsync(openId, 1, "Press", 1, reps: 10, weightKg: 47.5);

        IReadOnlyDictionary<string, IReadOnlyDictionary<int, LastSetMetrics>> map =
            await _sut.GetLastCompletedSessionSetMetricsByExerciseAsync(plan);

        Assert.Empty(map);
    }

    [Fact]
    public async Task GetLastCompletedSessionSetMetricsByExerciseAsync_FallsBackToOlderFullyCompletedSession()
    {
        var plan = new WorkoutPlan
        {
            Id = Guid.NewGuid(),
            Name = "Push",
            Exercises =
            [
                new ExercisePlan { Name = "Bench", SetCount = 2, Order = 0, DefaultReps = 8, DefaultWeightKg = 60 }
            ]
        };
        var snapshot = System.Text.Json.JsonSerializer.Serialize(plan);

        var completedId = await _sut.BeginSessionAsync(plan.Id, plan.Name, snapshot);
        await _sut.LogSetAsync(completedId, 0, "Bench", 0, reps: 8, weightKg: 70);
        await _sut.LogSetAsync(completedId, 0, "Bench", 1, reps: 6, weightKg: 75);
        await _sut.EndSessionAsync(completedId);

        var partialNewerId = await _sut.BeginSessionAsync(plan.Id, plan.Name, snapshot);
        await _sut.LogSetAsync(partialNewerId, 0, "Bench", 0, reps: 12, weightKg: 50);
        await _sut.EndSessionAsync(partialNewerId);

        var currentId = await _sut.BeginSessionAsync(plan.Id, plan.Name, snapshot);

        IReadOnlyDictionary<string, IReadOnlyDictionary<int, LastSetMetrics>> map =
            await _sut.GetLastCompletedSessionSetMetricsByExerciseAsync(plan, currentId);

        Assert.Single(map);
        Assert.Equal(70, map["Bench"][0].WeightKg);
        Assert.Equal(8, map["Bench"][0].Reps);
        Assert.Equal(75, map["Bench"][1].WeightKg);
        Assert.Equal(6, map["Bench"][1].Reps);
    }

    [Fact]
    public async Task GetLastCompletedSessionSetMetricsByExerciseAsync_UsesSnapshotWhenCurrentPlanAddedSets()
    {
        var plan = new WorkoutPlan
        {
            Id = Guid.NewGuid(),
            Name = "Push",
            Exercises =
            [
                new ExercisePlan { Name = "Bench", SetCount = 2, Order = 0, DefaultReps = 8, DefaultWeightKg = 60 }
            ]
        };
        var snapshot = System.Text.Json.JsonSerializer.Serialize(plan);

        var completedId = await _sut.BeginSessionAsync(plan.Id, plan.Name, snapshot);
        await _sut.LogSetAsync(completedId, 0, "Bench", 0, reps: 8, weightKg: 70);
        await _sut.LogSetAsync(completedId, 0, "Bench", 1, reps: 8, weightKg: 72.5);
        await _sut.EndSessionAsync(completedId);

        // User later adds a 3rd set to the plan
        plan.Exercises[0].SetCount = 3;

        IReadOnlyDictionary<string, IReadOnlyDictionary<int, LastSetMetrics>> map =
            await _sut.GetLastCompletedSessionSetMetricsByExerciseAsync(plan);

        Assert.Single(map);
        Assert.Equal(2, map["Bench"].Count);
        Assert.Equal(72.5, map["Bench"][1].WeightKg);
    }

    [Fact]
    public void TryParsePlanSnapshot_ReturnsNull_ForInvalidJson() => Assert.Null(WorkoutHistoryRepository.TryParsePlanSnapshot("{not json"));

    [Fact]
    public void TryParsePlanSnapshot_RoundTripsPlan()
    {
        var plan = new WorkoutPlan
        {
            Name = "Push",
            Exercises = [new ExercisePlan { Name = "Bench", SetCount = 3, Order = 0, RestIntervalSeconds = 90, DefaultReps = 10 }]
        };
        var json = System.Text.Json.JsonSerializer.Serialize(plan);
        WorkoutPlan? parsed = WorkoutHistoryRepository.TryParsePlanSnapshot(json);
        Assert.NotNull(parsed);
        Assert.Equal("Push", parsed.Name);
        Assert.Single(parsed.Exercises);
        Assert.Equal(10, parsed.Exercises[0].DefaultReps);
    }

    [Fact]
    public async Task CreateBackupSnapshotAsync_IncludesSessionsWithoutSets()
    {
        var sessionId = await _sut.BeginSessionAsync(Guid.NewGuid(), "Empty", null);

        WorkoutHistoryBackup backup = await _sut.CreateBackupSnapshotAsync();

        Assert.Single(backup.Sessions);
        Assert.Equal(sessionId, backup.Sessions[0].Session.Id);
        Assert.Empty(backup.Sessions[0].Sets);
    }

    [Fact]
    public async Task CreateBackupSnapshotAsync_OrdersSessionsNewestFirst_SetsChronological()
    {
        var planId = Guid.NewGuid();
        var baseTime = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
        var olderId = await InsertSessionAtUtcAsync(planId, "Old", baseTime);
        await _sut.LogSetAsync(olderId, 0, "A", 0);
        var newerId = await InsertSessionAtUtcAsync(planId, "New", baseTime.AddHours(1));

        WorkoutHistoryBackup backup = await _sut.CreateBackupSnapshotAsync();

        Assert.Equal(2, backup.Sessions.Count);
        Assert.Equal(newerId, backup.Sessions[0].Session.Id);
        Assert.Equal(olderId, backup.Sessions[1].Session.Id);
        Assert.Empty(backup.Sessions[0].Sets);
        Assert.Single(backup.Sessions[1].Sets);
    }

    [Fact]
    public async Task GetSessionCountAsync_TracksSessions()
    {
        Assert.Equal(0, await _sut.GetSessionCountAsync());

        await _sut.BeginSessionAsync(Guid.NewGuid(), "A", null);
        Assert.Equal(1, await _sut.GetSessionCountAsync());
    }

    [Fact]
    public async Task CreateBackupSnapshotAsync_ThenImportBackupAsync_RoundTrips()
    {
        var planId = Guid.NewGuid();
        const string snapshot = """{"name":"Snap"}""";
        var sessionId = await _sut.BeginSessionAsync(planId, "Leg day", snapshot);
        await _sut.LogSetAsync(sessionId, 0, "Squat", 0, reps: 5, weightKg: 40);
        await _sut.EndSessionAsync(sessionId);

        WorkoutHistoryBackup backup = await _sut.CreateBackupSnapshotAsync();
        Assert.Single(backup.Sessions);
        Assert.Single(backup.Sessions[0].Sets);
        Assert.Equal(snapshot, backup.Sessions[0].Session.PlanSnapshotJson);

        await _sut.DeleteSessionAsync(sessionId);
        Assert.Equal(0, await _sut.GetSessionCountAsync());

        await _sut.ImportBackupAsync(backup);

        Assert.Equal(1, await _sut.GetSessionCountAsync());
        IReadOnlyList<WorkoutSessionLogEntity> sessions = await _sut.GetRecentSessionsAsync();
        Assert.Single(sessions);
        Assert.Equal(sessionId, sessions[0].Id);
        Assert.Equal("Leg day", sessions[0].PlanName);

        IReadOnlyList<WorkoutSetLogEntity> sets = await _sut.GetSetsForSessionAsync(sessionId);
        Assert.Single(sets);
        Assert.Equal(5, sets[0].Reps);
        Assert.Equal(40, sets[0].WeightKg);
    }

    [Fact]
    public async Task UpsertBodyweightLogAsync_InsertsThenReplacesForSameDay()
    {
        var day = new DateOnly(2026, 8, 6);

        await _sut.UpsertBodyweightLogAsync(day, 82.5);
        await _sut.UpsertBodyweightLogAsync(day, 81.8);

        IReadOnlyList<BodyweightLogEntity> rows = await _sut.GetBodyweightLogsAsync();
        Assert.Single(rows);
        Assert.Equal(81.8, rows[0].BodyweightKg);
        Assert.Equal("2026-08-06", rows[0].Date);
    }

    [Fact]
    public async Task UpsertBodyweightLogAsync_RejectsNonPositiveValues()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _sut.UpsertBodyweightLogAsync(new DateOnly(2026, 8, 6), 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _sut.UpsertBodyweightLogAsync(new DateOnly(2026, 8, 6), -5));
    }

    [Fact]
    public async Task GetBodyweightLogsAsync_OrdersNewestFirst_AndRespectsLimit()
    {
        await _sut.UpsertBodyweightLogAsync(new DateOnly(2026, 8, 4), 84);
        await _sut.UpsertBodyweightLogAsync(new DateOnly(2026, 8, 6), 83);
        await _sut.UpsertBodyweightLogAsync(new DateOnly(2026, 8, 5), 83.5);

        IReadOnlyList<BodyweightLogEntity> rows = await _sut.GetBodyweightLogsAsync(2);

        Assert.Equal(2, rows.Count);
        Assert.Equal(["2026-08-06", "2026-08-05"], rows.Select(r => r.Date));
    }

    [Fact]
    public async Task GetAllBodyweightLogsAsync_ReturnsBeyondThePagedCap()
    {
        var rows = new List<BodyweightLogEntity>(1001);
        for (var i = 0; i < 1001; i++)
        {
            rows.Add(new BodyweightLogEntity
            {
                Date = new DateOnly(2020, 1, 1).AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                BodyweightKg = 80,
                UpdatedAtUtc = DateTime.UtcNow
            });
        }

        await _db.Database.InsertAllAsync(rows);

        Assert.Equal(1001, (await _sut.GetAllBodyweightLogsAsync()).Count);
        Assert.Equal(1000, (await _sut.GetBodyweightLogsAsync(5000)).Count);
    }

    [Fact]
    public async Task GetAdjacentSessionsAsync_ReturnsNeighboursForOlderSessions()
    {
        var planId = Guid.NewGuid();
        var baseTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var olderId = await InsertSessionAtUtcAsync(planId, "Older", baseTime);
        var currentId = await InsertSessionAtUtcAsync(planId, "Current", baseTime.AddDays(1));
        var newerId = await InsertSessionAtUtcAsync(planId, "Newer", baseTime.AddDays(2));

        WorkoutSessionLogEntity? current = await _sut.GetSessionAsync(currentId);
        (WorkoutSessionLogEntity? older, WorkoutSessionLogEntity? newer) =
            await _sut.GetAdjacentSessionsAsync(current!);

        Assert.Equal(olderId, older?.Id);
        Assert.Equal(newerId, newer?.Id);
    }

    [Fact]
    public async Task SearchSessionsAsync_MatchesPlanAndExerciseName_NewestFirst()
    {
        var planId = Guid.NewGuid();
        var baseTime = new DateTime(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc);
        var pushId = await InsertSessionAtUtcAsync(planId, "Push Day", baseTime);
        var pullId = await InsertSessionAtUtcAsync(planId, "Pull Day", baseTime.AddHours(1));
        var legId = await InsertSessionAtUtcAsync(planId, "Leg Day", baseTime.AddHours(2));
        await InsertSetRowAsync(pullId, "Bench Press", baseTime.AddHours(1));

        IReadOnlyList<WorkoutSessionLogEntity> planMatches = await _sut.SearchSessionsAsync("push");
        Assert.Equal([pushId], planMatches.Select(s => s.Id));

        IReadOnlyList<WorkoutSessionLogEntity> exerciseMatches = await _sut.SearchSessionsAsync("bench");
        Assert.Equal([pullId], exerciseMatches.Select(s => s.Id));

        IReadOnlyList<WorkoutSessionLogEntity> firstPage = await _sut.SearchSessionsAsync("day", limit: 1);
        Assert.Equal([legId], firstPage.Select(s => s.Id));
    }

    [Fact]
    public async Task DeleteBodyweightLogAsync_RemovesOnlyThatDay()
    {
        await _sut.UpsertBodyweightLogAsync(new DateOnly(2026, 8, 5), 83.5);
        await _sut.UpsertBodyweightLogAsync(new DateOnly(2026, 8, 6), 83);

        Assert.True(await _sut.DeleteBodyweightLogAsync(new DateOnly(2026, 8, 5)));
        Assert.False(await _sut.DeleteBodyweightLogAsync(new DateOnly(2026, 8, 5)));

        IReadOnlyList<BodyweightLogEntity> rows = await _sut.GetBodyweightLogsAsync();
        Assert.Single(rows);
        Assert.Equal("2026-08-06", rows[0].Date);
    }

    [Fact]
    public async Task CreateBackupSnapshotAsync_IncludesBodyweightEntries_AndImportRestoresThem()
    {
        await _sut.UpsertBodyweightLogAsync(new DateOnly(2026, 8, 5), 83.5);
        await _sut.UpsertBodyweightLogAsync(new DateOnly(2026, 8, 6), 83);

        WorkoutHistoryBackup backup = await _sut.CreateBackupSnapshotAsync();
        Assert.Equal(2, backup.BodyweightEntries.Count);

        await _sut.DeleteBodyweightLogAsync(new DateOnly(2026, 8, 5));
        await _sut.DeleteBodyweightLogAsync(new DateOnly(2026, 8, 6));
        Assert.Empty(await _sut.GetBodyweightLogsAsync());

        await _sut.ImportBackupAsync(backup);

        IReadOnlyList<BodyweightLogEntity> rows = await _sut.GetBodyweightLogsAsync();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.Date == "2026-08-05" && Math.Abs(r.BodyweightKg - 83.5) < 0.001);
        Assert.Contains(rows, r => r.Date == "2026-08-06" && Math.Abs(r.BodyweightKg - 83) < 0.001);
    }

    [Fact]
    public async Task GetSessionCountsByLocalDayAsync_GroupsSameUtcInstantIntoOneDay()
    {
        var started = new DateTime(2024, 4, 10, 15, 30, 0, DateTimeKind.Utc);
        await InsertRawSessionAsync(started);
        await InsertRawSessionAsync(started);

        var localDay = DateOnly.FromDateTime(started.ToLocalTime().Date);
        IReadOnlyDictionary<DateOnly, int> map = await _sut.GetSessionCountsByLocalDayAsync(
            new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Single(map);
        Assert.Equal(2, map[localDay]);
    }

    [Fact]
    public async Task GetSessionCountsByLocalDayAsync_RespectsUtcRange()
    {
        var inside = new DateTime(2024, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        var outside = new DateTime(2023, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        await InsertRawSessionAsync(inside);
        await InsertRawSessionAsync(outside);

        IReadOnlyDictionary<DateOnly, int> map = await _sut.GetSessionCountsByLocalDayAsync(
            new DateTime(2024, 4, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        var insideDay = DateOnly.FromDateTime(inside.ToLocalTime().Date);
        Assert.Single(map);
        Assert.Equal(1, map[insideDay]);
    }

    [Fact]
    public async Task GetSessionsForLocalDayAsync_ReturnsSessionsStartingThatLocalDay()
    {
        var localDay = new DateOnly(2024, 8, 20);
        TimeZoneInfo tz = TimeZoneInfo.Local;
        var startLocal = DateTime.SpecifyKind(localDay.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        DateTime startedUtc = TimeZoneInfo.ConvertTimeToUtc(startLocal.AddHours(14), tz);

        await InsertRawSessionAsync(startedUtc);
        await InsertRawSessionAsync(startedUtc.AddMinutes(30));

        IReadOnlyList<WorkoutSessionLogEntity> list = await _sut.GetSessionsForLocalDayAsync(localDay);
        Assert.Equal(2, list.Count);
        Assert.All(list, s => Assert.Equal(localDay, DateOnly.FromDateTime(s.StartedAtUtc.ToLocalTime().Date)));
    }

    [Fact]
    public async Task GetSessionsForLocalDayAsync_ExcludesAdjacentLocalDays()
    {
        var localDay = new DateOnly(2024, 3, 10);
        TimeZoneInfo tz = TimeZoneInfo.Local;
        DateTime prevUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(localDay.AddDays(-1).ToDateTime(new TimeOnly(12, 0)), DateTimeKind.Unspecified),
            tz);
        DateTime nextUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(localDay.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified),
            tz);

        await InsertRawSessionAsync(prevUtc);
        await InsertRawSessionAsync(nextUtc);

        IReadOnlyList<WorkoutSessionLogEntity> list = await _sut.GetSessionsForLocalDayAsync(localDay);
        Assert.Empty(list);
    }

    [Fact]
    public async Task GetExerciseSessionProgressAsync_GroupsSetsPerSession_NewestFirst()
    {
        var planId = Guid.NewGuid();
        TimeZoneInfo tz = TimeZoneInfo.Local;
        var day1 = new DateOnly(2024, 2, 1);
        var day2 = new DateOnly(2024, 2, 5);
        DateTime t1 = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day1.ToDateTime(TimeOnly.MinValue).AddHours(9), DateTimeKind.Unspecified), tz);
        DateTime t2 = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day2.ToDateTime(TimeOnly.MinValue).AddHours(9), DateTimeKind.Unspecified), tz);

        var s1 = await InsertSessionAtUtcAsync(planId, "Old", t1);
        await _sut.LogSetAsync(s1, 0, "Bench", 0, reps: 8, weightKg: 50);
        await _sut.LogSetAsync(s1, 0, "Bench", 1, reps: 6, weightKg: 55);

        var s2 = await InsertSessionAtUtcAsync(planId, "New", t2);
        await _sut.LogSetAsync(s2, 0, "Bench", 0, reps: 5, weightKg: 60);

        IReadOnlyList<ExerciseSessionProgressEntry> rows = await _sut.GetExerciseSessionProgressAsync(planId, "Bench", maxSessions: 10);
        Assert.Equal(2, rows.Count);
        Assert.Equal(s2, rows[0].SessionId);
        Assert.Equal(60, rows[0].BestWeightKg);
        Assert.Equal(5, rows[0].TotalReps);
        Assert.Equal(1, rows[0].SetCount);
        Assert.Equal(300, rows[0].TotalVolumeKg);

        Assert.Equal(s1, rows[1].SessionId);
        Assert.Equal(55, rows[1].BestWeightKg);
        Assert.Equal(14, rows[1].TotalReps);
        Assert.Equal(2, rows[1].SetCount);
        Assert.Equal(730, rows[1].TotalVolumeKg);
    }

    [Fact]
    public async Task GetExerciseSessionProgressAsync_PartialSetMetrics_CountZeroVolume()
    {
        var planId = Guid.NewGuid();
        TimeZoneInfo tz = TimeZoneInfo.Local;
        var day1 = new DateOnly(2024, 3, 1);
        var day2 = new DateOnly(2024, 3, 2);
        var day3 = new DateOnly(2024, 3, 3);
        DateTime t1 = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day1.ToDateTime(TimeOnly.MinValue).AddHours(9), DateTimeKind.Unspecified), tz);
        DateTime t2 = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day2.ToDateTime(TimeOnly.MinValue).AddHours(9), DateTimeKind.Unspecified), tz);
        DateTime t3 = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day3.ToDateTime(TimeOnly.MinValue).AddHours(9), DateTimeKind.Unspecified), tz);

        var sRepsOnly = await InsertSessionAtUtcAsync(planId, "Reps", t1);
        await _sut.LogSetAsync(sRepsOnly, 0, "Pull-Up", 0, reps: 10, weightKg: null);

        var sWeightOnly = await InsertSessionAtUtcAsync(planId, "Weight", t2);
        await _sut.LogSetAsync(sWeightOnly, 0, "Pull-Up", 0, reps: null, weightKg: 40);

        var sMixed = await InsertSessionAtUtcAsync(planId, "Mixed", t3);
        await _sut.LogSetAsync(sMixed, 0, "Pull-Up", 0, reps: 8, weightKg: 50);
        await _sut.LogSetAsync(sMixed, 0, "Pull-Up", 1, reps: 5, weightKg: null);

        IReadOnlyList<ExerciseSessionProgressEntry> rows = await _sut.GetExerciseSessionProgressAsync(planId, "Pull-Up", maxSessions: 10);
        Assert.Equal(3, rows.Count);
        Assert.Equal(sMixed, rows[0].SessionId);
        Assert.Equal(400, rows[0].TotalVolumeKg);
        Assert.Equal(sWeightOnly, rows[1].SessionId);
        Assert.Equal(0, rows[1].TotalVolumeKg);
        Assert.Equal(sRepsOnly, rows[2].SessionId);
        Assert.Equal(0, rows[2].TotalVolumeKg);
    }

    [Fact]
    public async Task GetExerciseSessionProgressAsync_ScopesByPlanAndName()
    {
        var p1 = Guid.NewGuid();
        var p2 = Guid.NewGuid();
        var s1 = await _sut.BeginSessionAsync(p1, "A", null);
        await _sut.LogSetAsync(s1, 0, "X", 0, reps: 1, weightKg: 10);
        var s2 = await _sut.BeginSessionAsync(p2, "B", null);
        await _sut.LogSetAsync(s2, 0, "X", 0, reps: 1, weightKg: 20);

        IReadOnlyList<ExerciseSessionProgressEntry> rows = await _sut.GetExerciseSessionProgressAsync(p1, "X", 10);
        Assert.Single(rows);
        Assert.Equal(10, rows[0].BestWeightKg);
        Assert.Equal(10, rows[0].TotalVolumeKg);
    }

    [Fact]
    public async Task GetExerciseSessionProgressAsync_WithBodyweight_ComputesAdjustedVolume()
    {
        var planId = Guid.NewGuid();
        TimeZoneInfo tz = TimeZoneInfo.Local;
        var day1 = new DateOnly(2024, 4, 1);
        DateTime t1 = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day1.ToDateTime(TimeOnly.MinValue).AddHours(9), DateTimeKind.Unspecified), tz);

        var s1 = await InsertSessionAtUtcAsync(planId, "Bodyweight", t1);
        // Set 1: 10 reps, null weight (offset 0)
        await _sut.LogSetAsync(s1, 0, "Pull-Up", 0, reps: 10, weightKg: null);
        // Set 2: 8 reps, +5 kg offset
        await _sut.LogSetAsync(s1, 0, "Pull-Up", 1, reps: 8, weightKg: 5);
        // Set 3: 6 reps, -10 kg offset
        await _sut.LogSetAsync(s1, 0, "Pull-Up", 2, reps: 6, weightKg: -10);

        // Bodyweight is set to 80 kg
        IReadOnlyList<ExerciseSessionProgressEntry> rows = await _sut.GetExerciseSessionProgressAsync(planId, "Pull-Up", maxSessions: 10, bodyweightKg: 80, logType: ExerciseLogType.BodyweightReps);
        Assert.Single(rows);
        // Best weight should still be the max offset (5 kg)
        Assert.Equal(5, rows[0].BestWeightKg);
        Assert.Equal(24, rows[0].TotalReps);
        Assert.Equal(3, rows[0].SetCount);
        // Total Volume = 10 * (80 + 0) + 8 * (80 + 5) + 6 * (80 - 10)
        //              = 800 + 680 + 420 = 1900
        Assert.Equal(1900, rows[0].TotalVolumeKg);
    }

    [Fact]
    public async Task GetExerciseSessionProgressAsync_WithBodyweight_DoesNotAffectWeightedExercises()
    {
        var planId = Guid.NewGuid();
        TimeZoneInfo tz = TimeZoneInfo.Local;
        var day1 = new DateOnly(2024, 5, 1);
        DateTime t1 = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day1.ToDateTime(TimeOnly.MinValue).AddHours(9), DateTimeKind.Unspecified), tz);

        var s1 = await InsertSessionAtUtcAsync(planId, "Weighted", t1);
        await _sut.LogSetAsync(s1, 0, "Bench", 0, reps: 8, weightKg: 100);

        // A profile bodyweight must never be folded into a weighted exercise's volume.
        IReadOnlyList<ExerciseSessionProgressEntry> rows = await _sut.GetExerciseSessionProgressAsync(planId, "Bench", maxSessions: 10, bodyweightKg: 80, logType: ExerciseLogType.WeightAndReps);
        Assert.Single(rows);
        Assert.Equal(800, rows[0].TotalVolumeKg);
    }

    [Fact]
    public async Task GetExerciseSessionProgressAsync_WithBodyweightShare_ScalesVolume()
    {
        var planId = Guid.NewGuid();
        TimeZoneInfo tz = TimeZoneInfo.Local;
        var day1 = new DateOnly(2024, 4, 15);
        DateTime t1 = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day1.ToDateTime(TimeOnly.MinValue).AddHours(9), DateTimeKind.Unspecified), tz);

        var s1 = await InsertSessionAtUtcAsync(planId, "Bodyweight", t1);
        // 10 reps, no offset: 10 × (80 × 65%) = 520
        await _sut.LogSetAsync(s1, 0, "Push-Up", 0, reps: 10, weightKg: null);
        // 10 reps, +5 kg offset: 10 × (80 × 65% + 5) = 570
        await _sut.LogSetAsync(s1, 0, "Push-Up", 1, reps: 10, weightKg: 5);

        IReadOnlyList<ExerciseSessionProgressEntry> rows = await _sut.GetExerciseSessionProgressAsync(
            planId, "Push-Up", maxSessions: 10, bodyweightKg: 80, logType: ExerciseLogType.BodyweightReps, bodyweightPercent: 65);

        Assert.Single(rows);
        Assert.Equal(520 + 570, rows[0].TotalVolumeKg);
    }

    [Fact]
    public async Task GetExerciseSessionProgressAsync_WithBodyweightShare_NullDefaultsToFullBodyweight()
    {
        var planId = Guid.NewGuid();
        TimeZoneInfo tz = TimeZoneInfo.Local;
        var day1 = new DateOnly(2024, 4, 20);
        DateTime t1 = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day1.ToDateTime(TimeOnly.MinValue).AddHours(9), DateTimeKind.Unspecified), tz);

        var s1 = await InsertSessionAtUtcAsync(planId, "Bodyweight", t1);
        await _sut.LogSetAsync(s1, 0, "Pull-Up", 0, reps: 10, weightKg: null);

        IReadOnlyList<ExerciseSessionProgressEntry> rows = await _sut.GetExerciseSessionProgressAsync(
            planId, "Pull-Up", maxSessions: 10, bodyweightKg: 80, logType: ExerciseLogType.BodyweightReps, bodyweightPercent: null);

        Assert.Single(rows);
        Assert.Equal(800, rows[0].TotalVolumeKg);
    }

    [Fact]
    public async Task GetExerciseSessionProgressAsync_UsesBodyweightLoggedOnEachSessionDay()
    {
        var planId = Guid.NewGuid();
        TimeZoneInfo tz = TimeZoneInfo.Local;
        DateTime t1 = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(new DateOnly(2024, 5, 1).ToDateTime(TimeOnly.MinValue).AddHours(9), DateTimeKind.Unspecified), tz);
        DateTime t2 = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(new DateOnly(2024, 5, 10).ToDateTime(TimeOnly.MinValue).AddHours(9), DateTimeKind.Unspecified), tz);

        var older = await InsertSessionAtUtcAsync(planId, "Older", t1);
        await _sut.LogSetAsync(older, 0, "Pull-Up", 0, reps: 10, weightKg: null);
        var newer = await InsertSessionAtUtcAsync(planId, "Newer", t2);
        await _sut.LogSetAsync(newer, 0, "Pull-Up", 0, reps: 10, weightKg: null);

        await _sut.UpsertBodyweightLogAsync(new DateOnly(2024, 5, 1), 80);
        await _sut.UpsertBodyweightLogAsync(new DateOnly(2024, 5, 10), 90);

        IReadOnlyList<ExerciseSessionProgressEntry> rows = await _sut.GetExerciseSessionProgressAsync(
            planId, "Pull-Up", maxSessions: 10, bodyweightKg: 100, logType: ExerciseLogType.BodyweightReps);

        Assert.Equal(2, rows.Count);
        Assert.Equal(900, rows[0].TotalVolumeKg);
        Assert.Equal(800, rows[1].TotalVolumeKg);
    }

    [Fact]
    public async Task GetExercisesSessionProgressAsync_ReturnsNewestSessionPerExercise_ScopedByPlan()
    {
        var planId = Guid.NewGuid();
        var otherPlanId = Guid.NewGuid();
        TimeZoneInfo tz = TimeZoneInfo.Local;
        DateTime t1 = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(new DateOnly(2024, 6, 1).ToDateTime(TimeOnly.MinValue).AddHours(9), DateTimeKind.Unspecified), tz);
        DateTime t2 = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(new DateOnly(2024, 6, 3).ToDateTime(TimeOnly.MinValue).AddHours(9), DateTimeKind.Unspecified), tz);

        var s1 = await InsertSessionAtUtcAsync(planId, "Day1", t1);
        await _sut.LogSetAsync(s1, 0, "Bench", 0, reps: 8, weightKg: 50);
        await _sut.LogSetAsync(s1, 0, "Squat", 0, reps: 5, weightKg: 100);

        var s2 = await InsertSessionAtUtcAsync(planId, "Day2", t2);
        await _sut.LogSetAsync(s2, 0, "Bench", 0, reps: 6, weightKg: 60);

        var otherSession = await InsertSessionAtUtcAsync(otherPlanId, "Other", t2.AddHours(1));
        await _sut.LogSetAsync(otherSession, 0, "Bench", 0, reps: 1, weightKg: 200);

        IReadOnlyList<ExerciseProgressRow> rows = await _sut.GetExercisesSessionProgressAsync(planId);

        Assert.Equal(3, rows.Count);
        Assert.DoesNotContain(rows, r => r.SessionId == otherSession);

        ExerciseProgressRow[] benchRows = [.. rows.Where(r => r.ExerciseName == "Bench")];
        Assert.Equal(2, benchRows.Length);
        Assert.Equal(s2, benchRows[0].SessionId);
        Assert.Equal(60, benchRows[0].BestWeightKg);
        Assert.Equal(6, benchRows[0].TotalReps);
        Assert.Equal(360, benchRows[0].TotalVolumeKg);
        Assert.Equal(s1, benchRows[1].SessionId);

        ExerciseProgressRow squat = Assert.Single(rows, r => r.ExerciseName == "Squat");
        Assert.Equal(100, squat.BestWeightKg);
        Assert.Equal(500, squat.TotalVolumeKg);
    }

    [Fact]
    public async Task GetExercisesSessionProgressAsync_LimitsSessionsPerExercise()
    {
        var planId = Guid.NewGuid();
        var baseTime = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 5; i++)
        {
            var sessionId = await InsertSessionAtUtcAsync(planId, $"Day{i}", baseTime.AddDays(i));
            await _sut.LogSetAsync(sessionId, 0, "Bench", 0, reps: 5, weightKg: 60);
        }

        IReadOnlyList<ExerciseProgressRow> rows = await _sut.GetExercisesSessionProgressAsync(planId, maxSessionsPerExercise: 3);

        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.Equal("Bench", r.ExerciseName));
        Assert.True(rows[0].StartedAtUtc > rows[^1].StartedAtUtc);
    }

    [Fact]
    public async Task GetExerciseSessionProgressAcrossPlansAsync_CombinesSessionsFromAllPlans()
    {
        var p1 = Guid.NewGuid();
        var p2 = Guid.NewGuid();
        var s1 = await _sut.BeginSessionAsync(p1, "A", null);
        await _sut.LogSetAsync(s1, 0, "Bench", 0, reps: 8, weightKg: 50);
        var s2 = await _sut.BeginSessionAsync(p2, "B", null);
        await _sut.LogSetAsync(s2, 0, "Bench", 0, reps: 6, weightKg: 60);
        var s3 = await _sut.BeginSessionAsync(p2, "B2", null);
        await _sut.LogSetAsync(s3, 0, "Squat", 0, reps: 5, weightKg: 100);

        IReadOnlyList<ExerciseSessionProgressEntry> rows = await _sut.GetExerciseSessionProgressAcrossPlansAsync("Bench");

        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.SessionId == s1 && Math.Abs(r.BestWeightKg.GetValueOrDefault() - 50) < 0.001);
        Assert.Contains(rows, r => r.SessionId == s2 && Math.Abs(r.BestWeightKg.GetValueOrDefault() - 60) < 0.001);
    }

    [Fact]
    public async Task GetExerciseSessionProgressAcrossPlansAsync_ReturnsEmpty_ForUnknownExercise() => Assert.Empty(await _sut.GetExerciseSessionProgressAcrossPlansAsync("Does Not Exist"));

    [Fact]
    public async Task ImportBackupAsync_Idempotent_WhenReImportingSameBackup()
    {
        var sessionId = await _sut.BeginSessionAsync(Guid.NewGuid(), "X", null);
        await _sut.LogSetAsync(sessionId, 0, "Move", 0, reps: 3, weightKg: null);
        WorkoutHistoryBackup backup = await _sut.CreateBackupSnapshotAsync();

        await _sut.ImportBackupAsync(backup);
        await _sut.ImportBackupAsync(backup);

        Assert.Equal(1, await _sut.GetSessionCountAsync());
        IReadOnlyList<WorkoutSetLogEntity> sets = await _sut.GetSetsForSessionAsync(sessionId);
        Assert.Single(sets);
        Assert.Equal(3, sets[0].Reps);
    }

    [Fact]
    public async Task GetInProgressSessionForPlanAsync_ReturnsOpenSession_IgnoresEnded()
    {
        var planId = Guid.NewGuid();
        var openId = await _sut.BeginSessionAsync(planId, "Open", null);
        var endedId = await _sut.BeginSessionAsync(planId, "Ended", null);
        await _sut.EndSessionAsync(endedId);

        WorkoutSessionLogEntity? result = await _sut.GetInProgressSessionForPlanAsync(planId);

        Assert.NotNull(result);
        Assert.Equal(openId, result.Id);
    }

    [Fact]
    public async Task GetAnyInProgressSessionAsync_ReturnsNewestOpen()
    {
        var olderPlan = Guid.NewGuid();
        var newerPlan = Guid.NewGuid();
        var baseTime = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        await InsertSessionAtUtcAsync(olderPlan, "Older", baseTime);
        var newerId = await InsertSessionAtUtcAsync(newerPlan, "Newer", baseTime.AddHours(1));

        WorkoutSessionLogEntity? result = await _sut.GetAnyInProgressSessionAsync();

        Assert.NotNull(result);
        Assert.Equal(newerId, result.Id);
        Assert.Equal("Newer", result.PlanName);
    }

    private Task InsertRawSessionAsync(DateTime startedAtUtc)
    {
        return _db.Database.InsertAsync(new WorkoutSessionLogEntity
        {
            Id = Guid.NewGuid().ToString(),
            WorkoutPlanId = Guid.NewGuid().ToString(),
            PlanName = "Test",
            StartedAtUtc = startedAtUtc
        });
    }

    [Fact]
    public async Task GetRecentSessionsAsync_PaginatesWithOffset()
    {
        var baseTime = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 5; i++)
        {
            await InsertRawSessionAsync(baseTime.AddHours(i));
        }

        IReadOnlyList<WorkoutSessionLogEntity> first = await _sut.GetRecentSessionsAsync(limit: 2);
        Assert.Equal(2, first.Count);

        IReadOnlyList<WorkoutSessionLogEntity> second = await _sut.GetRecentSessionsAsync(limit: 2, offset: 2);
        Assert.Equal(2, second.Count);

        IReadOnlyList<WorkoutSessionLogEntity> all = await _sut.GetRecentSessionsAsync(limit: 10);
        Assert.Equal(all.Take(4).Select(s => s.Id), first.Select(s => s.Id).Concat(second.Select(s => s.Id)));

        IReadOnlyList<WorkoutSessionLogEntity> beyond = await _sut.GetRecentSessionsAsync(limit: 2, offset: 4);
        Assert.Single(beyond);

        Assert.Empty(await _sut.GetRecentSessionsAsync(limit: 2, offset: 10));
    }

    [Fact]
    public async Task UpdateSetLogAsync_UpdatesRepsAndWeight()
    {
        var sessionId = await _sut.BeginSessionAsync(Guid.NewGuid(), "Test", null);
        await _sut.LogSetAsync(sessionId, 0, "Squat", 2, reps: 8, weightKg: 100);

        Assert.True(await _sut.UpdateSetLogAsync(sessionId, 0, 2, reps: 10, weightKg: 102.5));

        WorkoutSetLogEntity updated = Assert.Single(await _sut.GetSetsForSessionAsync(sessionId));
        Assert.Equal(10, updated.Reps);
        Assert.Equal(102.5, updated.WeightKg);
    }

    [Fact]
    public async Task UpdateSetLogAsync_ReturnsFalse_WhenSetMissing()
    {
        var sessionId = await _sut.BeginSessionAsync(Guid.NewGuid(), "Test", null);

        Assert.False(await _sut.UpdateSetLogAsync(sessionId, 0, 0, reps: 5, weightKg: 50));
    }

    [Fact]
    public async Task GetExerciseNamesAsync_ReturnsDistinctNames_MostRecentFirst()
    {
        var sessionId = await _sut.BeginSessionAsync(Guid.NewGuid(), "Day", null);
        var baseTime = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        await InsertSetRowAsync(sessionId, "Squat", baseTime);
        await InsertSetRowAsync(sessionId, "Bench", baseTime.AddMinutes(1));
        await InsertSetRowAsync(sessionId, "Squat", baseTime.AddMinutes(2));

        IReadOnlyList<string> names = await _sut.GetExerciseNamesAsync();

        Assert.Equal(["Squat", "Bench"], names);
    }

    [Fact]
    public async Task GetExerciseNamesAsync_ReturnsEmpty_WhenNoLogs() => Assert.Empty(await _sut.GetExerciseNamesAsync());

    [Fact]
    public async Task SearchSessionsForLocalDaysAsync_MatchesPlanAndExerciseOnSelectedDaysOnly()
    {
        var planId = Guid.NewGuid();
        var day = new DateOnly(2026, 4, 6);
        DateTime inDay = ToUtc(day.ToDateTime(new TimeOnly(9, 0)));
        DateTime otherDay = ToUtc(day.AddDays(2).ToDateTime(new TimeOnly(9, 0)));

        var planMatch = await InsertSessionAtUtcAsync(planId, "Push Day", inDay, inDay.AddHours(1));
        var exerciseMatch = await InsertSessionAtUtcAsync(planId, "Something", inDay.AddHours(2), inDay.AddHours(3));
        await _sut.LogSetAsync(exerciseMatch, 0, "Bench Press", 0, reps: 5);
        var outsideDay = await InsertSessionAtUtcAsync(planId, "Push Day", otherDay, otherDay.AddHours(1));

        IReadOnlyList<WorkoutSessionLogEntity> byPlan =
            await _sut.SearchSessionsForLocalDaysAsync("push", [day]);
        IReadOnlyList<WorkoutSessionLogEntity> byExercise =
            await _sut.SearchSessionsForLocalDaysAsync("bench", [day]);

        Assert.Equal(planMatch, Assert.Single(byPlan).Id);
        Assert.Equal(exerciseMatch, Assert.Single(byExercise).Id);
        Assert.Empty(await _sut.SearchSessionsForLocalDaysAsync("push", [day.AddDays(1)]));
        Assert.Empty(await _sut.SearchSessionsForLocalDaysAsync(" ", [day]));
        Assert.DoesNotContain(outsideDay, byPlan.Select(s => s.Id));
    }

    [Fact]
    public async Task GetLastSessionDateByPlanAsync_ReturnsNewestStartPerPlan()
    {
        var planId = Guid.NewGuid();
        var otherPlanId = Guid.NewGuid();
        var baseTime = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
        await InsertSessionAtUtcAsync(planId, "Old", baseTime, baseTime.AddHours(1));
        await InsertSessionAtUtcAsync(planId, "New", baseTime.AddDays(2), baseTime.AddDays(2).AddHours(1));
        await InsertSessionAtUtcAsync(otherPlanId, "Other", baseTime.AddDays(1), baseTime.AddDays(1).AddHours(1));

        IReadOnlyDictionary<string, DateTime> map = await _sut.GetLastSessionDateByPlanAsync();

        Assert.Equal(2, map.Count);
        Assert.Equal(baseTime.AddDays(2), map[planId.ToString()]);
        Assert.Equal(baseTime.AddDays(1), map[otherPlanId.ToString()]);
    }

    [Fact]
    public async Task GetLastSessionDateByPlanAsync_IgnoresInProgressSessions()
    {
        var planId = Guid.NewGuid();
        var baseTime = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
        await InsertSessionAtUtcAsync(planId, "Done", baseTime, baseTime.AddHours(1));
        await InsertSessionAtUtcAsync(planId, "Open", baseTime.AddDays(1));

        IReadOnlyDictionary<string, DateTime> map = await _sut.GetLastSessionDateByPlanAsync();

        Assert.Equal(baseTime, Assert.Single(map).Value);
    }

    [Fact]
    public async Task GetMostRecentlyCompletedSessionAsync_SkipsInProgress()
    {
        var planId = Guid.NewGuid();
        var baseTime = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
        await InsertSessionAtUtcAsync(planId, "Done", baseTime, baseTime.AddHours(1));
        await InsertSessionAtUtcAsync(planId, "Open", baseTime.AddDays(1));

        WorkoutSessionLogEntity? last = await _sut.GetMostRecentlyCompletedSessionAsync();

        Assert.NotNull(last);
        Assert.Equal("Done", last.PlanName);
    }

    [Fact]
    public async Task GetSessionsForLocalDaysAsync_CoalescesConsecutiveDays()
    {
        var planId = Guid.NewGuid();
        var day = new DateOnly(2026, 4, 6); // Monday
        var startLocal = day.ToDateTime(new TimeOnly(9, 0));
        DateTime dayOneUtc = ToUtc(startLocal);
        DateTime dayTwoUtc = ToUtc(startLocal.AddDays(1));
        DateTime skippedUtc = ToUtc(startLocal.AddDays(3));

        var dayOne = await InsertSessionAtUtcAsync(planId, "Mon", dayOneUtc, dayOneUtc.AddHours(1));
        var dayTwo = await InsertSessionAtUtcAsync(planId, "Tue", dayTwoUtc, dayTwoUtc.AddHours(1));
        await InsertSessionAtUtcAsync(planId, "Thu", skippedUtc, skippedUtc.AddHours(1));

        IReadOnlyList<WorkoutSessionLogEntity> rows =
            await _sut.GetSessionsForLocalDaysAsync([day, day.AddDays(1)]);

        Assert.Equal(2, rows.Count);
        Assert.Equal(dayTwo, rows[0].Id);
        Assert.Equal(dayOne, rows[1].Id);
        Assert.Empty(await _sut.GetSessionsForLocalDaysAsync([]));
    }

    [Fact]
    public async Task GetSessionsWithSetsAsync_ReturnsSessionsAndTheirSets()
    {
        var planId = Guid.NewGuid();
        var first = await _sut.BeginSessionAsync(planId, "A", null);
        await _sut.LogSetAsync(first, 0, "Squat", 0, reps: 5, weightKg: 50);
        await _sut.LogSetAsync(first, 0, "Squat", 1, reps: 5, weightKg: 55);
        var second = await _sut.BeginSessionAsync(planId, "B", null);
        await _sut.LogSetAsync(second, 0, "Bench", 0, reps: 8, weightKg: 40);

        IReadOnlyList<(WorkoutSessionLogEntity Session, List<WorkoutSetLogEntity> Sets)> snapshot =
            await _sut.GetSessionsWithSetsAsync([first, second, "missing"]);

        Assert.Equal(2, snapshot.Count);
        var firstEntry = Assert.Single(snapshot, s => s.Session.Id == first);
        Assert.Equal(2, firstEntry.Sets.Count);
        Assert.Equal(50, firstEntry.Sets[0].WeightKg);
        var secondEntry = Assert.Single(snapshot, s => s.Session.Id == second);
        Assert.Single(secondEntry.Sets);
        Assert.Empty(await _sut.GetSessionsWithSetsAsync([]));
    }

    [Fact]
    public async Task GetBodyweightKgForLocalDateAsync_UsesNewestEntryOnOrBeforeDay()
    {
        await _sut.UpsertBodyweightLogAsync(new DateOnly(2026, 4, 1), 80);
        await _sut.UpsertBodyweightLogAsync(new DateOnly(2026, 4, 10), 82);
        await _sut.UpsertBodyweightLogAsync(new DateOnly(2026, 4, 20), 84);

        Assert.Null(await _sut.GetBodyweightKgForLocalDateAsync(new DateOnly(2026, 3, 20)));
        Assert.Equal(80, await _sut.GetBodyweightKgForLocalDateAsync(new DateOnly(2026, 4, 5)));
        Assert.Equal(82, await _sut.GetBodyweightKgForLocalDateAsync(new DateOnly(2026, 4, 15)));
        Assert.Equal(84, await _sut.GetBodyweightKgForLocalDateAsync(new DateOnly(2026, 5, 1)));
    }

    private static DateTime ToUtc(DateTime localUnspecified) =>
        TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(localUnspecified, DateTimeKind.Unspecified),
            TimeZoneInfo.Local);

    private async Task<string> InsertSessionAtUtcAsync(
        Guid planId,
        string planName,
        DateTime startedAtUtc,
        DateTime? endedAtUtc = null)
    {
        var id = Guid.NewGuid().ToString();
        await _db.Database.InsertAsync(new WorkoutSessionLogEntity
        {
            Id = id,
            WorkoutPlanId = planId.ToString(),
            PlanName = planName,
            StartedAtUtc = startedAtUtc,
            EndedAtUtc = endedAtUtc
        });
        return id;
    }

    private Task InsertSetRowAsync(string sessionId, string exerciseName, DateTime completedAtUtc) =>
        _db.Database.InsertAsync(new WorkoutSetLogEntity
        {
            Id = Guid.NewGuid().ToString(),
            SessionId = sessionId,
            ExerciseIndex = 0,
            ExerciseName = exerciseName,
            SetIndex = 0,
            CompletedAtUtc = completedAtUtc,
            Reps = 5
        });

    [Fact]
    public async Task WarmupSets_AreExcludedFromLatestMetricsAndPersonalRecordRows()
    {
        var planId = Guid.NewGuid();
        var sessionId = await _sut.BeginSessionAsync(planId, "Push day", null);

        // Warm-up sets first (set index 0-1), then working sets.
        await _sut.LogSetAsync(sessionId, 0, "Bench Press", 0, reps: 8, weightKg: 60, isWarmup: true);
        await _sut.LogSetAsync(sessionId, 0, "Bench Press", 1, reps: 8, weightKg: 60, isWarmup: true);
        await _sut.LogSetAsync(sessionId, 0, "Bench Press", 2, reps: 8, weightKg: 80);
        await _sut.LogSetAsync(sessionId, 0, "Bench Press", 3, reps: 8, weightKg: 80);

        IReadOnlyList<WorkoutSetLogEntity> sets = await _sut.GetSetsForSessionAsync(sessionId);
        Assert.Equal(4, sets.Count);
        Assert.Equal([true, true, false, false], sets.Select(s => s.IsWarmup));

        LastSetMetrics? latest = await _sut.GetLatestSetMetricsForExerciseAsync(planId, "Bench Press");
        Assert.NotNull(latest);
        Assert.Equal(80, latest.WeightKg);
        Assert.Equal(8, latest.Reps);

        IReadOnlyList<ExerciseSetLogRow> rows = await _sut.GetExerciseSetLogRowsAsync(planId, "Bench Press");
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal(80, r.WeightKg));

        IReadOnlyDictionary<string, LastSetMetrics> byExercise = await _sut.GetLatestSetMetricsByExerciseAsync(planId);
        Assert.Equal(80, byExercise["Bench Press"].WeightKg);
    }

    [Fact]
    public async Task WarmupSets_AreExcludedFromSessionProgressVolume()
    {
        var planId = Guid.NewGuid();
        var sessionId = await _sut.BeginSessionAsync(planId, "Push day", null);

        await _sut.LogSetAsync(sessionId, 0, "Bench Press", 0, reps: 8, weightKg: 60, isWarmup: true);
        await _sut.LogSetAsync(sessionId, 0, "Bench Press", 1, reps: 8, weightKg: 80);

        IReadOnlyList<ExerciseSessionProgressEntry> progress =
            await _sut.GetExerciseSessionProgressAsync(planId, "Bench Press", bodyweightKg: null);

        var entry = Assert.Single(progress);
        Assert.Equal(640, entry.TotalVolumeKg);
        Assert.Equal(1, entry.SetCount);
        Assert.Equal(8, entry.TotalReps);
        Assert.Equal(80, entry.BestWeightKg);
    }
}
