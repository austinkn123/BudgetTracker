using BudgetTracker.Domain.Models;
using BudgetTracker.Domain.Engines;

namespace BudgetTracker.Tests.Engines;

public class BudgetPlanEngineTests
{
    private readonly BudgetPlanEngine _engine = new();

    [Theory]
    [InlineData(10_000_000, 10_000_000, null)]
    [InlineData(10_000_001, 0, "Net income must be 10,000,000 or less")]
    [InlineData(0, 10_000_001, "Entry 1: amount must be 10,000,000 or less")]
    public void Should_RejectAmountsTooBigToStore(int income, int amount, string? expected)
    {
        // 1e17 used to overflow the column and answer 500.
        var plan = new BudgetPlan
        {
            UserId = 1,
            Name = "Baseline",
            PlanMonth = new DateTime(2026, 6, 1),
            NetIncomeMonthly = income,
            Entries = [new BudgetPlanEntry { LineType = "Expense", Bucket = "Core", Cadence = "Monthly", Amount = amount, MonthlyEquivalent = amount }]
        };

        Assert.Equal(expected, _engine.ValidateBudgetPlan(plan));
    }

    [Theory]
    [InlineData(300, null)]
    [InlineData(301, "A plan can have up to 300 lines")]
    public void Should_AllowUpTo300LinesPerPlan(int lines, string? expected)
    {
        // Every Budget, dashboard and money map load reads all plans with all lines.
        var plan = new BudgetPlan
        {
            UserId = 1,
            Name = "Baseline",
            PlanMonth = new DateTime(2026, 6, 1),
            Entries = Enumerable.Range(0, lines)
                .Select(_ => new BudgetPlanEntry { LineType = "Expense", Bucket = "Core", Cadence = "Monthly" })
                .ToList()
        };

        Assert.Equal(expected, _engine.ValidateBudgetPlan(plan));
    }

    [Theory]
    [InlineData(99, null)]
    [InlineData(100, "You can have up to 100 budget plans. Delete one to add another.")]
    public void Should_AllowNewPlansUpTo100(int existing, string? expected)
    {
        Assert.Equal(expected, _engine.PlanLimitError(existing));
    }

    [Fact]
    public void Should_ReturnNull_When_NameIsNotTakenForTheMonth()
    {
        Assert.Null(_engine.ValidateNameIsUnique("Baseline", ["Stretch"]));
    }

    [Fact]
    public void Should_ReturnNull_When_UserHasNoOtherPlansForTheMonth()
    {
        Assert.Null(_engine.ValidateNameIsUnique("Baseline", []));
    }

    [Theory]
    [InlineData("Baseline")]
    [InlineData("baseline")]
    [InlineData("BASELINE")]
    public void Should_ReturnDuplicateError_When_NameMatchesExistingIgnoringCase(string name)
    {
        var error = _engine.ValidateNameIsUnique(name, ["Stretch", "Baseline"]);

        Assert.Equal($"A budget plan named \"{name}\" already exists for this month", error);
    }

    [Fact]
    public void Should_Throw_When_NameIsNull()
    {
        Assert.Throws<ArgumentNullException>(() => _engine.ValidateNameIsUnique(null!, ["Baseline"]));
    }

    [Fact]
    public void Should_Throw_When_ExistingNamesIsNull()
    {
        Assert.Throws<ArgumentNullException>(() => _engine.ValidateNameIsUnique("Baseline", null!));
    }

    [Fact]
    public void Should_ReturnTheUniquenessMessage_When_BuildingDuplicateNameError()
    {
        Assert.Equal(_engine.ValidateNameIsUnique("Baseline", ["Baseline"]), _engine.DuplicateNameError("Baseline"));
    }

    [Fact]
    public void Should_SetNameToEmptyWithoutThrowing_When_NormalizingANullName()
    {
        var plan = new BudgetPlan { UserId = 5, Name = null!, PlanMonth = new DateTime(2026, 3, 17) };

        _engine.NormalizeForPersistence(plan);

        Assert.Equal(string.Empty, plan.Name);
        Assert.Equal("Plan name is required", _engine.ValidateBudgetPlan(plan));
    }

