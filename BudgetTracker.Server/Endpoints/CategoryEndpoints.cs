using BudgetTracker.Domain.Interfaces.Managers;
using BudgetTracker.Domain.Interfaces.Utilities;
using BudgetTracker.Domain.Models;
using BudgetTracker.Server.Utilities;
using Microsoft.AspNetCore.Mvc;

namespace BudgetTracker.Server.Endpoints;

/// <summary>
/// Body of a category create or update. Only these fields bind: a body is never bound to the <see cref="Category"/>
/// entity, so nested objects (<c>transactions</c>, <c>user</c>) can't ride along into EF's insert. <see cref="Id"/> is
/// read by update only, which checks it against the route. A null <see cref="PlaidCategoryPrimary"/> means "not
/// supplied" on update (keep it); an empty string clears it.
/// </summary>
public sealed record CategoryRequest
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string CategoryType { get; init; } = "Expense";
    public string? PlaidCategoryPrimary { get; init; }
}

public static class CategoryEndpoints
{
    public static IEndpointRouteBuilder MapCategoryEndpoints(this IEndpointRouteBuilder categoryGroup)
    {
        categoryGroup.MapGet("/", async (ICategoryManager manager, ICurrentUserProvider currentUser) =>
        {
            var result = await manager.GetByUserIdAsync(currentUser.UserId);
            return Results.Ok(result.Value);
        });

        categoryGroup.MapGet("/usage", GetUsageAsync);

        categoryGroup.MapGet("/{id}", async (int id, ICategoryManager manager, ICurrentUserProvider currentUser) =>
        {
            var result = await manager.GetByIdAsync(id, currentUser.UserId);
            return result.IsSuccess ? Results.Ok(result.Value) : Results.NotFound();
        });

        categoryGroup.MapPost("/", CreateAsync);

        categoryGroup.MapPut("/{id}", UpdateAsync);

        categoryGroup.MapDelete("/{id}", DeleteAsync);

        return categoryGroup;
    }

    /// <summary>
    /// <c>DELETE /api/categories/{id}</c> — deletes one of the current user's categories. 204 on success; 404 when it
    /// does not exist; 400 with <c>{ error }</c> when transactions, plan lines or rules still use it, so the client can
    /// show the reason instead of a generic failure.
    /// </summary>
    /// <param name="id">The category to delete.</param>
    /// <param name="manager">Category workflow.</param>
    /// <param name="currentUser">The authenticated user.</param>
    /// <returns>The HTTP result.</returns>
    public static async Task<IResult> DeleteAsync(int id, ICategoryManager manager, ICurrentUserProvider currentUser)
    {
        var result = await manager.DeleteAsync(id, currentUser.UserId);
        if (result.IsSuccess)
            return Results.NoContent();

        return result.Error == "Category not found"
            ? Results.NotFound()
            : Results.BadRequest(new { error = result.Error });
    }

    /// <summary>
    /// <c>GET /api/categories/usage?since=</c> — per category with at least one of the user's transactions:
    /// <c>{ categoryId, transactionCount, inflowSince, outflowSince }</c>. The count is all-time; the flows sum positive
    /// and negative amounts dated on or after <paramref name="since"/>. 400 with <c>{ error }</c> when since is missing.
    /// </summary>
    /// <param name="since">ISO date-time the flow sums start at (inclusive). Required. Any zone suffix is ignored.</param>
    /// <param name="manager">Category workflow.</param>
    /// <param name="currentUser">The authenticated user.</param>
    /// <returns>The HTTP result.</returns>
    public static async Task<IResult> GetUsageAsync(DateTime? since, ICategoryManager manager, ICurrentUserProvider currentUser)
    {
        if (since is not DateTime start)
            return Results.BadRequest(new { error = "since is required (ISO date-time)" });

        var result = await manager.GetUsageAsync(currentUser.UserId, WallClock.Unzoned(start));
        return Results.Ok(result.Value);
    }

    /// <summary>
    /// <c>POST /api/categories</c> — creates a category for the current user. 201 on success; 400 with <c>{ error }</c>
    /// on a validation failure such as a duplicate name.
    /// </summary>
    /// <param name="request">The category to create. Any id in it is ignored.</param>
    /// <param name="manager">Category workflow.</param>
    /// <param name="currentUser">The authenticated user.</param>
    /// <returns>The HTTP result.</returns>
    public static async Task<IResult> CreateAsync(
        [FromBody] CategoryRequest request,
        ICategoryManager manager,
        ICurrentUserProvider currentUser)
    {
        var category = ToCategory(request with { Id = 0 }, currentUser.UserId);
        var result = await manager.CreateAsync(category);
        return result.IsSuccess
            ? Results.Created($"/api/categories/{result.Value}", category)
            : Results.BadRequest(new { error = result.Error });
    }

    /// <summary>
    /// <c>PUT /api/categories/{id}</c> — updates one of the current user's categories. 200 on success; 404 when the
    /// category does not exist; 400 with <c>{ error }</c> on a validation failure such as a duplicate name.
    /// </summary>
    /// <param name="id">The route id; must match <paramref name="request"/>.Id.</param>
    /// <param name="request">The updated category.</param>
    /// <param name="manager">Category workflow.</param>
    /// <param name="currentUser">The authenticated user.</param>
    /// <returns>The HTTP result.</returns>
    public static async Task<IResult> UpdateAsync(
        int id,
        [FromBody] CategoryRequest request,
        ICategoryManager manager,
        ICurrentUserProvider currentUser)
    {
        if (id != request.Id)
            return Results.BadRequest(new { error = "ID mismatch" });

        var category = ToCategory(request, currentUser.UserId);
        var result = await manager.UpdateAsync(category);
        if (result.IsSuccess)
            return Results.Ok(category);

        return result.Error == "Category not found"
            ? Results.NotFound()
            : Results.BadRequest(new { error = result.Error });
    }

    /// <summary>A fresh entity from the request's plain fields; the owner always comes from the signed-in user.</summary>
    private static Category ToCategory(CategoryRequest request, int userId) => new()
    {
        Id = request.Id,
        UserId = userId,
        Name = request.Name,
        CategoryType = request.CategoryType,
        PlaidCategoryPrimary = request.PlaidCategoryPrimary,
    };
}
