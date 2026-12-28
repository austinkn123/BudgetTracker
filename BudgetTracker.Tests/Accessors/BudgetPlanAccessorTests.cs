using BudgetTracker.Domain.Accessors;
using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Data;
using BudgetTracker.Domain.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BudgetTracker.Tests.Accessors;

/// <summary>
/// Unique-index violations raised by Postgres when two requests race past the manager's name pre-check, and the
/// active-plan writes (activate, delete-and-activate), which must change every flag in one save.
/// </summary>
public class BudgetPlanAccessorTests : IDisposable
{
    private const int UserId = 5;
    private const string NameIndex = "UQ_BudgetPlans_User_Month_Name";
    private readonly FailingSaveInterceptor _interceptor = new();
    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly BudgetTrackerDbContext _context;

    public BudgetPlanAccessorTests()
    {
        var options = new DbContextOptionsBuilder<BudgetTrackerDbContext>()
            .UseInMemoryDatabase(_databaseName)
            .AddInterceptors(_interceptor)
            .Options;
        _context = new BudgetTrackerDbContext(options);
    }

    /// <summary>A second context on the same store, so a test reads what was saved rather than what is tracked.</summary>
    private BudgetTrackerDbContext StoreContext() =>
        new(new DbContextOptionsBuilder<BudgetTrackerDbContext>().UseInMemoryDatabase(_databaseName).Options);

    private async Task<int> SeedAsync(string name, bool isActive, int userId = UserId)
    {
        var plan = new BudgetPlan
        {
            UserId = userId,
            Name = name,
            PlanMonth = new DateTime(2026, 3, 1),
            NetIncomeMonthly = 5000m,
            IsActive = isActive,
        };
        _context.BudgetPlans.Add(plan);
        await _context.SaveChangesAsync();
        return plan.Id;
    }

    private async Task<Dictionary<int, bool>> StoredActiveFlagsAsync()
    {
        await using var store = StoreContext();
        return await store.BudgetPlans.ToDictionaryAsync(bp => bp.Id, bp => bp.IsActive);
    }

    public void Dispose() => _context.Dispose();

    private BudgetPlanAccessor BuildSut() => new(_context);

    private static BudgetPlan BuildPlan() => new()
    {
        UserId = UserId,
        Name = "Baseline",
        PlanMonth = new DateTime(2026, 3, 1),
        NetIncomeMonthly = 5000m
    };

    [Fact]
    public async Task Create_NameIndexViolated_ThrowsUniqueNameViolation()
    {
        _interceptor.FailNextSaveWith(PostgresErrorCodes.UniqueViolation, NameIndex);

        var ex = await Assert.ThrowsAsync<UniqueNameViolationException>(() => BuildSut().CreateAsync(BuildPlan()));

        Assert.Equal(NameIndex, ex.ConstraintName);
        Assert.IsType<DbUpdateException>(ex.InnerException);
    }

    [Fact]
    public async Task Update_NameIndexViolated_ThrowsUniqueNameViolation()
    {
        var plan = BuildPlan();
        await BuildSut().CreateAsync(plan);
        _interceptor.FailNextSaveWith(PostgresErrorCodes.UniqueViolation, NameIndex);

        var rename = BuildPlan();
        rename.Id = plan.Id;
        rename.Name = "Stretch";

        await Assert.ThrowsAsync<UniqueNameViolationException>(() => BuildSut().UpdateAsync(rename, UserId));
    }

    [Fact]
    public async Task Create_OtherUniqueIndexViolated_RethrowsOriginalException()
    {
        _interceptor.FailNextSaveWith(PostgresErrorCodes.UniqueViolation, "PK_BudgetPlans");

        await Assert.ThrowsAsync<DbUpdateException>(() => BuildSut().CreateAsync(BuildPlan()));
    }

    [Fact]
    public async Task Activate_SwitchesOffOnlyTheUsersPlansItReplaces()
    {
        var old = await SeedAsync("Old", isActive: true);
        var upcoming = await SeedAsync("Upcoming", isActive: true);
        var target = await SeedAsync("Target", isActive: false);
        var otherUsers = await SeedAsync("Someone else's", isActive: true, userId: UserId + 1);

        Assert.True(await BuildSut().ActivateAsync(target, UserId, [old, otherUsers]));

        var stored = await StoredActiveFlagsAsync();
        Assert.False(stored[old]);
        Assert.True(stored[upcoming]);
        Assert.True(stored[target]);
        Assert.True(stored[otherUsers]);
    }

    [Fact]
    public async Task Activate_PlanOfAnotherUserOrMissing_ReturnsFalseAndChangesNothing()
    {
        var mine = await SeedAsync("Mine", isActive: true);
        var theirs = await SeedAsync("Theirs", isActive: false, userId: UserId + 1);

        Assert.False(await BuildSut().ActivateAsync(theirs, UserId, [mine]));
        Assert.False(await BuildSut().ActivateAsync(999, UserId, [mine]));

        var stored = await StoredActiveFlagsAsync();
        Assert.True(stored[mine]);
        Assert.False(stored[theirs]);
    }

    [Fact]
    public async Task Activate_SaveFails_LeavesTheActivePlanAsItWas()
    {
        var old = await SeedAsync("Old", isActive: true);
        var target = await SeedAsync("Target", isActive: false);
        _interceptor.FailNextSaveWith(PostgresErrorCodes.SerializationFailure, "");

        await Assert.ThrowsAsync<DbUpdateException>(() => BuildSut().ActivateAsync(target, UserId, [old]));

        var stored = await StoredActiveFlagsAsync();
        Assert.True(stored[old]);
        Assert.False(stored[target]);
    }

    [Fact]
    public async Task Delete_WithAPlanToActivate_DeletesAndActivatesIt()
    {
        var deleting = await SeedAsync("Deleting", isActive: true);
        var next = await SeedAsync("Next", isActive: false);

        Assert.True(await BuildSut().DeleteAsync(deleting, UserId, activateId: next));

        var stored = await StoredActiveFlagsAsync();
        Assert.False(stored.ContainsKey(deleting));
        Assert.True(stored[next]);
    }

    [Fact]
    public async Task Delete_SaveFails_KeepsThePlanAndActivatesNothing()
    {
        var deleting = await SeedAsync("Deleting", isActive: true);
        var next = await SeedAsync("Next", isActive: false);
        _interceptor.FailNextSaveWith(PostgresErrorCodes.SerializationFailure, "");

        await Assert.ThrowsAsync<DbUpdateException>(() => BuildSut().DeleteAsync(deleting, UserId, activateId: next));

        var stored = await StoredActiveFlagsAsync();
        Assert.True(stored[deleting]);
        Assert.False(stored[next]);
    }

    [Fact]
    public async Task Delete_PlanToActivateBelongsToAnotherUser_IsNotActivated()
    {
        var deleting = await SeedAsync("Deleting", isActive: true);
        var theirs = await SeedAsync("Theirs", isActive: false, userId: UserId + 1);

        Assert.True(await BuildSut().DeleteAsync(deleting, UserId, activateId: theirs));

        Assert.False((await StoredActiveFlagsAsync())[theirs]);
    }
}
