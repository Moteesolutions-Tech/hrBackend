using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Tenancy;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Auth;

internal sealed class PasswordChangeService(
    MoteeDbContext dbContext,
    UserManager<ApplicationUser> userManager,
    IRefreshTokenService refreshTokens,
    ISessionIssuer sessionIssuer,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    PasswordWriter passwords) : IPasswordChangeService
{
    public async Task<PasswordChangeResult> ChangeAsync(
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(requestContext.UserId, out Guid userId))
        {
            return PasswordChangeResult.Failed(PasswordChangeOutcome.NotSignedIn);
        }

        ApplicationUser? user = await dbContext.Users
            .FirstOrDefaultAsync(candidate => candidate.Id == userId, cancellationToken);

        if (user is null)
        {
            return PasswordChangeResult.Failed(PasswordChangeOutcome.NotSignedIn);
        }

        // Knowing the current password is the whole of what authorises this. Without it,
        // an access token left open on a shared machine is a password change.
        if (!await userManager.CheckPasswordAsync(user, currentPassword))
        {
            return PasswordChangeResult.Failed(PasswordChangeOutcome.WrongPassword);
        }

        // Refused whatever the reuse policy says. With no history kept the validator
        // allows the current password straight back - correctly, because "prevent reuse
        // of the last five" is off - but submitting the password you already have is not
        // a change, and reporting it as one would have somebody believe their other
        // devices had been signed out when nothing happened at all.
        if (string.Equals(currentPassword, newPassword, StringComparison.Ordinal))
        {
            return PasswordChangeResult.Failed(PasswordChangeOutcome.SameAsCurrent);
        }

        PasswordWrite written = await passwords.SetAsync(user, newPassword, cancellationToken);

        if (!written.Succeeded)
        {
            return PasswordChangeResult.Failed(
                written.Outcome switch
                {
                    PasswordWriteOutcome.PreviouslyUsed => PasswordChangeOutcome.PreviouslyUsed,
                    _ => PasswordChangeOutcome.WeakPassword,
                },
                written.Refusal);
        }

        // Every session on the account, this one included.
        //
        // Changing a password is frequently the response to somebody else knowing it, and
        // leaving their sessions alive would defeat the act. The device that made the
        // change gets a replacement below, which is what "signs your other devices out"
        // means from where the person is sitting.
        await refreshTokens.RevokeAllAsync(user.Id, cancellationToken);

        // Null where the request carries no company - which an authenticated caller
        // always does - or where the account has no usable membership there. The
        // password is changed either way, so this is not a refusal: the caller is simply
        // signed out along with everybody else and signs back in with the new password.
        IssuedSession? session = currentTenant.TenantId is Guid tenantId
            ? await sessionIssuer.IssueAsync(
                user.Id, tenantId, requestContext.IpAddress, cancellationToken)
            : null;

        return new PasswordChangeResult
        {
            Outcome = PasswordChangeOutcome.Succeeded,
            Session = session,
        };
    }
}
