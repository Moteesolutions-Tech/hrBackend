namespace Motee.Domain.Common;

// Where a dashboard item or a notice sends somebody.
//
// These are the frontend's own paths. They are here because a notification has
// to carry the place to go along with the thing it is about, and the item is
// rendered as a real link rather than as something the screen resolves itself.
//
// Gathered into one list after five of them rotted unnoticed. Each had been
// left behind by a reorganisation of the app's routes — assets moved from
// /organization to /operations, an employee's leave and training moved under
// /time-off and /growth, employee relations became /admin/grievance — and
// nothing failed, because a wrong path is still a valid string. They were
// scattered across six files, so there was nowhere to notice them together.
//
// Nothing on this side can check a path against the app's router. One list and
// a test naming every value is the guard available: a change here is a change
// the test states, and the pair is reviewed against the frontend's routes.
public static class ClientRoutes
{
    // ── the HR console ──────────────────────────────────────────────────

    public const string Employees = "/organization/employees";

    public const string Assets = "/operations/assets";

    public const string Contracts = "/operations/contracts";

    public const string Documents = "/operations/documents";

    public const string Submissions = "/hr-action-center/submissions";

    // One approval. Both portals render the same detail component under a
    // different base path, which is why there are two of these and why a notice
    // has to pick — see ApprovalNotices. Sending a line manager to the console
    // route is a screen the console refuses them; sending an HR admin to the
    // employee route drops them outside the register they work from.
    public static string Submission(Guid approvalId) =>
        $"{Submissions}/{approvalId}";

    // The grievance and disciplinary list. Not under hr-action-center, which is
    // where it reads as though it should be.
    public const string EmployeeRelations = "/admin/grievance";

    // One case. This screen exists, unlike the single-ticket one below, so a notice
    // about a case lands on the case rather than on a list to search.
    public static string Case(Guid caseId) =>
        $"{EmployeeRelations}/{caseId}";

    // The help desk queue the agents work from.
    //
    // There is no screen for one ticket on either side of the product — both portals
    // render the queue and open a ticket inside it — so every ticket notice lands on
    // the list and names the reference in its body. Worth revisiting if a detail route
    // appears.
    public const string Helpdesk = "/workspace/helpdesk";

    public const string Expenses = "/time-payroll/expenses";

    public static string Claim(Guid claimId) =>
        $"{Expenses}/{claimId}";

    public const string Attendance = "/time-payroll/attendance";

    public const string Tasks = "/hr-action-center/tasks";

    public const string WorkforceLens = "/organization/workforce-lens";

    // One risk. The id is a rule id and a subject glued together — "rtw-expired:{guid}"
    // — so it is escaped, as the client escapes it building the same link.
    public static string WorkforceRisk(string riskId) =>
        $"{WorkforceLens}/risks/{Uri.EscapeDataString(riskId)}";

    // The list. There is no screen for one request on its own, so a notice
    // about a single booking lands on the list that holds it rather than on a
    // route that does not exist.
    public const string Leave = "/time-payroll/leave";

    // ── what an employee is shown ───────────────────────────────────────
    //
    // Separate because the HR console refuses them. An employee's own notice
    // pointing at an HR screen is a dead end even when the route is real.

    public const string MyDocuments = "/employee/documents";

    public const string MyLeave = "/time-off/request";

    public const string MyTraining = "/growth/training";

    // Where somebody who is not an HR user is told to go about work on a risk plan. The
    // risk screen itself sits behind organization.workforce-lens, which a collaborator
    // on a branch's action plan has no reason to hold.
    public const string MyTasks = "/employee/tasks";

    // Where somebody reads a congratulation they were sent. The employee half: the
    // console renders the same screen under /workspace/community, which an employee with
    // no access level cannot open — and everybody has a birthday.
    public const string MyCommunity = "/company/community";

    // The self-service half of Submission above. /employee/approvals/{id} also
    // answers, and redirects here — so this is the one to send people to.
    public static string MySubmission(Guid approvalId) =>
        $"/employee/submissions/{approvalId}";

    // Where somebody reads their own help desk tickets. The console's queue is behind
    // workspace.helpdesk, which the person who raised the ticket has no reason to hold.
    public const string MyHelpdesk = "/company/helpdesk";

    public const string MyExpenses = "/employee/expenses";

    // One claim of theirs. A decision on a claim is about a single claim and this
    // screen answers for it, so the notice goes straight there.
    public static string MyClaim(Guid claimId) =>
        $"{MyExpenses}/{claimId}";

    public static string Employee(Guid employeeId) =>
        $"{Employees}/{employeeId}";

    public static string SicknessRecord(Guid recordId) =>
        $"/time-payroll/sickness/records/{recordId}";
}
