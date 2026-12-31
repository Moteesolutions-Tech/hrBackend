namespace Motee.Domain.Tenants;

// Closing a company account.
//
// The destructive one, and built so that no single click destroys anything. The web
// app's Delete Account button showed "Account deletion requires owner confirmation via
// email" and sent nothing, which was the right instinct with nothing behind it.
//
// Four gates, each closing a different way this goes wrong:
//
//   - Only the owner may ask. An HR admin with Settings access is not the person who
//     decides a company stops existing.
//   - They type the company name. A misread dialog does not match a typed name.
//   - A link goes to the owner's own address and nothing happens until it is followed.
//     This is what stops a hijacked session from ending the company.
//   - Then it waits. Thirty days of "scheduled", cancellable the whole time, before
//     anything is actually deleted — because the only recovery from a purge is a
//     backup, and a company that changes its mind on day three should not need one.
//
// The record survives the purge in no form at all; it goes with everything else. What
// it is for is the thirty days in between, where somebody has to be able to read what
// was asked for, by whom, and when it happens.
public class TenantClosure
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public TenantClosureStatus Status { get; set; } = TenantClosureStatus.AwaitingConfirmation;

    // Hashed, like every other emailed token here. A token readable in the database is
    // one an operator can use.
    public required string TokenHash { get; set; }

    public Guid? RequestedByUserId { get; set; }

    public DateTimeOffset RequestedAt { get; set; }

    // When the emailed link stops working. Short, because an unanswered request to
    // close a company should expire rather than sit waiting to be confirmed by whoever
    // reads that inbox next.
    public DateTimeOffset ConfirmBy { get; set; }

    public DateTimeOffset? ConfirmedAt { get; set; }

    // The day the data actually goes. Set on confirmation, not on the request: the
    // clock starts when somebody has proved they meant it.
    public DateOnly? PurgeOn { get; set; }

    public DateTimeOffset? CancelledAt { get; set; }

    public Guid? CancelledByUserId { get; set; }

    // Why they are leaving, if they said. Kept because it is the one piece of this
    // worth reading, and lost with everything else at the purge.
    public string? Reason { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public enum TenantClosureStatus
{
    // Asked for, link sent, nothing changed.
    AwaitingConfirmation,

    // Confirmed from the owner's own address. The account is closing: everybody but the
    // owner is locked out, and the data goes on PurgeOn unless somebody stops it.
    Scheduled,

    // Stopped before the date. The account carries on as before.
    Cancelled,

    // The link was never followed in time. Nothing happened, and asking again starts
    // over — which is the safe way for this one to fail.
    Expired,

    // Done. Only ever read in a test, because by then the tenant row is gone.
    Purged,
}

public static class TenantClosures
{
    // How long the emailed link lives.
    public static readonly TimeSpan ConfirmWithin = TimeSpan.FromHours(48);

    // How long the account sits closing before anything is deleted.
    public const int GraceDays = 30;

    // What the tenant's status reads while it is closing. Not an enum: Tenant.Status is
    // a string carrying "trial", "active" and the billing states, and narrowing it to
    // an enum is a change that belongs on its own.
    public const string ClosingStatus = "closing";

    public const int LongestReason = 1000;

    // Whether a closure in this state is stopping anybody signing in.
    public static bool IsClosing(TenantClosureStatus status) =>
        status == TenantClosureStatus.Scheduled;

    public static bool IsOver(TenantClosureStatus status) =>
        status is TenantClosureStatus.Cancelled
            or TenantClosureStatus.Expired
            or TenantClosureStatus.Purged;
}
