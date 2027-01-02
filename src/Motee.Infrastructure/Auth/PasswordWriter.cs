using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Motee.Domain.Auth;
using Motee.Domain.Settings;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Auth;

internal enum PasswordWriteOutcome
{
    Succeeded,

    // Refused by the company's strength requirements. The message says which.
    Weak,

    // Strong enough, and used before. Reported apart because "choose a stronger one" is
    // advice nobody can act on when that is not the problem.
    PreviouslyUsed,

    // Identity refused the update itself, which is not a thing the caller did.
    Failed,
}

internal readonly record struct PasswordWrite(PasswordWriteOutcome Outcome, string? Refusal)
{
    public bool Succeeded => Outcome == PasswordWriteOutcome.Succeeded;
}

// Setting an account's password, wherever the decision to set it was made.
//
// Extracted when changing a password while signed in arrived: it needs the same validator
// pass, the same history trimming and the same stamp rotation a reset does, and the one
// thing that must not happen is a second copy of the history arithmetic. That arithmetic
// is subtle — the password being replaced lives in users.password_hash and the validator
// checks it separately, so a policy of five is this table's four plus the current one —
// and two copies of it is how a reuse policy ends up applying to one route out of two.
//
// Deliberately knows nothing about why. No OTP, no current-password check, no sessions:
// the caller proves whatever it has to prove and this writes the result.
internal sealed class PasswordWriter(
    MoteeDbContext dbContext,
    UserManager<ApplicationUser> userManager,
    TimeProvider timeProvider)
{
    public async Task<PasswordWrite> SetAsync(
        ApplicationUser user,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        // Validated before anything is written, because RemovePassword/AddPassword would
        // leave the account with no password at all if the new one were rejected in
        // between. Every registered validator runs, which is what applies the company's
        // own policy — see TenantPasswordValidator.
        foreach (IPasswordValidator<ApplicationUser> validator in userManager.PasswordValidators)
        {
            IdentityResult validation = await validator.ValidateAsync(
                userManager, user, newPassword);

            if (!validation.Succeeded)
            {
                bool reuse = validation.Errors.Any(error =>
                    error.Code == Settings.TenantPasswordValidator.PreviouslyUsedCode);

                // The validator's own sentence, which names what this company requires.
                // "That password is not acceptable" is true and useless.
                return new PasswordWrite(
                    reuse ? PasswordWriteOutcome.PreviouslyUsed : PasswordWriteOutcome.Weak,
                    validation.Errors.FirstOrDefault()?.Description);
            }
        }

        // The outgoing hash is kept before it is overwritten, where the company's policy
        // forbids reuse. Written here rather than by the validator, which only ever
        // reads: a validator that wrote would record a password on every failed attempt
        // at setting one.
        await RememberAsync(user, cancellationToken);

        user.PasswordHash = userManager.PasswordHasher.HashPassword(user, newPassword);
        user.PasswordChangedAt = timeProvider.GetUtcNow();

        // Rotates the security stamp and persists both changes. Outstanding OTP codes
        // derive from that stamp, so any still in flight stop working.
        IdentityResult result = await userManager.UpdateSecurityStampAsync(user);

        return result.Succeeded
            ? new PasswordWrite(PasswordWriteOutcome.Succeeded, null)
            : new PasswordWrite(PasswordWriteOutcome.Failed, null);
    }

    // Keeps the password being replaced, and trims the history to the depth the company's
    // policy asks for. With the policy off nothing is written and anything previously
    // written is removed: a table of everybody's old password hashes that no rule reads
    // is a liability with no purpose.
    private async Task RememberAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        // How much history to keep is the strictest any of this account's companies asks
        // for, matching how the requirement itself is resolved: one password, so the
        // company wanting five remembered gets five even if the other wants none.
        List<Domain.Tenants.TenantSettings> everyCompany = await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.UserId == user.Id)
            .Join(
                dbContext.Tenants.AsNoTracking(),
                membership => membership.TenantId,
                tenant => tenant.Id,
                (_, tenant) => tenant.Settings)
            .ToListAsync(cancellationToken);

        PasswordPolicy policy = PasswordRules.Strictest(
            everyCompany.Select(settings => PasswordRules.Clamp(settings.PasswordPolicy)));

        // One fewer row than the policy forbids. The password being set now is the one in
        // users.password_hash, and the validator checks that separately — so a policy of
        // five is this table's four plus the current one. Keeping five here would forbid
        // six.
        int rows = Math.Max(0, PasswordRules.HistoryDepth(policy) - 1);

        List<PasswordHistoryEntry> kept = await dbContext.PasswordHistory
            .Where(entry => entry.UserId == user.Id)
            .OrderByDescending(entry => entry.CreatedAt)
            .ToListAsync(cancellationToken);

        if (rows == 0)
        {
            // Either no reuse policy, or one that forbids only the password being
            // replaced. Neither needs a row, and anything previously written goes.
            dbContext.PasswordHistory.RemoveRange(kept);
            return;
        }

        if (user.PasswordHash is string outgoing)
        {
            dbContext.PasswordHistory.Add(new PasswordHistoryEntry
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                PasswordHash = outgoing,
                CreatedAt = timeProvider.GetUtcNow(),
            });
        }

        // The entry just added takes the newest place, so one fewer of the old ones
        // survives.
        dbContext.PasswordHistory.RemoveRange(kept.Skip(rows - 1));
    }
}
