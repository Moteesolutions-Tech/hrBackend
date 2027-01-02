using Motee.Domain.Authorization;
using Motee.Domain.Employees;

namespace Motee.Application.Employees;

public enum NoteOutcome
{
    Succeeded,
    NotFound,
    Refused,
}

// HR's private notes and reminders about one person.
//
// The confidential filter is applied here rather than left to the caller: a
// manager asking for somebody's notes gets the ones marked for managers, and
// there is no parameter they could pass to get the rest.
public interface IEmployeeNoteService
{
    Task<IReadOnlyList<EmployeeNoteDto>> ForAsync(
        Guid employeeId,
        bool includePrivate,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    Task<NoteResult> AddAsync(
        Guid employeeId,
        EmployeeNoteRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    Task<NoteResult> UpdateAsync(
        Guid employeeId,
        Guid noteId,
        EmployeeNoteRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    Task<NoteResult> PinAsync(
        Guid employeeId,
        Guid noteId,
        bool pinned,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    Task<NoteOutcome> RemoveAsync(
        Guid employeeId,
        Guid noteId,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // The caller's own reminders that have come due. Theirs, because a
    // reminder is something a particular person asked to be told.
    Task<IReadOnlyList<EmployeeNoteDto>> MyRemindersAsync(
        CancellationToken cancellationToken = default);

    // Notes about the caller that were deliberately shared with them.
    //
    // No Viewer and no employee id: the person is read from the session, so there is
    // nothing to narrow and no id anybody could put in a URL. Only EmployeeVisible notes
    // come back — an HrOnly note is the frank one and a ManagerAndHr note is not for them
    // either, and both stay out however this is called.
    //
    // Empty for somebody with no employee record, which is an account that has not
    // joined a company rather than an error.
    Task<IReadOnlyList<EmployeeNoteDto>> SharedWithMeAsync(
        CancellationToken cancellationToken = default);
}

public sealed record NoteResult
{
    public required NoteOutcome Outcome { get; init; }

    public EmployeeNoteDto? Note { get; init; }

    public NoteRefusal Refusal { get; init; }

    public bool Succeeded => Outcome == NoteOutcome.Succeeded;

    public static NoteResult Ok(EmployeeNoteDto note) =>
        new() { Outcome = NoteOutcome.Succeeded, Note = note };

    public static NoteResult Failed(NoteOutcome outcome) => new() { Outcome = outcome };

    public static NoteResult Refused(NoteRefusal refusal) =>
        new() { Outcome = NoteOutcome.Refused, Refusal = refusal };
}

public sealed record EmployeeNoteDto
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    public string? AuthorName { get; init; }

    public required string Body { get; init; }

    public required NoteKind Kind { get; init; }

    public required NoteAudience Audience { get; init; }

    public required bool Pinned { get; init; }

    public DateOnly? RemindAt { get; init; }

    // The day a one-to-one was held. Null on every other kind.
    public DateOnly? MetOn { get; init; }

    public required bool ReminderIsDue { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record EmployeeNoteRequest
{
    public required string Body { get; init; }

    public NoteKind Kind { get; init; } = NoteKind.Note;

    // Private unless somebody says otherwise. A note written without thinking
    // about the setting is the one most likely to need protecting.
    //
    // EmployeeVisible shares it with the person it is about, who then reads it through
    // GET /me/notes. Sharing is a choice on every kind of note, including a one-to-one:
    // agreed actions are worth sharing and the manager's own read of the conversation
    // usually is not, and the setting is how the two are told apart.
    public NoteAudience Audience { get; init; } = NoteAudience.HrOnly;

    public bool Pinned { get; init; }

    public DateOnly? RemindAt { get; init; }

    // Required when Kind is OneToOne, ignored otherwise.
    //
    // Note that Audience still defaults to HrOnly here. A one-to-one is between the
    // manager and HR, so a manager writing one up has to send ManagerAndHr or they will
    // not be able to read it back — the audience rule is the existing one, which is why
    // the kind needed no new value, and it is not relaxed for this kind.
    public DateOnly? MetOn { get; init; }
}
