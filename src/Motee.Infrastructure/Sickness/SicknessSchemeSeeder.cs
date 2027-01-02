using Motee.Domain.Common;
using Motee.Domain.Health;
using Motee.Domain.Sickness;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Sickness;

// The sick pay scheme a new company starts with.
//
// Nobody is enrolled on it, and that is deliberate. SicknessRuleResolver governs by
// enrolment and falls back to SicknessRules.Statutory for anybody on no scheme, so a
// seeded scheme with no enrolments changes nobody's rules — it gives the settings screen
// something to show and edit instead of an empty state that implies sickness is
// unconfigured when the statutory rules are in fact already running.
//
// Which is also why every process field here is set to what the fallback already says.
// If the seed disagreed with it, the day a company enrolled its staff their sickness
// rules would change under them without anybody having decided anything.
internal sealed class SicknessSchemeSeeder(MoteeDbContext dbContext, TimeProvider timeProvider)
{
    // Nigeria's Labour Act s.16: up to twelve working days' wages in a calendar year,
    // during absence certified by a registered medical practitioner.
    private const int NigerianPaidDays = 12;

    public void Seed(Guid tenantId, CountryCode countryCode)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        bool nigeria = countryCode == CountryCode.Nigeria;

        SeedStatutoryRates(tenantId, nigeria, now);

        dbContext.SicknessSchemes.Add(new SicknessScheme
        {
            Id = Guid.NewGuid(),

            // Set explicitly: registration runs before any tenant is current, so the
            // context has nothing to stamp this from.
            TenantId = tenantId,
            Name = nigeria ? "Statutory sick pay" : "Statutory sick pay (SSP)",
            Description = nigeria
                ? "Twelve working days at full pay in a calendar year, under the "
                    + "Labour Act. Edit this to record a more generous company scheme."
                : "Statutory Sick Pay only, with no company top-up. Edit this to "
                    + "record an occupational sick pay scheme.",
            IsSystem = true,

            // Active rather than Draft. The scheme service refuses to activate anything
            // that grants nothing, and both of these grant something — Nigeria through
            // its step, the UK through statutory pay — so this is a complete policy
            // rather than half of one somebody has to finish before using.
            Status = SicknessSchemeStatus.Active,

            // ── entitlement ─────────────────────────────────────────────────
            //
            // The two countries express the same idea in different places, which is why
            // this seeder is country dependent at all.
            //
            // Nigeria states the entitlement itself: twelve days at full pay, and no
            // statutory top-up behind it, because there is no SSP in Nigerian law to top
            // up with. The UK does the opposite — SSP is the floor set by law, so the
            // scheme grants nothing of its own and leans on it. A company with
            // occupational sick pay edits the steps; that is the normal case and this is
            // the honest starting point for it.
            ApplyStatutory = !nigeria,
            Steps = nigeria
                ?
                [
                    new SicknessSchemeStep
                    {
                        Label = "Full pay",
                        Amount = NigerianPaidDays,
                        PayPercent = 100,
                    },
                ]
                : [],

            // A calendar year in Nigeria because the Labour Act says so. Rolling in the
            // UK, which is the common arrangement and the one that stops somebody
            // resetting their entitlement by waiting for January.
            Period = nigeria ? EntitlementPeriod.LeaveYear : EntitlementPeriod.Rolling,

            // ── process ─────────────────────────────────────────────────────
            //
            // Everything below reproduces SicknessRules.Statutory. Set explicitly even
            // where it matches the property default, because the point is that these
            // agree with the fallback rather than that they happen to be the defaults —
            // a default changing is exactly the drift this guards against.
            ReturnToWork = ReturnToWorkTrigger.Always,
            SelfCertDays = 7,

            // The fallback leaves this null and defers to OhStages, and a scheme cannot:
            // zero on a scheme means "never refer automatically", which is not what null
            // means. So the seed states the number the fallback would have resolved to,
            // read from OhStages rather than written out, so the two cannot drift.
            OccupationalHealthAfterDays = OhStages.ReferralThresholdDays,

            // The line manager and HR, which is what the fallback tells and what the
            // client's own schemes default to. Silence is the other candidate and it is
            // the wrong one: an absence nobody is told about is the failure the notify
            // lists exist to fix.
            NotifyOnSick = ["line_manager", "hr_contact"],
            NotifyOnReturn = ["line_manager", "hr_contact"],

            CreatedAt = now,
            UpdatedAt = now,
        });
    }

    // The statutory rates a new company starts with.
    //
    // Nothing at all for Nigeria, which has no statutory sick pay: its entitlement is
    // stated in the scheme's own step instead, and a table of UK figures sitting behind
    // it would be a payment waiting to be made by mistake.
    //
    // The historic versions are seeded as well as the current one, not only the latest.
    // A company importing last year's absences has to be able to price them, and a
    // version list that starts at today answers every earlier day with nothing.
    private void SeedStatutoryRates(Guid tenantId, bool nigeria, DateTimeOffset now)
    {
        if (nigeria)
        {
            return;
        }

        // Figures to confirm against GOV.UK each April. Held here rather than in the
        // pay engine precisely so that confirming them is an edit to a row, not a
        // release: the engine reads whatever version was in force on the day.
        (string From, decimal Weekly, int Waiting, decimal? Floor, decimal? Cap, string Note)[]
            versions =
            [
                ("2024-04-06", 116.75m, 3, 123m, null, "2024/25 rates"),
                ("2025-04-06", 118.75m, 3, 125m, null, "2025/26 rates"),

                // The Employment Rights Act 2025 changed statutory sick pay from 6 April
                // 2026: no waiting days, no earnings floor, and the weekly figure capped
                // at 80% of normal earnings.
                ("2026-04-06", 123.25m, 0, null, 80m, "Employment Rights Act 2025"),
            ];

        foreach ((string from, decimal weekly, int waiting, decimal? floor, decimal? cap,
            string note) in versions)
        {
            dbContext.StatutorySickPayRates.Add(new StatutorySickPayRate
            {
                Id = Guid.NewGuid(),

                // Set explicitly: registration runs before any tenant is current, so the
                // context has nothing to stamp this from.
                TenantId = tenantId,
                EffectiveFrom = DateOnly.Parse(from, System.Globalization.CultureInfo.InvariantCulture),
                WeeklyRate = weekly,
                WaitingDays = waiting,
                LowerEarningsLimit = floor,
                EarningsPercentCap = cap,
                Note = note,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
    }
}
