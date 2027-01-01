using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Controllers;
using Motee.Domain.Authorization;

namespace Motee.Tests.Authorization;

// Every read on a self-service module is either gated or deliberately open.
//
// This test exists because one bug was found three times. SelfServicePolicy grants
// View at Self scope to any signed-in employee on ten person-centric modules — that is
// what makes self-service work without an access level each. The permission handler
// succeeds on any scope above None, so the attribute alone admits every member of
// staff, and the endpoint is then expected to narrow its own query.
//
// Endpoints that forgot came to light in three separate sweeps: the organisation-wide
// registers, then GET /learning/enrollments, then every read of one record by its id.
// Each time the sweep looked complete. The structural problem is that passing the
// permission check is not narrowing, and nothing stopped the next endpoint forgetting.
//
// So this is an inventory rather than a rule. Every View-gated GET on a floor module
// must either declare a MinimumScope — "more than your own records" — or appear below
// with a reason. A new endpoint that does neither fails the build, which is the point:
// the decision becomes compulsory instead of remembered.
public class SelfServiceReadGateTests
{
    // Reads that deliberately need nothing beyond the floor's own grant, each with the
    // reason it is safe. Keyed "Controller.Action".
    //
    // Three kinds appear here. A route that is somebody's own records by construction
    // (the /mine family, which takes the caller's id from the token and never an
    // argument). A read whose service narrows by a viewer rather than by the attribute,
    // where the gate would be redundant. And a genuine public-to-staff read, of which
    // there is one.
    private static readonly Dictionary<string, string> DeliberatelyOpen = new(StringComparer.Ordinal)
    {
        // The course catalogue is not personal data: it is the list of training the
        // company offers, and somebody has to read it to enrol. Their own enrolments
        // are learning/mine; who else is on a course is learning/enrollments, which is
        // gated.
        ["LearningController.Courses"] = "A course catalogue is not personal data.",
        ["LearningController.Course"] = "One course from that same catalogue.",

        // Narrowed by the viewer inside the service, which is stricter than the
        // attribute could be: these answer null or an empty set for anything out of
        // reach rather than refusing the whole call, so self-service keeps working.
        ["ContractsController.Get"] = "Narrowed by Viewer in ContractService.GetAsync.",
        ["LeaveController.Get"] = "Narrowed by Viewer in LeaveRequestService.GetAsync.",
        ["ExpenseClaimsController.Get"] = "Narrowed by Viewer in ExpenseClaimService.GetAsync.",
        ["PerformanceReviewsController.Get"] =
            "Narrowed by Viewer in PerformanceReviewService.GetAsync.",
        ["PerformanceGoalsController.Get"] =
            "Narrowed by Viewer in PerformanceGoalService.GetAsync.",
        ["TimesheetsController.Get"] = "Narrowed by Viewer in TimesheetService.GetAsync.",
        ["DocumentsController.Get"] = "Narrowed by Viewer in DocumentService.GetAsync.",
        ["DocumentsController.Acknowledgements"] =
            "Narrowed by the same rule as reading the document.",
        ["ApprovalsController.Get"] =
            "Narrowed by Viewer in ApprovalService.GetAsync: raiser, approver, or subject in reach.",
        ["ApprovalsController.ForSubject"] = "Narrowed by the same rule as ApprovalsController.Get.",
        ["LeaveBalancesController.ForEmployee"] =
            "Narrowed by Viewer in LeaveBalanceService.ForEmployeeAsync.",
        ["LeaveBalancesController.AdjustmentsForEmployee"] =
            "Narrowed by Viewer in LeaveBalanceService.AdjustmentsAsync, as the balance it explains.",
        ["LeaveSchemesController.ForEmployee"] =
            "Narrowed by Viewer in LeaveSchemeService.ForEmployeeAsync; the register itself is gated.",

        // Employees is the one floor module whose register narrowed from the start: the
        // query carries the scope the controller resolved, so every read of it is
        // already reach-limited.
        ["EmployeesController.List"] = "EmployeeQuery.Scope narrows this.",
        ["EmployeesController.Get"] = "Reachability checked against the granted scope.",
        ["EmployeesController.Guarantors"] = "Reachability narrowed in the controller.",

        // Same narrowing as the guarantors beside it, and Self scope is what makes it
        // serve self-service: somebody reading the documents they filed themselves.
        // The files behind the ids are checked again on the way out, in
        // FileUploadService.ReadableAsync.
        ["EmployeesController.JoinerDocuments"] = "Reachability narrowed in the controller.",
        ["EmployeesController.ChangeRequests"] = "Reachability narrowed against the granted scope.",

        // What is on one person's file, and the work on their list. Both narrowed by
        // Viewer in the service rather than gated, and for the same reason as the
        // profile record sets above: at Self scope each resolves to the caller's own,
        // which is what makes one route serve both My Profile and HR's view of a
        // colleague. Requiring more than the floor would take the first away.
        ["EmployeesController.Documents"] =
            "Narrowed by Viewer in DocumentService.ForEmployeeAsync.",

        // How complete one person's record is. Narrowed by Viewer in the service, and
        // open at the floor on purpose: this is the completion card on somebody's own
        // profile, and the whole point of it is that they can see what to fill in. The
        // company-wide roll-up is employees/data-quality, which is gated.
        ["EmployeesController.ProfileCompletion"] =
            "Narrowed by Viewer in WorkforceDataQualityService.ForAsync.",
        ["EmployeesController.Tasks"] = "Narrowed by Viewer in TaskService.ForEmployeeAsync.",

        // Where somebody has been posted. Narrowed by Viewer in the service, and open at
        // the floor on purpose: this is the posting history on an employee's own record,
        // and it shows them approved moves only — a refused transfer is a decision taken
        // about them without them. Requiring more than the floor would take their own
        // history away to hide nothing.
        ["BranchMovesController.List"] = "Narrowed by Viewer in BranchMoveService.ForAsync.",
        ["AssetsController.List"] = "AssetQuery.Scope narrows this.",
        ["AssetsController.Get"] = "AssetQuery.Scope narrows this.",

        // The profile record sets. Narrowed by Viewer rather than gated because these
        // are also how an employee reads their own qualifications, checks, preferences
        // and history — requiring more than the floor would take that away, and the
        // service answers null for anybody out of reach.
        ["EmployeeProfileRecordsController.Qualifications"] =
            "Narrowed by Viewer in EmployeeProfileRecordService.QualificationsAsync.",
        ["EmployeeProfileRecordsController.BackgroundChecks"] =
            "Narrowed by Viewer in EmployeeProfileRecordService.BackgroundChecksAsync.",
        ["EmployeeProfileRecordsController.Preferences"] =
            "Narrowed by Viewer in EmployeeProfileRecordService.PreferencesAsync.",
        ["EmployeeProfileRecordsController.Timeline"] =
            "Narrowed by Viewer in EmployeeProfileRecordService.TimelineAsync.",
        ["EmployeeProfileRecordsController.Languages"] =
            "Narrowed by Viewer in EmployeeProfileRecordService.LanguagesAsync.",
        ["EmployeeProfileRecordsController.CareerAspirations"] =
            "Narrowed by Viewer in EmployeeProfileRecordService.CareerAspirationsAsync.",

        // The skill catalogue names nobody — it is the company's own list, and an
        // employee has to read it to record their own skills against it. One person's
        // skills are narrowed by Viewer; the gap is gated, because it is arithmetic
        // over people.
        ["SkillsController.List"] = "A skill catalogue is not personal data.",
        ["SkillsController.ForEmployee"] =
            "Narrowed by Viewer in SkillService.ForEmployeeAsync.",

        // Who has applied for what is a fact about them, and one their current manager
        // has no automatic business knowing. Narrowed by Viewer rather than gated,
        // because this is also how somebody reads their own applications.
        ["InternalJobsController.ForEmployee"] =
            "Narrowed by Viewer in InternalJobService.ForEmployeeAsync.",

        // Narrowed by the viewer rather than gated, because there is no
        // benefit-plans/mine route: this is how an employee reads their own
        // entitlement, so refusing everybody below HR would take that away.
        ["BenefitPlansController.ForEmployee"] =
            "Narrowed by Viewer in BenefitPlanService.ForEmployeeAsync.",

        // The company's own rules, which an employee has to be able to read in order to
        // follow them. None of these names a person.
        ["LeavePoliciesController.ListTypes"] =
            "The leave types the company offers; needed to book leave at all.",
        ["LeavePoliciesController.ListHolidays"] = "Public holidays. Dates, not people.",
        ["LeavePoliciesController.Blackouts"] =
            "When leave is refused, which somebody needs before asking for it.",
        ["WorkSchedulesController.List"] =
            "The shift patterns the company defines, not who is on them.",
        ["WorkSchedulesController.Get"] = "One of those patterns.",

        // The three places the staff talk to each other, which are company-wide by
        // design: a kudos wall only some people can read is a wall facing the wrong
        // way. Nothing here is narrowed because narrowing it would break what it is
        // for - these are the one kind of read on the floor that is meant to show
        // everybody's, and writing to them is still Create, and moderating them still
        // Edit.
        ["KudosController.Wall"] = "Public praise. Everybody's, on purpose.",
        ["KudosController.Get"] = "One of those, by id.",
        ["KudosController.Summary"] = "Counts over the wall above.",
        ["KudosController.Leaderboard"] = "Who has been thanked most; the point of a wall.",
        ["KudosController.Reactors"] = "Who reacted to a public post.",
        ["CommunityController.Feed"] = "The staff noticeboard. Company-wide by design.",
        ["CommunityController.Summary"] = "Counts over that noticeboard.",

        // Anonymity is kept inside the service rather than by this gate: an anonymous
        // suggestion's submitter never leaves SuggestionService except to its own
        // author. So opening the list to staff discloses nothing a reader should not
        // see, and a suggestion box only management can open is not a suggestion box.
        ["SuggestionsController.List"] = "The suggestion box, which the staff fill.",
        ["SuggestionsController.Get"] = "One suggestion; the submitter is hidden in the service.",
        ["SuggestionsController.Summary"] = "Counts over those suggestions.",
    };

