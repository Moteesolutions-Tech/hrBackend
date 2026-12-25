namespace Motee.Domain.Employees;

// Whether somebody on the books can actually sign in.
//
// A separate question from employment status, and the one nobody could answer: neither
// employee DTO said anything about an account, so "we imported two hundred people in
// March — which of them has never signed in?" meant reading the invitations list and
// matching it against the directory by hand. The people who most need chasing are
// exactly the ones no screen could name.
public enum AccountStatus
{
    // Nobody has sent them anything. The ordinary state of an imported record until
    // somebody asks for invitations to go out.
    NotInvited,

    // A live link is in their mailbox.
    Invited,

    // The link lapsed before they used it, so they are waiting on a new one rather
    // than on themselves. Distinct from NotInvited because the action differs: this
    // one is HR's to repeat, and it is the state a migration quietly produces when
    // nobody opens their email for a fortnight.
    InviteExpired,

    // Linked to an account that can sign in.
    Activated,
}

public static class AccountAccess
{
    // Activated wins outright: a live invitation alongside a working account is an
    // unused second link, not a person still waiting.
    //
    // openInviteExpiresAt is the latest invitation that has been neither consumed nor
    // revoked. Null means there is no outstanding link — either none was ever sent, or
    // the only ones sent were used or withdrawn.
    public static AccountStatus Status(
        bool activated,
        DateTimeOffset? openInviteExpiresAt,
        DateTimeOffset now) =>
        activated
            ? AccountStatus.Activated
            : openInviteExpiresAt is not DateTimeOffset expires
                ? AccountStatus.NotInvited
                : expires > now
                    ? AccountStatus.Invited
                    : AccountStatus.InviteExpired;
}
