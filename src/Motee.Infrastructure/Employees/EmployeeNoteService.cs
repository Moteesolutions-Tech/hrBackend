using Microsoft.EntityFrameworkCore;
using Motee.Application.Audit;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Tenancy;
using Motee.Domain.Audit;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Infrastructure.Common;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Employees;

// HR's private notes and reminders about one person.
//
// The audience filter is applied here rather than left to the caller, and
// includePrivate is resolved by the controller from the caller's data scope —
// so a manager asking for somebody's notes gets the ones marked for managers
// and there is no parameter they could pass to get the rest.
internal sealed class EmployeeNoteService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    ICurrentEmployee currentEmployee,
    IRequestContext requestContext,
    IAuditTrail audit,
    Authorization.EmployeeReach reach,
    TimeProvider timeProvider) : IEmployeeNoteService
{
    private const string Module = "employee.notes";

    // Whether this employee is somebody the caller may act on at all.
    //
    // One check rather than a row filter, because every method here is already about one
    // named employee: either they are in reach or the call is not the caller's to make.
    //
    // employee.notes is seeded only to HR Admin and SuperAdmin, and both hold Everything,
    // so nothing is reachable with the levels a new tenant gets. It becomes reachable the
    // moment a company builds its own level — AccessLevelPermissions carries one Scope
    // for the whole level, so a "Regional HR" level scoped to a branch applies that scope
    // to every module in it, this one included. Before this, the register ignored it.
    private async Task<bool> InReachAsync(
        Guid employeeId,
        Viewer viewer,
        CancellationToken cancellationToken) =>
        viewer.ReachesEveryone
            || await reach.IdsOf(viewer).AnyAsync(id => id == employeeId, cancellationToken);

    private readonly TenantCalendar _calendar = new(dbContext, currentTenant, timeProvider);

    public async Task<IReadOnlyList<EmployeeNoteDto>> ForAsync(
        Guid employeeId,
        bool includePrivate,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        // Empty rather than refused: a refusal would confirm there are notes on somebody
        // this caller is not supposed to be looking at.
        if (!await InReachAsync(employeeId, viewer, cancellationToken))
        {
            return [];
        }

        List<EmployeeNote> notes = await dbContext.EmployeeNotes
            .AsNoTracking()
            .Where(note => note.EmployeeId == employeeId)
            .ToListAsync(cancellationToken);

        if (!includePrivate)
        {
            notes = [.. notes.Where(EmployeeNotes.IsReadableByManager)];
        }

        DateOnly today = await _calendar.TodayAsync(cancellationToken);

        return [.. EmployeeNotes.InReadingOrder(notes).Select(note => Describe(note, today))];
    }

    public async Task<NoteResult> AddAsync(
        Guid employeeId,
        EmployeeNoteRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        // The write matters more than the read. A note is a permanent record on somebody's
        // file that they cannot see, so filing one is not something a scope should permit
        // by omission.
        if (!await InReachAsync(employeeId, viewer, cancellationToken))
        {
            return NoteResult.Failed(NoteOutcome.NotFound);
        }

        Employee? employee = await dbContext.Employees
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == employeeId, cancellationToken);

        if (employee is null)
        {
            return NoteResult.Refused(NoteRefusal.EmployeeNotFound);
        }

        DateOnly today = await _calendar.TodayAsync(cancellationToken);
        DateTimeOffset now = timeProvider.GetUtcNow();

        EmployeeNote note = new()
        {
            Id = Guid.NewGuid(),
            TenantId = employee.TenantId,
            EmployeeId = employeeId,
            Body = (request.Body ?? string.Empty).Trim(),
            Kind = request.Kind,
            Audience = request.Audience,
            Pinned = request.Pinned,
            RemindAt = request.Kind == NoteKind.Reminder ? request.RemindAt : null,

            // Cleared on every other kind for the same reason RemindAt is: a
            // meeting date on a plain note is a field nothing reads, and one
            // left behind by a kind change would be read as a meeting.
            MetOn = request.Kind == NoteKind.OneToOne ? request.MetOn : null,

            // From the request, not the payload: the author of a private note
            // is not something a client gets to claim.
            AuthorUserId = AuthorId(),
            AuthorName = await AuthorNameAsync(cancellationToken),
            CreatedAt = now,
            UpdatedAt = now,
        };

        NoteRefusal refusal = EmployeeNotes.Check(note, today);

        if (refusal != NoteRefusal.None)
        {
            return NoteResult.Refused(refusal);
        }

        dbContext.EmployeeNotes.Add(note);

        // The sentence says a note was added and never what it said. These are
        // the notes somebody writes before a difficult conversation, and
        // reproducing one into the audit trail would put it in a table this
        // module does not gate.
        audit.Record(
            AuditAction.Create,
            Module,
            note.Kind == NoteKind.Reminder ? "Reminder added" : "Note added",
            entityId: note.Id,
            entityType: nameof(EmployeeNote));

        await dbContext.SaveChangesAsync(cancellationToken);

        return NoteResult.Ok(Describe(note, today));
    }

    public async Task<NoteResult> UpdateAsync(
        Guid employeeId,
        Guid noteId,
        EmployeeNoteRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        if (!await InReachAsync(employeeId, viewer, cancellationToken))
        {
            return NoteResult.Failed(NoteOutcome.NotFound);
        }

        EmployeeNote? note = await dbContext.EmployeeNotes
            .FirstOrDefaultAsync(
                row => row.Id == noteId && row.EmployeeId == employeeId, cancellationToken);

        if (note is null)
        {
            return NoteResult.Failed(NoteOutcome.NotFound);
        }

        DateOnly today = await _calendar.TodayAsync(cancellationToken);

        note.Body = (request.Body ?? string.Empty).Trim();
        note.Kind = request.Kind;
        note.Audience = request.Audience;
        note.Pinned = request.Pinned;

        // Moving the date re-arms it. Otherwise pushing a reminder out would
        // leave it already raised and it would never fire again.
        if (request.Kind == NoteKind.Reminder)
        {
            if (note.RemindAt != request.RemindAt)
            {
                note.RemindedAt = null;
            }

            note.RemindAt = request.RemindAt;
        }
        else
        {
            note.RemindAt = null;
            note.RemindedAt = null;
        }

        note.MetOn = request.Kind == NoteKind.OneToOne ? request.MetOn : null;

        NoteRefusal refusal = EmployeeNotes.Check(note, today);

        if (refusal != NoteRefusal.None)
        {
            return NoteResult.Refused(refusal);
        }

        note.UpdatedAt = timeProvider.GetUtcNow();

        audit.Record(
            AuditAction.Update,
            Module,
            "Note updated",
            entityId: note.Id,
            entityType: nameof(EmployeeNote));

        await dbContext.SaveChangesAsync(cancellationToken);

        return NoteResult.Ok(Describe(note, today));
    }

    public async Task<NoteResult> PinAsync(
        Guid employeeId,
        Guid noteId,
        bool pinned,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        if (!await InReachAsync(employeeId, viewer, cancellationToken))
        {
            return NoteResult.Failed(NoteOutcome.NotFound);
        }

        EmployeeNote? note = await dbContext.EmployeeNotes
            .FirstOrDefaultAsync(
                row => row.Id == noteId && row.EmployeeId == employeeId, cancellationToken);

        if (note is null)
        {
            return NoteResult.Failed(NoteOutcome.NotFound);
        }

        note.Pinned = pinned;
        note.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return NoteResult.Ok(Describe(note, await _calendar.TodayAsync(cancellationToken)));
    }

    public async Task<NoteOutcome> RemoveAsync(
        Guid employeeId,
        Guid noteId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        if (!await InReachAsync(employeeId, viewer, cancellationToken))
        {
            return NoteOutcome.NotFound;
        }

        EmployeeNote? note = await dbContext.EmployeeNotes
            .FirstOrDefaultAsync(
                row => row.Id == noteId && row.EmployeeId == employeeId, cancellationToken);

        if (note is null)
        {
            return NoteOutcome.NotFound;
        }

        dbContext.EmployeeNotes.Remove(note);

        audit.Record(
            AuditAction.Delete,
            Module,
            "Note removed",
            entityId: note.Id,
            entityType: nameof(EmployeeNote));

        await dbContext.SaveChangesAsync(cancellationToken);

        return NoteOutcome.Succeeded;
    }

    public async Task<IReadOnlyList<EmployeeNoteDto>> MyRemindersAsync(
        CancellationToken cancellationToken = default)
    {
        if (AuthorId() is not Guid userId)
        {
            return [];
        }

        DateOnly today = await _calendar.TodayAsync(cancellationToken);

        List<EmployeeNote> mine = await dbContext.EmployeeNotes
            .AsNoTracking()
            .Where(note => note.AuthorUserId == userId
                && note.Kind == NoteKind.Reminder
                && note.RemindAt != null
                && note.RemindAt <= today)
            .OrderBy(note => note.RemindAt)
            .ToListAsync(cancellationToken);

        return [.. mine.Select(note => Describe(note, today))];
    }

    public async Task<IReadOnlyList<EmployeeNoteDto>> SharedWithMeAsync(
        CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return [];
        }

        // Narrowed in the query rather than filtered after it. The alternative reads
        // every note on somebody's file into memory to throw most of them away, and the
        // one time that matters is the time somebody forgets the throwing-away part.
        List<EmployeeNote> shared = await dbContext.EmployeeNotes
            .AsNoTracking()
            .Where(note => note.EmployeeId == me
                && note.Audience == NoteAudience.EmployeeVisible)
            .ToListAsync(cancellationToken);

        DateOnly today = await _calendar.TodayAsync(cancellationToken);

        return [.. EmployeeNotes.InReadingOrder(shared).Select(note => Describe(note, today))];
    }

    private static EmployeeNoteDto Describe(EmployeeNote note, DateOnly today) => new()
    {
        Id = note.Id,
        EmployeeId = note.EmployeeId,
        AuthorName = note.AuthorName,
        Body = note.Body,
        Kind = note.Kind,
        Audience = note.Audience,
        Pinned = note.Pinned,
        RemindAt = note.RemindAt,
        MetOn = note.MetOn,
        ReminderIsDue = note.Kind == NoteKind.Reminder
            && note.RemindAt is DateOnly remind
            && remind <= today,
        CreatedAt = note.CreatedAt,
    };

    private Guid? AuthorId() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    private async Task<string?> AuthorNameAsync(CancellationToken cancellationToken)
    {
        if (AuthorId() is not Guid userId)
        {
            return null;
        }

        return await dbContext.Users
            .IgnoreQueryFilters()
            .Where(user => user.Id == userId)
            .Select(user => $"{user.FirstName} {user.LastName}")
            .FirstOrDefaultAsync(cancellationToken);
    }
}
