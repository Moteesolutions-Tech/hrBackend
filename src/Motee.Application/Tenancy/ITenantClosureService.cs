using Motee.Domain.Tenants;

namespace Motee.Application.Tenancy;

// Closing a company account.
//
// Deliberately four calls rather than one delete. Nothing is destroyed by the first,
// the second needs the owner's own mailbox, and the third is a month of being able to
// change their mind — because the only recovery from a purge is a backup, and a company
// that reconsiders on day three should not need one.
public interface ITenantClosureService
{
    // What is in train, if anything. The settings screen reads this to say "scheduled
    // for deletion on 14 February" instead of offering the button again.
    Task<TenantClosureDto?> CurrentAsync(CancellationToken cancellationToken = default);

    // Ask. Sends a link to the owner's own address and changes nothing else.
    Task<TenantClosureResult> RequestAsync(
        CloseAccountRequest request,
        CancellationToken cancellationToken = default);

    // Follow the link. This is the point at which the account starts closing.
    Task<TenantClosureResult> ConfirmAsync(
        string token,
        CancellationToken cancellationToken = default);

    // Stop it, any time before the date.
    Task<TenantClosureResult> CancelAsync(CancellationToken cancellationToken = default);
}

public enum ClosureOutcome
{
    Succeeded,

    // Not the owner. An HR admin with Settings access is not the person who decides a
    // company stops existing.
    NotTheOwner,

    // The typed name does not match the company's. A misread dialog does not get past
    // having to type it.
    NameDoesNotMatch,

    // One closure at a time. Asking again while a link is outstanding would send two
    // and leave both working.
    AlreadyRequested,

    // Nothing to confirm or cancel.
    NothingInTrain,

    // The link is wrong, already used, or past its date.
    TokenNotValid,

    ReasonTooLong,

    // The owner has no address on file to send the link to, which is the one failure
    // here that cannot be worked around: the confirmation has nowhere to go.
    NoOwnerEmail,
}

public sealed record CloseAccountRequest
{
    // The company's name, typed out. Checked case-insensitively and trimmed, because
    // this is a confirmation rather than a password.
    public required string ConfirmCompanyName { get; init; }

    public string? Reason { get; init; }
}

public sealed record TenantClosureResult
{
    public required ClosureOutcome Outcome { get; init; }

    public TenantClosureDto? Closure { get; init; }

    public bool Succeeded => Outcome == ClosureOutcome.Succeeded;

    public static TenantClosureResult Failed(ClosureOutcome outcome) => new() { Outcome = outcome };

    public static TenantClosureResult Ok(TenantClosureDto closure) =>
        new() { Outcome = ClosureOutcome.Succeeded, Closure = closure };
}

public sealed record TenantClosureDto
{
    public required Guid Id { get; init; }

    public required TenantClosureStatus Status { get; init; }

    public required DateTimeOffset RequestedAt { get; init; }

    public string? RequestedByName { get; init; }

    public required DateTimeOffset ConfirmBy { get; init; }

    public DateTimeOffset? ConfirmedAt { get; init; }

    // The day the data goes, once it is scheduled. Null while a link is outstanding:
    // the clock starts when somebody has proved they meant it.
    public DateOnly? PurgeOn { get; init; }

    public string? Reason { get; init; }

    // Whether everybody but the owner is currently locked out.
    public required bool IsClosing { get; init; }

    // Where the confirmation went, masked. The screen has to be able to say which
    // mailbox to look in without printing the address back at somebody who may not be
    // the owner.
    public string? SentTo { get; init; }
}
