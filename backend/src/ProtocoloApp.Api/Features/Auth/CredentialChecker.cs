using Microsoft.AspNetCore.Identity;
using ProtocoloApp.Api.Shared.Data;

namespace ProtocoloApp.Api.Features.Auth;

/// <summary>
/// Checks an e-mail and password the same way everywhere the user types them (app login, OAuth authorization page): a
/// missing e-mail costs as much as a wrong password, a locked account answers like a wrong password, failures count towards
/// the lockout and a success resets the count.
/// </summary>
public sealed class CredentialChecker(UserManager<AppUser> users)
{
    // Verified against when the e-mail does not exist, so a miss costs as much as a wrong password.
    private static readonly AppUser DummyUser = new();
    private static string? _dummyHash;

    /// <summary>The user when the credentials are right and the account is not locked; otherwise null.</summary>
    public async Task<AppUser?> CheckAsync(string email, string password)
    {
        ArgumentNullException.ThrowIfNull(email);
        ArgumentNullException.ThrowIfNull(password);

        var user = await users.FindByEmailAsync(email);
        if (user is null)
        {
            _dummyHash ??= users.PasswordHasher.HashPassword(DummyUser, "dummy-password-for-timing");
            users.PasswordHasher.VerifyHashedPassword(DummyUser, _dummyHash, password);
            return null;
        }

        if (await users.IsLockedOutAsync(user))
            return null;

        if (!await users.CheckPasswordAsync(user, password))
        {
            await users.AccessFailedAsync(user);
            return null;
        }

        await users.ResetAccessFailedCountAsync(user);
        return user;
    }
}
