using System.Reflection;
using System.Text.Json.Serialization;
using BudgetTracker.Domain.Data;
using BudgetTracker.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace BudgetTracker.Tests.Data;

/// <summary>
/// Entities double as API responses, and EF fills their navigations from whatever the DbContext is tracking. A
/// navigation the JSON writer follows can then loop (Category → User → Categories → …) and turn a saved write into a
/// 500, or pull rows into a response nobody asked for. So every navigation is [JsonIgnore] unless it is a child list an
/// endpoint returns on purpose; those only point down, so they can't loop.
/// </summary>
public class JsonNavigationTests
{
    /// <summary>Child lists that are part of a response. Each must point from parent to child.</summary>
    private static readonly HashSet<(Type, string)> ReturnedOnPurpose =
    [
        (typeof(BudgetPlan), nameof(BudgetPlan.Entries)),
    ];

    private static IEnumerable<(Type Owner, PropertyInfo Property, bool PointsDown)> Navigations()
    {
        using var context = new BudgetTrackerDbContext(
            new DbContextOptionsBuilder<BudgetTrackerDbContext>().UseInMemoryDatabase(nameof(JsonNavigationTests)).Options);

        foreach (var entity in context.Model.GetEntityTypes())
        foreach (var navigation in entity.GetNavigations())
        {
            if (navigation.PropertyInfo is { } property)
                yield return (entity.ClrType, property, !navigation.IsOnDependent);
        }
    }

    [Fact]
    public void Should_FindTheModelsNavigations() => Assert.True(Navigations().Count() > 10);

    [Fact]
    public void Should_KeepEveryNavigationOutOfJson_UnlessAResponseReturnsIt()
    {
        var written = Navigations()
            .Where(n => !ReturnedOnPurpose.Contains((n.Owner, n.Property.Name)))
            .Where(n => n.Property.GetCustomAttribute<JsonIgnoreAttribute>() is null)
            .Select(n => $"{n.Owner.Name}.{n.Property.Name}")
            .ToList();

        Assert.True(written.Count == 0, $"Add [JsonIgnore] to: {string.Join(", ", written)}");
    }

    [Fact]
    public void Should_OnlyReturnChildListsThatPointDown()
    {
        var returned = Navigations().Where(n => ReturnedOnPurpose.Contains((n.Owner, n.Property.Name))).ToList();

        Assert.Equal(ReturnedOnPurpose.Count, returned.Count);
        Assert.All(returned, n => Assert.True(n.PointsDown, $"{n.Owner.Name}.{n.Property.Name} points up"));
        Assert.All(returned, n => Assert.Null(n.Property.GetCustomAttribute<JsonIgnoreAttribute>()));
    }
}
