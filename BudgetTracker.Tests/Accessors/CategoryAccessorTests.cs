using BudgetTracker.Domain.Accessors;
using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Data;
using BudgetTracker.Domain.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BudgetTracker.Tests.Accessors;

/// <summary>
/// Unique-index violations raised by Postgres when two requests race past the manager's name pre-check.
/// </summary>
public class CategoryAccessorTests : IDisposable
{
    private const string NameIndex = "UQ_Categories_User_Name";
    private readonly FailingSaveInterceptor _interceptor = new();
    private readonly BudgetTrackerDbContext _context;

    public CategoryAccessorTests()
    {
        var options = new DbContextOptionsBuilder<BudgetTrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(_interceptor)
            .Options;
        _context = new BudgetTrackerDbContext(options);
    }

    public void Dispose() => _context.Dispose();

    private CategoryAccessor BuildSut() => new(_context);

    private static Category BuildCategory() => new() { UserId = 5, Name = "Rent", CategoryType = "Expense" };

    [Fact]
    public async Task Create_NameIndexViolated_ThrowsUniqueNameViolation()
    {
        _interceptor.FailNextSaveWith(PostgresErrorCodes.UniqueViolation, NameIndex);

        var ex = await Assert.ThrowsAsync<UniqueNameViolationException>(() => BuildSut().CreateAsync(BuildCategory()));

        Assert.Equal(NameIndex, ex.ConstraintName);
        Assert.IsType<DbUpdateException>(ex.InnerException);
    }

    [Fact]
    public async Task Create_NameIndexViolated_LeavesNothingQueuedForTheNextSave()
    {
        var clashing = BuildCategory();
        _interceptor.FailNextSaveWith(PostgresErrorCodes.UniqueViolation, NameIndex);
        await Assert.ThrowsAsync<UniqueNameViolationException>(() => BuildSut().CreateAsync(clashing));

        // The first-sync starters carry on after a clash; the next insert must save on its own.
        await BuildSut().CreateAsync(new Category { UserId = 5, Name = "Food & dining", CategoryType = "Expense" });

        Assert.Equal(EntityState.Detached, _context.Entry(clashing).State);
        Assert.Equal(["Food & dining"], await _context.Categories.Select(c => c.Name).ToListAsync());
    }

    [Fact]
    public async Task Update_NameIndexViolated_ThrowsUniqueNameViolation()
    {
        var category = BuildCategory();
        await BuildSut().CreateAsync(category);
        _interceptor.FailNextSaveWith(PostgresErrorCodes.UniqueViolation, NameIndex);

        await Assert.ThrowsAsync<UniqueNameViolationException>(() => BuildSut().UpdateAsync(category));
    }

    [Fact]
    public async Task Create_OtherUniqueIndexViolated_RethrowsOriginalException()
    {
        _interceptor.FailNextSaveWith(PostgresErrorCodes.UniqueViolation, "UQ_Categories_User_PlaidCategory");

        await Assert.ThrowsAsync<DbUpdateException>(() => BuildSut().CreateAsync(BuildCategory()));
    }

    [Fact]
    public async Task Create_OtherSqlStateOnNameIndex_RethrowsOriginalException()
    {
        _interceptor.FailNextSaveWith(PostgresErrorCodes.ForeignKeyViolation, NameIndex);

        await Assert.ThrowsAsync<DbUpdateException>(() => BuildSut().CreateAsync(BuildCategory()));
    }

    [Theory]
    [InlineData("FK_Transactions_Categories_CategoryId")]
    [InlineData("FK_BudgetPlanEntries_Categories_CategoryId")]
    public async Task Delete_ReferencedByForeignKey_ThrowsEntityInUse(string foreignKey)
    {
        var category = BuildCategory();
        await BuildSut().CreateAsync(category);
        _interceptor.FailNextSaveWith(PostgresErrorCodes.ForeignKeyViolation, foreignKey);

        var ex = await Assert.ThrowsAsync<EntityInUseException>(() => BuildSut().DeleteAsync(category.Id, category.UserId));

        Assert.Equal(foreignKey, ex.ConstraintName);
        Assert.IsType<DbUpdateException>(ex.InnerException);
    }

    [Fact]
    public async Task Delete_OtherForeignKeyViolated_RethrowsOriginalException()
    {
        var category = BuildCategory();
        await BuildSut().CreateAsync(category);
        _interceptor.FailNextSaveWith(PostgresErrorCodes.ForeignKeyViolation, "FK_Accounts_Users_UserId");

        await Assert.ThrowsAsync<DbUpdateException>(() => BuildSut().DeleteAsync(category.Id, category.UserId));
    }

    [Fact]
    public async Task Delete_OtherSqlStateOnCategoryForeignKey_RethrowsOriginalException()
    {
        var category = BuildCategory();
        await BuildSut().CreateAsync(category);
        _interceptor.FailNextSaveWith(PostgresErrorCodes.UniqueViolation, "FK_Transactions_Categories_CategoryId");

        await Assert.ThrowsAsync<DbUpdateException>(() => BuildSut().DeleteAsync(category.Id, category.UserId));
    }
}
