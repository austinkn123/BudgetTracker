using BudgetTracker.Domain.Engines;

namespace BudgetTracker.Tests.Engines;

public class UserEngineTests
{
    private readonly UserEngine _sut = new();

    [Theory]
    [InlineData(0, 50, true)]
    [InlineData(49, 50, true)]
    [InlineData(50, 50, false)]
    [InlineData(51, 50, false)]
    [InlineData(0, 0, false)]
    public void IsSignUpOpen_OnlyBelowTheCap(int users, int max, bool open) =>
        Assert.Equal(open, _sut.IsSignUpOpen(users, max));

    [Fact]
    public void ValidateProvisioning_AtTheCap_FailsWithSignUpsClosed()
    {
        var result = _sut.ValidateProvisioning("sub-1", userCount: 50, maxUsers: 50);

        Assert.False(result.IsSuccess);
        Assert.Equal(UserEngine.SignUpsClosedMessage, result.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void ValidateProvisioning_BlankSub_Fails(string sub) =>
        Assert.False(_sut.ValidateProvisioning(sub, userCount: 0, maxUsers: 50).IsSuccess);

    [Fact]
    public void ValidateProvisioning_BelowTheCap_Succeeds() =>
        Assert.True(_sut.ValidateProvisioning("sub-1", userCount: 49, maxUsers: 50).IsSuccess);
}
