using Microsoft.EntityFrameworkCore;
using Motee.Application.Tenancy;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Common;

// What "today" is where the company is.
//
// Almost everything that asks the question asked it of UTC, which is right for nobody:
// a Lagos company is an hour ahead, so between midnight and one in the morning the
// server's date is still yesterday. An expense bought that evening was refused as
// incurred in the future, and a leave request's notice was a day out — both wrong only
// on a boundary, which is what makes them the kind of bug nobody can reproduce on
// demand.
//
// Attendance already did this correctly and carried its own copy of the lookup. This is
// that copy, moved somewhere the rest of the product can use it rather than reimplement
// it with a different fallback.
internal sealed class TenantDay(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider)
{
    private Guid? _knownFor;
    private string? _zoneId;

    public async Task<DateOnly> TodayAsync(CancellationToken cancellationToken = default) =>
        TenantClock.DayOf(timeProvider.GetUtcNow(), await ZoneAsync(cancellationToken));

    // Two things this has to get right, and the attendance version documents why.
    //
    // Scoped by id, because tenants are not themselves tenant-scoped — the global filter
    // does not touch this table, so an unfiltered read returns some arbitrary company's
    // row and judges a Lagos office against London's clock.
    //
    // And the whole Settings object, not a property of it. Settings is jsonb behind a
    // value converter and is opaque to the query translator, so selecting a field of it
    // does not reach the column and comes back empty — which falls back to UTC and
    // quietly reintroduces the bug this class exists to fix.
    public async Task<string?> ZoneAsync(CancellationToken cancellationToken = default)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return null;
        }

        // Remembered per company rather than per scope. A request serves one company, so
        // this is one query instead of one per rule that asks the date — and keying it
        // by id means a scope whose tenant changes, which is what the test fixtures do,
        // cannot be answered with the wrong company's zone.
        if (_knownFor == tenantId)
        {
            return _zoneId;
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        _knownFor = tenantId;
        _zoneId = settings?.TimeZoneId;

        return _zoneId;
    }
}
