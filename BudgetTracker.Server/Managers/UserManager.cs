using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Interfaces.Accessors;
using BudgetTracker.Domain.Interfaces.Engines;
using BudgetTracker.Domain.Interfaces.Managers;
using BudgetTracker.Domain.Models;
using Microsoft.Extensions.Options;

namespace BudgetTracker.Server.Managers;

public class UserManager(IUserEngine engine, IUserAccessor accessor, IOptions<SignUpOptions> signUp) : IUserManager
{
    public async Task<Result<User>> GetByIdAsync(int id)
    {
        var user = await accessor.GetByIdAsync(id);
        return user is not null
            ? Result<User>.Success(user)
            : Result<User>.Failure("User not found");
    }

    public async Task<Result<int>> GetOrProvisionByCognitoSubAsync(string sub)
    {
        var existingUser = await accessor.GetByCognitoSubAsync(sub);
        if (existingUser is not null)
            return Result<int>.Success(existingUser.Id);

        // ponytail: count-then-insert, so two first sign-ins at the same moment can land one over the cap. Fine at 50.
        var validationResult = engine.ValidateProvisioning(sub, await accessor.CountAsync(), signUp.Value.MaxUsers);
        if (!validationResult.IsSuccess)
            return Result<int>.Failure(validationResult.Error!);

        var newUser = new User { CognitoSub = sub };

        var userId = await accessor.CreateAsync(newUser);
        return Result<int>.Success(userId);
    }

    public async Task<bool> IsSignUpOpenAsync() =>
        engine.IsSignUpOpen(await accessor.CountAsync(), signUp.Value.MaxUsers);
}
