using Motee.Domain.Common;
using Motee.Domain.Leave;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Leave;

// The leave setup a new company starts with.
//
// Country-dependent, unlike the other seeders here, because statutory minimums differ and
// a shared default would be wrong for one of the two countries on the day it was written.
// These are starting points a tenant edits freely, like the access levels and the
// approval chain beside them.
internal sealed class LeaveSeeder(MoteeDbContext dbContext, TimeProvider timeProvider)
{
    // Statutory minimums, not generous defaults. A company that offers more should say so
    // deliberately rather than inherit a number we invented — and one that never looks at
    // the screen is at least compliant.
    //
    // UK: 28 days including bank holidays (Working Time Regulations). Recorded as 28 with
    // holidays excluded from the count, which is how most UK employers actually run it —
    // the alternative charges staff for days the office is shut.
    //
    // Nigeria: 6 working days after twelve months' service (Labour Act s.18). Low enough
    // that most employers improve on it, which is exactly why it should be visible rather
    // than assumed.
    private static decimal AnnualDaysFor(CountryCode country) =>
        country == CountryCode.UnitedKingdom ? 28m : 6m;

    // Statutory sick pay in both countries runs far longer than most companies grant in
    // full pay. Twelve days is a common company scheme and a number HR will recognise as
    // ours rather than the law's.
    private const decimal SickDays = 12m;

    // The leave year the seeded schemes are written against. January, because that is
    // what TenantSettings starts at — and a scheme whose year disagrees with the
    // company's is refused when anybody tries to save it, so a seeded one that did
    // would be uneditable from the day it was made.
    private const int SeededLeaveYearStartMonth = 1;

    // The hours a full-time week is pro-rated against. 37.5 rather than 40: a 9-to-5
    // with an hour for lunch is what most of these contracts actually say, and this is
    // the divisor every part-time entitlement is measured by.
    private const decimal SeededWeeklyHours = 37.5m;

    public void Seed(Guid tenantId, CountryCode country)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        Dictionary<string, Guid> typeIds = [];

        typeIds["annual"] = AddType(tenantId, now, "annual", "Annual Leave", 0, policy => policy with
        {
            DaysPerYear = AnnualDaysFor(country),
            MinNoticeDays = 14,
            MaxConsecutiveDays = 0,
            CarryOverAllowed = true,
            MaxCarryOverDays = 5m,
            CarryOverExpiryMonths = 3,
            AccruesMonthly = true,
            PublicHolidayNote = "Public holidays are not deducted from your entitlement.",
        });

        // No notice, because nobody gives notice of falling ill. A fit note is what the
        // policy asks for instead, and only past a week — asking for one on day one is
        // how staff come to work ill.
        typeIds["sick"] = AddType(tenantId, now, "sick", "Sick Leave", 1, policy => policy with
        {
            DaysPerYear = SickDays,
            MinNoticeDays = 0,
            RequiresMedicalCertificate = true,
            AttachmentRequirement = "Fit note required for absences longer than 7 days.",
        });

        // Statutory maternity is far longer than annual leave and is not a bank anybody
        // runs down — it is a block of time around one event, so the entitlement is a
        // ceiling per occasion rather than days that lapse at the year end.
        typeIds["maternity"] = AddType(
            tenantId, now, "maternity", "Maternity Leave", 2, policy => policy with
        {
            DaysPerYear = country == CountryCode.UnitedKingdom ? 365m : 84m,
            MinNoticeDays = 28,
            TracksBalance = false,
        });

        typeIds["paternity"] = AddType(
            tenantId, now, "paternity", "Paternity Leave", 3, policy => policy with
        {
            DaysPerYear = country == CountryCode.UnitedKingdom ? 10m : 5m,
            MinNoticeDays = 28,
            TracksBalance = false,
        });

        typeIds["compassionate"] = AddType(
            tenantId, now, "compassionate", "Compassionate Leave", 4, policy => policy with
        {
            DaysPerYear = 5m,
            MinNoticeDays = 0,
            TracksBalance = false,
        });

        // Unpaid leave has no entitlement to run down — the limit is what a manager will
        // agree to, not a number of days somebody has banked.
        typeIds["unpaid"] = AddType(
            tenantId, now, "unpaid", "Unpaid Leave", 5, policy => policy with
        {
            DaysPerYear = 0m,
            MinNoticeDays = 14,
            IsPaidType = false,
            TracksBalance = false,
        });

        SeedSchemes(tenantId, country, typeIds, now);

