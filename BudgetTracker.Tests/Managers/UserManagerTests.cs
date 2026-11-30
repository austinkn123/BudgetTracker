using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Engines;
using BudgetTracker.Domain.Interfaces.Accessors;
using BudgetTracker.Domain.Models;
using BudgetTracker.Server.Managers;
using Microsoft.Extensions.Options;
using Moq;

namespace BudgetTracker.Tests.Managers;

public class UserManagerTests
{
    private readonly Mock<IUserAccessor> _accessor = new(MockBehavior.Strict);

    private UserManager BuildSut(int maxUsers = 50) =>
        new(new UserEngine(), _accessor.Object, Options.Create(new SignUpOptions { MaxUsers = maxUsers }));

    [Fact]
    public async Task GetOrProvision_ExistingUser_ReturnsItEvenWhenTheCapIsReached()
    {
        _accessor.Setup(a => a.GetByCognitoSubAsync("sub-1")).ReturnsAsync(new User { Id = 7, CognitoSub = "sub-1" });

        var result = await BuildSut(maxUsers: 0).GetOrProvisionByCognitoSubAsync("sub-1");

        Assert.Equal(7, result.Value);
        _accessor.Verify(a => a.CountAsync(), Times.Never);
    }

    [Fact]
    public async Task GetOrProvision_NewUserBelowTheCap_CreatesThem()
    {
        _accessor.Setup(a => a.GetByCognitoSubAsync("sub-new")).ReturnsAsync((User?)null);
        _accessor.Setup(a => a.CountAsync()).ReturnsAsync(49);
        _accessor.Setup(a => a.CreateAsync(It.Is<User>(u => u.CognitoSub == "sub-new"))).ReturnsAsync(50);

        var result = await BuildSut().GetOrProvisionByCognitoSubAsync("sub-new");

        Assert.Equal(50, result.Value);
    }

    [Fact]
    public async Task GetOrProvision_NewUserAtTheCap_FailsWithoutCreating()
    {
        _accessor.Setup(a => a.GetByCognitoSubAsync("sub-new")).ReturnsAsync((User?)null);
        _accessor.Setup(a => a.CountAsync()).ReturnsAsync(50);

        var result = await BuildSut().GetOrProvisionByCognitoSubAsync("sub-new");

        Assert.Equal(UserEngine.SignUpsClosedMessage, result.Error);
        _accessor.Verify(a => a.CreateAsync(It.IsAny<User>()), Times.Never);
    }

    [Theory]
    [InlineData(49, true)]
    [InlineData(50, false)]
    public async Task IsSignUpOpen_ComparesTheUserCountWithTheCap(int users, bool open)
    {
        _accessor.Setup(a => a.CountAsync()).ReturnsAsync(users);

        Assert.Equal(open, await BuildSut().IsSignUpOpenAsync());
    }
}
