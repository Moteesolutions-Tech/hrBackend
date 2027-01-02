namespace Motee.Application.Auth;

// Changing your own password while signed in.
//
// Separate from a reset, which it resembles and is not. A reset answers "I cannot get in"
// and proves control of the mailbox with a code; this answers "I would like a different
// password" and proves it by knowing the current one. The outcomes differ accordingly -
// there is no expired code here, and there is a wrong current password - so they are two
// operations sharing a writer rather than one operation with a flag.
//
// It existed nowhere at all, so My Profile's Security section had to send somebody round
// the forgotten-password email to change a password they already knew: an email, a code,
// and a flow built for people who are locked out, for a person sitting signed in.
public interface IPasswordChangeService
{
    // The caller is read from the session rather than named, because the one thing this
    // must never be is a way to set somebody else's password.
    Task<PasswordChangeResult> ChangeAsync(
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default);
}

public enum PasswordChangeOutcome
{
    Succeeded,

    // No caller on the request, or an account that no longer exists.
    NotSignedIn,

    // The current password given does not match. Deliberately not distinguished from an
    // account with no password at all.
    WrongPassword,

    // The new password is the one they already have. Refused whatever the reuse policy
    // says, because it is not a change — a policy of zero means "we keep no history", not
    // "setting the same password counts as setting a new one".
    SameAsCurrent,

    // Refused by the company's strength requirements. The refusal says which, in the
    // validator's own words, because a Security section that says "not acceptable" gives
    // somebody nothing to act on.
    WeakPassword,

    // Strong enough, and used before.
    PreviouslyUsed,
}

public sealed record PasswordChangeResult
{
    public required PasswordChangeOutcome Outcome { get; init; }

    // A session for the device that made the change.
    //
    // Changing a password ends every session on the account, this one included — the
    // point of the act is often that somebody else may have the old password, and
    // leaving their sessions alone would defeat it. So a replacement is issued here and
    // the caller swaps its tokens, which is what keeps the person who changed it signed
    // in while everybody else is put out.
    //
    // Null on every refusal, and null on success only where the account has no usable
    // membership to issue against — the password is changed either way.
    public IssuedSession? Session { get; init; }

    public string? Refusal { get; init; }

    public bool Succeeded => Outcome == PasswordChangeOutcome.Succeeded;

    public static PasswordChangeResult Failed(
        PasswordChangeOutcome outcome,
        string? refusal = null) =>
        new() { Outcome = outcome, Refusal = refusal };
}
