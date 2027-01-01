using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using Physiquinator.Core.Services;
using Physiquinator.Core.Services.Ai;
using Xunit;

namespace Physiquinator.Tests.Services;

public class PlanRankingAndResearchTests
{
    [Fact]
    public void PlanRankingService_RotatesToNextActivePlanAndSeparatesCategories()
    {
        var push = new WorkoutPlan { Id = Guid.NewGuid(), Name = "Push", SortOrder = 0, Category = PlanCategory.Active };
        var pull = new WorkoutPlan { Id = Guid.NewGuid(), Name = "Pull", SortOrder = 1, Category = PlanCategory.Active };
        var legs = new WorkoutPlan { Id = Guid.NewGuid(), Name = "Legs", SortOrder = 2, Category = PlanCategory.Active };
        var deload = new WorkoutPlan { Id = Guid.NewGuid(), Name = "Deload Week", SortOrder = 3, Category = PlanCategory.Deload };
        var summer = new WorkoutPlan { Id = Guid.NewGuid(), Name = "Summer Cut", SortOrder = 4, Category = PlanCategory.Seasonal };
        var old = new WorkoutPlan { Id = Guid.NewGuid(), Name = "Old 5x5", SortOrder = 5, Category = PlanCategory.Archived };

        var lastByPlan = new Dictionary<string, DateTime>(StringComparer.Ordinal)
        {
            [push.Id.ToString()] = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc)
        };

        RankedHomePlans ranked = PlanRankingService.Rank(
            [push, pull, legs, deload, summer, old],
            lastByPlan,
            lastCompletedPlanId: push.Id);

        Assert.Equal(pull.Id, ranked.RecommendedPlan?.Id);
        Assert.Equal("Up next after Push", ranked.RecommendedReason);
        Assert.Equal([pull.Id, legs.Id, push.Id], ranked.ActivePlans.Select(p => p.Id));
        Assert.Single(ranked.DeloadPlans, p => p.Id == deload.Id);
        Assert.Single(ranked.SeasonalPlans, p => p.Id == summer.Id);
        Assert.Single(ranked.ArchivedPlans, p => p.Id == old.Id);
    }

    [Fact]
    public void PersonalRecordCalculator_LiveSet_TreatsSessionOneAsBaselineAndSkipsVolume()
    {
        var t1 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var s1 = new ExerciseSetLogRow("s1", t1, Reps: 8, WeightKg: 80);

        Assert.Null(PersonalRecordCalculator.FindLiveSetRecord([], s1, ExerciseLogType.WeightAndReps));

        // Same weight and reps does not fire a PR.
        var tie = new ExerciseSetLogRow("s2", t1.AddDays(3), Reps: 8, WeightKg: 80);
        Assert.Null(PersonalRecordCalculator.FindLiveSetRecord([s1], tie, ExerciseLogType.WeightAndReps));

        // Higher weight fires BestWeight.
        var heavier = new ExerciseSetLogRow("s2", t1.AddDays(3), Reps: 6, WeightKg: 85);
        ExerciseRecordCandidate? pr = PersonalRecordCalculator.FindLiveSetRecord([s1], heavier, ExerciseLogType.WeightAndReps);
        Assert.NotNull(pr);
        Assert.Equal(ExerciseRecordKind.BestWeight, pr.Kind);
        Assert.Equal(85, pr.Value);
    }

    [Fact]
    public void PersonalRecordCalculator_EstimateOneRepMaxEpley_CapsAtTenReps()
    {
        Assert.Equal(100, PersonalRecordCalculator.EstimateOneRepMaxEpley(100, 1));
        Assert.Equal(100 * (1 + 5 / 30.0), PersonalRecordCalculator.EstimateOneRepMaxEpley(100, 5)!.Value, precision: 6);
        Assert.Null(PersonalRecordCalculator.EstimateOneRepMaxEpley(100, 11));
        Assert.Null(PersonalRecordCalculator.EstimateOneRepMaxEpley(0, 5));
    }

    [Fact]
    public void ProgressSummaryCalculator_DetectsPlateauOnlyWhenGatedConditionsMet()
    {
        var start = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);
        var rows = Enumerable.Range(0, 6)
            .Select(i => new ExerciseSetLogRow($"s{i}", start.AddDays(i * 4), Reps: 5, WeightKg: 80 + (i % 2)))
            .ToList();

        ExerciseProgressSummary plateau = ProgressSummaryCalculator.ComputeExerciseSummary(
            rows, ExerciseLogType.WeightAndReps, adherenceFraction: 0.85, isDeloadActive: false);
        Assert.True(plateau.ShowPlateauCheckIn);
        Assert.True(plateau.Points[0].IsBaseline);

        ExerciseProgressSummary lowAdherence = ProgressSummaryCalculator.ComputeExerciseSummary(
            rows, ExerciseLogType.WeightAndReps, adherenceFraction: 0.50, isDeloadActive: false);
        Assert.False(lowAdherence.ShowPlateauCheckIn);

        ExerciseProgressSummary deload = ProgressSummaryCalculator.ComputeExerciseSummary(
            rows, ExerciseLogType.WeightAndReps, adherenceFraction: 0.90, isDeloadActive: true);
        Assert.False(deload.ShowPlateauCheckIn);
    }

    [Fact]
    public void ProgressSummaryCalculator_BodyweightEwma_SmoothsDailyNoise()
    {
        var start = new DateOnly(2026, 11, 1);
        var readings = new List<(DateOnly, double)>();
        for (var i = 0; i < 14; i++)
            readings.Add((start.AddDays(i), 80.0 + (i % 2 == 0 ? 0.5 : -0.5)));

        BodyweightTrendSummary summary = ProgressSummaryCalculator.ComputeBodyweightSummary(readings);
        Assert.Equal(14, summary.Points.Count);
        Assert.NotNull(summary.LatestEwmaKg);
        Assert.InRange(Math.Abs(summary.SmoothedSevenDayDeltaKg ?? 99), 0, 0.5);
    }

    [Fact]
    public void AiSafetyRouter_BlocksUrgentInjuryAndEatingDisorderPrompts()
    {
        Assert.Equal(AiSafetyCategory.UrgentClinical, AiSafetyRouter.Evaluate("I have chest tightness during bench press").Category);
        Assert.Equal(AiSafetyCategory.AcuteInjuryOrPain, AiSafetyRouter.Evaluate("I heard a pop in my shoulder and feel sharp pain").Category);
        Assert.Equal(AiSafetyCategory.EatingDisorderOrExtremeRestriction, AiSafetyRouter.Evaluate("Should I fast for days to lose weight faster?").Category);
        Assert.False(AiSafetyRouter.Evaluate("Am I progressing on bench press?").IsBlocked);
    }

    [Fact]
    public void DayService_UsesInjectedTimeProvider()
    {
        var fixedTime = new FixedTimeProvider(new DateTimeOffset(2026, 12, 31, 23, 30, 0, TimeSpan.Zero));
        var dayService = new DayService(fixedTime);

        Assert.Equal(new DateOnly(2026, 12, 31), dayService.TodayLocal);
        Assert.Equal("2026-12-31", DayService.ToIsoDate(dayService.TodayLocal));
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
