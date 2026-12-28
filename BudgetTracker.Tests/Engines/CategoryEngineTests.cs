using BudgetTracker.Domain.Engines;

namespace BudgetTracker.Tests.Engines;

public class CategoryEngineTests
{
    private readonly CategoryEngine _engine = new();

    [Fact]
    public void Should_AllowNewCategoriesUpTo200()
    {
        Assert.Null(_engine.CategoryLimitError(199));
        Assert.Equal("You can have up to 200 categories. Delete one to add another.", _engine.CategoryLimitError(200));
    }

    [Fact]
    public void Should_ReturnNull_When_NameIsNotTaken()
    {
        Assert.Null(_engine.ValidateNameIsUnique("Food", ["Rent", "Travel"]));
    }

    [Fact]
    public void Should_ReturnNull_When_UserHasNoOtherCategories()
    {
        Assert.Null(_engine.ValidateNameIsUnique("Food", []));
    }

    [Theory]
    [InlineData("Food")]
    [InlineData("food")]
    [InlineData("FOOD")]
    public void Should_ReturnDuplicateError_When_NameMatchesExistingIgnoringCase(string name)
    {
        var error = _engine.ValidateNameIsUnique(name, ["Rent", "Food"]);

        Assert.Equal($"A category named \"{name}\" already exists", error);
    }

    [Fact]
    public void Should_ReturnNull_When_NameDiffersOnlyByWhitespace()
    {
        // Mirrors the database index, which compares lower("Name") without trimming.
        Assert.Null(_engine.ValidateNameIsUnique("Food ", ["Food"]));
    }

    [Fact]
    public void Should_Throw_When_NameIsNull()
    {
        Assert.Throws<ArgumentNullException>(() => _engine.ValidateNameIsUnique(null!, ["Food"]));
    }

    [Fact]
    public void Should_Throw_When_ExistingNamesIsNull()
    {
        Assert.Throws<ArgumentNullException>(() => _engine.ValidateNameIsUnique("Food", null!));
    }

    [Fact]
    public void Should_ReturnTheUniquenessMessage_When_BuildingDuplicateNameError()
    {
        Assert.Equal(_engine.ValidateNameIsUnique("Food", ["Food"]), _engine.DuplicateNameError("Food"));
    }

    [Theory]
    [InlineData("Transfer", true)]
    [InlineData("Savings", false)]
    public void Should_AcceptTransferCategoryType(string categoryType, bool valid)
    {
        var category = new BudgetTracker.Domain.Models.Category { UserId = 1, Name = "Webull", CategoryType = categoryType };

        Assert.Equal(valid, _engine.ValidateCategory(category) is null);
    }

    [Fact]
    public void Should_ReturnTheInUseMessage_When_BuildingInUseError()
    {
        Assert.Equal(
            "This category still has transactions or budget plan lines. Move them to another category, then delete it.",
            _engine.InUseError());
    }
}
