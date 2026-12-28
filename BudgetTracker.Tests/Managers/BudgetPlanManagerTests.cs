using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Engines;
using BudgetTracker.Domain.Interfaces.Accessors;
using BudgetTracker.Domain.Models;
using BudgetTracker.Server.Managers;
using Moq;

namespace BudgetTracker.Tests.Managers;

public class BudgetPlanManagerTests
{
    private const int UserId = 5;
    private static readonly DateTime March = new(2026, 3, 1);

    private readonly Mock<IBudgetPlanAccessor> _accessor = new(MockBehavior.Strict);
    private readonly BudgetPlanEngine _engine = new();
    private readonly Mock<IDataVersionAccessor> _dataVersion = new(MockBehavior.Strict);
    private readonly List<string> _calls = [];

    public BudgetPlanManagerTests()
    {
        _accessor.Setup(a => a.GetOtherNamesForMonthAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<int>()))
            .ReturnsAsync([]);
        _accessor.Setup(a => a.GetByUserIdAsync(It.IsAny<int>())).ReturnsAsync([]);
        _dataVersion.Setup(d => d.BumpAsync(It.IsAny<int>()))
            .Callback<int>(userId => _calls.Add($"bump:{userId}"))
            .ReturnsAsync(true);
    }

    private BudgetPlanManager BuildSut() => new(_engine, _accessor.Object, _dataVersion.Object);

    private static BudgetPlan BuildPlan(int id = 0, string name = "Baseline") => new()
    {
        Id = id,
        Name = name,
        PlanMonth = new DateTime(2026, 3, 17),
        NetIncomeMonthly = 5000m
    };

    [Fact]
    public async Task Create_UniqueName_Persists()
    {
        _accessor.Setup(a => a.CreateAsync(It.IsAny<BudgetPlan>())).ReturnsAsync(3);

        var result = await BuildSut().CreateAsync(BuildPlan(), UserId);

        Assert.True(result.IsSuccess);
        Assert.Equal(3, result.Value);
    }

    [Fact]
    public async Task Create_NameTakenForTheMonthIgnoringCase_ReturnsDuplicateErrorAndDoesNotPersist()
    {
        _accessor.Setup(a => a.GetOtherNamesForMonthAsync(UserId, March, 0)).ReturnsAsync(["baseline"]);

        var result = await BuildSut().CreateAsync(BuildPlan(name: "  Baseline  "), UserId);

        Assert.False(result.IsSuccess);
        Assert.Equal("A budget plan named \"Baseline\" already exists for this month", result.Error);
        _accessor.Verify(a => a.CreateAsync(It.IsAny<BudgetPlan>()), Times.Never);
    }

    [Fact]
    public async Task Create_AtThePlanLimit_ReturnsLimitErrorAndDoesNotPersist()
    {
        _accessor.Setup(a => a.GetByUserIdAsync(UserId))
            .ReturnsAsync(Enumerable.Range(1, 100).Select(i => BuildPlan(i, $"Plan {i}")).ToList());

        var result = await BuildSut().CreateAsync(BuildPlan(), UserId);

        Assert.Equal("You can have up to 100 budget plans. Delete one to add another.", result.Error);
        _accessor.Verify(a => a.CreateAsync(It.IsAny<BudgetPlan>()), Times.Never);
    }

    [Fact]
    public async Task Create_ComparesAgainstTheNormalizedPlanMonth()
    {
        _accessor.Setup(a => a.CreateAsync(It.IsAny<BudgetPlan>())).ReturnsAsync(3);

        await BuildSut().CreateAsync(BuildPlan(), UserId);

        _accessor.Verify(a => a.GetOtherNamesForMonthAsync(UserId, March, 0), Times.Once);
    }

    [Fact]
    public async Task Create_InvalidPlan_DoesNotFetchNames()
    {
        var result = await BuildSut().CreateAsync(BuildPlan(name: " "), UserId);

        Assert.Equal("Plan name is required", result.Error);
        _accessor.Verify(
            a => a.GetOtherNamesForMonthAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task Update_NameTakenByAnotherPlanIgnoringCase_ReturnsDuplicateErrorAndDoesNotPersist()
    {
        _accessor.Setup(a => a.GetOtherNamesForMonthAsync(UserId, March, 7)).ReturnsAsync(["STRETCH"]);

        var result = await BuildSut().UpdateAsync(BuildPlan(id: 7, name: "Stretch"), UserId);

        Assert.False(result.IsSuccess);
        Assert.Equal("A budget plan named \"Stretch\" already exists for this month", result.Error);
        _accessor.Verify(a => a.UpdateAsync(It.IsAny<BudgetPlan>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task Create_NullName_ReturnsNameRequiredInsteadOfThrowing()
    {
        var result = await BuildSut().CreateAsync(BuildPlan(name: null!), UserId);

        Assert.False(result.IsSuccess);
        Assert.Equal("Plan name is required", result.Error);
    }

    [Fact]
    public async Task Update_NullName_ReturnsNameRequiredInsteadOfThrowing()
    {
        var result = await BuildSut().UpdateAsync(BuildPlan(id: 7, name: null!), UserId);

        Assert.False(result.IsSuccess);
        Assert.Equal("Plan name is required", result.Error);
    }

    [Fact]
    public async Task Create_ConcurrentInsertWinsTheUniqueIndex_ReturnsDuplicateError()
    {
        // Both requests passed the name pre-check; the index rejects the second one.
        _accessor.Setup(a => a.CreateAsync(It.IsAny<BudgetPlan>()))
            .ThrowsAsync(new UniqueNameViolationException("UQ_BudgetPlans_User_Month_Name", new Exception("23505")));

        var result = await BuildSut().CreateAsync(BuildPlan(name: " Baseline "), UserId);

        Assert.False(result.IsSuccess);
        Assert.Equal("A budget plan named \"Baseline\" already exists for this month", result.Error);
    }

    [Fact]
    public async Task Update_ConcurrentSaveWinsTheUniqueIndex_ReturnsDuplicateError()
    {
        _accessor.Setup(a => a.UpdateAsync(It.IsAny<BudgetPlan>(), UserId))
            .ThrowsAsync(new UniqueNameViolationException("UQ_BudgetPlans_User_Month_Name", new Exception("23505")));

        var result = await BuildSut().UpdateAsync(BuildPlan(id: 7, name: "Stretch"), UserId);

        Assert.False(result.IsSuccess);
        Assert.Equal("A budget plan named \"Stretch\" already exists for this month", result.Error);
    }

    [Fact]
    public async Task Update_ExcludesThePlanBeingUpdated()
    {
        _accessor.Setup(a => a.UpdateAsync(It.IsAny<BudgetPlan>(), UserId)).ReturnsAsync(true);

        var result = await BuildSut().UpdateAsync(BuildPlan(id: 7, name: "BASELINE"), UserId);

        Assert.True(result.IsSuccess);
        _accessor.Verify(a => a.GetOtherNamesForMonthAsync(UserId, March, 7), Times.Once);
    }

    // ── Data version (live refresh) ─────────────────────────────────────────

    private void VerifyNeverBumped() => _dataVersion.Verify(d => d.BumpAsync(It.IsAny<int>()), Times.Never);

    [Fact]
    public async Task Create_Persisted_BumpsTheDataVersionAfterTheWrite()
    {
        _accessor.Setup(a => a.CreateAsync(It.IsAny<BudgetPlan>())).Callback(() => _calls.Add("write")).ReturnsAsync(3);

        var result = await BuildSut().CreateAsync(BuildPlan(), UserId);

        Assert.True(result.IsSuccess);
        Assert.Equal(["write", $"bump:{UserId}"], _calls);
    }

    [Fact]
    public async Task Create_InvalidDuplicateOrForeignCategory_DoesNotBump()
    {
        await BuildSut().CreateAsync(BuildPlan(name: null!), UserId);

        _accessor.Setup(a => a.GetOtherNamesForMonthAsync(UserId, March, 0)).ReturnsAsync(["baseline"]);
        await BuildSut().CreateAsync(BuildPlan(), UserId);

        _accessor.Setup(a => a.GetOtherNamesForMonthAsync(UserId, March, 0)).ReturnsAsync([]);
        _accessor.Setup(a => a.CategoriesBelongToUserAsync(It.IsAny<IEnumerable<int>>(), UserId)).ReturnsAsync(false);
        var foreign = BuildPlan();
        foreign.Entries = [new BudgetPlanEntry { CategoryId = 99, LineType = "Expense", Bucket = "Needs", Cadence = "Monthly", Amount = 1m }];
        await BuildSut().CreateAsync(foreign, UserId);

        _accessor.Setup(a => a.CreateAsync(It.IsAny<BudgetPlan>()))
            .ThrowsAsync(new UniqueNameViolationException("UQ_BudgetPlans_User_Month_Name", new Exception("23505")));
        await BuildSut().CreateAsync(BuildPlan(), UserId);

        VerifyNeverBumped();
    }

    [Fact]
    public async Task Update_Persisted_BumpsTheDataVersionAfterTheWrite()
    {
        _accessor.Setup(a => a.UpdateAsync(It.IsAny<BudgetPlan>(), UserId)).Callback(() => _calls.Add("write")).ReturnsAsync(true);

        var result = await BuildSut().UpdateAsync(BuildPlan(id: 7), UserId);

        Assert.True(result.IsSuccess);
        Assert.Equal(["write", $"bump:{UserId}"], _calls);
    }

    [Fact]
    public async Task Update_NotFoundInvalidOrDuplicate_DoesNotBump()
    {
        await BuildSut().UpdateAsync(BuildPlan(id: 7, name: null!), UserId);

        _accessor.Setup(a => a.UpdateAsync(It.IsAny<BudgetPlan>(), UserId)).ReturnsAsync(false);
        await BuildSut().UpdateAsync(BuildPlan(id: 7), UserId);

        _accessor.Setup(a => a.UpdateAsync(It.IsAny<BudgetPlan>(), UserId))
            .ThrowsAsync(new UniqueNameViolationException("UQ_BudgetPlans_User_Month_Name", new Exception("23505")));
        await BuildSut().UpdateAsync(BuildPlan(id: 7), UserId);

        VerifyNeverBumped();
    }

    [Fact]
    public async Task Delete_Deleted_BumpsTheDataVersionAfterTheWrite()
    {
        _accessor.Setup(a => a.GetByUserIdAsync(UserId)).ReturnsAsync([BuildPlan(id: 7)]);
        _accessor.Setup(a => a.DeleteAsync(7, UserId, null)).Callback(() => _calls.Add("write")).ReturnsAsync(true);

        var result = await BuildSut().DeleteAsync(7, UserId);

        Assert.True(result.IsSuccess);
        Assert.Equal(["write", $"bump:{UserId}"], _calls);
    }

    [Fact]
    public async Task Delete_TheOnlyActivePlan_ActivatesTheNewestOtherPlanInTheSameWrite()
    {
        var deleting = BuildPlan(id: 7);
        deleting.IsActive = true;
        var older = BuildPlan(id: 8, name: "Older");
        older.PlanMonth = new DateTime(2026, 1, 1);
        var newer = BuildPlan(id: 9, name: "Newer");
        newer.PlanMonth = new DateTime(2026, 2, 1);
        _accessor.Setup(a => a.GetByUserIdAsync(UserId)).ReturnsAsync([deleting, older, newer]);
        _accessor.Setup(a => a.DeleteAsync(7, UserId, 9)).ReturnsAsync(true);

        var result = await BuildSut().DeleteAsync(7, UserId);

        Assert.True(result.IsSuccess);
        _accessor.Verify(a => a.DeleteAsync(7, UserId, 9), Times.Once);
    }

    [Fact]
    public async Task Delete_NotFound_DoesNotBump()
    {
        _accessor.Setup(a => a.GetByUserIdAsync(UserId)).ReturnsAsync([]);
        _accessor.Setup(a => a.DeleteAsync(99, UserId, null)).ReturnsAsync(false);

        var result = await BuildSut().DeleteAsync(99, UserId);

        Assert.Equal("Budget plan not found", result.Error);
        VerifyNeverBumped();
    }

    [Fact]
    public async Task Activate_Activated_BumpsTheDataVersionAfterTheWrite()
    {
        _accessor.Setup(a => a.GetByUserIdAsync(UserId)).ReturnsAsync([BuildPlan(id: 7)]);
        _accessor.Setup(a => a.ActivateAsync(7, UserId, It.IsAny<IReadOnlyCollection<int>>())).Callback(() => _calls.Add("write")).ReturnsAsync(true);

        var result = await BuildSut().ActivateAsync(7, UserId);

        Assert.True(result.IsSuccess);
        Assert.Equal(["write", $"bump:{UserId}"], _calls);
    }

    [Fact]
    public async Task Activate_APlanForNextMonth_LeavesTheCurrentOneActive()
    {
        var today = DateTime.UtcNow.Date;
        var thisMonth = new DateTime(today.Year, today.Month, 1);
        var current = BuildPlan(id: 7);
        (current.IsActive, current.PlanMonth) = (true, thisMonth);
        var next = BuildPlan(id: 8, name: "Next");
        (next.IsActive, next.PlanMonth) = (false, thisMonth.AddMonths(1));
        _accessor.Setup(a => a.GetByUserIdAsync(UserId)).ReturnsAsync([current, next]);
        IReadOnlyCollection<int>? switchedOff = null;
        _accessor.Setup(a => a.ActivateAsync(8, UserId, It.IsAny<IReadOnlyCollection<int>>()))
            .Callback<int, int, IReadOnlyCollection<int>>((_, _, ids) => switchedOff = ids)
            .ReturnsAsync(true);

        await BuildSut().ActivateAsync(8, UserId, today);

        Assert.Empty(switchedOff!);
    }

    [Fact]
    public async Task Activate_NotFound_ReturnsNotFoundAndDoesNotBump()
    {
        _accessor.Setup(a => a.GetByUserIdAsync(UserId)).ReturnsAsync([]);
        _accessor.Setup(a => a.ActivateAsync(99, UserId, It.IsAny<IReadOnlyCollection<int>>())).ReturnsAsync(false);

        var result = await BuildSut().ActivateAsync(99, UserId);

        Assert.Equal("Budget plan not found", result.Error);
        VerifyNeverBumped();
    }
}