    // Reads the floor can reach, as the API declares them today.
    private static IReadOnlyList<(string Key, string Module, DataScopeKind Minimum)> FloorReads()
    {
        List<(string, string, DataScopeKind)> found = [];

        foreach (Type controller in typeof(EmployeesController).Assembly
            .GetTypes()
            .Where(type => typeof(ControllerBase).IsAssignableFrom(type) && !type.IsAbstract))
        {
            foreach (MethodInfo action in controller.GetMethods(
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (action.GetCustomAttribute<HttpGetAttribute>() is null)
                {
                    continue;
                }

                // Method first, then the class: an action can carry its own, and a
                // controller can set one for all of them.
                RequiresPermissionAttribute? permission =
                    action.GetCustomAttributes<RequiresPermissionAttribute>().FirstOrDefault()
                    ?? controller.GetCustomAttributes<RequiresPermissionAttribute>()
                        .FirstOrDefault();

                if (permission is null || permission.Action != PermissionAction.View)
                {
                    continue;
                }

                // Only the modules the floor hands to everybody. Elsewhere, holding the
                // permission means somebody granted it on purpose, so a missing minimum
                // is not this class of bug.
                if (!SelfServicePolicy.Grants(permission.Module, PermissionAction.View))
                {
                    continue;
                }

                found.Add((
                    $"{controller.Name}.{action.Name}",
                    permission.Module,
                    permission.MinimumScope));
            }
        }

        return found;
    }

    [Fact]
    public void EveryFloorReadIsEitherGatedOrDeliberatelyOpen()
    {
        string[] unclassified =
        [
            .. FloorReads()
                .Where(read =>
                    read.Minimum <= DataScopeKind.Self
                    && !DeliberatelyOpen.ContainsKey(read.Key))
                .Select(read => $"{read.Key}  ({read.Module})")
                .Distinct()
                .Order(),
        ];

        Assert.True(
            unclassified.Length == 0,
            "These reads are on a module every signed-in employee holds at Self scope, "
            + "and they neither require a broader scope nor appear in DeliberatelyOpen. "
            + "Either add MinimumScope = DataScopeKind.DirectReports to the endpoint, or "
            + "add it to DeliberatelyOpen with the reason it is safe:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, unclassified.Select(line => "  " + line)));
    }

    // The allowlist is only worth having if it stays honest. An entry for an endpoint
    // that has since been gated, renamed or deleted is a line nobody will question
    // later, and it would quietly excuse a future endpoint that happened to take the
    // same name.
    [Fact]
    public void NothingInTheAllowlistIsStale()
    {
        HashSet<string> ungated =
        [
            .. FloorReads()
                .Where(read => read.Minimum <= DataScopeKind.Self)
                .Select(read => read.Key),
        ];

        string[] stale = [.. DeliberatelyOpen.Keys.Where(key => !ungated.Contains(key)).Order()];

        Assert.True(
            stale.Length == 0,
            "These are listed as deliberately open but no longer exist as ungated floor "
            + "reads — they have been gated, renamed or removed. Delete the entries:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, stale.Select(line => "  " + line)));
    }

    // The sweep is only as good as its reach. If this found nothing, the reflection has
    // stopped matching — a renamed attribute, a moved controller — and both tests above
    // would pass while checking nothing at all.
    [Fact]
    public void TheSweepActuallyFindsFloorReads() =>
        Assert.True(
            FloorReads().Count > 20,
            $"Only {FloorReads().Count} floor reads found, which is too few to be right: "
            + "the reflection has stopped matching the API.");
}