    private static BudgetPlan Plan(int id, DateTime planMonth, bool isActive = true) =>
        new() { Id = id, UserId = 1, Name = $"Plan {id}", PlanMonth = planMonth, IsActive = isActive };

    [Fact]
    public void Should_PickNewestEffectivePlan_When_SeveralHaveTakenEffect()
    {
        var plans = new[] { Plan(1, new DateTime(2026, 1, 1)), Plan(2, new DateTime(2026, 5, 1)), Plan(3, new DateTime(2026, 3, 1)) };

        Assert.Equal(2, _engine.SelectEffectivePlan(plans, new DateTime(2026, 6, 1))?.Id);
    }

    [Fact]
    public void Should_IncludePlanDatedThatMonth_When_SelectingEffectivePlan()
    {
        var plans = new[] { Plan(1, new DateTime(2026, 1, 1)), Plan(2, new DateTime(2026, 6, 1)) };

        Assert.Equal(2, _engine.SelectEffectivePlan(plans, new DateTime(2026, 6, 1))?.Id);
    }

    [Fact]
    public void Should_IgnoreFuturePlans_When_SelectingEffectivePlan()
    {
        var plans = new[] { Plan(1, new DateTime(2026, 1, 1)), Plan(2, new DateTime(2026, 7, 1)) };

        Assert.Equal(1, _engine.SelectEffectivePlan(plans, new DateTime(2026, 6, 1))?.Id);
    }

    [Fact]
    public void Should_IgnoreInactivePlans_When_SelectingEffectivePlan()
    {
        var plans = new[] { Plan(1, new DateTime(2026, 1, 1)), Plan(2, new DateTime(2026, 5, 1), isActive: false) };

        Assert.Equal(1, _engine.SelectEffectivePlan(plans, new DateTime(2026, 6, 1))?.Id);
    }

    [Fact]
    public void Should_ReturnNull_When_NoPlanHasTakenEffect()
    {
        var plans = new[] { Plan(1, new DateTime(2026, 7, 1)), Plan(2, new DateTime(2026, 1, 1), isActive: false) };

        Assert.Null(_engine.SelectEffectivePlan(plans, new DateTime(2026, 6, 1)));
    }

    [Fact]
    public void Should_ReturnNull_When_UserHasNoPlans()
    {
        Assert.Null(_engine.SelectEffectivePlan([], new DateTime(2026, 6, 1)));
    }

    [Fact]
    public void Should_ActivateTheNewestOtherPlan_When_DeletingTheOnlyActivePlan()
    {
        var plans = new[]
        {
            Plan(1, new DateTime(2026, 6, 1)),
            Plan(2, new DateTime(2026, 3, 1), isActive: false),
            Plan(3, new DateTime(2026, 5, 1), isActive: false),
        };

        Assert.Equal(3, _engine.SelectPlanToActivateOnDelete(plans, deletingId: 1, MidJune));
    }

    [Fact]
    public void Should_BreakMonthTiesByName_When_PickingThePlanToActivate()
    {
        var plans = new[]
        {
            Plan(1, new DateTime(2026, 6, 1)),
            Plan(2, new DateTime(2026, 5, 1), isActive: false),
            Plan(3, new DateTime(2026, 5, 1), isActive: false),
        };
        plans[1].Name = "Stretch";
        plans[2].Name = "Baseline";

        Assert.Equal(3, _engine.SelectPlanToActivateOnDelete(plans, deletingId: 1, MidJune));
    }

    [Fact]
    public void Should_ActivateNothing_When_AnotherPlanIsStillActive()
    {
        var plans = new[] { Plan(1, new DateTime(2026, 6, 1)), Plan(2, new DateTime(2026, 3, 1)) };

        Assert.Null(_engine.SelectPlanToActivateOnDelete(plans, deletingId: 1, MidJune));
    }

