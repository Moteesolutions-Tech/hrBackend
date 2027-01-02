using Motee.Domain.Common;

namespace Motee.Tests.Unit;

// The screens a dashboard item or a notice can send somebody to.
//
// Five of these were wrong and nothing failed. Each had been left behind by a
// reorganisation of the app's routes: an HR alert about an asset still issued
// to a leaver linked to /organization/assets after the screen became
// /operations/assets, and an employee with a pending leave request was sent to
// /employee/leave, which has never existed. They are rendered as real links —
// hr-alerts reads the href straight into a Link — so each was a 404 reached
// from the dashboard.
//
// Nothing on this side can check a path against the app's router, so the values
// are named here and the two are reviewed together. Written before the fix.
public class ClientRouteTests
{
    public static TheoryData<string> Routes =>
    [
        ClientRoutes.Employees,
        ClientRoutes.Assets,
        ClientRoutes.Contracts,
        ClientRoutes.Documents,
        ClientRoutes.Submissions,
        ClientRoutes.EmployeeRelations,
        ClientRoutes.Attendance,
        ClientRoutes.Leave,
        ClientRoutes.Tasks,
        ClientRoutes.WorkforceLens,
        ClientRoutes.MyDocuments,
        ClientRoutes.MyLeave,
        ClientRoutes.MyTraining,
        ClientRoutes.MyTasks,
        ClientRoutes.MyCommunity,
        ClientRoutes.Helpdesk,
        ClientRoutes.Expenses,
        ClientRoutes.MyHelpdesk,
        ClientRoutes.MyExpenses,
    ];

    [Theory]
    [MemberData(nameof(Routes))]
    public void EveryRouteIsAnAbsolutePath(string route)
    {
        Assert.StartsWith("/", route, StringComparison.Ordinal);
        Assert.DoesNotContain(' ', route);
        Assert.DoesNotContain("//", route, StringComparison.Ordinal);
        Assert.False(route.EndsWith('/'), route);
    }

    // Named rather than counted. A swap between two real routes passes every
    // other check here and still sends somebody to the wrong screen.
    [Fact]
    public void TheRoutesAreTheOnesTheAppServes()
    {
        Assert.Equal("/organization/employees", ClientRoutes.Employees);
        Assert.Equal("/operations/assets", ClientRoutes.Assets);
        Assert.Equal("/operations/contracts", ClientRoutes.Contracts);
        Assert.Equal("/operations/documents", ClientRoutes.Documents);
        Assert.Equal("/hr-action-center/submissions", ClientRoutes.Submissions);
        Assert.Equal("/admin/grievance", ClientRoutes.EmployeeRelations);
        Assert.Equal("/time-payroll/attendance", ClientRoutes.Attendance);
        Assert.Equal("/time-payroll/leave", ClientRoutes.Leave);
        Assert.Equal("/hr-action-center/tasks", ClientRoutes.Tasks);
        Assert.Equal("/organization/workforce-lens", ClientRoutes.WorkforceLens);
        Assert.Equal("/employee/documents", ClientRoutes.MyDocuments);
        Assert.Equal("/time-off/request", ClientRoutes.MyLeave);
        Assert.Equal("/growth/training", ClientRoutes.MyTraining);
        Assert.Equal("/employee/tasks", ClientRoutes.MyTasks);
        Assert.Equal("/company/community", ClientRoutes.MyCommunity);
        Assert.Equal("/workspace/helpdesk", ClientRoutes.Helpdesk);
        Assert.Equal("/time-payroll/expenses", ClientRoutes.Expenses);
        Assert.Equal("/company/helpdesk", ClientRoutes.MyHelpdesk);
        Assert.Equal("/employee/expenses", ClientRoutes.MyExpenses);
    }

    // What an employee is sent to has to be a screen an employee can open. The
    // HR console refuses them, so a notice pointing into it is a dead end even
    // where the route exists.
    [Theory]
    [InlineData(nameof(ClientRoutes.MyDocuments))]
    [InlineData(nameof(ClientRoutes.MyLeave))]
    [InlineData(nameof(ClientRoutes.MyTraining))]
    [InlineData(nameof(ClientRoutes.MyTasks))]
    [InlineData(nameof(ClientRoutes.MyCommunity))]
    [InlineData(nameof(ClientRoutes.MyHelpdesk))]
    [InlineData(nameof(ClientRoutes.MyExpenses))]
    public void AnEmployeesOwnRoutesStayOutOfTheHrConsole(string name)
    {
        string route = name switch
        {
            nameof(ClientRoutes.MyDocuments) => ClientRoutes.MyDocuments,
            nameof(ClientRoutes.MyLeave) => ClientRoutes.MyLeave,
            nameof(ClientRoutes.MyTasks) => ClientRoutes.MyTasks,
            nameof(ClientRoutes.MyCommunity) => ClientRoutes.MyCommunity,
            nameof(ClientRoutes.MyHelpdesk) => ClientRoutes.MyHelpdesk,
            nameof(ClientRoutes.MyExpenses) => ClientRoutes.MyExpenses,
            _ => ClientRoutes.MyTraining,
        };

        Assert.DoesNotContain(
            route.Split('/', StringSplitOptions.RemoveEmptyEntries)[0],
            new[] { "organization", "operations", "hr-action-center", "admin", "talent", "time-payroll" });
    }

    [Fact]
    public void ARecordRouteCarriesItsId()
    {
        Guid id = Guid.NewGuid();

        Assert.Equal($"/organization/employees/{id}", ClientRoutes.Employee(id));
        Assert.Equal($"/time-payroll/sickness/records/{id}", ClientRoutes.SicknessRecord(id));
        Assert.Equal($"/admin/grievance/{id}", ClientRoutes.Case(id));
        Assert.Equal($"/time-payroll/expenses/{id}", ClientRoutes.Claim(id));
        Assert.Equal($"/employee/expenses/{id}", ClientRoutes.MyClaim(id));
    }

    // A risk id is a rule id and a subject glued together with a colon, which a path
    // segment has to carry escaped — as the client escapes it building the same link.
    [Fact]
    public void ARiskRouteEscapesTheIdItCarries()
    {
        Guid id = Guid.NewGuid();

        Assert.Equal(
            $"/organization/workforce-lens/risks/rtw-expired%3A{id}",
            ClientRoutes.WorkforceRisk($"rtw-expired:{id}"));
    }

    // One approval, two paths. Both exist and both render the same detail
    // component; which one a notice carries depends on who is being told, so
    // getting either wrong sends half the approvers to a 404.
    [Fact]
    public void AnApprovalHasAPathInEachPortal()
    {
        Guid id = Guid.NewGuid();

        Assert.Equal($"/hr-action-center/submissions/{id}", ClientRoutes.Submission(id));
        Assert.Equal($"/employee/submissions/{id}", ClientRoutes.MySubmission(id));
    }
}
