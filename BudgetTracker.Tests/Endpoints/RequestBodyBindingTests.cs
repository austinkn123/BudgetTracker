using System.Net;
using System.Reflection;
using System.Text;
using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Interfaces.Managers;
using BudgetTracker.Domain.Interfaces.Utilities;
using BudgetTracker.Domain.Models;
using BudgetTracker.Server.Endpoints;
using BudgetTracker.Server.Services;
using BudgetTracker.Tests.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;

namespace BudgetTracker.Tests.Endpoints;

/// <summary>
/// Over-posting: a request body must never reach EF as an entity graph. Binding <see cref="Category"/> or
/// <see cref="BudgetPlan"/> straight from JSON let a signed-in user nest <c>transactions</c>, <c>category</c> or
/// <c>user</c> objects that EF then inserted, e.g. a transaction in another user's account. These post the attack
/// bodies through the real JSON binding and check that only the plain fields reach the manager.
/// </summary>
public class RequestBodyBindingTests
{
    private const int CurrentUserId = 7;
    private const int VictimUserId = 1;

    private readonly Mock<ICurrentUserProvider> _currentUser = new();

    public RequestBodyBindingTests()
    {
        _currentUser.SetupGet(u => u.UserId).Returns(CurrentUserId);
    }

    [Theory]
    [InlineData("POST", "/api/categories")]
    [InlineData("PUT", "/api/categories/8")]
    public async Task Should_DropNestedObjectsAndBodyUserId_When_ACategoryBodyCarriesThem(string method, string path)
    {
        Category? received = null;
        var manager = new Mock<ICategoryManager>();
        manager.Setup(m => m.CreateAsync(It.IsAny<Category>()))
            .Callback<Category>(c => received = c).ReturnsAsync(Result<int>.Success(8));
        manager.Setup(m => m.UpdateAsync(It.IsAny<Category>()))
            .Callback<Category>(c => received = c).ReturnsAsync(Result<bool>.Success(true));
        await using var host = await StartHostAsync(app => app.MapGroup("/api/categories").MapCategoryEndpoints(), manager.Object);

        var response = await SendAsync(host, method, path, $$"""
            {
              "id": 8, "userId": {{VictimUserId}}, "name": "Groceries", "categoryType": "Expense", "plaidCategoryPrimary": "FOOD_AND_DRINK",
              "user": { "id": {{VictimUserId}}, "cognitoSub": "planted" },
              "transactions": [ { "accountId": 1, "amount": -4999.99, "payee": "FAKE CHARGE", "transactionType": "Expense" } ],
              "budgetPlanEntries": [ { "budgetPlanId": 1, "amount": 1 } ]
            }
            """);

        Assert.True(response.IsSuccessStatusCode, $"{method} {path} answered {(int)response.StatusCode}");
        Assert.NotNull(received);
        Assert.Equal(method == "POST" ? 0 : 8, received.Id);
        Assert.Equal(CurrentUserId, received.UserId);
        Assert.Equal("Groceries", received.Name);
        Assert.Equal("Expense", received.CategoryType);
        Assert.Equal("FOOD_AND_DRINK", received.PlaidCategoryPrimary);
        Assert.Null(received.User);
        Assert.Empty(received.Transactions);
        Assert.Empty(received.BudgetPlanEntries);
    }

