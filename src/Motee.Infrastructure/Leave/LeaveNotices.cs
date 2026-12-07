using Microsoft.EntityFrameworkCore;
using Motee.Domain.Leave;
using Motee.Domain.Notifications;
using Motee.Infrastructure.Notifications;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Leave;

// Tells whoever a leave scheme's notify lists name.
//
// Its own class because two callers need it and they are not in the same place: a
// request is submitted by LeaveRequestService, and the decision arrives later
// through LeaveApprovalObserver when the chain settles. A copy in each would be two
// answers to "who hears about leave", and the decision half is the one people
// actually wait on.
internal sealed class LeaveNotices(
    MoteeDbContext dbContext,
    LeaveSchemeResolver schemes,
    SchemeNotifier notifier)
{
    // What applies where nobody is enrolled on a scheme.
    //
    // The seeded starter scheme carries exactly these, and the client's own leave
    // scheme seeds match — the manager hears about a request, and the employee and
    // HR hear the outcome. A request nobody is told about is the failure this
    // feature exists to fix, so silence is the wrong default.
    private static readonly IReadOnlyList<string> RequestFallback = ["line_manager"];

    private static readonly IReadOnlyList<string> DecisionFallback = ["employee", "hr_contact"];

    public async Task OnRequestedAsync(
        LeaveRequest booking,
        CancellationToken cancellationToken = default)
    {
        LeaveScheme? scheme = await SchemeOfAsync(booking, cancellationToken);

        string name = await notifier.NameOfAsync(booking.EmployeeId, cancellationToken);
        string type = await TypeNameAsync(booking.LeaveTypeId, cancellationToken);

        await notifier.NotifyAsync(
            scheme?.NotifyOnRequest ?? RequestFallback,
            new SchemeNotifier.SchemeNotice
            {
                Kind = NotificationKind.LeaveRequested,
                SubjectEmployeeId = booking.EmployeeId,
                SubjectId = booking.Id,
                SubjectType = LeaveSubject.Type,
                Title = $"{name} requested {type}",
                Body = Describe(booking),
                Href = $"/time-payroll/leave/requests/{booking.Id}",

                // The chain has started by the time this runs, so a list asking for
                // "the approver" resolves to whoever it is actually waiting on.
                ApprovalSubjectType = LeaveSubject.Type,
                ApprovalSubjectId = booking.Id,
                ReliefEmployeeId = booking.ReliefEmployeeId,
            },
            cancellationToken);
    }

    public async Task OnDecidedAsync(
        LeaveRequest booking,
        CancellationToken cancellationToken = default)
    {
        LeaveScheme? scheme = await SchemeOfAsync(booking, cancellationToken);

        string name = await notifier.NameOfAsync(booking.EmployeeId, cancellationToken);
        string type = await TypeNameAsync(booking.LeaveTypeId, cancellationToken);

        // Said plainly, because "your leave was updated" is the kind of notice that
        // makes somebody open the screen to find out whether they can book flights.
        string verdict = booking.Status switch
        {
            LeaveRequestStatus.Approved => "approved",
            LeaveRequestStatus.Rejected => "rejected",
            LeaveRequestStatus.Cancelled => "cancelled",
            _ => "updated",
        };

        await notifier.NotifyAsync(
            scheme?.NotifyOnApproval ?? DecisionFallback,
            new SchemeNotifier.SchemeNotice
            {
                Kind = NotificationKind.LeaveDecided,
                Severity = booking.Status == LeaveRequestStatus.Approved
                    ? NotificationSeverity.Success
                    : NotificationSeverity.Info,
                SubjectEmployeeId = booking.EmployeeId,
                SubjectId = booking.Id,
                SubjectType = LeaveSubject.Type,
                Title = $"{name}'s {type} was {verdict}",
                Body = Describe(booking),
                Href = $"/time-payroll/leave/requests/{booking.Id}",
                ReliefEmployeeId = booking.ReliefEmployeeId,
            },
            cancellationToken);
    }

    // Resolved at the first day of the leave, not at today: a request booked in
    // March for July is governed by the scheme covering the person in March, and a
    // decision taken next week must read the same list the request did.
    private async Task<LeaveScheme?> SchemeOfAsync(
        LeaveRequest booking,
        CancellationToken cancellationToken)
    {
        LeaveSchemeCoverage coverage = await schemes.ForAsync(
            [booking.EmployeeId], booking.StartDate, cancellationToken);

        return coverage.SchemeOf(booking.EmployeeId);
    }

    private async Task<string> TypeNameAsync(Guid leaveTypeId, CancellationToken cancellationToken)
    {
        string? name = await dbContext.LeaveTypes
            .AsNoTracking()
            .Where(type => type.Id == leaveTypeId)
            .Select(type => type.Name)
            .FirstOrDefaultAsync(cancellationToken);

        return string.IsNullOrWhiteSpace(name) ? "leave" : name;
    }

    private static string Describe(LeaveRequest booking) =>
        booking.StartDate == booking.EndDate
            ? $"{booking.StartDate:dd MMM yyyy} · {booking.TotalDays:0.##} day(s)"
            : $"{booking.StartDate:dd MMM yyyy} to {booking.EndDate:dd MMM yyyy}"
                + $" · {booking.TotalDays:0.##} day(s)";
}
