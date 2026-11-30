using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Interfaces.Engines;

namespace BudgetTracker.Domain.Engines;

public class UserEngine : IUserEngine
{
    /// <summary>The provisioning failure when the user cap is reached; the request pipeline turns it into a 403.</summary>
    public const string SignUpsClosedMessage = "Sign-ups are closed right now.";

    public Result ValidateProvisioning(string sub, int userCount, int maxUsers)
    {
        if (string.IsNullOrWhiteSpace(sub))
            return Result.Failure("Cognito sub claim is required");

        return IsSignUpOpen(userCount, maxUsers) ? Result.Success() : Result.Failure(SignUpsClosedMessage);
    }

    public bool IsSignUpOpen(int userCount, int maxUsers) => userCount < maxUsers;
}
