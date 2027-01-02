using Motee.Application.Approvals;
using Motee.Application.Common;
using Motee.Domain.Authorization;
using Motee.Domain.Leave;

namespace Motee.Application.Leave;

// Booking time off, and the rules that decide whether it can be booked.
//
// The approval itself is not implemented here — it is a chain, and the engine owns it.
// This service checks what the engine cannot know: whether the notice was long enough,
// whether the days exist, and whether the request collides with something.
public interface ILeaveRequestService
{
    // The viewer is a separate argument rather than a field on the query, because the
    // query is bound from the request and a scope in a query string is one the caller
    // can widen. Required, so a new call site has to say what it may see.
    Task<PagedResult<LeaveRequestDto>> ListAsync(
        LeaveRequestQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // Narrowed to what the viewer reaches. See IContractService.GetAsync for why a
    // by-id read needs this as much as the register does.
    Task<LeaveRequestDto?> GetAsync(
        Guid id,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    Task<LeaveRequestResult> SubmitAsync(
        LeaveRequestSubmission request,
        CancellationToken cancellationToken = default);

    // Changing a request nobody has decided yet — a typo in a date, a trip that got
    // shorter. The row and its place in the queue survive, which cancel-and-rebook
    // loses.
    //
    // Refused once anybody in the chain has ruled on it: they decided on the dates in
    // front of them. Every policy rule is re-checked, with this request's own days and
    // dates left out of the balance and overlap tests — it is Pending, so it reserves
    // days and overlaps itself, and counting either would refuse most edits.
    Task<LeaveRequestResult> AmendAsync(
        Guid id,
        LeaveRequestAmendment request,
        CancellationToken cancellationToken = default);

    // The same two, for the person whose leave it is.
    //
    // SelfServicePolicy grants leave View and Create to every employee, not Edit — so
    // booking works for anybody and the two routes above reach only people holding a
    // leave access level, which is not the same set as "people who book leave". Widening
    // the policy to Edit would hand every employee the whole module, including other
    // people's requests.
    //
    // So these check the request is theirs instead, which is the pattern the expenses
    // note in SelfServicePolicy already describes. Somebody else's request reads as not
    // found: saying "that is not yours" confirms whose it is.
    Task<LeaveRequestResult> AmendMineAsync(
        Guid id,
        LeaveRequestAmendment request,
        CancellationToken cancellationToken = default);

    Task<LeaveRequestResult> CancelMineAsync(
        Guid id,
        string? reason = null,
        CancellationToken cancellationToken = default);

    // Withdrawing. Allowed after approval as well as before — plans change, and the
    // alternative is somebody's balance permanently down for a holiday they never took.
    Task<LeaveRequestResult> CancelAsync(
        Guid id,
        string? reason = null,
        CancellationToken cancellationToken = default);

    // What a request would cost before anybody commits to it, so the form can show the
    // number as the dates are picked rather than after it is refused.
    // The viewer, because the quote now carries warnings and a warning can name people.
    // The figures are the same for everybody who may ask; the names are not.
    Task<LeaveQuoteDto> QuoteAsync(
        LeaveQuoteRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);
}

public enum LeaveRequestOutcome
{
    Succeeded,
    NotFound,

    // No such leave type here, or it has been deactivated.
    UnknownLeaveType,

    // No policy configured for the type, so there is no entitlement to draw on and no
    // rules to check against.
    NoPolicy,

    // The leave chain asks the person booking to sign a declaration and none was sent.
    // The booking is withdrawn. Split out of NoPolicy, which it used to be reported as:
    // that sent somebody to look at a leave policy, when what was missing was a
    // signature on the request in front of them.
    SignatureRequired,

    // End before start, or a half day claimed across a range.
    InvalidDates,

    // Every day in the range is a weekend or a public holiday, so the request costs
    // nothing and means nothing.
    NoWorkingDays,

    // Less notice than the policy asks for.
    InsufficientNotice,

    // Longer than the policy's maximum unbroken stretch.
    TooLong,

    // More days than are left, counting what is already pending.
    InsufficientBalance,

    // The same person already has leave booked over these dates.
    Overlaps,

    // The dates fall in a period the company does not approve planned leave over. The
    // blackout's own reason is returned with it, because "refused" without "the warehouse
    // is closed to leave over Christmas" sends the person to HR to ask.
    Blackout,

    // The signed-in account has no employee record, so it has no leave of its own. The
    // owner is permanently in this state.
    NoEmployeeRecord,

    // Already decided, or already withdrawn.
    NotCancellable,

    // The first day off has arrived, so there is nothing left to call off. Cancelling
    // restores the days, and leave that has been taken must not come back as balance.
    //
    // Only an employee cancelling their own hits this. HR keeps the power for the whole
    // of it: somebody recalled from holiday, or an absence reclassified as sickness, is
    // a record being corrected rather than a balance being rewritten.
    AlreadyStarted,

    // Not waiting any more, so there is nothing to amend. Approved leave is changed by
    // cancelling and rebooking, which leaves a record that it changed.
    NotAmendable,

    // Somebody in the chain has already ruled on it. They decided on the dates in front
    // of them, and editing those underneath them would make their approval attest to
    // something they never saw — so the request is cancelled and rebooked instead.
    AlreadyDecided,
}

public sealed record LeaveRequestQuery : PagedQuery
{
    public Guid? EmployeeId { get; init; }

    public Guid? DepartmentId { get; init; }

    public Guid? LeaveTypeId { get; init; }

    public LeaveRequestStatus? Status { get; init; }

    // Anything overlapping this window, which is what a calendar asks for — not requests
    // that start inside it, since a fortnight beginning last Friday is still absence
    // during this week.
    public DateOnly? From { get; init; }

    public DateOnly? To { get; init; }

    public string? Search { get; init; }
}

public sealed record LeaveRequestSubmission
{
    // Whose leave. HR book on behalf of people, so this is not always the caller — and
    // when it is not, the audit trail records both.
    public required Guid EmployeeId { get; init; }

    public required Guid LeaveTypeId { get; init; }

    public required DateOnly StartDate { get; init; }

    public required DateOnly EndDate { get; init; }

    public bool IsHalfDay { get; init; }

    public string? HalfDayPeriod { get; init; }

    public string? Reason { get; init; }

    public string? Notes { get; init; }

    public Guid? ReliefEmployeeId { get; init; }

    // Where to reach them while they are away. Both optional: most leave needs neither,
    // and the profile already holds the details that apply when somebody is back.
    public string? ContactPhone { get; init; }

    public string? ContactAddress { get; init; }

    // Evidence for the chain — a fit note. Passed through to the approval engine, which
    // enforces whether the workflow requires one.
    public IReadOnlyList<Guid> FileIds { get; init; } = [];

    // The requester's own signature, where the chain asks for one.
    //
    // An uploaded ApprovalSignature file, as POST /approvals takes. Optional here and
    // required only by the chain: a company that has not turned "the submitter must
    // sign" on never sees it, and one that has cannot be submitted to without it.
    public Guid? SignatureFileId { get; init; }
}

// A change to a request nobody has decided yet.
//
// EmployeeId is absent on purpose: whose leave it is cannot be amended. Moving a booking
// to another person is a different request, and allowing it here would let somebody edit
// their way into booking leave for a colleague.
public sealed record LeaveRequestAmendment
{
    public required Guid LeaveTypeId { get; init; }

    public required DateOnly StartDate { get; init; }

    public required DateOnly EndDate { get; init; }

    public bool IsHalfDay { get; init; }

    public string? HalfDayPeriod { get; init; }

    public string? Reason { get; init; }

    public string? Notes { get; init; }

    public Guid? ReliefEmployeeId { get; init; }

    public string? ContactPhone { get; init; }

    public string? ContactAddress { get; init; }
}

public sealed record LeaveQuoteRequest
{
    public required Guid EmployeeId { get; init; }

    public required Guid LeaveTypeId { get; init; }

    public required DateOnly StartDate { get; init; }

    public required DateOnly EndDate { get; init; }

    public bool IsHalfDay { get; init; }

    // A request to leave out of the balance and overlap checks: the one being amended.
    //
    // Without it an amendment is measured against itself. A Pending request reserves its
    // days and occupies its dates, so keeping the same range reads as an overlap and
    // lengthening it reads as asking for the old days plus the new ones.
    //
    // Also what the edit form quotes against, so the number on screen matches the answer
    // the save gives.
    public Guid? ExcludeRequestId { get; init; }

    // Who would be covering, so the clash can be reported while the form is still open.
    //
    // The employee form checks this before it submits — against a request that does not
    // exist yet — which is why the quote takes it rather than only the saved request
    // carrying it.
    public Guid? ReliefEmployeeId { get; init; }
}

// What the form needs to show while somebody is still choosing dates: the cost, what
// they would have left, and anything that would stop it.
public sealed record LeaveQuoteDto
{
    public required decimal TotalDays { get; init; }

    public required decimal AvailableBefore { get; init; }

    public required decimal AvailableAfter { get; init; }

    // The days inside the range that cost nothing — weekends and closures. Listed so the
    // form can explain why ten calendar days cost six, rather than leaving somebody to
    // wonder whether it is broken.
    public required IReadOnlyList<LeaveNonWorkingDayDto> NonWorkingDays { get; init; }

    // Empty when the request would be accepted.
    public required IReadOnlyList<LeaveRequestOutcome> Problems { get; init; }

    // Things worth seeing that would not stop it: who else is off, whether the cover is
    // away too, whether the department would be left short. A problem refuses; a warning
    // is shown and approved anyway as often as not.
    public IReadOnlyList<LeaveWarningDto> Warnings { get; init; } = [];

    public string? Message { get; init; }
}

// What a company should see before approving, without it being a refusal.
//
// Moved off the browser, which worked these out from whatever requests it had already
// loaded — so the answer depended on which page was open, and the coverage ratio was a
// constant in the client. Sent with the quote while somebody is still choosing dates, and
// with the request afterwards, because both screens ask the same question.
public sealed record LeaveWarningDto
{
    // Branch on this, never on the sentence. The message is written to be shown and will
    // be reworded; the kind is the contract.
    public required LeaveWarningKind Kind { get; init; }

    // Ready to render, because that is what the screens currently do with these. Anything
    // the sentence mentions is also a field below, so a client that would rather write its
    // own wording never has to read it back out of the text.
    public required string Message { get; init; }

    // Who else is away. Everybody for ColleaguesAway; the one nominated person for
    // CoverAlsoAway; empty for ShortStaffed, which is about a count rather than people.
    public IReadOnlyList<LeaveClashDto> Who { get; init; } = [];

    // The three figures behind ShortStaffed, null on the other two. Sent so a screen can
    // say "3 of 11, below 9" in its own words, or draw it.
    public int? TeamSize { get; init; }

    public int? AtWorkIfApproved { get; init; }

    public int? MinimumAtWork { get; init; }
}

// Somebody whose absence overlaps the request being looked at.
public sealed record LeaveClashDto
{
    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public required DateOnly StartDate { get; init; }

    public required DateOnly EndDate { get; init; }

    // Approved, or still waiting. Both count towards cover — a pending request is not yet
    // an absence, but approving this one without seeing it is how two people end up off
    // the same week.
    public required LeaveRequestStatus Status { get; init; }
}

public enum LeaveWarningKind
{
    // Others in the same department are off over the same days.
    ColleaguesAway,

    // The nominated cover is themselves away. Deliberately not department-scoped: cover
    // can be nominated from another team, and that case is the one worth catching.
    CoverAlsoAway,

    // Approving would leave the department below the share that has to stay at work.
    ShortStaffed,
}

public sealed record LeaveNonWorkingDayDto
{
    public required DateOnly Date { get; init; }

    // "Weekend", or the holiday's name.
    public required string Reason { get; init; }
}

public sealed record LeaveRequestResult
{
    public required LeaveRequestOutcome Outcome { get; init; }

    public LeaveRequestDto? Request { get; init; }

    // Why, when the outcome alone cannot say it — "You have 3 days left and asked for 5."
    public string? Reason { get; init; }

    public bool Succeeded => Outcome == LeaveRequestOutcome.Succeeded;

    public static LeaveRequestResult Failed(LeaveRequestOutcome outcome, string? reason = null) =>
        new() { Outcome = outcome, Reason = reason };

    public static LeaveRequestResult Ok(LeaveRequestDto request) =>
        new() { Outcome = LeaveRequestOutcome.Succeeded, Request = request };
}

public sealed record LeaveRequestDto
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public string? JobTitle { get; init; }

    public string? DepartmentName { get; init; }

    public required Guid LeaveTypeId { get; init; }

    public required string LeaveTypeName { get; init; }

    public required DateOnly StartDate { get; init; }

    public required DateOnly EndDate { get; init; }

    public required decimal TotalDays { get; init; }

    public required bool IsHalfDay { get; init; }

    public string? HalfDayPeriod { get; init; }

    public required LeaveRequestStatus Status { get; init; }

    public string? Reason { get; init; }

    public string? Notes { get; init; }

    public Guid? ReliefEmployeeId { get; init; }

    public string? ReliefEmployeeName { get; init; }

    public string? ContactPhone { get; init; }

    public string? ContactAddress { get; init; }

    // The chain, straight from the engine — who it is with, what has been decided, the
    // history and any attachments. Null when no workflow was configured.
    public ApprovalDto? Approval { get; init; }

    // Who else is off, whether the cover is away, whether the team would be left short.
    //
    // Filled in on every row of a page, not only on a single read, because the review
    // screen opens its modal from the row it already has rather than fetching it again.
    // Two extra queries per page however long the page is — see WithWarningsAsync.
    public IReadOnlyList<LeaveWarningDto> Warnings { get; init; } = [];

    public required DateTimeOffset SubmittedAt { get; init; }

    public DateTimeOffset? DecidedAt { get; init; }

    public DateTimeOffset? CancelledAt { get; init; }

    public string? CancellationReason { get; init; }
}
