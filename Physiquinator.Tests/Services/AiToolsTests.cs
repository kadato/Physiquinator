using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using Physiquinator.Core.Services;
using Physiquinator.Core.Services.Ai;
using Physiquinator.Core.Services.Ai.Tools;
using System.Text.Json;
using Xunit;

namespace Physiquinator.Tests.Services;

public class AiToolsTests
{
    private static (AppDatabase db, WorkoutPlanRepository planRepo, WorkoutHistoryRepository historyRepo, WorkoutPlanService planService, UserProfileService profileService) CreateTestContext()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"physiquinator_ai_test_{Guid.NewGuid():N}.db");
        var db = new AppDatabase(dbPath);
        TimeProvider time = TimeProvider.System;
        var planRepo = new WorkoutPlanRepository(db);
        var historyRepo = new WorkoutHistoryRepository(db, time);
        var planService = new WorkoutPlanService(planRepo);

        var prefs = new InMemoryPreferences();
        var dbPathProvider = new TestDatabasePathProvider(dbPath);
        var sessionService = new WorkoutSessionService(time);

        var profileService = new UserProfileService(db, sessionService, prefs, dbPathProvider, time);

        return (db, planRepo, historyRepo, planService, profileService);
    }

    private sealed class TestDatabasePathProvider(string path) : IDatabasePathProvider
    {
        public string GetDatabasePath(Guid profileId) => path;
    }

    private sealed class InMemoryPreferences : IAppPreferences
    {
        private readonly Dictionary<string, string> _strDict = [];
        private readonly Dictionary<string, bool> _boolDict = [];

        public string Get(string key, string defaultValue) => _strDict.TryGetValue(key, out var v) ? v : defaultValue;
        public bool Get(string key, bool defaultValue) => _boolDict.TryGetValue(key, out var v) ? v : defaultValue;
        public void Set(string key, string value) => _strDict[key] = value;
        public void Set(string key, bool value) => _boolDict[key] = value;
    }

    [Fact]
    public async Task CreateWorkoutPlanTool_CreatesPlanInDatabase()
    {
        (AppDatabase _, WorkoutPlanRepository _, WorkoutHistoryRepository _, WorkoutPlanService? planService, UserProfileService _) = CreateTestContext();
        var tool = new CreateWorkoutPlanTool(planService);

        var args = JsonSerializer.Serialize(new
        {
            name = "Push Hypertrophy",
            exercises = new[]
            {
                new { name = "Bench Press", targetSets = 4, targetReps = 8, targetWeightKg = 80.0, restTimerSeconds = 120 }
            }
        });

        var responseJson = await tool.ExecuteAsync(args);
        Assert.Contains("success", responseJson);

        List<WorkoutPlan> plans = await planService.GetAllPlansAsync();
        Assert.Single(plans);
        Assert.Equal("Push Hypertrophy", plans[0].Name);
        Assert.Single(plans[0].Exercises);
        Assert.Equal("Bench Press", plans[0].Exercises[0].Name);
    }

    [Fact]
    public async Task CreateWorkoutPlanTool_InfersBodyweightAndDurationLogTypes()
    {
        (AppDatabase _, WorkoutPlanRepository _, WorkoutHistoryRepository _, WorkoutPlanService? planService, UserProfileService _) = CreateTestContext();
        var tool = new CreateWorkoutPlanTool(planService);

        var args = JsonSerializer.Serialize(new
        {
            name = "Calisthenics",
            exercises = new object[]
            {
                new { name = "Plank", targetSets = 3, targetReps = 60, restTimerSeconds = 45 },
                new { name = "Pull-Ups", targetSets = 4, restTimerSeconds = 90 },
                new { name = "Push-Up", targetSets = 3 }
            }
        });

        await tool.ExecuteAsync(args);

        List<WorkoutPlan> plans = await planService.GetAllPlansAsync();
        WorkoutPlan plan = Assert.Single(plans);
        Assert.Equal(3, plan.Exercises.Count);

        ExercisePlan plank = Assert.Single(plan.Exercises, e => e.Name == "Plank");
        Assert.Equal(ExerciseLogType.Duration, plank.LogType);
        Assert.Equal(60, plank.DefaultReps);

        ExercisePlan pullUps = Assert.Single(plan.Exercises, e => e.Name == "Pull-Ups");
        Assert.Equal(ExerciseLogType.BodyweightReps, pullUps.LogType);
        Assert.Equal(100, pullUps.BodyweightPercent);
        Assert.Equal(8, pullUps.DefaultReps);

        ExercisePlan pushUp = Assert.Single(plan.Exercises, e => e.Name == "Push-Up");
        Assert.Equal(ExerciseLogType.BodyweightReps, pushUp.LogType);
        Assert.Equal(65, pushUp.BodyweightPercent);
    }

    [Fact]
    public async Task UpdateWorkoutPlanTool_PreservesLogSettingsWhenOmitted()
    {
        (AppDatabase _, WorkoutPlanRepository _, WorkoutHistoryRepository _, WorkoutPlanService? planService, UserProfileService _) = CreateTestContext();
        var exercise = new ExercisePlan
        {
            Name = "Hollow Body Hold",
            SetCount = 3,
            WarmupSetCount = 1,
            SupersetGroupId = "A",
            RestIntervalSeconds = 45,
            DefaultReps = 30,
            LogType = ExerciseLogType.Duration,
        };
        var plan = new WorkoutPlan { Name = "Core", Exercises = [exercise] };
        await planService.SavePlanAsync(plan);

        var tool = new UpdateWorkoutPlanTool(planService);
        var args = JsonSerializer.Serialize(new
        {
            planId = plan.Id,
            exercises = new[]
            {
                new { id = exercise.Id, name = "Hollow Body Hold", targetSets = 4 }
            }
        });

        await tool.ExecuteAsync(args);

        WorkoutPlan updated = (await planService.GetPlanAsync(plan.Id))!;
        ExercisePlan saved = Assert.Single(updated.Exercises);
        Assert.Equal(4, saved.SetCount);
        Assert.Equal(ExerciseLogType.Duration, saved.LogType);
        Assert.Equal(1, saved.WarmupSetCount);
        Assert.Equal("A", saved.SupersetGroupId);
        Assert.Equal(30, saved.DefaultReps);
        Assert.Equal(45, saved.RestIntervalSeconds);
    }

    [Fact]
    public async Task LogBodyweightTool_SavesBodyweightToHistoryAndProfile()
    {
        (AppDatabase _, WorkoutPlanRepository _, WorkoutHistoryRepository? historyRepo, WorkoutPlanService _, UserProfileService? profileService) = CreateTestContext();
        var tool = new LogBodyweightTool(historyRepo, profileService);

        var args = JsonSerializer.Serialize(new
        {
            bodyweightKg = 84.5,
            date = DateTime.Today.ToString("yyyy-MM-dd")
        });

        var responseJson = await tool.ExecuteAsync(args);
        Assert.Contains("success", responseJson);

        UserProfile activeProfile = profileService.GetActiveProfile();
        Assert.Equal(84.5, activeProfile.BodyweightKg);

        IReadOnlyList<BodyweightLogEntity> logs = await historyRepo.GetBodyweightLogsAsync(10);
        Assert.Single(logs);
        Assert.Equal(84.5, logs[0].BodyweightKg);
    }

    [Fact]
    public async Task LogBodyweightTool_PastDate_DoesNotOverwriteCurrentProfileBodyweight()
    {
        (AppDatabase _, WorkoutPlanRepository _, WorkoutHistoryRepository? historyRepo, WorkoutPlanService _, UserProfileService? profileService) = CreateTestContext();
        var clock = new ManualTimeProvider();
        clock.SetUtcNow(new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero));
        var tool = new LogBodyweightTool(historyRepo, profileService, clock);

        var args = JsonSerializer.Serialize(new
        {
            bodyweightKg = 70.0,
            date = "2026-01-01"
        });

        var responseJson = await tool.ExecuteAsync(args);
        Assert.Contains("success", responseJson);
        Assert.Null(profileService.GetActiveProfile().BodyweightKg);

        IReadOnlyList<BodyweightLogEntity> logs = await historyRepo.GetBodyweightLogsAsync(10);
        Assert.Single(logs);
        Assert.Equal(70.0, logs[0].BodyweightKg);
    }

    [Fact]
    public async Task GenerateDeloadPlanWorkflowTool_CreatesDeloadPlan()
    {
        (AppDatabase _, WorkoutPlanRepository _, WorkoutHistoryRepository _, WorkoutPlanService? planService, UserProfileService _) = CreateTestContext();
        var basePlan = new WorkoutPlan
        {
            Id = Guid.NewGuid(),
            Name = "Heavy Legs",
            Exercises =
            [
                new() { Id = Guid.NewGuid(), Name = "Squat", SetCount = 4, DefaultReps = 6, DefaultWeightKg = 120.0 }
            ]

        };
        await planService.SavePlanAsync(basePlan);

        var tool = new GenerateDeloadPlanWorkflowTool(planService);
        var args = JsonSerializer.Serialize(new { planId = basePlan.Id.ToString() });

        var responseJson = await tool.ExecuteAsync(args);
        Assert.Contains("success", responseJson);

        List<WorkoutPlan> plans = await planService.GetAllPlansAsync();
        Assert.Equal(2, plans.Count);

        WorkoutPlan? deloadPlan = plans.FirstOrDefault(p => p.Name.Contains("Deload"));
        Assert.NotNull(deloadPlan);
        Assert.Equal(2, deloadPlan.Exercises[0].SetCount); // 50% volume of 4 sets
        Assert.Equal(108.0, deloadPlan.Exercises[0].DefaultWeightKg); // 90% of 120kg
    }

    [Fact]
    public async Task GenerateDeloadPlanWorkflowTool_KeepsBodyweightAndDurationSettings()
    {
        (AppDatabase _, WorkoutPlanRepository _, WorkoutHistoryRepository _, WorkoutPlanService? planService, UserProfileService _) = CreateTestContext();
        var basePlan = new WorkoutPlan
        {
            Id = Guid.NewGuid(),
            Name = "Calisthenics",
            Exercises =
            [
                new()
                {
                    Id = Guid.NewGuid(),
                    Name = "Pull-Ups",
                    SetCount = 4,
                    WarmupSetCount = 1,
                    SupersetGroupId = "A",
                    DefaultReps = 8,
                    DefaultWeightKg = -10,
                    LogType = ExerciseLogType.BodyweightReps,
                    BodyweightPercent = 100,
                },
                new()
                {
                    Id = Guid.NewGuid(),
                    Name = "Plank",
                    SetCount = 3,
                    DefaultReps = 45,
                    DefaultWeightKg = 5,
                    LogType = ExerciseLogType.Duration,
                }
            ]
        };
        await planService.SavePlanAsync(basePlan);

        var tool = new GenerateDeloadPlanWorkflowTool(planService);
        await tool.ExecuteAsync(JsonSerializer.Serialize(new { planId = basePlan.Id.ToString() }));

        WorkoutPlan deload = (await planService.GetAllPlansAsync()).Single(p => p.Name.Contains("Deload"));
        ExercisePlan pullUps = Assert.Single(deload.Exercises, e => e.Name == "Pull-Ups");
        Assert.Equal(ExerciseLogType.BodyweightReps, pullUps.LogType);
        Assert.Equal(-10, pullUps.DefaultWeightKg);
        Assert.Equal(100, pullUps.BodyweightPercent);
        Assert.Equal(1, pullUps.WarmupSetCount);
        Assert.Equal("A", pullUps.SupersetGroupId);

        ExercisePlan plank = Assert.Single(deload.Exercises, e => e.Name == "Plank");
        Assert.Equal(ExerciseLogType.Duration, plank.LogType);
        Assert.Equal(5, plank.DefaultWeightKg);
        Assert.Equal(45, plank.DefaultReps);
    }

    [Fact]
    public async Task CalculateProgressiveOverloadWorkflowTool_RecommendsIncreaseFromLatestSession()
    {
        (AppDatabase _, WorkoutPlanRepository _, WorkoutHistoryRepository? historyRepo, WorkoutPlanService? planService, UserProfileService _) = CreateTestContext();

        var plan = new WorkoutPlan
        {
            Id = Guid.NewGuid(),
            Name = "Push",
            Exercises = [new ExercisePlan { Id = Guid.NewGuid(), Name = "Bench Press", SetCount = 3, DefaultReps = 8, DefaultWeightKg = 80.0 }]
        };
        await planService.SavePlanAsync(plan);

        var sessionId = await historyRepo.BeginSessionAsync(plan.Id, plan.Name, null);
        await historyRepo.LogSetAsync(sessionId, 0, "Bench Press", 0, reps: 8, weightKg: 100);
        await historyRepo.LogSetAsync(sessionId, 0, "Bench Press", 1, reps: 8, weightKg: 100);
        await historyRepo.EndSessionAsync(sessionId);

        var tool = new CalculateProgressiveOverloadWorkflowTool(historyRepo, planService);
        var responseJson = await tool.ExecuteAsync("{}");

        using var doc = JsonDocument.Parse(responseJson);
        JsonElement recommendations = doc.RootElement.GetProperty("recommendations");
        Assert.Equal(1, recommendations.GetArrayLength());
        Assert.Equal("Bench Press", recommendations[0].GetProperty("exerciseName").GetString());
        Assert.Equal(16, recommendations[0].GetProperty("lastLoggedTotalReps").GetInt32());
        Assert.Equal(100.0, recommendations[0].GetProperty("lastLoggedWeightKg").GetDouble());
        Assert.Equal(102.5, recommendations[0].GetProperty("recommendedWeightKg").GetDouble());
        Assert.Contains("+2.5%", recommendations[0].GetProperty("recommendationReason").GetString());
    }

    [Fact]
    public async Task GetExerciseProgressionTool_ReturnsSessionsAcrossPlans()
    {
        (AppDatabase _, WorkoutPlanRepository _, WorkoutHistoryRepository? historyRepo, WorkoutPlanService? planService, UserProfileService _) = CreateTestContext();

        var planA = new WorkoutPlan { Id = Guid.NewGuid(), Name = "A" };
        var planB = new WorkoutPlan { Id = Guid.NewGuid(), Name = "B" };
        await planService.SavePlanAsync(planA);
        await planService.SavePlanAsync(planB);

        var s1 = await historyRepo.BeginSessionAsync(planA.Id, planA.Name, null);
        await historyRepo.LogSetAsync(s1, 0, "Squat", 0, reps: 5, weightKg: 100);
        await historyRepo.EndSessionAsync(s1);

        var s2 = await historyRepo.BeginSessionAsync(planB.Id, planB.Name, null);
        await historyRepo.LogSetAsync(s2, 0, "Squat", 0, reps: 8, weightKg: 110);
        await historyRepo.EndSessionAsync(s2);

        var tool = new GetExerciseProgressionTool(historyRepo);
        var args = JsonSerializer.Serialize(new { exerciseName = "Squat" });
        var responseJson = await tool.ExecuteAsync(args);

        using var doc = JsonDocument.Parse(responseJson);
        Assert.Equal(2, doc.RootElement.GetProperty("totalSessions").GetInt32());
        JsonElement sessions = doc.RootElement.GetProperty("sessions");
        Assert.Equal(2, sessions.GetArrayLength());
        Assert.Contains(sessions.EnumerateArray(), s => s.GetProperty("SessionId").GetString() == s1 && Math.Abs(s.GetProperty("BestWeightKg").GetDouble() - 100) < 0.001);
        Assert.Contains(sessions.EnumerateArray(), s => s.GetProperty("SessionId").GetString() == s2 && Math.Abs(s.GetProperty("BestWeightKg").GetDouble() - 110) < 0.001);
    }

    [Fact]
    public async Task DeleteWorkoutPlanTool_ReturnsNotFound_WhenPlanDoesNotExist()
    {
        (AppDatabase _, WorkoutPlanRepository _, WorkoutHistoryRepository _, WorkoutPlanService? planService, UserProfileService _) = CreateTestContext();
        var tool = new DeleteWorkoutPlanTool(planService);

        var responseJson = await tool.ExecuteAsync(JsonSerializer.Serialize(new { planId = Guid.NewGuid().ToString() }));

        using var doc = JsonDocument.Parse(responseJson);
        Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains("not found", doc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RequiresConfirmation_MatchesDestructiveToolsAndPlanExerciseOverwrites()
    {
        Assert.True(AiToolRegistry.RequiresConfirmation("delete_workout_plan", "{}"));
        Assert.True(AiToolRegistry.RequiresConfirmation("delete_bodyweight_entry", "{}"));
        Assert.True(AiToolRegistry.RequiresConfirmation("update_workout_plan", """{"planId":"1","exercises":[]}"""));
        Assert.False(AiToolRegistry.RequiresConfirmation("update_workout_plan", """{"planId":"1","name":"Renamed"}"""));
        Assert.False(AiToolRegistry.RequiresConfirmation("get_workout_plans", "{}"));
    }
}
