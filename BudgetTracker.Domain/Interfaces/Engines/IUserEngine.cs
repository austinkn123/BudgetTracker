using BudgetTracker.Domain.Common;

namespace BudgetTracker.Domain.Interfaces.Engines;

public interface IUserEngine
{
    /// <summary>Whether a new user may be provisioned, given how many users exist and the cap.</summary>
    Result ValidateProvisioning(string sub, int userCount, int maxUsers);

    /// <summary>True while there is room for another user.</summary>
    bool IsSignUpOpen(int userCount, int maxUsers);
}
