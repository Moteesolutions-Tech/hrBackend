using Motee.Domain.Authorization;

namespace Motee.Application.Attendance;

// The contracted hours a company runs, and who is on which.
//
// Attendance asks this for every judgement it makes, so the one method that matters is
// EffectiveForAsync: it answers "which hours is this person held to", which is their
// own schedule or the company default, and never nothing.
public interface IWorkScheduleService
{
    Task<IReadOnlyList<WorkScheduleDto>> ListAsync(CancellationToken cancellationToken = default);

    // The patterns an employee may ask to be put on.
    //
    // Separate from ListAsync because an employee holds no attendance grant, and the
    // company's list is behind one. What they are choosing between is not confidential —
    // "Standard" and "Late shift" are on the wall — but how many people are on each and
    // which ones the company has retired are not their business, so neither is here.
    Task<IReadOnlyList<WorkScheduleDto>> ChoicesAsync(CancellationToken cancellationToken = default);

    Task<WorkScheduleDto?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<WorkScheduleResult> CreateAsync(
        WorkScheduleRequest request,
        CancellationToken cancellationToken = default);

    Task<WorkScheduleResult> UpdateAsync(
        Guid id,
        WorkScheduleRequest request,
        CancellationToken cancellationToken = default);

    Task<WorkScheduleOutcome> DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    // Moves the default. Exactly one schedule holds it, so this is a move rather than
    // a flag somebody sets twice.
    Task<WorkScheduleOutcome> MakeDefaultAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    // Puts one person on a schedule, or back on the company default.
    //
    // Takes a viewer, and it is not optional. This checked the schedule and the employee
    // existed and never asked whose employee it was, so a Line Manager with Edit over
    // their direct reports could put anybody in the company on a night shift by putting
    // their id in the URL — the same gap the employee writes had, reported as B19.
    Task<WorkScheduleOutcome> AssignAsync(
        Guid employeeId,
        Guid? scheduleId,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // Hours for one person, without putting a pattern on the company's list.
    //
    // B34. The only way to give somebody different hours was to create a shared pattern
    // for them, so a company with four part-timers had a list of patterns that was a list
    // of employees — and "who is on lates?" stopped being a question with an answer.
    //
    // Creates their own pattern or rewrites it, and puts them on it. Checked by the same
    // rules a shared pattern is: at least one working day, no zero-hour day, no break
    // longer than the shift.
    Task<WorkScheduleResult> SaveOwnHoursAsync(
        Guid employeeId,
        OwnHoursRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // Their own hours, or null when they are on one of the company's patterns. Distinct
    // from EffectiveForAsync, which always answers with something: this answers "have
    // they got hours of their own", which is what a profile screen needs to decide
    // between showing a pattern picker and showing the hours.
    Task<WorkScheduleDto?> OwnHoursAsync(
        Guid employeeId,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // Takes their own hours away and puts them back on a shared pattern, or on the
    // company default when none is named. The personal pattern goes with them: a pattern
    // belonging to somebody who is no longer on it is a row nothing will ever read again.
    Task<WorkScheduleOutcome> ClearOwnHoursAsync(
        Guid employeeId,
        Guid? scheduleId,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // The hours this person is actually held to: their own if they have one, the
    // company default otherwise.
    //
    // Null only when the employee does not exist, or when a tenant somehow has no
    // default at all — which registration prevents and the unique index keeps to at
    // most one. Callers treat null as "cannot judge this day" rather than guessing.
    Task<WorkScheduleDto?> EffectiveForAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default);
}

public sealed record WorkingHoursDto
{
    // Local times. A shift starts at nine where the person is, and an instant would
    // move it when the clocks change.
    public required TimeOnly Start { get; init; }

    public required TimeOnly End { get; init; }
}

public sealed record WorkScheduleDto
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    // Keyed by day name — "monday" — so the client reads it without knowing the order
    // of an enum. Days absent from the map are not worked.
    public required IReadOnlyDictionary<string, WorkingHoursDto> Days { get; init; }

    public required int BreakMinutes { get; init; }

    public required int GraceMinutes { get; init; }

    public required bool IsDefault { get; init; }

    public required bool IsActive { get; init; }

    // Whose own hours these are, or null for one of the company's shared patterns. A
    // personal pattern never appears on GET /attendance/schedules, so a client reading
    // this off an effective-hours answer is how it tells "their own hours" from "the
    // pattern they are on".
    public Guid? OwnerEmployeeId { get; init; }

    // Derived from the days, never stored beside them. A stored total is a second
    // answer to the same question, and the two disagree the first time one is edited.
    public required decimal WeeklyHours { get; init; }

    // How many people are on it. The number that makes "can I delete this?" a question
    // with a visible answer.
    public required int AssignedCount { get; init; }
}

public sealed record WorkScheduleRequest
{
    public required string Name { get; init; }

    public required IReadOnlyDictionary<string, WorkingHoursDto> Days { get; init; }

    public int BreakMinutes { get; init; }

    public int GraceMinutes { get; init; } = 10;
}

// One person's own hours. The same shape as a shared pattern without the name: a personal
// pattern is named after whoever it belongs to, and asking HR to type "Ada's hours" would
// be asking them to name something that is not a choice.
public sealed record OwnHoursRequest
{
    public required IReadOnlyDictionary<string, WorkingHoursDto> Days { get; init; }

    public int BreakMinutes { get; init; }

    public int GraceMinutes { get; init; } = 10;
}

public enum WorkScheduleOutcome
{
    Succeeded,
    NotFound,
    DuplicateName,

    // Every schedule needs at least one working day. A pattern with none is not a
    // part-time week, it is a person contracted to never work.
    NoWorkingDays,

    // End is not after start, on some day. Allowed to wrap midnight for a night
    // shift; not allowed to be the same instant, which is a zero-hour day.
    InvalidHours,

    // A break longer than the shift it is taken from leaves negative paid hours.
    BreakLongerThanShift,

    // People are on it. Reassign them first — deleting it would silently move them
    // onto the default and change what counts as late for them.
    InUse,

    // The default cannot be deleted, and cannot be deactivated. Something has to
    // catch a new hire, and a company that has deleted its only schedule discovers
    // it one punch at a time.
    IsDefault,

    EmployeeNotFound,

    // Asked of a personal pattern through a route that manages the company's shared
    // ones: making it the default, or renaming it. Those hours belong to one person and
    // are managed on their own record.
    //
    // Not NotFound, because the caller reached it deliberately — an HR screen showing
    // somebody's hours has the id and would otherwise be told they do not exist.
    PersonalSchedule,
}

public sealed record WorkScheduleResult
{
    public required WorkScheduleOutcome Outcome { get; init; }

    public WorkScheduleDto? Schedule { get; init; }

    public bool Succeeded => Outcome == WorkScheduleOutcome.Succeeded;

    public static WorkScheduleResult Failed(WorkScheduleOutcome outcome) =>
        new() { Outcome = outcome };

    public static WorkScheduleResult Ok(WorkScheduleDto schedule) =>
        new() { Outcome = WorkScheduleOutcome.Succeeded, Schedule = schedule };
}