    [Fact]
    public void Should_ActivateNothing_When_DeletingAnInactivePlan()
    {
        var plans = new[] { Plan(1, new DateTime(2026, 6, 1), isActive: false), Plan(2, new DateTime(2026, 3, 1), isActive: false) };

        Assert.Null(_engine.SelectPlanToActivateOnDelete(plans, deletingId: 1, MidJune));
    }

    [Fact]
    public void Should_ActivateNothing_When_DeletingTheLastPlanOrAnUnknownOne()
    {
        Assert.Null(_engine.SelectPlanToActivateOnDelete([Plan(1, new DateTime(2026, 6, 1))], deletingId: 1, MidJune));
        Assert.Null(_engine.SelectPlanToActivateOnDelete([Plan(1, new DateTime(2026, 6, 1), isActive: false)], deletingId: 9, MidJune));
    }

    // ── Plans that start in a later month ───────────────────────────────────

    private static readonly DateTime MidJune = new(2026, 6, 15);
    private static readonly DateTime May = new(2026, 5, 1);
    private static readonly DateTime June = new(2026, 6, 1);
    private static readonly DateTime July = new(2026, 7, 1);
    private static readonly DateTime August = new(2026, 8, 1);

    [Fact]
    public void Should_KeepTheCurrentPlan_When_ActivatingOneThatStartsLater()
    {
        // Setting July's plan active in June used to switch June's off, so June had no plan at all.
        var plans = new[] { Plan(1, May), Plan(2, July, isActive: false), Plan(3, August) };

        Assert.Empty(_engine.SelectPlansToDeactivate(plans, activateId: 2, MidJune));
    }

    [Fact]
    public void Should_ReplaceThePlanStartingTheSameMonth_When_ActivatingOneThatStartsLater()
    {
        var plans = new[] { Plan(1, June), Plan(2, July), Plan(3, July, isActive: false) };

        Assert.Equal([2], _engine.SelectPlansToDeactivate(plans, activateId: 3, MidJune));
    }

    [Theory]
    [InlineData(5)]   // going back to an older plan
    [InlineData(6)]   // this month's
    public void Should_ReplaceEveryStartedPlanButNotLaterOnes_When_ActivatingOneForNow(int month)
    {
        var plans = new[] { Plan(1, May), Plan(2, June), Plan(3, July), Plan(4, new DateTime(2026, month, 1), isActive: false) };

        Assert.Equal([1, 2], _engine.SelectPlansToDeactivate(plans, activateId: 4, MidJune));
    }

    [Fact]
    public void Should_DeactivateNothing_When_ThePlanIsAlreadyTheOnlyActiveOneOrUnknown()
    {
        var plans = new[] { Plan(1, June), Plan(2, May, isActive: false) };

        Assert.Empty(_engine.SelectPlansToDeactivate(plans, activateId: 1, MidJune));
        Assert.Empty(_engine.SelectPlansToDeactivate(plans, activateId: 9, MidJune));
    }

    [Fact]
    public void Should_ActivateAStartedPlan_When_DeletingTheCurrentOneLeavesOnlyALaterOneActive()
    {
        var plans = new[] { Plan(1, June), Plan(2, July), Plan(3, May, isActive: false) };

        Assert.Equal(3, _engine.SelectPlanToActivateOnDelete(plans, deletingId: 1, MidJune));
    }

    [Fact]
    public void Should_PreferAStartedPlan_When_PickingThePlanToActivate()
    {
        var plans = new[] { Plan(1, June), Plan(2, August, isActive: false), Plan(3, May, isActive: false) };

        Assert.Equal(3, _engine.SelectPlanToActivateOnDelete(plans, deletingId: 1, MidJune));
    }

    [Fact]
    public void Should_ActivateNothing_When_TheOnlyOtherPlanIsAlreadyActiveAndStartsLater()
    {
        Assert.Null(_engine.SelectPlanToActivateOnDelete([Plan(1, June), Plan(2, July)], deletingId: 1, MidJune));
    }
}