        SeedHolidays(tenantId, country, now);
    }

    // The entitlement packages a new company starts with.
    //
    // Nobody is enrolled on them. That is deliberate: an enrolment changes what people
    // are entitled to, and a figure that appeared because of a seeder is a figure
    // nobody decided. The policies above keep answering until HR puts somebody on a
    // scheme, which is the fallback the whole design turns on.
    //
    // Starting points a tenant edits, like the access levels and the approval chain
    // beside them — so the schemes screen opens with something to read rather than
    // empty, and the shape of a scheme is visible before anybody has to invent one.
    private void SeedSchemes(
        Guid tenantId,
        CountryCode country,
        IReadOnlyDictionary<string, Guid> typeIds,
        DateTimeOffset now)
    {
        if (country == CountryCode.UnitedKingdom)
        {
            // 5.6 weeks is the statutory minimum, which is 28 days on a five-day week.
            // Recorded as days rather than weeks because that is the number on the
            // screen, and bank holidays counted within it — the common UK arrangement,
            // and the one the leave policy's own note already describes.
            AddScheme(
                tenantId, now, "Standard UK Holiday Scheme",
                "5.6 weeks' statutory holiday including bank holidays, one extra day a "
                + "year after two years' service up to five, and family leave.",
                PublicHolidayTreatment.Included,
                [
                    Entitlement(typeIds, "annual", 28, carryOverMax: 5, carryOverExpiry: 3),
                    Entitlement(typeIds, "maternity", 52, LeaveUnit.Weeks, proRata: false),
                    Entitlement(typeIds, "paternity", 2, LeaveUnit.Weeks, proRata: false),
                    Entitlement(typeIds, "compassionate", 5, proRata: false),
                    Entitlement(typeIds, "unpaid", 10, proRata: false, paid: false),
                ],
                [
                    new LeaveServiceIncrement { AfterYears = 2, ExtraDays = 1 },
                    new LeaveServiceIncrement { AfterYears = 3, ExtraDays = 2 },
                    new LeaveServiceIncrement { AfterYears = 4, ExtraDays = 3 },
                    new LeaveServiceIncrement { AfterYears = 5, ExtraDays = 4 },
                    new LeaveServiceIncrement { AfterYears = 6, ExtraDays = 5 },
                ],
                maxServiceExtraDays: 5);

            AddScheme(
                tenantId, now, "Senior Leadership Holiday Scheme",
                "30 days on top of bank holidays, with a larger carry-over.",
                PublicHolidayTreatment.InAddition,
                [
                    Entitlement(typeIds, "annual", 30, carryOverMax: 10, carryOverExpiry: 6),
                    Entitlement(typeIds, "maternity", 52, LeaveUnit.Weeks, proRata: false),
                    Entitlement(typeIds, "paternity", 2, LeaveUnit.Weeks, proRata: false),
                    Entitlement(typeIds, "compassionate", 10, proRata: false),
                ],
                [],
                maxServiceExtraDays: 0);

            return;
        }

        // Nigeria. Twenty days rather than the Labour Act's six: the statutory figure is
        // low enough that almost every employer improves on it, so six is the right
        // default for the *policy* — which is a compliance floor — and a wrong one for a
        // scheme, which is what a company actually offers.
        AddScheme(
            tenantId, now, "Standard Leave Scheme",
            "20 working days' annual leave, rising with service, plus statutory "
            + "maternity and paternity leave.",
            PublicHolidayTreatment.InAddition,
            [
                Entitlement(typeIds, "annual", 20, carryOverMax: 5, carryOverExpiry: 3),
                Entitlement(typeIds, "maternity", 12, LeaveUnit.Weeks, proRata: false),
                Entitlement(typeIds, "paternity", 5, proRata: false),
                Entitlement(typeIds, "compassionate", 5, proRata: false),
                Entitlement(typeIds, "unpaid", 10, proRata: false, paid: false),
            ],
            [
                new LeaveServiceIncrement { AfterYears = 5, ExtraDays = 2 },
                new LeaveServiceIncrement { AfterYears = 10, ExtraDays = 5 },
            ],
            maxServiceExtraDays: 5);

        // Accruing rather than granted up front, which is the point of a separate
        // scheme for fixed-term staff: somebody six months into a twelve-month contract
        // has earned half of it and not all of it.
        AddScheme(
            tenantId, now, "Contract Staff Leave Scheme",
            "Accruing annual leave for fixed-term contract staff.",
            PublicHolidayTreatment.InAddition,
            [
                Entitlement(typeIds, "annual", 15, accrual: AccrualMethod.Monthly),
                Entitlement(typeIds, "compassionate", 3, proRata: false),
            ],
            [],
            maxServiceExtraDays: 0);
    }

    private void AddScheme(
        Guid tenantId,
        DateTimeOffset now,
        string name,
        string description,
        PublicHolidayTreatment publicHolidays,
        IReadOnlyList<LeaveSchemeEntitlement?> entitlements,
        IReadOnlyList<LeaveServiceIncrement> increments,
        decimal maxServiceExtraDays)
    {
        dbContext.LeaveSchemes.Add(new LeaveScheme
        {
            Id = Guid.NewGuid(),

            // Set explicitly: registration runs before any tenant is current, so the
            // context has nothing to stamp this from.
            TenantId = tenantId,
            Name = name,
            Description = description,
            Status = LeaveSchemeStatus.Active,

            // Kept rather than deletable, so an employee enrolled on one never points at
            // nothing. The entitlements are still theirs to change.
            IsSystem = true,
            LeaveYearStartMonth = SeededLeaveYearStartMonth,

            // Nulls dropped: a scheme cannot grant a leave type the tenant does not
            // have, and an entitlement pointing at nothing would be a blank row with a
            // number beside it.
            Entitlements = [.. entitlements.OfType<LeaveSchemeEntitlement>()],
            ServiceIncrements = [.. increments],
            MaxServiceExtraDays = maxServiceExtraDays,
            PublicHolidays = publicHolidays,
            FullTimeDaysPerWeek = 5m,
            FullTimeWeeklyHours = SeededWeeklyHours,
            PartTimeFormula = LeavePartTimeFormula.DaysRatio,
            MinNoticeDays = 14,
            AllowHalfDays = true,
            NotifyOnRequest = ["line_manager"],
            NotifyOnApproval = ["employee", "hr_contact"],
            CreatedAt = now,
            UpdatedAt = now,
        });
    }

    private static LeaveSchemeEntitlement? Entitlement(
        IReadOnlyDictionary<string, Guid> typeIds,
        string code,
        decimal amount,
        LeaveUnit unit = LeaveUnit.Days,
        AccrualMethod accrual = AccrualMethod.Upfront,
        bool proRata = true,
        decimal carryOverMax = 0,
        int carryOverExpiry = 0,
        bool paid = true) =>
        typeIds.TryGetValue(code, out Guid leaveTypeId)
            ? new LeaveSchemeEntitlement
            {
                LeaveTypeId = leaveTypeId,
                Amount = amount,
                Unit = unit,
                Accrual = accrual,
                ProRataJoiners = proRata,
                CarryOverMax = carryOverMax,
                CarryOverExpiryMonths = carryOverExpiry,
                Paid = paid,
            }
            : null;

    // This year and the next two. Far enough ahead that somebody booking Christmas in
    // eighteen months gets the right day count, and short enough that the rows stay
    // reviewable — a tenant who wants more can add years, and the calendar is computed so
    // extending is arithmetic rather than research.
    public void SeedHolidays(Guid tenantId, CountryCode country, DateTimeOffset now)
    {
        int thisYear = now.Year;

        for (int year = thisYear; year <= thisYear + 2; year++)
        {
            foreach ((DateOnly date, string name) in PublicHolidayCalendar.For(country, year))
            {
                dbContext.PublicHolidays.Add(new PublicHoliday
                {
                    Id = Guid.NewGuid(),

                    // Set explicitly: registration runs before any tenant is current, so
                    // the context has nothing to stamp these from.
                    TenantId = tenantId,
                    Date = date,
                    Name = name,
                    CountryCode = country.Value,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }
        }
    }

    // Returns the type's id, which the seeded schemes above need: a scheme's
    // entitlements name leave types by id, and generating them here is the only place
    // that knows which id went with which code.
    private Guid AddType(
        Guid tenantId,
        DateTimeOffset now,
        string code,
        string name,
        int sequence,
        Func<PolicyDraft, PolicyDraft> configure)
    {
        PolicyDraft draft = configure(new PolicyDraft());

        Guid typeId = Guid.NewGuid();

        dbContext.LeaveTypes.Add(new LeaveType
        {
            Id = typeId,
            TenantId = tenantId,
            Code = code,
            Name = name,
            IsPaid = draft.IsPaidType,
            IsActive = true,
            Sequence = sequence,
            CreatedAt = now,
            UpdatedAt = now,
        });

        dbContext.LeavePolicies.Add(new LeavePolicy
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            LeaveTypeId = typeId,
            Name = $"{name} Policy",
            DaysPerYear = draft.DaysPerYear,
            MinNoticeDays = draft.MinNoticeDays,
            MaxConsecutiveDays = draft.MaxConsecutiveDays,
            ExcludePublicHolidays = true,
            RequiresMedicalCertificate = draft.RequiresMedicalCertificate,
            AttachmentRequirement = draft.AttachmentRequirement,
            TracksBalance = draft.TracksBalance,
            CarryOverAllowed = draft.CarryOverAllowed,
            MaxCarryOverDays = draft.MaxCarryOverDays,
            CarryOverExpiryMonths = draft.CarryOverExpiryMonths,
            AccruesMonthly = draft.AccruesMonthly,
            PublicHolidayNote = draft.PublicHolidayNote,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        });

        return typeId;
    }

    // A plain bag so each type above reads as the handful of things that make it
    // different, rather than as fifteen arguments most of which are the default.
    private sealed record PolicyDraft
    {
        public decimal DaysPerYear { get; init; }

        public int MinNoticeDays { get; init; }

        public int MaxConsecutiveDays { get; init; }

        public bool RequiresMedicalCertificate { get; init; }

        public string? AttachmentRequirement { get; init; }

        public bool CarryOverAllowed { get; init; }

        public decimal MaxCarryOverDays { get; init; }

        public int CarryOverExpiryMonths { get; init; }

        public bool AccruesMonthly { get; init; }

        public string? PublicHolidayNote { get; init; }

        public bool IsPaidType { get; init; } = true;

        public bool TracksBalance { get; init; } = true;
    }
}
