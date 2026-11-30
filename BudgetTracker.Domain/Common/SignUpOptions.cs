namespace BudgetTracker.Domain.Common;

/// <summary>
/// Configuration bound from the "SignUp" section. On Lambda, <c>/budgettracker/SignUp/MaxUsers</c> in SSM overrides
/// the default; it is read at cold start (deploy/README.md, "Sign-up").
/// </summary>
public class SignUpOptions
{
    public const string SectionName = "SignUp";

    /// <summary>The most app users there can be. Once reached, new sign-ins get no profile and see "sign-ups are closed".</summary>
    public int MaxUsers { get; set; } = 50;
}
