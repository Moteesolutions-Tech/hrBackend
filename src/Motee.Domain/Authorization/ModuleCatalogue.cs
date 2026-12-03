using Motee.Domain.Identity;

namespace Motee.Domain.Authorization;

// Generated from the frontend's permissions/modules.ts and permissions/seeds.ts.
// The matrix is derived the same way the UI derives it: a module grants access to a
// listed role, and a role's action set is uniform across every module it can reach.
public static class ModuleCatalogue
{
    public static readonly IReadOnlyList<string> All =
    [
        "workspace.workflows",
        "submissions.queue",
        "submissions.workflows",
        "organization.company",
        "organization.branches",
        "organization.departments",
        "organization.structure",
        "organization.roles",
        "organization.headcount",
        "organization.employees",
        "organization.employment-types",
        "organization.benefit-plans",
        "organization.loans",
        "organization.eor",
        "organization.employee-checklist",
        "employee.medical",
        "employee.disciplinary",
        "employee.grievances",
        "employee.notes",

        // Pay figures about a named person, wherever they are reported. No screen and no
        // endpoints of its own, like the four sensitive sections above it — those are
        // gated inside the employee detail page, and this is gated inside the reports
        // screen's column list.
        //
        // Its own key because salary is recorded on the contract, so it used to ride on
        // operations.contracts — the permission for managing employment paperwork, which
        // every HR Manager holds organisation-wide by default. Filing somebody's contract
        // is not the same standing as reading the whole company's salaries, and while the
        // two were one key the pay-gap report was open to anybody who could do the first.
        //
        // The frontend's permissions matrix needs the same row, as it has for
        // employee.medical, or this is a permission nobody but the account owner can be
        // granted. Flagged in the handover.
        "employee.pay",
        "talent.workforce-requests",
        "talent.requisition",
        "talent.recruitment",
        "talent.hire-tracker",
        "talent.onboarding",
        "talent.offboarding",
        "talent.performance",
        "talent.training",
        "time-payroll.attendance",
        "time-payroll.leave",
        "time-payroll.sickness",
        "time-payroll.occupational-health",
        "time-payroll.shifts",
        "time-payroll.expenses",
        "operations.assets",
        "operations.documents",
        "operations.contracts",
        // No endpoints of its own, like analytics. Requesting an export happens
        // on the controller that owns the data, gated by that module; retrieving
        // your own finished export is self-service, and ExportService scopes it
        // to the account that asked for it. The key exists so HR can grant the
        // reports screen at all.
        "operations.reports",

        // Analytics has no endpoints of its own: every figure on it is a
        // projection over modules that already serve their own data. The key
        // exists so the permissions matrix can grant the screen at all —
        // without it, HR cannot give anybody analytics.
        "operations.analytics",

        "operations.workforce",

        // Like analytics, a projection: the lens pivots employees and
        // diversity declarations and serves nothing of its own. The key exists
        // because without it HR cannot grant the screen at all — it was
        // missing entirely, so the route was unreachable by anybody but the
        // account owner.
        "organization.workforce-lens",

        "workspace.announcements",
        "workspace.calendar",
        "workspace.kudos",
        "workspace.suggestions",
        "workspace.surveys",
        "workspace.helpdesk",
        "workspace.knowledge",
        "workspace.community",
        "workspace.projects",
        "admin.access-levels",
        "admin.users",
        "admin.audit-trail",
        "admin.grievance",
        "admin.settings",
    ];

