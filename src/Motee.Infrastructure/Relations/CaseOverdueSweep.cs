using Microsoft.EntityFrameworkCore;
using Motee.Application.Relations;
using Motee.Application.Tenancy;
using Motee.Domain.Relations;
using Motee.Infrastructure.Common;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Relations;

// Finds the cases that have quietly gone past their date.
//
// The only one of the three modules in this batch with a standing condition rather than
// an event. A ticket being raised happens at a moment and somebody can be told then; a
// case being overdue becomes true at midnight with nobody present, which is exactly what
// the nightly sweep exists for — and is why a case that ran forty days over used to be
// something you found by opening the screen.
//
// Narrowed in SQL to the cases that could qualify and then judged by CaseSla, so there
// is one answer to "is this overdue" rather than a copy of the rule here. The gap
// matters: CaseSla calls a case that closed late overdue, because the question HR asks
// of the figure is which ones ran over. That is the right answer for a report and the
// wrong one for a bell, so closed cases are excluded here before the rule is asked.
internal sealed class CaseOverdueSweep(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    CaseNotices notices,
    TimeProvider timeProvider) : ICaseOverdueSweep
{
    public async Task<int> SweepAsync(
        Guid tenantId,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await new TenantCalendar(dbContext, currentTenant, timeProvider)
            .TodayAsync(cancellationToken);

        List<ErCase> late = await dbContext.ErCases
            .AsNoTracking()
            .Where(row => row.TargetResolutionOn != null
                && row.TargetResolutionOn < today
                && row.Stage != CaseStage.Closed
                && row.CaseOwnerEmployeeId != null

                // An archived case is a deleted one as far as anybody is concerned.
                // Chasing somebody about it would be chasing them about a record the
                // screens no longer show.
                && row.ArchivedAt == null)
            .ToListAsync(cancellationToken);

        int raised = 0;

        foreach (ErCase row in late)
        {
            raised += await notices.OnOverdueAsync(tenantId, row, today, cancellationToken)
                ? 1
                : 0;
        }

        return raised;
    }
}
