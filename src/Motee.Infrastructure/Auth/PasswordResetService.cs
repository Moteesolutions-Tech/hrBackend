using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Motee.Application.Auth;
using Motee.Domain.Auth;
using Motee.Domain.Settings;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Auth;

internal sealed class PasswordResetService(
    MoteeDbContext dbContext,
    UserManager<ApplicationUser> userManager,
    IOtpService otpService,
    IRefreshTokenService refreshTokens,
    PasswordWriter passwords,
    ILogger<PasswordResetService> logger) : IPasswordResetService
{
    public async Task RequestAsync(string email, CancellationToken cancellationToken = default)
    {
        ApplicationUser? user = await FindAsync(email, cancellationToken);

        if (user is null)
        {
            // Returning quietly keeps "is this address registered?" unanswerable.
            logger.LogInformation("Password reset requested for an unknown address.");
            return;
        }

        await otpService.IssueAsync(user.Id, OtpPurpose.PasswordReset, cancellationToken);
    }

    public async Task<PasswordResetOutcome> ResetAsync(
        string email,
        string code,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        ApplicationUser? user = await FindAsync(email, cancellationToken);

        // An unknown address is reported exactly as a wrong code would be.
        if (user is null)
        {
            return PasswordResetOutcome.InvalidCode;
        }

        OtpAttemptOutcome verification = await otpService.VerifyAsync(
            user.Id, OtpPurpose.PasswordReset, code, cancellationToken);

        if (verification != OtpAttemptOutcome.Verified)
        {
            return verification switch
            {
                OtpAttemptOutcome.Expired => PasswordResetOutcome.Expired,
                OtpAttemptOutcome.LockedOut => PasswordResetOutcome.LockedOut,
                OtpAttemptOutcome.AlreadyUsed => PasswordResetOutcome.AlreadyUsed,
                _ => PasswordResetOutcome.InvalidCode,
            };
        }

        // The verified OTP already proves control of the mailbox, so Identity's own
        // reset token would be a second proof of the same thing. The password is set
        // directly instead, by the same writer that changing a password while signed in
        // goes through — the validator pass, the history trimming and the stamp rotation
        // are the same work whatever established who this is.
        PasswordWrite written = await passwords.SetAsync(user, newPassword, cancellationToken);

        if (!written.Succeeded)
        {
            // Reuse reported distinctly. The password may be perfectly strong, and
            // "choose a stronger one" is advice somebody cannot act on when the real
            // problem is that they have used it before.
            return written.Outcome == PasswordWriteOutcome.PreviouslyUsed
                ? PasswordResetOutcome.PreviouslyUsed
                : PasswordResetOutcome.WeakPassword;
        }

        // A reset is the response to a suspected compromise, so every existing
        // session ends — otherwise whoever prompted it keeps their access.
        await refreshTokens.RevokeAllAsync(user.Id, cancellationToken);

        // Resetting a password proves control of the mailbox, so an account still
        // waiting on verification becomes confirmed here.
        if (!user.EmailConfirmed)
        {
            user.EmailConfirmed = true;
            await userManager.UpdateAsync(user);
        }

        return PasswordResetOutcome.Succeeded;
    }

    private Task<ApplicationUser?> FindAsync(string email, CancellationToken cancellationToken)
    {
        string normalised = userManager.NormalizeEmail(email.Trim());

        return dbContext.Users
            .FirstOrDefaultAsync(user => user.NormalizedEmail == normalised, cancellationToken);
    }
}
