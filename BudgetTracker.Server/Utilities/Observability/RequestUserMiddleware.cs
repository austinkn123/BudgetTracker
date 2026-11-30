using BudgetTracker.Domain.Interfaces.Utilities;
using BudgetTracker.Server.Utilities;
using Microsoft.AspNetCore.Authorization;

namespace BudgetTracker.Server.Utilities.Observability;

/// <summary>
/// Adds the internal UserId to the request's <see cref="RequestLogScope"/> once authentication has run. Uses
/// <see cref="ICurrentUserProvider"/> (scoped, so endpoints reuse the resolved user) and never the Cognito sub.
/// A user that cannot be resolved is left out of the scope; the request carries on unchanged. Anonymous endpoints
/// (e.g. <c>/health</c>) are skipped even when a token is sent, so they never touch the database. A new account
/// past the user cap is stopped here with a 403, so no endpoint runs for it.
/// </summary>
public sealed class RequestUserMiddleware(RequestDelegate next, ILogger<RequestUserMiddleware> logger)
{
    /// <summary>Runs the middleware for one request.</summary>
    /// <param name="context">The current request.</param>
    /// <returns>A task that completes when the rest of the pipeline has run.</returns>
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.User.Identity?.IsAuthenticated == true
            && context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is null
            && RequestLogScope.For(context) is { } scope
            && context.RequestServices.GetService<ICurrentUserProvider>() is { } currentUser)
        {
            try
            {
                scope.UserId = currentUser.UserId;
            }
            catch (SignUpsClosedException ex)
            {
                await Results.Problem(title: "Sign-ups are closed", detail: ex.Message, statusCode: StatusCodes.Status403Forbidden)
                    .ExecuteAsync(context);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Only the type: provisioning messages can echo claim values. The endpoint surfaces the real failure.
                logger.UserLookupFailed(ex.GetType().Name);
            }
        }

        await next(context);
    }
}
