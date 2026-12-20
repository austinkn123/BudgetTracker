using System.Text.Json;
using System.Text.Json.Serialization;
using BudgetTracker.Domain.Accessors;
using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Data;
using BudgetTracker.Domain.Engines;
using BudgetTracker.Domain.Interfaces.Accessors;
using BudgetTracker.Domain.Interfaces.Engines;
using BudgetTracker.Domain.Interfaces.Utilities;
using BudgetTracker.Server.Endpoints;
using BudgetTracker.Server.Managers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;

namespace BudgetTracker.Tests.Endpoints;

/// <summary>
/// A brand-new user whose very first request creates a category: provisioning and the create share one DbContext, as
/// they do in a request. The provisioned user stayed tracked, so EF linked the new category to it both ways and writing
/// the 201 threw a JSON cycle after the category was saved.
/// </summary>
public class CategoryCreateResponseTests : IDisposable
{
    private readonly BudgetTrackerDbContext _context = new(
        new DbContextOptionsBuilder<BudgetTrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    public void Dispose() => _context.Dispose();

    private async Task<int> ProvisionNewUserAsync()
    {
        var users = new UserManager(new UserEngine(), new UserAccessor(_context), Options.Create(new SignUpOptions()));
        var result = await users.GetOrProvisionByCognitoSubAsync("sub-brand-new");
        Assert.True(result.IsSuccess);
        return result.Value;
    }

    private CategoryManager BuildManager()
    {
        var dataVersion = new Mock<IDataVersionAccessor>();
        dataVersion.Setup(d => d.BumpAsync(It.IsAny<int>())).ReturnsAsync(true);
        return new CategoryManager(
            new CategoryEngine(),
            new CategoryAccessor(_context),
            Mock.Of<ITransactionAccessor>(),
            Mock.Of<IPlaidEngine>(),
            dataVersion.Object,
            Mock.Of<ICategoryRuleAccessor>(),
            Mock.Of<ICategoryRuleEngine>());
    }

    /// <summary>Writes the result to a response body the way the host does, with the host's JSON options.</summary>
    private static async Task<(int Status, JsonDocument Body)> ExecuteAsync(IResult result)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .Configure<JsonOptions>(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .BuildServiceProvider();
        var body = new MemoryStream();
        var httpContext = new DefaultHttpContext { RequestServices = services };
        httpContext.Response.Body = body;

        await result.ExecuteAsync(httpContext);

        body.Position = 0;
        return (httpContext.Response.StatusCode, await JsonDocument.ParseAsync(body));
    }

    [Fact]
    public async Task Should_Return201WithTheCategory_When_ItIsANewUsersFirstRequest()
    {
        var userId = await ProvisionNewUserAsync();
        var currentUser = new Mock<ICurrentUserProvider>();
        currentUser.SetupGet(u => u.UserId).Returns(userId);

        var result = await CategoryEndpoints.CreateAsync(
            new CategoryRequest { Name = "Pet food", CategoryType = "Expense" }, BuildManager(), currentUser.Object);
        var (status, body) = await ExecuteAsync(result);

        Assert.Equal(StatusCodes.Status201Created, status);
        Assert.Equal("Pet food", body.RootElement.GetProperty("name").GetString());
        Assert.Equal(userId, body.RootElement.GetProperty("userId").GetInt32());
        // The owner's row never rides along in a response.
        Assert.False(body.RootElement.TryGetProperty("user", out _));
    }

    [Fact]
    public async Task Should_LeaveNothingTracked_When_ProvisioningANewUser()
    {
        await ProvisionNewUserAsync();

        Assert.Empty(_context.ChangeTracker.Entries());
    }
}
