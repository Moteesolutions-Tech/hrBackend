namespace Motee.Domain.Common;

// Whether something is shaped like an address somebody could actually receive mail at.
//
// Here rather than in a validator because the first caller is a domain rule: a branch
// performance report may go to a typed outside address, and "a recipient we cannot send
// to" is a refusal the domain has to be able to state, not a field a request validator
// happens to check on the way in.
//
// Deliberately the same rule RegisterTenantValidator.BeAWellFormedEmail applies, and
// deliberately stricter than FluentValidation's EmailAddress(), which accepts "user@host"
// with no dot — an address no sign-up form would take and no server would deliver to.
// That validator still has its own copy; worth collapsing onto this one, but not in the
// same pass as a fix to how people register.
//
// Not an attempt at RFC 5322. A real address is proved by sending to it, and the only
// job here is to catch what is plainly not one before it becomes a delivery that fails
// silently at three in the morning.
public static class EmailAddress
{
    public static bool LooksReal(string? email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Any(char.IsWhiteSpace))
        {
            return false;
        }

        string[] parts = email.Split('@');

        return parts.Length == 2
            && parts[0].Length > 0
            && parts[1].Contains('.', StringComparison.Ordinal)
            && !parts[1].StartsWith('.')
            && !parts[1].EndsWith('.');
    }
}