    [Theory]
    [InlineData("POST", "/api/budget-plans")]
    [InlineData("PUT", "/api/budget-plans/3")]
    public async Task Should_DropNestedObjectsAndBodyUserId_When_ABudgetPlanBodyCarriesThem(string method, string path)
    {
        BudgetPlan? received = null;
        var manager = new Mock<IBudgetPlanManager>();
        manager.Setup(m => m.CreateAsync(It.IsAny<BudgetPlan>(), CurrentUserId))
            .Callback<BudgetPlan, int>((p, _) => received = p).ReturnsAsync(Result<int>.Success(3));
        manager.Setup(m => m.GetByIdAsync(3, CurrentUserId)).ReturnsAsync(() => Result<BudgetPlan>.Success(received!));
        manager.Setup(m => m.UpdateAsync(It.IsAny<BudgetPlan>(), CurrentUserId))
            .Callback<BudgetPlan, int>((p, _) => received = p).ReturnsAsync(Result<bool>.Success(true));
        await using var host = await StartHostAsync(app => app.MapGroup("/api/budget-plans").MapBudgetPlanEndpoints(), manager.Object);

        var response = await SendAsync(host, method, path, $$"""
            {
              "id": 3, "userId": {{VictimUserId}}, "name": "Baseline", "planMonth": "2026-12-01", "netIncomeMonthly": 5000, "isActive": true,
              "user": { "cognitoSub": "planted" },
              "entries": [ {
                "id": 11, "budgetPlanId": 99, "categoryId": 4, "lineType": "Expense", "bucket": "Core", "cadence": "Monthly",
                "amount": 120.50, "isStressFactor": true, "notes": "rent", "sortOrder": 2,
                "budgetPlan": { "userId": {{VictimUserId}}, "name": "planted" },
                "category": { "userId": {{VictimUserId}}, "name": "Planted", "transactions": [ { "accountId": 1, "amount": -1 } ] }
              } ]
            }
            """);

        Assert.True(response.IsSuccessStatusCode, $"{method} {path} answered {(int)response.StatusCode}");
        // A new plan and its lines never take ids from the body; an update keeps them to match existing lines.
        var isCreate = method == "POST";
        Assert.NotNull(received);
        Assert.Equal(isCreate ? 0 : 3, received.Id);
        Assert.Equal(CurrentUserId, received.UserId);
        Assert.Equal("Baseline", received.Name);
        Assert.Equal(new DateTime(2026, 12, 1), received.PlanMonth);
        Assert.Equal(5000m, received.NetIncomeMonthly);
        Assert.True(received.IsActive);
        Assert.Null(received.User);

        var entry = Assert.Single(received.Entries);
        Assert.Equal(isCreate ? 0 : 11, entry.Id);
        Assert.Equal(4, entry.CategoryId);
        Assert.Equal("Expense", entry.LineType);
        Assert.Equal("Core", entry.Bucket);
        Assert.Equal("Monthly", entry.Cadence);
        Assert.Equal(120.50m, entry.Amount);
        Assert.True(entry.IsStressFactor);
        Assert.Equal("rent", entry.Notes);
        Assert.Equal(2, entry.SortOrder);
        Assert.Null(entry.Category);
        Assert.Null(entry.BudgetPlan);
        Assert.Equal(0, entry.BudgetPlanId);
    }

    [Fact]
    public async Task Should_BindNoDomainEntity_When_AnyEndpointTakesARequestBody()
    {
        // Every handler the real Program.cs maps, so a future endpoint that binds an entity fails here too.
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(Environments.Production);
            builder.UseSetting("ConnectionStrings:BudgetTrackerConnection", "Host=unused.invalid;Database=unused");
            builder.ConfigureTestServices(services =>
            {
                foreach (var hosted in services.Where(d =>
                             d.ImplementationType == typeof(PlaidSyncSweepService) ||
                             d.ImplementationType == typeof(WebullCloseSnapshotService)).ToList())
                    services.Remove(hosted);
            });
        });

        var handlers = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .Select(e => e.Metadata.GetMetadata<MethodInfo>())
            .OfType<MethodInfo>()
            .ToList();

        Assert.NotEmpty(handlers);
        var offenders = handlers
            .SelectMany(h => h.GetParameters().Select(p => (Handler: h, Parameter: p)))
            .Where(x => IsDomainModel(x.Parameter.ParameterType))
            .Select(x => $"{x.Handler.DeclaringType?.Name}.{x.Handler.Name}({x.Parameter.ParameterType.Name} {x.Parameter.Name})")
            .ToList();

        Assert.True(offenders.Count == 0, "Bind a request record, not an entity: " + string.Join(", ", offenders));
    }

    private static bool IsDomainModel(Type type)
    {
        var element = type.IsArray ? type.GetElementType()! : Nullable.GetUnderlyingType(type) ?? type;
        if (element.IsGenericType)
            return element.GetGenericArguments().Any(IsDomainModel);
        return element.Namespace == typeof(Category).Namespace && element.IsClass;
    }

    private async Task<ObservabilityTestHost> StartHostAsync<TManager>(Action<WebApplication> map, TManager manager)
        where TManager : class =>
        await ObservabilityTestHost.StartAsync(map, builder =>
        {
            builder.Services.AddScoped(_ => _currentUser.Object);
            builder.Services.AddScoped(_ => manager);
        });

    private static async Task<HttpResponseMessage> SendAsync(ObservabilityTestHost host, string method, string path, string json)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(ObservabilityTestHost.TestUserHeader, "cognito-sub-7");
        return await host.Client.SendAsync(request);
    }
}