    public static readonly IReadOnlyDictionary<string, IReadOnlyList<Role>> AccessByModule =
        new Dictionary<string, IReadOnlyList<Role>>
        {
            ["workspace.workflows"] = [Role.SuperAdmin, Role.HrAdmin],
            ["submissions.queue"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Finance, Role.LineManager, Role.Executive, Role.Recruiter, Role.ItAdmin, Role.Auditor, Role.ReadOnly],
            ["submissions.workflows"] = [Role.SuperAdmin, Role.HrAdmin],
            ["organization.company"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Auditor, Role.ReadOnly],
            ["organization.departments"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Auditor, Role.ReadOnly],
            // Its own module, not a corner of structure. The frontend grants
            // branches to Facilities Manager and withholds structure from
            // them, and grants structure to Line Manager and withholds
            // branches — so sharing one grant gets both wrong. Facilities
            // Manager is one of the roles this backend does not model, so it
            // is absent here the same way Payroll Admin is.
            ["organization.branches"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Auditor, Role.ReadOnly],
            ["organization.structure"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.LineManager, Role.Auditor, Role.ReadOnly],
            ["organization.roles"] = [Role.SuperAdmin, Role.HrAdmin, Role.Recruiter, Role.Auditor, Role.ReadOnly],
            ["organization.headcount"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Recruiter, Role.Executive, Role.Auditor, Role.ReadOnly],
            ["organization.employees"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.LineManager, Role.Recruiter, Role.Auditor, Role.ReadOnly],
            ["organization.employment-types"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Auditor, Role.ReadOnly],
            ["organization.benefit-plans"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Auditor, Role.ReadOnly],
            ["organization.loans"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Finance, Role.Auditor, Role.ReadOnly],
            ["organization.eor"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Finance, Role.Auditor, Role.ReadOnly],
            ["organization.employee-checklist"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Auditor, Role.ReadOnly],
            ["employee.medical"] = [Role.SuperAdmin, Role.HrAdmin],
            ["employee.disciplinary"] = [Role.SuperAdmin, Role.HrAdmin],
            ["employee.grievances"] = [Role.SuperAdmin, Role.HrAdmin],
            ["employee.notes"] = [Role.SuperAdmin, Role.HrAdmin],

            // Wider than the four sections above it, and narrower than contracts.
            //
            // Finance by its own description — payroll, benefits, compensation and
            // finance-side reporting. Executive, because the payroll cost of a department
            // is an executive figure. Auditor, because a pay-equity audit is the question
            // this answers and an auditor can read and export but change nothing.
            //
            // Not HR Manager, which is the case the key exists for: they run day-to-day
            // people operations and hold contracts organisation-wide, and that should not
            // carry everybody's salary. Not Read-only, which held contracts for the same
            // reason and is reference access rather than compensation. Not Line Manager,
            // who gets their team's roster — a report of their reports' pay is a
            // different thing and is not what the module is for.
            ["employee.pay"] = [Role.SuperAdmin, Role.HrAdmin, Role.Finance, Role.Executive, Role.Auditor],
            ["talent.workforce-requests"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.LineManager, Role.Executive, Role.Finance, Role.Auditor, Role.ReadOnly],
            // Raising a vacancy and running the hiring are different jobs with
            // different grants: a line manager asks and Finance signs off,
            // while the recruiter owns what happens next. Gating requisitions
            // on recruitment denied the two roles the module exists for and
            // handed it to the one it does not.
            ["talent.requisition"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.LineManager, Role.Finance, Role.Auditor, Role.ReadOnly],
            ["talent.recruitment"] = [Role.SuperAdmin, Role.HrAdmin, Role.Recruiter, Role.Auditor, Role.ReadOnly],

            // Wider than recruitment itself, because the tracker is the one
            // screen that answers "where has this got to" without exposing
            // candidates: it carries the role, the stage and the days since it
            // moved. A line manager waiting on a hire, and Finance watching
            // what the headcount they approved turned into, both belong here.
            ["talent.hire-tracker"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.LineManager, Role.Executive, Role.Recruiter, Role.Finance, Role.Auditor, Role.ReadOnly],
            ["talent.onboarding"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Recruiter, Role.Auditor, Role.ReadOnly],
            ["talent.offboarding"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Auditor, Role.ReadOnly],
            ["talent.performance"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.LineManager, Role.Auditor, Role.ReadOnly],
            ["talent.training"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Auditor, Role.ReadOnly],
            ["time-payroll.attendance"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.LineManager, Role.Finance, Role.Auditor, Role.ReadOnly],
            ["time-payroll.leave"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.LineManager, Role.Auditor, Role.ReadOnly],

            // Same roles as leave, because a line manager has to be able to
            // see their team is off. What the module does not carry is the
            // clinical detail: that follows the data scope, so a manager
            // reads "absent" where HR reads "mental health". Granting the
            // module and withholding the reason is the whole §10.8 design.
            ["time-payroll.sickness"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.LineManager, Role.Auditor, Role.ReadOnly],

            // The same roles as sickness, and for the same reason: a line
            // manager has to be able to see that somebody is under referral and
            // what adjustments were agreed, because they are the person who has
            // to deliver them.
            //
            // What the module does not carry for them is the case notes or the
            // absence reason — that follows the data scope, exactly as it does
            // on sickness, and the manager view is a shape with nowhere to put
            // either. Read-only is present because an auditor asking "was the
            // referral made on time" is the question this register answers.
            ["time-payroll.occupational-health"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.LineManager, Role.Auditor, Role.ReadOnly],

            // The same roles as attendance, because a rota is an attendance
            // decision: whoever judges lateness is whoever decides which hours
            // somebody was meant to work. Finance is here for the same reason
            // it is on attendance — rostered hours are what a shift premium is
            // calculated from.
            ["time-payroll.shifts"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.LineManager, Role.Finance, Role.Auditor, Role.ReadOnly],

            // Finance holds this one, unlike leave: the last step of an expense
            // chain is the pay-out, and whoever pays has to be able to see what
            // they are paying. Line managers validate their own team's claims
            // through the chain rather than through the module.
            ["time-payroll.expenses"] = [Role.SuperAdmin, Role.HrAdmin, Role.Finance, Role.LineManager, Role.Auditor, Role.ReadOnly],
            ["operations.assets"] = [Role.SuperAdmin, Role.HrAdmin, Role.ItAdmin, Role.Auditor, Role.ReadOnly],
            ["operations.documents"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Auditor, Role.ReadOnly],
            ["operations.contracts"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Auditor, Role.ReadOnly],
            ["operations.reports"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Finance, Role.Executive, Role.Auditor, Role.ReadOnly],
            ["operations.analytics"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Finance, Role.Executive, Role.Auditor, Role.ReadOnly],
            ["operations.workforce"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Recruiter, Role.Executive, Role.Auditor, Role.ReadOnly],

            // Narrower than the workforce screen it sits beside. The lens
            // groups people by diversity dimensions, and the suppression
            // threshold is what keeps a group of two from identifying
            // somebody — a protection that only works if the audience is
            // small to begin with.
            ["organization.workforce-lens"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Executive, Role.Auditor],
            ["workspace.announcements"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Finance, Role.LineManager, Role.Recruiter, Role.ItAdmin, Role.Auditor, Role.ReadOnly],

            // Narrower than it first looks. Reading the calendar and putting
            // things on your own and your reports' needs nothing — that is
            // self-service and line management. This grants the two wider
            // powers: writing on the company calendar, which everybody sees,
            // and writing on the calendar of somebody who is not yours.
            ["workspace.calendar"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Executive, Role.Auditor, Role.ReadOnly],
            ["workspace.kudos"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Finance, Role.LineManager, Role.Recruiter, Role.ItAdmin, Role.Auditor, Role.ReadOnly],
            ["workspace.suggestions"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Auditor, Role.ReadOnly],
            ["workspace.surveys"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Auditor, Role.ReadOnly],
            ["workspace.helpdesk"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.ItAdmin, Role.Auditor, Role.ReadOnly],
            ["workspace.knowledge"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Finance, Role.LineManager, Role.Recruiter, Role.ItAdmin, Role.Auditor, Role.ReadOnly],
            ["workspace.community"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Finance, Role.LineManager, Role.Recruiter, Role.ItAdmin, Role.Auditor, Role.ReadOnly],
            ["workspace.projects"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.LineManager, Role.Finance, Role.Auditor, Role.ReadOnly],
            ["admin.access-levels"] = [Role.SuperAdmin, Role.HrAdmin, Role.ItAdmin, Role.Auditor, Role.ReadOnly],

            // Managing accounts, as distinct from defining what a role may do.
            // Read-only is deliberately absent: the frontend withholds it
            // here while granting it on access levels, because a list of
            // people's accounts is not the same kind of reference data as a
            // permission matrix.
            ["admin.users"] = [Role.SuperAdmin, Role.HrAdmin, Role.ItAdmin, Role.Auditor],
            ["admin.audit-trail"] = [Role.SuperAdmin, Role.HrAdmin, Role.ItAdmin, Role.Auditor],
            ["admin.grievance"] = [Role.SuperAdmin, Role.HrAdmin, Role.HrManager, Role.Auditor, Role.ReadOnly],
            ["admin.settings"] = [Role.SuperAdmin, Role.HrAdmin, Role.ItAdmin],
        };
}
