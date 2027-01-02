using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Sickness;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Sickness;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Authorization;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Sickness;

// Sick pay schemes and who is on them.
//
// The validation is most of this file, and deliberately so: every figure in a scheme
// ends up as somebody's sick pay, so a rule that is merely absent does not fail
// visibly — it produces a plausible wrong number. A pay percentage above 100 overpays
// quietly; two service bands at the same length of service make the entitlement
// ambiguous with no way to tell which won; bands on a rolling scheme are configuration
// that does nothing, which is worse than configuration that is refused.
internal sealed class SicknessSchemeService(
    MoteeDbContext dbContext,
    EmployeeReach reach,
    SicknessEntitlementReader entitlements,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    TimeProvider timeProvider) : ISicknessSchemeService
{
    public async Task<IReadOnlyList<SicknessSchemeDto>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        List<SicknessScheme> schemes = await dbContext.SicknessSchemes
            .AsNoTracking()

            // Active and draft first, then archived — the order somebody works in.
            // Archived schemes stay listed because an employee may still be on one.
            .OrderBy(scheme => scheme.Status == SicknessSchemeStatus.Archived)
            .ThenBy(scheme => scheme.Name)
            .ToListAsync(cancellationToken);

        return await DescribeAsync(schemes, cancellationToken);
    }

    public async Task<SicknessSchemeDto?> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        SicknessScheme? scheme = await dbContext.SicknessSchemes
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        return scheme is null ? null : (await DescribeAsync([scheme], cancellationToken))[0];
    }

    public async Task<SicknessSchemeResult> CreateAsync(
        SicknessSchemeRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await ValidateAsync(request, excluding: null, cancellationToken)
            is SicknessSchemeResult bad)
        {
            return bad;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        SicknessScheme scheme = new()
        {
            Id = Guid.NewGuid(),
            Name = request.Name.Trim(),
            LastModifiedByUserId = CurrentUser(),
            CreatedAt = now,
            UpdatedAt = now,
        };

        Apply(scheme, request);

        dbContext.SicknessSchemes.Add(scheme);

        await dbContext.SaveChangesAsync(cancellationToken);

        return SicknessSchemeResult.Ok((await DescribeAsync([scheme], cancellationToken))[0]);
    }

    public async Task<SicknessSchemeResult> UpdateAsync(
        Guid id,
        SicknessSchemeRequest request,
        CancellationToken cancellationToken = default)
    {
        SicknessScheme? scheme = await dbContext.SicknessSchemes
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (scheme is null)
        {
            return SicknessSchemeResult.Failed(SicknessSchemeOutcome.NotFound);
        }

        // An archived scheme is history. Editing one would restate the terms people were
        // on at the time, which is the thing archiving exists to prevent.
        if (scheme.Status == SicknessSchemeStatus.Archived
            && request.Status == SicknessSchemeStatus.Archived)
        {
            return SicknessSchemeResult.Failed(SicknessSchemeOutcome.Archived);
        }

        if (await ValidateAsync(request, excluding: id, cancellationToken)
            is SicknessSchemeResult bad)
        {
            return bad;
        }

        // A seeded scheme keeps its name: a contract may refer to it, and the seeded
        // identity is what makes it findable after a rename spree.
        if (scheme.IsSystem
            && !string.Equals(scheme.Name, request.Name.Trim(), StringComparison.Ordinal))
        {
            return SicknessSchemeResult.Failed(SicknessSchemeOutcome.NotEditable, "name");
        }

        if (!scheme.IsSystem)
        {
            scheme.Name = request.Name.Trim();
        }

        Apply(scheme, request);

        scheme.LastModifiedByUserId = CurrentUser();
        scheme.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return SicknessSchemeResult.Ok((await DescribeAsync([scheme], cancellationToken))[0]);
    }

    public async Task<SicknessSchemeResult> ArchiveAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        SicknessScheme? scheme = await dbContext.SicknessSchemes
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (scheme is null)
        {
            return SicknessSchemeResult.Failed(SicknessSchemeOutcome.NotFound);
        }

        // Refused while anybody is still on it, rather than archived and left to break
        // their sick pay quietly. Moving them is a decision about their entitlement, not
        // a side effect of tidying a list.
        bool enrolled = await dbContext.SicknessSchemeEnrolments
            .AnyAsync(
                enrolment => enrolment.SchemeId == id && enrolment.EffectiveTo == null,
                cancellationToken);

        if (enrolled)
        {
            return SicknessSchemeResult.Failed(SicknessSchemeOutcome.StillEnrolled);
        }

        scheme.Status = SicknessSchemeStatus.Archived;
        scheme.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return SicknessSchemeResult.Ok((await DescribeAsync([scheme], cancellationToken))[0]);
    }

    public async Task<SicknessSchemeResult> AssignAsync(
        AssignSicknessSchemeRequest request,
        CancellationToken cancellationToken = default)
    {
        SicknessScheme? scheme = await dbContext.SicknessSchemes
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == request.SchemeId, cancellationToken);

        if (scheme is null)
        {
            return SicknessSchemeResult.Failed(SicknessSchemeOutcome.NotFound);
        }

        if (scheme.Status == SicknessSchemeStatus.Archived)
        {
            return SicknessSchemeResult.Failed(SicknessSchemeOutcome.Archived);
        }

        if (!await dbContext.Employees
            .AnyAsync(candidate => candidate.Id == request.EmployeeId, cancellationToken))
        {
            return SicknessSchemeResult.Failed(SicknessSchemeOutcome.EmployeeNotFound);
        }

        DateOnly from = request.EffectiveFrom ?? await TodayAsync(cancellationToken);

        // Any enrolment still open is closed the day before this one starts, so a move
        // reads as a move rather than two overlapping truths. Closed rather than
        // deleted: last year's sick pay has to stay computable on the scheme they were
        // actually on.
        List<SicknessSchemeEnrolment> open = await dbContext.SicknessSchemeEnrolments
            .Where(enrolment =>
                enrolment.EmployeeId == request.EmployeeId && enrolment.EffectiveTo == null)
            .ToListAsync(cancellationToken);

        // Already on this scheme from this date: nothing to record, and closing it would
        // leave a one-day gap in their own history.
        //
        // Tested over the whole list before anything is written, rather than inside the
        // loop that writes. Returning from the middle of that loop left any enrolment it
        // had not reached yet still open, so somebody with two could come out of this
        // with two.
        if (open.Exists(enrolment =>
            enrolment.SchemeId == request.SchemeId && enrolment.EffectiveFrom == from))
        {
            return SicknessSchemeResult.Ok(
                (await DescribeAsync([scheme], cancellationToken))[0]);
        }

        // The day before this one starts is only a valid end date for an enrolment that
        // started before it. Writing it regardless is what produced a 500 here: the
        // database checks effective_to >= effective_from, and an enrolment that began
        // today, closed yesterday, fails it.
        //
        // Two ways that happens, both ordinary. Somebody is put on one scheme and moved
        // to another the same day — a correction, usually within a minute of the mistake.
        // Or a change was dated ahead, and a second assignment is backdated behind it.
        foreach (SicknessSchemeEnrolment enrolment in open)
        {
            if (enrolment.EffectiveFrom < from)
            {
                enrolment.EffectiveTo = from.AddDays(-1);

                continue;
            }

            if (enrolment.EffectiveFrom == from)
            {
                // Superseded before it covered a single day, so there is no history in it
                // to preserve — the reason the rest of these are closed rather than
                // deleted does not apply. Keeping it as a same-day range would record
                // somebody as having been on a scheme they were never on.
                dbContext.SicknessSchemeEnrolments.Remove(enrolment);

                continue;
            }

            // Dated ahead of the one being written. Left alone: it is a decision somebody
            // recorded, and the new enrolment runs up to the day before it takes over
            // rather than through it. See ends below.
        }

        // Where a later change is already on the books, this enrolment is bounded by it
        // instead of being open-ended, so the two do not both claim the same days.
        DateOnly? ends = open
            .Where(enrolment => enrolment.EffectiveFrom > from)
            .Select(enrolment => (DateOnly?)enrolment.EffectiveFrom.AddDays(-1))
            .Min();

        dbContext.SicknessSchemeEnrolments.Add(new SicknessSchemeEnrolment
        {
            Id = Guid.NewGuid(),
            EmployeeId = request.EmployeeId,
            SchemeId = request.SchemeId,
            EffectiveFrom = from,
            EffectiveTo = ends,
            EnrolledByUserId = CurrentUser(),
            EnrolledAt = timeProvider.GetUtcNow(),
        });

        await dbContext.SaveChangesAsync(cancellationToken);

        return SicknessSchemeResult.Ok((await DescribeAsync([scheme], cancellationToken))[0]);
    }

    public async Task<EmployeeSicknessSchemeDto?> ForEmployeeAsync(
        Viewer viewer,
        Guid employeeId,
        DateOnly? on = null,
        CancellationToken cancellationToken = default)
    {
        // Reach first, and before anything is read. Somebody's sick pay entitlement is
        // as much a fact about them as their medical note, and SelfServicePolicy hands
        // every signed-in employee View at Self scope on the modules behind this.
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

        return await entitlements.ForAsync(employeeId, asOf, cancellationToken);
    }

    // ── validation ──────────────────────────────────────────────────────────

    // Null when the request is sound; otherwise the refusal to return as it stands.
    private async Task<SicknessSchemeResult?> ValidateAsync(
        SicknessSchemeRequest request,
        Guid? excluding,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return SicknessSchemeResult.Failed(SicknessSchemeOutcome.NameRequired);
        }

        if (request.RollingMonths <= 0)
        {
            return SicknessSchemeResult.Failed(SicknessSchemeOutcome.InvalidRollingMonths);
        }

        // Zero divides by zero in every pro-rata. A week longer than a week actually is
        // makes every part-time ratio read low, which docks somebody quietly.
        if (request.FullTimeDaysPerWeek is <= 0 or > 7
            || request.FullTimeWeeklyHours is <= 0 or > 168)
        {
            return SicknessSchemeResult.Failed(SicknessSchemeOutcome.InvalidFullTimeBasis);
        }

        if (request.WaitingDays < 0
            || request.LinkingDays < 0
            || request.SelfCertDays < 0
            || request.ReturnToWorkAfterDays < 0
            || request.OccupationalHealthAfterDays < 0)
        {
            return SicknessSchemeResult.Failed(SicknessSchemeOutcome.InvalidSpellRule);
        }

        if (Invalid(request.Steps) is string badStep)
        {
            return SicknessSchemeResult.Failed(SicknessSchemeOutcome.InvalidStep, badStep);
        }

        if (BandsRefused(request) is SicknessSchemeResult bands)
        {
            return bands;
        }

        // A scheme that grants nothing and does not apply statutory pay either is a
        // scheme nobody gets anything from. Fine as a draft — somebody building one has
        // to be able to save half of it — and refused on the way to Active, where it
        // would enrol people on nothing at all.
        bool grantsSomething = (request.Steps?.Count ?? 0) > 0
            || (request.ServiceBands?.Count ?? 0) > 0
            || request.ApplyStatutory;

        if (request.Status == SicknessSchemeStatus.Active && !grantsSomething)
        {
            return SicknessSchemeResult.Failed(SicknessSchemeOutcome.GrantsNothing);
        }

        string name = request.Name.Trim();

        bool duplicate = await dbContext.SicknessSchemes
            .AnyAsync(
                scheme => scheme.Id != excluding
                    && EF.Functions.ILike(scheme.Name, Escaped(name), "\\"),
                cancellationToken);

        return duplicate
            ? SicknessSchemeResult.Failed(SicknessSchemeOutcome.DuplicateName, name)
            : null;
    }

    // The offending step's label, or null when every step is sound.
    private static string? Invalid(IReadOnlyList<SicknessSchemeStep>? steps)
    {
        foreach (SicknessSchemeStep step in steps ?? [])
        {
            // A step without a label is a row on the screen with no name, and the label
            // is what tells somebody which stage they have reached.
            if (string.IsNullOrWhiteSpace(step.Label))
            {
                return "(unnamed)";
            }

            // Above 100% overpays quietly; below zero reads as a deduction nobody set.
            if (step.Amount < 0 || step.PayPercent is < 0 or > 100)
            {
                return step.Label;
            }
        }

        return null;
    }

    private static SicknessSchemeResult? BandsRefused(SicknessSchemeRequest request)
    {
        IReadOnlyList<SicknessServiceBand> bands = request.ServiceBands ?? [];
        bool byService = request.Period == EntitlementPeriod.LengthOfService;

        // Bands and the period have to agree about where the entitlement comes from.
        // Bands on a rolling scheme are configuration that does nothing, which is worse
        // than configuration that is refused; a service scheme with no bands falls back
        // to the plain steps and quietly ignores the choice.
        if (byService != bands.Count > 0)
        {
            return SicknessSchemeResult.Failed(
                SicknessSchemeOutcome.ServiceBandsMismatch,
                byService ? "serviceBands" : "period");
        }

        HashSet<int> seen = [];

        foreach (SicknessServiceBand band in bands)
        {
            if (band.MinServiceMonths < 0)
            {
                return SicknessSchemeResult.Failed(
                    SicknessSchemeOutcome.InvalidStep,
                    band.MinServiceMonths.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            // Two bands at the same length of service make the entitlement ambiguous
            // with no way to say which one won.
            if (!seen.Add(band.MinServiceMonths))
            {
                return SicknessSchemeResult.Failed(
                    SicknessSchemeOutcome.DuplicateServiceBand,
                    band.MinServiceMonths.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            if (Invalid(band.Steps) is string badStep)
            {
                return SicknessSchemeResult.Failed(SicknessSchemeOutcome.InvalidStep, badStep);
            }
        }

        return null;
    }

    private static void Apply(SicknessScheme scheme, SicknessSchemeRequest request)
    {
        scheme.Description = Trimmed(request.Description);
        scheme.Reference = Trimmed(request.Reference);
        scheme.Status = request.Status;
        scheme.Period = request.Period;
        scheme.RollingMonths = request.RollingMonths;
        scheme.Unit = request.Unit;

        // Replaced rather than mutated, which is this codebase's rule for a jsonb
        // collection: the value comparer serialises, so a replacement registers as a
        // change where an in-place edit does not.
        scheme.Steps = [.. request.Steps ?? []];
        scheme.ServiceBands = [.. request.ServiceBands ?? []];
        scheme.EmploymentTypeIds = [.. request.EmploymentTypeIds ?? []];
        scheme.NotifyOnSick = [.. request.NotifyOnSick ?? []];
        scheme.NotifyOnReturn = [.. request.NotifyOnReturn ?? []];

        scheme.PublicHolidays = request.PublicHolidays;
        scheme.FullTimeDaysPerWeek = request.FullTimeDaysPerWeek;
        scheme.FullTimeWeeklyHours = request.FullTimeWeeklyHours;
        scheme.PartTimeFormula = request.PartTimeFormula;
        scheme.MinServiceDays = request.MinServiceDays;
        scheme.ExcludeProbation = request.ExcludeProbation;
        scheme.WaitingDays = request.WaitingDays;
        scheme.LinkingDays = request.LinkingDays;
        scheme.ApplyStatutory = request.ApplyStatutory;
        scheme.SelfCertDays = request.SelfCertDays;
        scheme.ReturnToWork = request.ReturnToWork;
        scheme.ReturnToWorkAfterDays = request.ReturnToWorkAfterDays;
        scheme.OccupationalHealthAfterDays = request.OccupationalHealthAfterDays;
        scheme.PayrollCode = Trimmed(request.PayrollCode);
        scheme.ExportToPayroll = request.ExportToPayroll;
    }

    private async Task<IReadOnlyList<SicknessSchemeDto>> DescribeAsync(
        IReadOnlyList<SicknessScheme> schemes,
        CancellationToken cancellationToken)
    {
        if (schemes.Count == 0)
        {
            return [];
        }

        List<Guid> ids = [.. schemes.Select(scheme => scheme.Id)];

        // How many people are on each, so the list screen can say so before somebody
        // tries to archive one and is refused.
        Dictionary<Guid, int> enrolled = await dbContext.SicknessSchemeEnrolments
            .AsNoTracking()
            .Where(enrolment => ids.Contains(enrolment.SchemeId) && enrolment.EffectiveTo == null)
            .GroupBy(enrolment => enrolment.SchemeId)
            .Select(group => new { SchemeId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.SchemeId, row => row.Count, cancellationToken);

        return [.. schemes.Select(scheme => Describe(scheme, enrolled.GetValueOrDefault(scheme.Id)))];
    }

    internal static SicknessSchemeDto Describe(SicknessScheme scheme, int enrolledCount) => new()
    {
        Id = scheme.Id,
        Name = scheme.Name,
        Description = scheme.Description,
        Reference = scheme.Reference,
        Status = scheme.Status,
        IsSystem = scheme.IsSystem,
        Period = scheme.Period,
        RollingMonths = scheme.RollingMonths,
        Unit = scheme.Unit,
        Steps = [.. scheme.Steps.Select(Step)],
        ServiceBands =
        [
            .. scheme.ServiceBands
                .OrderBy(band => band.MinServiceMonths)
                .Select(band => new SicknessServiceBandDto
                {
                    MinServiceMonths = band.MinServiceMonths,
                    Steps = [.. band.Steps.Select(Step)],
                }),
        ],
        PublicHolidays = scheme.PublicHolidays,
        FullTimeDaysPerWeek = scheme.FullTimeDaysPerWeek,
        FullTimeWeeklyHours = scheme.FullTimeWeeklyHours,
        PartTimeFormula = scheme.PartTimeFormula,
        MinServiceDays = scheme.MinServiceDays,
        EmploymentTypeIds = [.. scheme.EmploymentTypeIds],
        ExcludeProbation = scheme.ExcludeProbation,
        WaitingDays = scheme.WaitingDays,
        LinkingDays = scheme.LinkingDays,
        ApplyStatutory = scheme.ApplyStatutory,
        SelfCertDays = scheme.SelfCertDays,
        ReturnToWork = scheme.ReturnToWork,
        ReturnToWorkAfterDays = scheme.ReturnToWorkAfterDays,
        OccupationalHealthAfterDays = scheme.OccupationalHealthAfterDays,
        PayrollCode = scheme.PayrollCode,
        ExportToPayroll = scheme.ExportToPayroll,
        NotifyOnSick = [.. scheme.NotifyOnSick],
        NotifyOnReturn = [.. scheme.NotifyOnReturn],
        EnrolledCount = enrolledCount,
        CreatedAt = scheme.CreatedAt,
        UpdatedAt = scheme.UpdatedAt == scheme.CreatedAt ? null : scheme.UpdatedAt,
    };

    private static SicknessSchemeStepDto Step(SicknessSchemeStep step) => new()
    {
        Label = step.Label,
        Amount = step.Amount,
        PayPercent = step.PayPercent,
    };

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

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
