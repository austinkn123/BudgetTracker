using BudgetTracker.Domain.Interfaces.Managers;
using BudgetTracker.Domain.Interfaces.Utilities;
using BudgetTracker.Domain.Models;
using BudgetTracker.Server.Utilities;
using Microsoft.AspNetCore.Mvc;

namespace BudgetTracker.Server.Endpoints;

/// <summary>
/// Body of a budget plan create or update. Only these fields bind: a body is never bound to the
/// <see cref="BudgetPlan"/> entity, so nested objects (<c>user</c>, an entry's <c>category</c> or <c>budgetPlan</c>)
/// can't ride along into EF's insert. <see cref="Id"/> is read by update only, which checks it against the route.
/// </summary>
public sealed record BudgetPlanRequest
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public DateTime PlanMonth { get; init; }
    public decimal NetIncomeMonthly { get; init; }
    public bool IsActive { get; init; }
    public IReadOnlyList<BudgetPlanEntryRequest>? Entries { get; init; }
}

/// <summary>
/// One line of a <see cref="BudgetPlanRequest"/>. On update, a positive <see cref="Id"/> edits that line of the plan
/// and 0 adds one; on create every line is new. The monthly equivalent is derived, so it is not accepted.
/// </summary>
public sealed record BudgetPlanEntryRequest
{
    public int Id { get; init; }
    public int? CategoryId { get; init; }
    public string LineType { get; init; } = string.Empty;
    public string Bucket { get; init; } = string.Empty;
    public string Cadence { get; init; } = string.Empty;
    public decimal Amount { get; init; }
    public bool IsStressFactor { get; init; }
    public string? Notes { get; init; }
    public int SortOrder { get; init; }
}

public static class BudgetPlanEndpoints
{
    public static IEndpointRouteBuilder MapBudgetPlanEndpoints(this IEndpointRouteBuilder budgetPlanGroup)
    {
        budgetPlanGroup.MapGet("/", async (IBudgetPlanManager manager, ICurrentUserProvider currentUser) =>
        {
            var result = await manager.GetByUserIdAsync(currentUser.UserId);
            return Results.Ok(result.Value);
        });

        budgetPlanGroup.MapGet("/{id}", async (int id, IBudgetPlanManager manager, ICurrentUserProvider currentUser) =>
        {
            var result = await manager.GetByIdAsync(id, currentUser.UserId);
            return result.IsSuccess ? Results.Ok(result.Value) : Results.NotFound();
        });

        budgetPlanGroup.MapPost("/", CreateAsync);

        budgetPlanGroup.MapPut("/{id}", UpdateAsync);

        budgetPlanGroup.MapDelete("/{id}", async (int id, IBudgetPlanManager manager, ICurrentUserProvider currentUser, DateTime? today = null) =>
        {
            var result = await manager.DeleteAsync(id, currentUser.UserId, WallClock.Unzoned(today));
            return result.IsSuccess ? Results.NoContent() : Results.NotFound(result.Error);
        });

        budgetPlanGroup.MapPost("/{id}/activate", ActivateAsync);

        return budgetPlanGroup;
    }

    /// <summary>
    /// <c>POST /api/budget-plans/{id}/activate</c> — makes the plan active in place of the ones it replaces, in one write,
    /// so a failure never leaves the user with no active plan. A plan for a later month leaves the current one active
    /// until it starts. 204 on success; 404 with <c>{ error }</c> when the plan
    /// does not exist for the user.
    /// </summary>
    /// <param name="id">The plan to activate.</param>
    /// <param name="manager">Budget plan workflow.</param>
    /// <param name="currentUser">The authenticated user.</param>
    /// <param name="today">The caller's local date (yyyy-MM-dd); used when within a day of UTC, else the UTC date.</param>
    /// <returns>The HTTP result.</returns>
    public static async Task<IResult> ActivateAsync(
        int id, IBudgetPlanManager manager, ICurrentUserProvider currentUser, DateTime? today = null)
    {
        var result = await manager.ActivateAsync(id, currentUser.UserId, WallClock.Unzoned(today));
        return result.IsSuccess ? Results.NoContent() : Results.NotFound(new { error = result.Error });
    }

