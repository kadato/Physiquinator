using Physiquinator.Core.Formatting;
using Physiquinator.Core.Models;
using Physiquinator.UI.Components.Shared;
using Xunit;

namespace Physiquinator.Tests.Formatting;

public class PlanExerciseRowSummaryTests
{
    [Fact]
    public void BuildSummaryItems_WeightAndReps_OrdersVolumeTargetsAndRest()
    {
        var plan = new ExercisePlan
        {
            Name = "Bench Press",
            SetCount = 4,
            WarmupSetCount = 2,
            DefaultReps = 8,
            DefaultWeightKg = 60,
            RestIntervalSeconds = 120,
            LogType = ExerciseLogType.WeightAndReps
        };

        var items = PlanExerciseRow.BuildSummaryItems(plan, WeightUnit.Kilograms);

        Assert.Collection(items,
            i =>
            {
                Assert.Equal(PlanExerciseRow.SummaryItemKind.Sets, i.Kind);
                Assert.Equal("6 sets", i.Text);
            },
            i =>
            {
                Assert.Equal(PlanExerciseRow.SummaryItemKind.Warmup, i.Kind);
                Assert.Equal("2 warm-up", i.Text);
            },
            i =>
            {
                Assert.Equal(PlanExerciseRow.SummaryItemKind.Reps, i.Kind);
                Assert.Equal("8 reps", i.Text);
            },
            i =>
            {
                Assert.Equal(PlanExerciseRow.SummaryItemKind.Weight, i.Kind);
                Assert.Equal("60 kg", i.Text);
            },
            i =>
            {
                Assert.Equal(PlanExerciseRow.SummaryItemKind.Rest, i.Kind);
                Assert.Equal("120s rest", i.Text);
            });
    }

    [Fact]
    public void BuildSummaryItems_SingularAndFractionalWeight_FormatsCleanly()
    {
        var plan = new ExercisePlan
        {
            Name = "Incline Dumbbell Press",
            SetCount = 1,
            WarmupSetCount = 0,
            DefaultReps = 1,
            DefaultWeightKg = 22.5,
            RestIntervalSeconds = 90,
            LogType = ExerciseLogType.WeightAndReps
        };

        var summary = PlanExerciseRow.FormatSummary(plan, WeightUnit.Kilograms);

        Assert.Equal("1 set · 1 rep · 22.5 kg · 90s rest", summary);
    }

    [Fact]
    public void BuildSummaryItems_BodyweightAndDuration_PreserveLogTypeLabels()
    {
        var bw = new ExercisePlan
        {
            SetCount = 3,
            DefaultReps = 10,
            BodyweightPercent = 75,
            DefaultWeightKg = -10,
            RestIntervalSeconds = 60,
            LogType = ExerciseLogType.BodyweightReps
        };

        Assert.Equal("3 sets · 10 reps · 75% bw · -10 kg · 60s rest",
            PlanExerciseRow.FormatSummary(bw, WeightUnit.Kilograms));

        var duration = new ExercisePlan
        {
            SetCount = 3,
            DefaultReps = 45,
            DefaultWeightKg = 10,
            RestIntervalSeconds = 60,
            LogType = ExerciseLogType.Duration
        };

        Assert.Equal("3 sets · 45s · 10 kg added · 60s rest",
            PlanExerciseRow.FormatSummary(duration, WeightUnit.Kilograms));
    }
}
