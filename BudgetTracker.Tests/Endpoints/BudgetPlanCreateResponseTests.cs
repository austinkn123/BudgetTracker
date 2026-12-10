using System.Text.Json;
using System.Text.Json.Serialization;
using BudgetTracker.Domain.Accessors;
using BudgetTracker.Domain.Data;
using BudgetTracker.Domain.Engines;
using BudgetTracker.Domain.Interfaces.Accessors;
using BudgetTracker.Domain.Interfaces.Utilities;
using BudgetTracker.Server.Endpoints;
using BudgetTracker.Server.Managers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace BudgetTracker.Tests.Endpoints;

/// <summary>
/// Create runs through the real manager and accessor, then the 201 is written as JSON the way the host writes it.
/// Mocked managers can't catch this: once EF saves a plan with lines, each line points back at the plan, and writing
/// that graph threw after the plan was already saved, so the client got a 500 and its retry hit the duplicate name.
/// </summary>
public class BudgetPlanCreateResponseTests : IDisposable
{
    private const int UserId = 5;

    private readonly BudgetTrackerDbContext _context = new(
        new DbContextOptionsBuilder<BudgetTrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private readonly Mock<ICurrentUserProvider> _currentUser = new();
    private readonly Mock<IDataVersionAccessor> _dataVersion = new();

    public BudgetPlanCreateResponseTests()
    {
        _currentUser.SetupGet(u => u.UserId).Returns(UserId);
        _dataVersion.Setup(d => d.BumpAsync(It.IsAny<int>())).ReturnsAsync(true);
    }

    public void Dispose() => _context.Dispose();

    private BudgetPlanManager BuildManager() =>
        new(new BudgetPlanEngine(), new BudgetPlanAccessor(_context), _dataVersion.Object);

    private static BudgetPlanRequest PlanWithLines() => new()
    {
        Name = "My budget",
        PlanMonth = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
        NetIncomeMonthly = 5000m,
        IsActive = true,
        Entries =
        [
            new BudgetPlanEntryRequest { LineType = "Expense", Bucket = "Core", Cadence = "Monthly", Amount = 1800m, Notes = "Rent" },
            new BudgetPlanEntryRequest { LineType = "Expense", Bucket = "Buffer", Cadence = "Monthly", Amount = 300m, SortOrder = 1 },
        ],
    };

    /// <summary>Writes the result to a response body the way the host does, with the host's JSON options.</summary>
    private static async Task<(int Status, string? Location, JsonDocument Body)> ExecuteAsync(IResult result)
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
        return (httpContext.Response.StatusCode, httpContext.Response.Headers.Location, await JsonDocument.ParseAsync(body));
    }

    [Fact]
    public async Task Should_Return201WithSavedPlan_When_CreatingAPlanWithLines()
    {
        var result = await BudgetPlanEndpoints.CreateAsync(PlanWithLines(), BuildManager(), _currentUser.Object);

        var (status, location, body) = await ExecuteAsync(result);

        Assert.Equal(StatusCodes.Status201Created, status);
        var root = body.RootElement;
        var id = root.GetProperty("id").GetInt32();
        Assert.True(id > 0);
        Assert.Equal("My budget", root.GetProperty("name").GetString());
        var entries = root.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.Equal(id, e.GetProperty("budgetPlanId").GetInt32()));
        Assert.Equal($"/api/budget-plans/{id}", location);
    }
}
