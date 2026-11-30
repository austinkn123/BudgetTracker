using BudgetTracker.Domain.Engines;
using BudgetTracker.Domain.Interfaces.Managers;
using BudgetTracker.Domain.Interfaces.Utilities;

namespace BudgetTracker.Server.Utilities;

public class CognitoCurrentUserProvider(IHttpContextAccessor contextAccessor, IUserManager userManager) : ICurrentUserProvider
{
    private int? _userId;
    private string? _cognitoSub;
    private string? _email;

    public int UserId
    {
        get
        {
            EnsureResolved();
            return _userId!.Value;
        }
    }

    public string CognitoSub
    {
        get
        {
            EnsureResolved();
            return _cognitoSub!;
        }
    }

    public string Email
    {
        get
        {
            EnsureResolved();
            return _email!;
        }
    }

    private void EnsureResolved()
    {
        if (_userId.HasValue)
            return;

        var context = contextAccessor.HttpContext ?? throw new InvalidOperationException("HttpContext is not available");
        var user = context.User;

        var sub = user.FindFirst("sub")?.Value ?? throw new InvalidOperationException("Cognito sub claim not found");
        var email = user.FindFirst("email")?.Value ?? throw new InvalidOperationException("Email claim not found");

        var result = userManager.GetOrProvisionByCognitoSubAsync(sub).GetAwaiter().GetResult();
        if (result.Error == UserEngine.SignUpsClosedMessage)
            throw new SignUpsClosedException();
        if (!result.IsSuccess)
            throw new InvalidOperationException($"Failed to provision user: {result.Error}");

        _userId = result.Value;
        _cognitoSub = sub;
        _email = email;
    }
}

/// <summary>A signed-in Cognito account has no profile and the user cap is reached. RequestUserMiddleware answers 403.</summary>
public sealed class SignUpsClosedException() : Exception(UserEngine.SignUpsClosedMessage);
