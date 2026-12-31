using Motee.Application.Common;
using Motee.Domain.Authorization;
using Motee.Domain.Contracts;

namespace Motee.Application.Contracts;

// Contracts, issued and signed.
//
// Signing here means a recorded act with a timestamp and an attributed party, not a
// cryptographic signature. That is an honest description of what a drawn signature
// in a browser is worth, and the audit trail — who, when, as what, against which
// version of the terms — is the part that would actually be relied on.
public interface IContractService
{
    // The viewer is a separate argument rather than a field on the query because the
    // query is bound from the request: a scope that can arrive in a query string is a
    // scope the caller can widen. Required, so that a new call site has to say what it
    // may see rather than defaulting to everything — which is how this register came to
    // hand every employee's pay to anybody who could log in.
    Task<PagedResult<ContractDto>> ListAsync(
        ContractQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // One contract, narrowed to what the viewer reaches — null when it is somebody
    // they cannot see, which the endpoint answers as not found.
    //
    // The viewer is required here for the same reason as on the register, and the gap
    // between the two was the sharper hole: closing the list left this open, so a
    // contract came back to anybody holding the module permission who had the id, pay
    // included. A guid is not an access rule.
    Task<ContractDto?> GetAsync(
        Guid id,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    Task<ContractResult> CreateAsync(
        ContractRequest request,
        CancellationToken cancellationToken = default);

    Task<ContractResult> UpdateAsync(
        Guid id,
        ContractRequest request,
        CancellationToken cancellationToken = default);

    Task<ContractResult> SendForSignatureAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    Task<ContractResult> ActivateAsync(Guid id, CancellationToken cancellationToken = default);

    Task<ContractResult> TerminateAsync(
        Guid id,
        string reason,
        CancellationToken cancellationToken = default);

    Task<ContractOutcome> DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    Task<ContractResult> AddNoteAsync(
        Guid id,
        string content,
        CancellationToken cancellationToken = default);

    // Signing on behalf of the company. The employee's own signature goes through
    // the self-service route, which resolves the contract against them.
    Task<ContractResult> SignAsync(
        Guid id,
        SignContractRequest request,
        CancellationToken cancellationToken = default);

    // Record a signature that was made with a pen on a printed copy.
    //
    // Not the same call as SignAsync with a date. Somebody keying in a paper signature
    // is not signing — they are testifying that somebody else did, on a day that has
    // already passed — and a record that cannot tell those apart is a record that
    // answers nothing when a contract is disputed.
    Task<ContractResult> RecordPaperSignatureAsync(
        Guid id,
        PaperSignatureRequest request,
        CancellationToken cancellationToken = default);

    // Files the signed copy into the documents module and shares it with the
    // person it is about.
    //
    // The two modules hold different things: a contract is the terms and their
    // lifecycle, a document is the artefact somebody can open. Linking them means
    // an employee finds their contract where they look for every other document,
    // without the contracts screen having to reimplement sharing and versions.
    //
    // The PDF is uploaded through the files endpoint first, like every other
    // document — the signed copy is produced by the signing flow, not here.
    Task<ContractResult> FileToDocumentsAsync(
        Guid id,
        Guid storedFileId,
        CancellationToken cancellationToken = default);

    // ── the employee's side ─────────────────────────────────────────────────

    Task<IReadOnlyList<ContractDto>> MineAsync(CancellationToken cancellationToken = default);

    Task<ContractResult> SignMineAsync(
        Guid id,
        SignContractRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record ContractSignatureDto
{
    public Guid? EmployeeId { get; init; }

    public required string SignedAs { get; init; }

    public required string SignedByName { get; init; }

    public Guid? SignatureFileId { get; init; }

    // Electronic or on paper. Served rather than inferred from whether a file is
    // attached: a company that collects no drawn signatures attaches none either way.
    public required SignatureMethod Method { get; init; }

    // Who keyed in a paper signature, and when. Null on an electronic one, where the
    // signer and the person at the keyboard are the same.
    public string? RecordedByName { get; init; }

    public DateTimeOffset? RecordedAt { get; init; }

    public string? Note { get; init; }

    public required DateTimeOffset SignedAt { get; init; }
}

public sealed record ContractNoteDto
{
    public required Guid Id { get; init; }

    public required string Content { get; init; }

    public string? CreatedByName { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record ContractDto
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public string? DepartmentName { get; init; }

    public required string Title { get; init; }

    public string? Description { get; init; }

    public required ContractType ContractType { get; init; }

    public required ContractStatus Status { get; init; }

    // Both derived from the end date, so they become true at midnight and stop the
    // day a contract is renewed or terminated.
    public required bool IsExpired { get; init; }

    public required bool IsExpiringSoon { get; init; }

    public required DateOnly StartDate { get; init; }

    public DateOnly? EndDate { get; init; }

    public required bool AutoRenew { get; init; }

    public required int NoticePeriodDays { get; init; }

    public decimal? Salary { get; init; }

    public required string Currency { get; init; }

    public required SignatureStatus SignatureStatus { get; init; }

    public required IReadOnlyList<ContractSignatureDto> Signatures { get; init; }

    public required IReadOnlyList<ContractNoteDto> Notes { get; init; }

    public required bool IsArchived { get; init; }

    // The filed copy in the documents module, once there is one.
    public Guid? DocumentId { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record ContractRequest
{
    public required Guid EmployeeId { get; init; }

    public required string Title { get; init; }

    public string? Description { get; init; }

    public required ContractType ContractType { get; init; }

    public required DateOnly StartDate { get; init; }

    public DateOnly? EndDate { get; init; }

    public bool AutoRenew { get; init; }

    public int NoticePeriodDays { get; init; }

    public decimal? Salary { get; init; }

    // Defaults to the company's own currency, like an expense claim.
    public string? Currency { get; init; }
}

public sealed record SignContractRequest
{
    // "Employee", "HR Director". What they signed as, which is not always what
    // their job title says today.
    public required string SignedAs { get; init; }

    // The drawn signature, uploaded through the files endpoint first. Optional: a
    // recorded click with a timestamp is still a signature, and a company that
    // does not collect drawn ones should not be forced to.
    public Guid? SignatureFileId { get; init; }
}

public sealed record PaperSignatureRequest
{
    // Whose signature it is. True records the employee's own; false records the
    // company's, signed by whoever countersigned the printed copy.
    //
    // Explicit rather than inferred from who is logged in, because the whole point of
    // this call is that the person keying it in is not the person who signed.
    public required bool ForEmployee { get; init; }

    // "Employee", "HR Director". What they signed as on the page.
    public required string SignedAs { get; init; }

    // The name as written on the page. Optional for the employee's own signature,
    // where their record already says it; needed for the company's, because the
    // director who countersigned a printed copy may have no account at all.
    public string? SignedByName { get; init; }

    // The day the pen touched the page, not the day this was typed in.
    public required DateOnly SignedOn { get; init; }

    // The scan of the signed page, uploaded through the files endpoint first.
    // Optional, because a company that files the paper original and does not scan it
    // has still signed — but the record says so either way.
    public Guid? SignatureFileId { get; init; }

    // Where the paper actually is: "Original in the HR cabinet, ref 2024/18".
    public string? Note { get; init; }
}

public sealed record ContractQuery : PagedQuery
{
    public Guid? EmployeeId { get; init; }

    public Guid? DepartmentId { get; init; }

    public ContractStatus? Status { get; init; }

    public ContractType? ContractType { get; init; }

    public bool IncludeArchived { get; init; }

    // Inside their notice window and not auto-renewing. The list somebody has to
    // act on, which is not the same as everything with an end date.
    public bool? ExpiringSoonOnly { get; init; }
}

public enum ContractOutcome
{
    Succeeded,
    NotFound,
    EmployeeNotFound,

    // The lifecycle will not make that move. The message says which.
    NotAllowed,

    TitleRequired,
    ReasonRequired,
    ContentRequired,

    // Ends before it starts.
    EndBeforeStart,

    // A negative salary, or a negative notice period.
    AmountNotPositive,

    CurrencyInvalid,

    // Already signed as that party. Twice would move the date and make a late
    // signature look prompt.
    AlreadySigned,

    // Editing the terms of something people have signed. The signature was against
    // what it said then, so changing it afterwards is forgery by another name.
    SignedContractIsFixed,

    // Already in the documents module. Filing twice would leave the employee with
    // two copies and nothing to say which is current.
    AlreadyFiled,

    // Filing a draft files nothing — there is no agreed copy yet.
    NotReadyToFile,

    // The uploaded PDF does not exist, or belongs to another company.
    FileNotFound,

    // A paper signature dated in the future. Nobody signed tomorrow, so this is a
    // mistyped year rather than an unusual arrangement — and stored it would make a
    // contract look signed before anybody had read it.
    SignedInTheFuture,

    // Recording the employee's paper signature on a contract that names no employee.
    ContractHasNoEmployee,
}

public sealed record ContractResult
{
    public required ContractOutcome Outcome { get; init; }

    public ContractDto? Contract { get; init; }

    public string? Reason { get; init; }

    public bool Succeeded => Outcome == ContractOutcome.Succeeded;

    public static ContractResult Failed(ContractOutcome outcome, string? reason = null) =>
        new() { Outcome = outcome, Reason = reason };

    public static ContractResult Ok(ContractDto contract) =>
        new() { Outcome = ContractOutcome.Succeeded, Contract = contract };
}
