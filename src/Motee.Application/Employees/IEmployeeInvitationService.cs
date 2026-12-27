using Motee.Application.Auth;
using Motee.Application.Onboarding;
using Motee.Domain.Compensation;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Onboarding;
using Motee.Domain.Organisation;

namespace Motee.Application.Employees;

public interface IEmployeeInvitationService
{
    Task<InviteResult> InviteAsync(InviteRequest request, CancellationToken cancellationToken = default);

    // For someone who is already on the payroll but has no way in: everyone added by
    // Manual Entry or Bulk Upload, and anyone whose emailed link expired or went to
    // spam. Issuing revokes any invitation still outstanding, so only the newest link
    // works — otherwise a link from three resends ago is still live.
    Task<IssueInviteResult> IssueAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default);

    // Withdrawn before it was used — someone who left between offer and start date.
    Task<IssueInviteResult> RevokeAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default);

    // Who has been invited and not yet joined, so HR can chase rather than guess.
    Task<IReadOnlyList<PendingInvitationDto>> PendingAsync(
        CancellationToken cancellationToken = default);

    // Anonymous: the joiner has no account yet, so this reaches across tenants by
    // token alone.
    Task<InvitationPreview?> PreviewAsync(string token, CancellationToken cancellationToken = default);

    // Which record a join token may act on.
    //
    // Exists so the pre-boarding endpoints can take a token rather than a record id. A
    // joiner has no account and no tenant claim, so an endpoint accepting an id would let
    // anybody with any link fill in anybody else's pack — the token has to be the only
    // thing that decides what is reachable.
    Task<JoinerScope?> ScopeAsync(string token, CancellationToken cancellationToken = default);

    // The joiner's profile photo, uploaded during self-onboarding — before they have
    // an account, so the token is the only credential. It resolves the tenant, which
    // is what lets the file be stored against the right company at all.
    Task<JoinPhotoResult> UploadPhotoAsync(
        string token,
        JoinFileUpload upload,
        CancellationToken cancellationToken = default);

    // A document for their pack, with the link as the only credential.
    //
    // Takes the file itself rather than an id, which is the whole point. The id form of
    // this — attach a file that POST /files already stored — cannot be reached by a
    // joiner: that endpoint requires a session they do not have until they accept, and
    // once they accept this token is spent. So a route needing both was a route nobody
    // could use, and the flow only worked from a browser signed in as somebody else.
    Task<JoinDocumentResult> UploadDocumentAsync(
        string token,
        JoinerDocumentKind kind,
        JoinFileUpload upload,
        CancellationToken cancellationToken = default);

    // Mails a code to somebody who is already on Motee, so they can join this company
    // without being asked for the password they use at another one.
    //
    // The address is not a parameter and must not be: it comes from the invitation, so
    // the code can only ever go where the link already went. Taking it from the caller
    // would turn this into a way to post codes to arbitrary mailboxes.
    Task<JoinCodeResult> SendJoinCodeAsync(
        string token,
        CancellationToken cancellationToken = default);

    Task<AcceptInviteResult> AcceptAsync(
        string token,
        AcceptInviteRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record InviteRequest
{
    public required string FirstName { get; init; }

    public string? MiddleName { get; init; }

    public required string LastName { get; init; }

    public required string Email { get; init; }

    public required string JobTitle { get; init; }

    public required Guid DepartmentId { get; init; }

    public required EmploymentType EmploymentType { get; init; }

    public DateOnly? StartDate { get; init; }

    public Guid? ManagerId { get; init; }

    // What they are being hired to do, in permission terms. Applied when they accept,
    // because a level is held by an account and there is no account until then.
    //
    // Checked now as well as then, so an owner choosing a level that cannot be granted
    // hears about it while they are looking at the form — not in two weeks, silently,
    // when somebody else finishes a wizard.
    public Guid? AccessLevelId { get; init; }

    // ── what recruitment already knows about them ───────────────────────────
    //
    // All optional, because an employee invited by hand has none of it. These
    // are filled when the invitation comes from a hired candidate: every one
    // was already stored against the candidate, the offer or the vacancy, and
    // every one was dropped at the handover — so HR retyped a phone number the
    // product had, and attached a CV it was already holding.

    public string? Phone { get; init; }

    public string? WorkLocation { get; init; }

    // The accepted offer's figure. A plain number and a currency, not a pay
    // record: payroll is a later phase, and this is the opening salary it will
    // read when it arrives. Storing it now means the figure survives the gap
    // rather than living only on an offer nobody opens again.
    public decimal? StartingSalary { get; init; }

    public string? Currency { get; init; }

    // Whether the figure above is a year's pay or a month's.
    //
    // Was missing, and the amount was stored without it. "450,000" is a perfectly
    // ordinary monthly salary in Nigeria and a perfectly ordinary annual one in the
    // UK, so a figure with no period beside it is a number nobody can act on — and
    // the reports column that reads pay is headed "Annual Salary".
    //
    // Defaulted rather than required, because an invitation that came from an offer
    // made before this existed has no answer, and refusing it would break hiring. The
    // default matches the invite form's own, which arrives at Yearly.
    public SalaryPeriod SalaryPeriod { get; init; } = SalaryPeriod.Yearly;

    // The CV, the cover letter and the signed offer, by reference.
    //
    // The same stored file, not a copy: the bytes are already in the bucket and
    // duplicating them would give the company two copies to keep, redact and
    // delete, which is two chances to miss one.
    public IReadOnlyList<InviteDocument>? Documents { get; init; }

    // For companies that issue a work address before day one. Distinct from
    // Email, which is where the invitation goes and is the address they applied
    // with — overwriting it would send the invitation to a mailbox that does
    // not exist yet.
    public string? WorkEmail { get; init; }
}

// A document recruitment already holds, to be filed against the new employee.
public sealed record InviteDocument
{
    public required Guid FileId { get; init; }

    // "CV", "Cover letter", "Offer letter". What somebody looking at the
    // employee's documents needs to see, which a file id does not tell them.
    public required string Name { get; init; }
}

public sealed record InviteResult
{
    public required EmployeeOutcome Outcome { get; init; }

    public EmployeeDto? Employee { get; init; }

    // Returned so a dev environment can log the link. Never emitted by the API.
    public string? Token { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public bool Succeeded => Outcome == EmployeeOutcome.Succeeded;

    public static InviteResult Failed(EmployeeOutcome outcome) => new() { Outcome = outcome };
}

public enum IssueInviteOutcome
{
    Succeeded,
    EmployeeNotFound,

    // They already have an account, so an invitation would create a second one. They
    // should sign in, or reset their password.
    AccountExists,

    // Revoke found nothing outstanding to withdraw.
    NoInvitationOutstanding,

    // A leaver or a deleted record. Inviting them back in would be a mistake, not a
    // convenience.
    EmployeeNotJoinable,
}

public sealed record IssueInviteResult
{
    public required IssueInviteOutcome Outcome { get; init; }

    // Returned so a dev environment can log the link. Never emitted by the API.
    public string? Token { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public bool Succeeded => Outcome == IssueInviteOutcome.Succeeded;

    public static IssueInviteResult Failed(IssueInviteOutcome outcome) => new() { Outcome = outcome };
}

// The chase list. Deliberately not the raw invitation row — the token hash has no
// business leaving the service.
public sealed record PendingInvitationDto
{
    public required Guid EmployeeId { get; init; }

    public required string Name { get; init; }

    public required string Email { get; init; }

    public string? JobTitle { get; init; }

    public required DateTimeOffset SentAt { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    // Separate from ExpiresAt so the UI does not have to compare clocks itself, and
    // so "expired" means the same thing here as it does on the join page.
    public required bool Expired { get; init; }

    // When the email reached the mail provider, or null if it never has.
    //
    // SentAt above is when the invitation was created, which is not the same thing and
    // was the only date here — so somebody ignoring their link and somebody who never
    // got one looked identical, while needing opposite responses: chase the first,
    // resend to the second.
    //
    // Null does not always mean failure. It is also what the first second or two look
    // like, before the worker has picked the message up.
    public DateTimeOffset? EmailSentAt { get; init; }

    // The level this person will hold once they accept, by name so the list can say
    // "invited as HR Admin" without a second call.
    //
    // It is what makes an outstanding invitation to the person who will run HR worth
    // chasing harder than the rest.
    public string? AccessLevelName { get; init; }
}

// What the join page renders before the person has typed anything.
public sealed record InvitationPreview
{
    public required InvitationOutcome Outcome { get; init; }

    // Which screen to render. Credentials means a password field and nothing else —
    // every other field below is null, because HR already has the record and this
    // person has nothing to complete.
    public InvitationPurpose Purpose { get; init; } = InvitationPurpose.Onboarding;

    public string? FirstName { get; init; }

    public string? MiddleName { get; init; }

    public string? LastName { get; init; }

    public string? Email { get; init; }

    public string? JobTitle { get; init; }

    public Guid? DepartmentId { get; init; }

    public string? Department { get; init; }

    public EmploymentType? EmploymentType { get; init; }

    public DateOnly? StartDate { get; init; }

    public string? CompanyName { get; init; }

    // They are already on Motee, at another company. Orthogonal to Purpose, which says
    // what the page shows: somebody invited through Send Invite still has a profile to
    // complete here whether or not they hold an account elsewhere. This says only what
    // the password field is for — proving the password they have, not choosing one.
    //
    // Computed on every read rather than stored on the invitation, because an account
    // can be created in the fortnight a link lives and the answer would go stale.
    public bool AccountExists { get; init; }

    public bool Valid => Outcome == InvitationOutcome.Valid;
}

// Self-onboarding: the same profile the manual wizard collects, about themselves,
// plus the password that creates their account. Everything the admin set at invite
// time is deliberately absent — sending a different departmentId must not be able to
// move someone into another department.
public sealed record AcceptInviteRequest : SelfProfileRequest
{
    // Chosen, for somebody who has no account yet. Ignored when they already have one:
    // joining a second company does not set a password, and must not change the one
    // they sign in with elsewhere.
    public string? Password { get; init; }

    // The code mailed to them, for somebody who is already on Motee.
    //
    // Their password is not asked for, and deliberately: an administrator at the
    // inviting company must never be in a position to collect it, and the person
    // joining should not have to type a credential belonging to another company into
    // a form this one rendered. A code proves the same mailbox the invitation reached,
    // which is already the thing that can reset that password.
    public string? Code { get; init; }
}

// What a join token is allowed to touch. Resolved from the token alone, across tenants,
// because that is the only credential the joiner has.
public sealed record JoinerScope
{
    public required InvitationOutcome Outcome { get; init; }

    public required Guid TenantId { get; init; }

    public required Guid EmployeeId { get; init; }

    // Null only if the employee somehow has no onboarding record, which EnsureAsync makes
    // unlikely — surfaced rather than created here, because creating one as a side effect
    // of an anonymous call is how a bad token ends up writing rows.
    public Guid? OnboardingRecordId { get; init; }

    public bool Usable => Outcome == InvitationOutcome.Valid && OnboardingRecordId is not null;
}

public sealed record JoinFileUpload
{
    public required string FileName { get; init; }

    public required string ContentType { get; init; }

    public required Stream Content { get; init; }

    public required long SizeBytes { get; init; }
}

public sealed record JoinPhotoResult
{
    public required InvitationOutcome Outcome { get; init; }

    // Set only when the link was good but the file was not — a screenshot of a PDF
    // renamed to .png, or something over the size limit.
    public FileRejection? Rejection { get; init; }

    public Guid? FileId { get; init; }

    public bool Succeeded => Outcome == InvitationOutcome.Valid && Rejection is null;

    public static JoinPhotoResult Failed(InvitationOutcome outcome) => new() { Outcome = outcome };
}

// Three ways to fail, kept apart because they are three different things to tell somebody:
// the link is no good, the file is no good, or the pack will not take it yet.
public sealed record JoinDocumentResult
{
    public required InvitationOutcome Outcome { get; init; }

    public JoinerPackOutcome Pack { get; init; } = JoinerPackOutcome.Succeeded;

    public FileRejection? Rejection { get; init; }

    public Guid? FileId { get; init; }

    public bool Succeeded =>
        Outcome == InvitationOutcome.Valid
        && Rejection is null
        && Pack == JoinerPackOutcome.Succeeded;

    public static JoinDocumentResult Failed(InvitationOutcome outcome) =>
        new() { Outcome = outcome };

    public static JoinDocumentResult Refused(JoinerPackOutcome pack) =>
        new() { Outcome = InvitationOutcome.Valid, Pack = pack };
}

public sealed record JoinCodeResult
{
    public required InvitationOutcome Outcome { get; init; }

    // False when nobody holds this address yet, which is not a failure: that person
    // chooses a password instead and needs no code at all.
    public bool AccountExists { get; init; }

    public bool Sent { get; init; }

    // Set when a resend was refused during the cooldown, so the screen can say how long
    // rather than appearing to do nothing.
    public TimeSpan RetryAfter { get; init; }

    public bool Succeeded => Outcome == InvitationOutcome.Valid && Sent;
}

public enum AcceptInviteOutcome
{
    Succeeded,
    InvalidToken,
    Expired,
    AlreadyUsed,
    Revoked,
    WeakPassword,

    // They already belong to this company, so there is nothing to accept. An account
    // existing at some *other* company is not this: that one joins, and the purpose of
    // the link says so.
    AccountExists,

    // They are already on Motee and the password offered is not theirs. Reported apart
    // from WeakPassword because the two ask for opposite things — one for a better
    // password, this one for the code mailed to them.
    //
    // Nothing is disclosed by saying so. The link already told them an account exists,
    // and the link only ever reached their own mailbox.
    CodeRequired,

    // Wrong, or already spent. The two are reported as one: telling somebody a code was
    // right but used is of no help to them and of some help to anybody guessing.
    InvalidCode,

    CodeExpired,

    // Enough wrong attempts that the challenge is closed. They ask for a new code.
    TooManyAttempts,
}

public sealed record AcceptInviteResult
{
    public required AcceptInviteOutcome Outcome { get; init; }

    public IssuedSession? Session { get; init; }

    public bool Succeeded => Outcome == AcceptInviteOutcome.Succeeded;

    public static AcceptInviteResult Failed(AcceptInviteOutcome outcome) => new() { Outcome = outcome };
}
