using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Leave;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Leave;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Authorization;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Leave;

// Leave schemes and who is on them.
//
// The validation is most of this file, and deliberately so: a scheme is the thing that
// decides how much leave people get, and every refusal below is a figure that would
// otherwise be wrong on a payslip-adjacent screen rather than visibly broken. A
// carry-over cap above the allowance lets somebody carry days they never had; a
// full-time week of zero divides by zero in every pro-rata; the same leave type twice
// makes "how much annual leave" ambiguous with no way to tell which rule won.
internal sealed class LeaveSchemeService(
    MoteeDbContext dbContext,
    EmployeeReach reach,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    TimeProvider timeProvider) : ILeaveSchemeService
{
    public async Task<IReadOnlyList<LeaveSchemeDto>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        List<LeaveScheme> schemes = await dbContext.LeaveSchemes
            .AsNoTracking()

            // Active first, then draft, then archived — the order somebody works in.
            // Archived schemes stay listed because an employee may still be on one.
            .OrderBy(scheme => scheme.Status == LeaveSchemeStatus.Archived)
            .ThenBy(scheme => scheme.Name)
            .ToListAsync(cancellationToken);

        return await DescribeAsync(schemes, cancellationToken);
    }

    public async Task<LeaveSchemeDto?> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        LeaveScheme? scheme = await dbContext.LeaveSchemes
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        return scheme is null ? null : (await DescribeAsync([scheme], cancellationToken))[0];
    }

    public async Task<LeaveSchemeResult> CreateAsync(
        LeaveSchemeRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await ValidateAsync(request, excluding: null, cancellationToken) is LeaveSchemeResult bad)
        {
            return bad;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        LeaveScheme scheme = new()
        {
            Id = Guid.NewGuid(),
            Name = request.Name.Trim(),
            LastModifiedByUserId = CurrentUser(),
            CreatedAt = now,
            UpdatedAt = now,
        };

        Apply(scheme, request);

        dbContext.LeaveSchemes.Add(scheme);

        await dbContext.SaveChangesAsync(cancellationToken);

        return LeaveSchemeResult.Ok((await DescribeAsync([scheme], cancellationToken))[0]);
    }

    public async Task<LeaveSchemeResult> UpdateAsync(
        Guid id,
        LeaveSchemeRequest request,
        CancellationToken cancellationToken = default)
    {
        LeaveScheme? scheme = await dbContext.LeaveSchemes
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (scheme is null)
        {
            return LeaveSchemeResult.Failed(LeaveSchemeOutcome.NotFound);
        }

        if (RowVersions.Stale(request.RowVersion, RowVersions.Of(dbContext, scheme)))
        {
            return LeaveSchemeResult.Failed(LeaveSchemeOutcome.StaleVersion);
        }

        // An archived scheme is history. Editing one would restate the terms people
        // were on at the time, which is the thing archiving exists to prevent.
        if (scheme.Status == LeaveSchemeStatus.Archived
            && request.Status == LeaveSchemeStatus.Archived)
        {
            return LeaveSchemeResult.Failed(LeaveSchemeOutcome.Archived);
        }

        if (await ValidateAsync(request, excluding: id, cancellationToken) is LeaveSchemeResult bad)
        {
            return bad;
        }

        // A system scheme keeps its name: an employee's contract may refer to it, and
        // the seeded identity is what makes it findable after a rename spree.
        if (scheme.IsSystem
            && !string.Equals(scheme.Name, request.Name.Trim(), StringComparison.Ordinal))
        {
            return LeaveSchemeResult.Failed(LeaveSchemeOutcome.NotEditable, "name");
        }

        if (!scheme.IsSystem)
        {
            scheme.Name = request.Name.Trim();
        }

        Apply(scheme, request);

        scheme.LastModifiedByUserId = CurrentUser();
        scheme.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return LeaveSchemeResult.Ok((await DescribeAsync([scheme], cancellationToken))[0]);
    }

    public async Task<LeaveSchemeResult> ArchiveAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        LeaveScheme? scheme = await dbContext.LeaveSchemes
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (scheme is null)
        {
            return LeaveSchemeResult.Failed(LeaveSchemeOutcome.NotFound);
        }

        // Refused while anybody is still on it, rather than archived and left to break
        // their balance quietly. Move them to another scheme first — which is a
        // decision about their entitlement, not a side effect of tidying a list.
        bool enrolled = await dbContext.LeaveSchemeEnrolments
            .AnyAsync(
                enrolment => enrolment.SchemeId == id && enrolment.EffectiveTo == null,
                cancellationToken);

        if (enrolled)
        {
            return LeaveSchemeResult.Failed(LeaveSchemeOutcome.StillEnrolled);
        }

        scheme.Status = LeaveSchemeStatus.Archived;
        scheme.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return LeaveSchemeResult.Ok((await DescribeAsync([scheme], cancellationToken))[0]);
    }

    public async Task<LeaveSchemeResult> AssignAsync(
        AssignLeaveSchemeRequest request,
        CancellationToken cancellationToken = default)
    {
        LeaveScheme? scheme = await dbContext.LeaveSchemes
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == request.SchemeId, cancellationToken);

        if (scheme is null)
        {
            return LeaveSchemeResult.Failed(LeaveSchemeOutcome.NotFound);
        }

        if (scheme.Status == LeaveSchemeStatus.Archived)
        {
            return LeaveSchemeResult.Failed(LeaveSchemeOutcome.Archived);
        }

        bool employee = await dbContext.Employees
            .AnyAsync(candidate => candidate.Id == request.EmployeeId, cancellationToken);

        if (!employee)
        {
            return LeaveSchemeResult.Failed(LeaveSchemeOutcome.EmployeeNotFound);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        DateOnly from = request.EffectiveFrom ?? await TodayAsync(cancellationToken);

        // Any enrolment still open is closed the day before this one starts, so a move
        // reads as a move rather than two overlapping truths. Closed rather than
        // deleted: last year's balance has to stay computable on the scheme they were
        // actually on.
        List<LeaveSchemeEnrolment> open = await dbContext.LeaveSchemeEnrolments
            .Where(enrolment =>
                enrolment.EmployeeId == request.EmployeeId && enrolment.EffectiveTo == null)
            .ToListAsync(cancellationToken);

        foreach (LeaveSchemeEnrolment enrolment in open)
        {
            // Already on this scheme from this date: nothing to record, and closing it
            // would leave a one-day gap in their own history.
            if (enrolment.SchemeId == request.SchemeId && enrolment.EffectiveFrom == from)
            {
                return LeaveSchemeResult.Ok(
                    (await DescribeAsync([scheme], cancellationToken))[0]);
            }

            enrolment.EffectiveTo = from.AddDays(-1);
        }

        dbContext.LeaveSchemeEnrolments.Add(new LeaveSchemeEnrolment
        {
            Id = Guid.NewGuid(),
            EmployeeId = request.EmployeeId,
            SchemeId = request.SchemeId,
            EffectiveFrom = from,
            EnrolledByUserId = CurrentUser(),
            EnrolledAt = now,
        });

        await dbContext.SaveChangesAsync(cancellationToken);

        return LeaveSchemeResult.Ok((await DescribeAsync([scheme], cancellationToken))[0]);
    }

    public async Task<EmployeeLeaveSchemeDto?> ForEmployeeAsync(
        Viewer viewer,
        Guid employeeId,
        DateOnly? on = null,
        CancellationToken cancellationToken = default)
    {
        // Reach first, and before anything is read. An employee's scheme is their
        // entitlement package, so this is as much a fact about them as their balance.
        if (!await reach.ReachesAsync(viewer, employeeId, cancellationToken))
        {
            return null;
        }

        // Existence checked separately, because a reachable id that nobody holds has to
        // answer the same way as an unreachable one rather than as an employee on no
        // scheme.
        if (!await dbContext.Employees
            .AnyAsync(employee => employee.Id == employeeId, cancellationToken))
        {
            return null;
        }

        DateOnly asOf = on ?? await TodayAsync(cancellationToken);

        List<LeaveSchemeEnrolment> enrolments = await dbContext.LeaveSchemeEnrolments
            .AsNoTracking()
            .Where(enrolment => enrolment.EmployeeId == employeeId)
            .ToListAsync(cancellationToken);

        LeaveSchemeEnrolment? covering = LeaveSchemes.CoveringOn(enrolments, asOf);

        return new EmployeeLeaveSchemeDto
        {
            EmployeeId = employeeId,
            On = asOf,
            Scheme = covering is null
                ? null
                : await GetAsync(covering.SchemeId, cancellationToken),
            EffectiveFrom = covering?.EffectiveFrom,
            EffectiveTo = covering?.EffectiveTo,
        };
    }

    // ── validation ──────────────────────────────────────────────────────────

    // Null when the request is sound; otherwise the refusal to return as it stands.
    private async Task<LeaveSchemeResult?> ValidateAsync(
        LeaveSchemeRequest request,
        Guid? excluding,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return LeaveSchemeResult.Failed(LeaveSchemeOutcome.NameRequired);
        }

        if (request.LeaveYearStartMonth is < 1 or > 12)
        {
            return LeaveSchemeResult.Failed(LeaveSchemeOutcome.InvalidLeaveYearStart);
        }

        // The company's leave year, not the scheme's own. Leave requests and carry-over
        // rows are filed against the company year, so a scheme measuring its allowance
        // over a different twelve months would hand out days that never line up with
        // the ones spent out of them. Refused rather than silently ignored, because a
        // field somebody set and nothing honours is worse than one they cannot set.
        int companyMonth = await LeaveYearMonthAsync(cancellationToken);

        if (request.LeaveYearStartMonth != companyMonth)
        {
            return LeaveSchemeResult.Failed(
                LeaveSchemeOutcome.LeaveYearMismatch,
                companyMonth.ToString(CultureInfo.InvariantCulture));
        }

        // Zero would divide by zero in every pro-rata and every weeks-to-days
        // conversion. Negative is nonsense that reads as a credit. And a full-time week
        // longer than a week actually is makes every part-time ratio read low — a
        // five-day employee against an eight-day week loses a day and a half of leave.
        if (request.FullTimeDaysPerWeek is <= 0 or > 7
            || request.FullTimeWeeklyHours is <= 0 or > 168)
        {
            return LeaveSchemeResult.Failed(LeaveSchemeOutcome.InvalidFullTimeBasis);
        }

        // A scheme that grants nothing is fine as a draft and not as an active one:
        // enrolling somebody on it would give them an entitlement of nothing, with
        // nothing on the screen to say the scheme was never finished.
        if (request.Status == LeaveSchemeStatus.Active
            && (request.Entitlements is null || request.Entitlements.Count == 0))
        {
            return LeaveSchemeResult.Failed(LeaveSchemeOutcome.NoEntitlements);
        }

        string name = request.Name.Trim();

        bool duplicate = await dbContext.LeaveSchemes
            .AnyAsync(
                scheme => scheme.Id != excluding
                    && EF.Functions.ILike(scheme.Name, Escaped(name), "\\"),
                cancellationToken);

        if (duplicate)
        {
            return LeaveSchemeResult.Failed(LeaveSchemeOutcome.DuplicateName, name);
        }

        return await ValidateEntitlementsAsync(request, cancellationToken);
    }

    private async Task<LeaveSchemeResult?> ValidateEntitlementsAsync(
        LeaveSchemeRequest request,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<LeaveSchemeEntitlement> rules = request.Entitlements ?? [];

        if (rules.Count == 0)
        {
            return null;
        }

        HashSet<Guid> seen = [];

        List<Guid> known = await dbContext.LeaveTypes
            .AsNoTracking()
            .Select(type => type.Id)
            .ToListAsync(cancellationToken);

        foreach (LeaveSchemeEntitlement rule in rules)
        {
            if (!known.Contains(rule.LeaveTypeId))
            {
                return LeaveSchemeResult.Failed(
                    LeaveSchemeOutcome.UnknownLeaveType, rule.LeaveTypeId.ToString());
            }

            // The same type twice makes "how much annual leave" ambiguous, with no way
            // to say which rule won.
            if (!seen.Add(rule.LeaveTypeId))
            {
                return LeaveSchemeResult.Failed(
                    LeaveSchemeOutcome.DuplicateLeaveType, rule.LeaveTypeId.ToString());
            }

            if (rule.Amount < 0 || rule.CarryOverMax < 0 || rule.CarryOverExpiryMonths < 0)
            {
                return LeaveSchemeResult.Failed(
                    LeaveSchemeOutcome.InvalidAmount, rule.LeaveTypeId.ToString());
            }

            // Carrying more than the allowance means carrying days nobody had. The
            // comparison is in the entitlement's own unit, so a weeks allowance is
            // converted first.
            decimal allowance = rule.Unit == LeaveUnit.Weeks
                ? rule.Amount * request.FullTimeDaysPerWeek
                : rule.Amount;

            if (rule.CarryOverMax > allowance)
            {
                return LeaveSchemeResult.Failed(
                    LeaveSchemeOutcome.InvalidAmount, rule.LeaveTypeId.ToString());
            }
        }

        return null;
    }

    private static void Apply(LeaveScheme scheme, LeaveSchemeRequest request)
    {
        scheme.Description = Trimmed(request.Description);
        scheme.Reference = Trimmed(request.Reference);
        scheme.Status = request.Status;
        scheme.LeaveYearStartMonth = request.LeaveYearStartMonth;

        // Replaced rather than mutated, which is this codebase's rule for a jsonb
        // collection: the value comparer serialises, so a replacement registers as a
        // change where an in-place edit does not.
        scheme.Entitlements = [.. request.Entitlements ?? []];
        scheme.ServiceIncrements = [.. request.ServiceIncrements ?? []];
        scheme.EmploymentTypeIds = [.. request.EmploymentTypeIds ?? []];
        scheme.NotifyOnRequest = [.. request.NotifyOnRequest ?? []];
        scheme.NotifyOnApproval = [.. request.NotifyOnApproval ?? []];

        scheme.MaxServiceExtraDays = request.MaxServiceExtraDays;
        scheme.PublicHolidays = request.PublicHolidays;
        scheme.FullTimeDaysPerWeek = request.FullTimeDaysPerWeek;
        scheme.FullTimeWeeklyHours = request.FullTimeWeeklyHours;
        scheme.PartTimeFormula = request.PartTimeFormula;
        scheme.MinNoticeDays = request.MinNoticeDays;
        scheme.MaxConsecutiveDays = request.MaxConsecutiveDays;
        scheme.AllowHalfDays = request.AllowHalfDays;
        scheme.AllowNegativeBalance = request.AllowNegativeBalance;
        scheme.MinServiceDays = request.MinServiceDays;
    }

    private async Task<IReadOnlyList<LeaveSchemeDto>> DescribeAsync(
        IReadOnlyList<LeaveScheme> schemes,
        CancellationToken cancellationToken)
    {
        if (schemes.Count == 0)
        {
            return [];
        }

        // Leave type names, so a scheme reads as "Annual leave — 25 days" without the
        // client holding its own copy of the type list. The code comes with them
        // because that is what the client matches a type to a kind by.
        Dictionary<Guid, (string Name, string? Code)> types = await dbContext.LeaveTypes
            .AsNoTracking()
            .Select(type => new { type.Id, type.Name, type.Code })
            .ToDictionaryAsync(
                type => type.Id, type => (type.Name, type.Code), cancellationToken);

        List<Guid> ids = [.. schemes.Select(scheme => scheme.Id)];

        // How many people are on each, so the list screen can say so before somebody
        // tries to archive one and is refused.
        Dictionary<Guid, int> enrolled = await dbContext.LeaveSchemeEnrolments
            .AsNoTracking()
            .Where(enrolment => ids.Contains(enrolment.SchemeId) && enrolment.EffectiveTo == null)
            .GroupBy(enrolment => enrolment.SchemeId)
            .Select(group => new { SchemeId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.SchemeId, row => row.Count, cancellationToken);

        // Asked for here rather than read off the entity, because the list and the
        // single read come back untracked and a shadow property has nowhere to live on
        // an untracked instance. Read after a save, so the DTO a save returns already
        // carries the version the next save has to match.
        Dictionary<Guid, string> versions = await dbContext.LeaveSchemes
            .AsNoTracking()
            .Where(scheme => ids.Contains(scheme.Id))
            .Select(scheme => new
            {
                scheme.Id,
                Version = EF.Property<uint>(scheme, "xmin").ToString(),
            })
            .ToDictionaryAsync(row => row.Id, row => row.Version, cancellationToken);

        return
        [
            .. schemes.Select(scheme => new LeaveSchemeDto
            {
                Id = scheme.Id,
                Name = scheme.Name,
                Description = scheme.Description,
                Reference = scheme.Reference,
                Status = scheme.Status,
                IsSystem = scheme.IsSystem,
                LeaveYearStartMonth = scheme.LeaveYearStartMonth,
                Entitlements =
                [
                    .. scheme.Entitlements.Select(rule => new LeaveSchemeEntitlementDto
                    {
                        LeaveTypeId = rule.LeaveTypeId,
                        LeaveTypeName = types.GetValueOrDefault(rule.LeaveTypeId).Name,
                        LeaveTypeCode = types.GetValueOrDefault(rule.LeaveTypeId).Code,
                        Amount = rule.Amount,
                        Unit = rule.Unit,

                        // Resolved here so a client does not repeat the weeks
                        // conversion and reach a different number.
                        Days = LeaveSchemes.DaysOf(scheme, rule),
                        Accrual = rule.Accrual,
                        ProRataJoiners = rule.ProRataJoiners,
                        CarryOverMax = rule.CarryOverMax,
                        CarryOverExpiryMonths = rule.CarryOverExpiryMonths,
                        Paid = rule.Paid,
                    }),
                ],
                ServiceIncrements = [.. scheme.ServiceIncrements],
                MaxServiceExtraDays = scheme.MaxServiceExtraDays,
                PublicHolidays = scheme.PublicHolidays,
                FullTimeDaysPerWeek = scheme.FullTimeDaysPerWeek,
                FullTimeWeeklyHours = scheme.FullTimeWeeklyHours,
                PartTimeFormula = scheme.PartTimeFormula,
                MinNoticeDays = scheme.MinNoticeDays,
                MaxConsecutiveDays = scheme.MaxConsecutiveDays,
                AllowHalfDays = scheme.AllowHalfDays,
                AllowNegativeBalance = scheme.AllowNegativeBalance,
                MinServiceDays = scheme.MinServiceDays,
                EmploymentTypeIds = [.. scheme.EmploymentTypeIds],
                NotifyOnRequest = [.. scheme.NotifyOnRequest],
                NotifyOnApproval = [.. scheme.NotifyOnApproval],
                EnrolledCount = enrolled.GetValueOrDefault(scheme.Id),
                CreatedAt = scheme.CreatedAt,
                UpdatedAt = scheme.UpdatedAt == scheme.CreatedAt ? null : scheme.UpdatedAt,
                RowVersion = versions.GetValueOrDefault(scheme.Id),
            }),
        ];
    }

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    // The month the company's leave year turns over. January unless somebody has said
    // otherwise, and January again if the stored value is nonsense — the same fallback
    // LeaveYearResolver makes, so the two cannot disagree about which year a day is in.
    private async Task<int> LeaveYearMonthAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return 1;
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        int month = settings?.LeaveYearStartMonth ?? 1;

        return month is < 1 or > 12 ? 1 : month;
    }

    // The tenant's own day, so "from today" means what the company means.
    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        }

        // The whole Settings object rather than a field of it: it is jsonb behind a
        // value converter and selecting into it does not reach the column.
        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return TenantClock.DayOf(timeProvider.GetUtcNow(), settings?.TimeZoneId);
    }

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // A literal, not a pattern: a scheme called "R_D" must not match "RAD".
    private static string Escaped(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