    /// <summary>
    /// <c>POST /api/budget-plans</c> — creates a plan for the current user. 201 with the saved plan, as
    /// <c>GET /{id}</c> returns it; 400 with <c>{ error }</c> on a validation failure such as a duplicate name.
    /// </summary>
    /// <param name="request">The plan to create. Any plan or line ids in it are ignored.</param>
    /// <param name="manager">Budget plan workflow.</param>
    /// <param name="currentUser">The authenticated user.</param>
    /// <returns>The HTTP result.</returns>
    public static async Task<IResult> CreateAsync(
        [FromBody] BudgetPlanRequest request,
        IBudgetPlanManager manager,
        ICurrentUserProvider currentUser)
    {
        var budgetPlan = ToBudgetPlan(request, currentUser.UserId, isNew: true);
        var result = await manager.CreateAsync(budgetPlan, currentUser.UserId);
        if (!result.IsSuccess)
            return Results.BadRequest(new { error = result.Error });

        // The body is the plan as GET /{id} reads it back, never the graph EF just saved: after the insert each
        // line points back at the plan, and writing that cycle as JSON 500s a request whose plan was already saved.
        var saved = await manager.GetByIdAsync(result.Value, currentUser.UserId);
        return Results.Created($"/api/budget-plans/{result.Value}", saved.IsSuccess ? saved.Value : null);
    }

    /// <summary>
    /// <c>PUT /api/budget-plans/{id}</c> — updates one of the current user's plans. 200 on success; 404 when the plan
    /// does not exist; 400 with <c>{ error }</c> on a validation failure such as a duplicate name for the month.
    /// </summary>
    /// <param name="id">The route id; must match <paramref name="request"/>.Id.</param>
    /// <param name="request">The updated plan.</param>
    /// <param name="manager">Budget plan workflow.</param>
    /// <param name="currentUser">The authenticated user.</param>
    /// <returns>The HTTP result.</returns>
    public static async Task<IResult> UpdateAsync(
        int id,
        [FromBody] BudgetPlanRequest request,
        IBudgetPlanManager manager,
        ICurrentUserProvider currentUser)
    {
        if (id != request.Id)
            return Results.BadRequest(new { error = "ID mismatch" });

        var budgetPlan = ToBudgetPlan(request, currentUser.UserId, isNew: false);
        var result = await manager.UpdateAsync(budgetPlan, currentUser.UserId);
        if (result.IsSuccess)
            return Results.Ok(budgetPlan);

        return result.Error == "Budget plan not found"
            ? Results.NotFound(result.Error)
            : Results.BadRequest(new { error = result.Error });
    }

    /// <summary>
    /// A fresh entity graph from the request's plain fields; the owner always comes from the signed-in user. A new plan
    /// takes no ids from the body, so neither the plan nor its lines can claim an existing key.
    /// </summary>
    private static BudgetPlan ToBudgetPlan(BudgetPlanRequest request, int userId, bool isNew) => new()
    {
        Id = isNew ? 0 : request.Id,
        UserId = userId,
        Name = request.Name,
        PlanMonth = request.PlanMonth,
        NetIncomeMonthly = request.NetIncomeMonthly,
        IsActive = request.IsActive,
        Entries = (request.Entries ?? []).Select(entry => new BudgetPlanEntry
        {
            Id = isNew ? 0 : entry.Id,
            CategoryId = entry.CategoryId,
            LineType = entry.LineType,
            Bucket = entry.Bucket,
            Cadence = entry.Cadence,
            Amount = entry.Amount,
            IsStressFactor = entry.IsStressFactor,
            Notes = entry.Notes,
            SortOrder = entry.SortOrder,
        }).ToList(),
    };
}
