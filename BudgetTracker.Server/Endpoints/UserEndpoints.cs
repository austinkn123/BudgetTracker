using BudgetTracker.Domain.Interfaces.Managers;
using BudgetTracker.Domain.Interfaces.Utilities;

namespace BudgetTracker.Server.Endpoints;

public static class UserEndpoints
{
    public static IEndpointRouteBuilder MapUserEndpoints(this IEndpointRouteBuilder userGroup)
    {
        userGroup.MapGet("/me", async (ICurrentUserProvider currentUser, IUserManager manager) =>
        {
            var result = await manager.GetByIdAsync(currentUser.UserId);
            if (!result.IsSuccess)
                return Results.NotFound();

            var user = result.Value!;
            return Results.Ok(new UserProfile(user.Id, currentUser.Email, user.CreatedAt));
        });

        // Anonymous: the sign-up page asks before showing its form. Only a yes/no, never the count. Cached so a
        // stranger polling it can't keep the database awake; a stale "open" only means the sign-up itself is refused.
        userGroup.MapGet("/signup-status", async (IUserManager manager) =>
            Results.Ok(new { open = await manager.IsSignUpOpenAsync() }))
            .AllowAnonymous()
            .CacheOutput(policy => policy.Expire(TimeSpan.FromHours(1)));

        return userGroup;
    }
}
