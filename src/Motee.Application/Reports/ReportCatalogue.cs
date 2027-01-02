using Motee.Domain.Authorization;

namespace Motee.Application.Reports;

// What can be reported on, and which columns each dataset offers.
//
// This is deliberately not a query builder. The request was POST /reports/run taking a
// dataset plus arbitrary columns, filters, groupBy and sort — which is an API-level SQL
// builder, and this schema is the wrong shape for one. A good part of it is jsonb behind
// value converters: a blackout's departments, a holiday's exemptions, an access level's
// permissions, an intake request's field map. None of those can be filtered in SQL, so a
// generic engine over them either throws at runtime or quietly loads whole tables to
// filter in memory — and the second is worse, because it works until the table is big.
//
// A declared catalogue gives the same screen. Each dataset names its columns and which
// of them may be filtered; anything else is refused. The pattern is already here —
// EmployeeExportColumns does exactly this for one dataset, and ProfileFields and
// ApprovalIntake do it for their own surfaces — so this generalises something the
// codebase already relies on rather than introducing a new idea.
//
// Rows come from the module's own list service rather than fresh queries, so a report
// and the screen it reports on cannot disagree. That is the same reason
// /dashboard/mine delegates for its clock.
public enum ReportColumnKind
{
    Text,
    Number,

    // ISO on the wire. A date is a date whatever the reader's locale, and formatting
    // belongs to whoever draws the grid.
    Date,

    Boolean,
}

public sealed record ReportColumn
{
    // What the caller selects by. Stable across header rewording, like an export
    // column's key.
    public required string Key { get; init; }

    public required string Header { get; init; }

    public required ReportColumnKind Kind { get; init; }

    // Whether this column can be narrowed on. Only the ones a real query can narrow:
    // offering a filter the service has to apply in memory would be a filter that
    // works on a hundred rows and times out on a hundred thousand.
    public bool Filterable { get; init; }

    // Offered as a filter and never emitted as a cell.
    //
    // For the two ends of a range. One value cannot express two bounds, so a column
    // meaning "the day this happened" cannot also mean "on or after this day" — but the
    // report has only one list of keys, and a filter has to be on it to be accepted.
    //
    // A client draws its grid from the columns that are not filter-only, and its filter
    // bar from the ones that are filterable. Most columns are neither.
    public bool FilterOnly { get; init; }

    // A column needing its own permission on top of the dataset's, or null for the
    // ordinary case.
    //
    // Pay is why this exists. The reports screen declares an "Annual Salary" column on
    // a report gated by organization.employees, which as specified means anybody who
    // can open the staff list can read everyone's pay. The permission that governs it
    // is employee.pay, which exists for this and nothing else.
    //
    // Not operations.contracts, which is where this started. Salary is recorded on the
    // contract, so the contracts permission looked like the right one — but that is the
    // permission for managing employment paperwork, held organisation-wide by every HR
    // Manager. Filing somebody's contract is not the same standing as reading the whole
    // company's salaries, and while the two were one key the pay-gap report was open to
    // anybody who could do the first.
    //
    // The column is dropped and the rows are kept. A manager without pay access should
    // still get their team's roster — refusing the whole report would be worse, and
    // returning the column blank would read as "everybody earns nothing".
    public string? RequiresModule { get; init; }
}

// How to read a total. A count of people and an average length of service are both
// numbers on the wire and mean different things on a screen, and the alternative to
// saying which is a client holding its own list of "these ones are days" and getting it
// wrong the first time a figure is added.
public enum ReportFigureKind
{
    Count,

    // Days of leave or absence. Fractional: half days are real, and a department's
    // total can land on .5.
    Days,

    Years,

    Money,
}

// A figure a summary carries — one scalar, or one point's value in a breakdown.
//
// Declared in the catalogue beside the columns for the same reason the columns are:
// the screen draws itself from what the response says it contains, rather than holding
// a second copy of this list that goes out of step the first time a figure is added.
public sealed record ReportFigure
{
    public required string Key { get; init; }

    public required string Header { get; init; }

    public required ReportFigureKind Kind { get; init; }

    // What a reader needs to know to not misread it: which population it counts, or
    // which statuses it leaves out. Null where the header says everything.
    public string? Note { get; init; }
}

public sealed record ReportDataset
{
    public required string Key { get; init; }

    public required string Label { get; init; }

    // How the reports screen groups them: People, Operations, Talent.
    public required string Group { get; init; }

    // The module permission the dataset's own screen is behind. A report is the same
    // data in a different shape, so it is the same permission — somebody who cannot
    // open the leave screen has no business exporting it.
    public required string Module { get; init; }

    public required IReadOnlyList<ReportColumn> Columns { get; init; }

    // The single figures this dataset totals, per department and for the company. Empty
    // for a dataset with no summary, which is most of them for now.
    public IReadOnlyList<ReportFigure> Measures { get; init; } = [];

    // The breakdowns it totals — employment type, month, leave type. Each is a list of
    // points rather than a scalar, and the figure describes what one point's value is.
    public IReadOnlyList<ReportFigure> Series { get; init; } = [];
}

public static class ReportCatalogue
{
    public const string People = "People";

    public const string Operations = "Operations";

    public const string Talent = "Talent";

    // Three datasets to begin with, each reading its module's own list service. The
    // registry is the point: adding the remaining fourteen is one entry and one
    // projection each, with nothing else to change — and a dataset declared here with
    // no rows behind it would be a form that always comes back empty, so they arrive
    // together.
    public static readonly IReadOnlyList<ReportDataset> All =
    [
        new ReportDataset
        {
            Key = "employees",
            Label = "Employees / Headcount",
            Group = People,
            Module = "organization.employees",
            // Keyed to match the reports screen's own row shape — EmpRow in
            // src/lib/reports/registry/people.ts — because five of its reports read
            // this one dataset (the roster, Gender Split, Age Demographics, Department
            // Breakdown and Hiring Trend) and compute their charts in the browser from
            // these fields. A field missing here is not a narrower table; it is a graph
            // that renders empty.
            Columns =
            [
                Text("employeeNumber", "Employee ID"),
                Text("fullName", "Name", filterable: true),
                Text("email", "Email"),
                Text("phone", "Phone"),
                Text("jobTitle", "Job Title", filterable: true),
                Text("department", "Department", filterable: true),
                Text("employmentType", "Employment Type", filterable: true),
                Text("grade", "Grade", filterable: true),
                Text("gender", "Gender", filterable: true),
                Text("workMode", "Work Mode", filterable: true),
                Text("workLocation", "Work Location"),

                // The branch's own region, falling back to its city and then to the
                // employee's free-text work location, matching the screen's chain.
                Text("region", "Region"),
                Text("manager", "Manager"),
                Number("directReports", "Direct Reports"),

                // Derived against the tenant's own today rather than stored, so a
                // birthday does not need a nightly job to be true. Not filterable:
                // narrowing on an age means narrowing on a date of birth window, and
                // that is a filter the screen does not offer either.
                Number("age", "Age"),
                Number("tenureYears", "Tenure (yrs)"),
                Date("startDate", "Start Date", filterable: true),
                Text("status", "Status", filterable: true),

                // Behind its own permission rather than the contracts one it is recorded
                // under. Not filterable even for those who can see it: a filterable
                // hidden column leaks by halves, and one that is visible has no need of
                // it here.
                Money("salary", "Annual Salary", "employee.pay"),
            ],

            // Headcount by department. The figures the reports screen worked out in the
            // browser from the rows above, answered here instead so that two screens
            // cannot disagree about a headcount.
            Measures =
            [
                Count("inPost", "People employed now",
                    "Active, on probation, on leave or working their notice."),
                Count("leaving", "Leaving", "Working their notice."),
                Count("managers", "Manage somebody", "At least one direct report."),
                Years("averageTenureYears", "Average length of service",
                    "Of the people employed now who have a start date on file."),
            ],

            Series =
            [
                Count("byEmploymentType", "By employment type",
                    "Of the people employed now."),
                Count("joinedByMonth", "Joined by month",
                    "The last twelve months, including any who have since left."),
            ],
        },

        new ReportDataset
        {
            Key = "leave",
            Label = "Leave",

            // People, not Operations: the reports screen groups leave with the
            // workforce reports, and a dataset in the wrong group lands on the wrong
            // tab.
            Group = People,
            Module = "time-payroll.leave",

            // Keyed to the screen's LeaveRow — employee, type, days — with the extra
            // columns it does not read left in for whoever builds a custom report.
            Columns =
            [
                Text("employee", "Employee", filterable: true),
                Text("department", "Department", filterable: true),
                Text("type", "Leave Type", filterable: true),
                Date("startDate", "From", filterable: true),

                // Both ends filterable, so a year can be asked for. With only a lower
                // bound the narrowest question anybody could put was "from January
                // onwards", which on a leave register includes next year's bookings.
                //
                // The pair is an overlap window, like the register itself: absence that
                // began before the window and runs into it is absence inside it. A
                // request crossing either edge is counted whole, on both the rows and the
                // totals — clipping it would make the months stop adding up to the total,
                // and half a request is not a thing anybody took.
                Date("endDate", "To", filterable: true),
                Number("days", "Days"),
                Boolean("isHalfDay", "Half Day"),
                Text("status", "Status", filterable: true),
                Text("reason", "Reason"),
                Text("relief", "Covered By"),
            ],

            // Leave by department. Rejected and cancelled requests count towards none of
            // these: a refused request is not leave anybody took, and counting it would
            // make a department that asks for a lot and is turned down look like one
            // that is never at its desk.
            Measures =
            [
                Days("approvedDays", "Approved days", "Rejected and cancelled excluded."),
                Count("people", "People who took leave",
                    "Counted once each, however many requests they made."),
                Days("averageDaysPerPerson", "Average days each",
                    "Approved days divided by the people who took them."),
                Count("pendingRequests", "Waiting for a decision"),

                // Today, not a day inside whatever range the report was filtered to.
                // "On leave today" is a question about right now, and answering it
                // against last March's filter would return nought and look like nobody
                // is off.
                Count("onLeaveToday", "On leave today",
                    "As of today, whatever date range the report is filtered to."),
            ],

            Series =
            [
                Days("daysByType", "By leave type", "Approved days."),
                Days("daysByMonth", "By month",
                    "Approved days, split across the months a request spans by the days "
                    + "falling in each."),

                // Within each department group, and again across the whole result on
                // the total. Keyed by employee id rather than name: two people share a
                // name often enough, and a screen wanting to open the person needs the
                // id anyway.
                //
                // Ordered most-first, because unlike the other two a ranking is the
                // whole point of this one and a series has no other natural order.
                Days("daysByPerson", "By person",
                    "Approved days, most first. Within a department group, the people in "
                    + "that department."),
            ],
        },

        new ReportDataset
        {
            Key = "attendance",
            Label = "Attendance",
            Group = People,
            Module = "time-payroll.attendance",

            // Keyed to AttRow. Hours is the worked figure rather than scheduled: the
            // screen's question is how long people were actually here.
            Columns =
            [
                Date("date", "Date", filterable: true),
                Text("employee", "Employee", filterable: true),
                Text("department", "Department", filterable: true),
                Text("status", "Status", filterable: true),
                Text("clockIn", "Clock In"),
                Text("clockOut", "Clock Out"),
                Number("hours", "Hours"),
            ],
        },

        new ReportDataset
        {
            Key = "performance",
            Label = "Performance",
            Group = Talent,
            Module = "talent.performance",

            // Keyed to ReviewRow. The three ratings are the point of the report: self,
            // manager and the calibrated figure a moderation meeting settled on.
            Columns =
            [
                Text("employee", "Employee", filterable: true),
                Text("department", "Department", filterable: true),
                Text("cycle", "Cycle", filterable: true),
                Number("self", "Self"),
                Number("manager", "Manager"),
                Number("calibrated", "Calibrated"),
                Text("status", "Status", filterable: true),
                Date("completedAt", "Completed"),
            ],
        },

        new ReportDataset
        {
            Key = "learning",
            Label = "Learning",
            Group = Talent,
            Module = "talent.training",

            // Keyed to EnrolRow. Category is the course's, carried onto the enrolment
            // so a completion-by-category chart needs no second read.
            Columns =
            [
                Text("employee", "Employee", filterable: true),
                Text("course", "Course", filterable: true),
                Text("category", "Category"),
                Text("status", "Status", filterable: true),
                Number("progress", "Progress"),
                Date("enrolledAt", "Enrolled"),
                Boolean("mandatory", "Mandatory"),
            ],
        },

        new ReportDataset
        {
            Key = "onboarding",
            Label = "Onboarding",
            Group = Talent,
            Module = "talent.onboarding",

            // Keyed to HireRow. The same roster the employees dataset reads, narrowed
            // to the last twelve months — a joiner report is a question about the
            // employee list, not a separate register, so it reads the same service and
            // cannot disagree with it.
            Columns =
            [
                Text("employee", "Employee", filterable: true),
                Text("department", "Department", filterable: true),
                Text("jobTitle", "Job Title", filterable: true),
                Text("employmentType", "Type", filterable: true),
                Text("grade", "Grade", filterable: true),
                Date("startDate", "Start Date"),
            ],
        },

        new ReportDataset
        {
            Key = "offboarding",
            Label = "Offboarding",
            Group = Talent,
            Module = "talent.offboarding",

            // Keyed to OffRow.
            Columns =
            [
                Text("employee", "Employee", filterable: true),
                Text("department", "Department", filterable: true),
                Date("lastDay", "Last Day"),
                Text("reason", "Exit Reason", filterable: true),
                Text("status", "Status", filterable: true),

                // Yes, No, or empty for an interview not yet held — three states, so
                // "no" never stands in for "not asked". The figure people read off this
                // is the share of leavers who said yes.
                Text("recommend", "Would Recommend", filterable: true),

                // "3 of 7", because a bare count means nothing without the total and a
                // percentage hides how much is left to chase.
                Text("clearance", "Clearance"),
            ],
        },

        new ReportDataset
        {
            Key = "recruitment",
            Label = "Recruitment",
            Group = Talent,
            Module = "talent.recruitment",

            // Keyed to CandRow.
            Columns =
            [
                Text("name", "Candidate", filterable: true),
                Text("role", "Role", filterable: true),
                Text("stage", "Stage", filterable: true),
                Text("status", "Status", filterable: true),
                Text("source", "Source", filterable: true),

                // 1 to 5, and empty for a candidate nobody has scored. Not zero: an
                // unscored application would otherwise sit at the bottom of the
                // distribution, which is the opposite of what it means.
                Number("rating", "Rating", filterable: true),

                Date("appliedAt", "Applied"),
            ],
        },

        // Three reports, one register. The ER case table holds both what employees
        // raise and what is put to them, and CaseGroup is the axis that separates
        // them — so the two narrower datasets below are this one with a group fixed,
        // rather than three tables that could drift apart.
        new ReportDataset
        {
            Key = "er-cases",
            Label = "Employee Relations Cases",
            Group = People,
            Module = "admin.grievance",
            Columns =
            [
                Text("caseNumber", "Case", filterable: true),
                Text("type", "Type", filterable: true),
                Text("employee", "Employee", filterable: true),
                Text("department", "Department", filterable: true),
                Text("stage", "Stage", filterable: true),
                Text("priority", "Priority", filterable: true),
                Text("confidentiality", "Confidentiality"),
                Text("assignedTo", "Assigned To"),
                Date("dateRaised", "Raised"),
                Date("targetDate", "Target"),
                Number("daysOpen", "Days Open"),
                Text("sla", "SLA"),
                Text("outcome", "Outcome", filterable: true),
                Date("closureDate", "Closed"),
                Boolean("isOpen", "Open"),
                Boolean("isOverdue", "Overdue"),
                Boolean("hasAppeal", "Appealed"),
            ],
        },

        new ReportDataset
        {
            Key = "disciplinary",
            Label = "Disciplinary",
            Group = Operations,
            Module = "admin.grievance",

            // Keyed to DiscRow. No "reason" column: the narrative of a case is not on
            // the register row, and putting a free-text account of somebody's conduct
            // into an exportable grid is not a decision to make by inference.
            Columns =
            [
                Text("employee", "Employee", filterable: true),
                Text("department", "Department", filterable: true),
                Date("date", "Raised"),
                Text("type", "Type", filterable: true),
                Text("status", "Stage", filterable: true),
                Text("outcome", "Outcome", filterable: true),
            ],
        },

        new ReportDataset
        {
            Key = "grievance",
            Label = "Grievance",
            Group = Operations,
            Module = "admin.grievance",

            // Keyed to GrvRow, whose "id" is the case number rather than a guid: it is
            // the thing printed on the file and the thing somebody quotes.
            Columns =
            [
                Text("id", "Case", filterable: true),
                Text("category", "Category", filterable: true),
                Text("severity", "Severity", filterable: true),
                Text("status", "Stage", filterable: true),
                Date("openedAt", "Opened"),
                Text("assignedTo", "Assigned To"),
            ],
        },

        new ReportDataset
        {
            Key = "assets",
            Label = "Assets",
            Group = Operations,
            Module = "operations.assets",
            // Keyed to match the reports screen's AssetRow, which charts the condition
            // breakdown and totals the value.
            Columns =
            [
                Text("assetTag", "Tag", filterable: true),
                Text("name", "Asset"),
                Text("category", "Category", filterable: true),
                Text("serialNumber", "Serial Number"),
                Text("condition", "Condition", filterable: true),
                Text("assignedTo", "Assigned To", filterable: true),
                Date("assignedDate", "Assigned On"),
                Text("status", "Status", filterable: true),

                // An asset's price is not personal data, so unlike an employee's pay
                // this needs no permission of its own beyond the assets module.
                Number("value", "Value"),
            ],
        },

        new ReportDataset
        {
            Key = "expenses",
            Label = "Expenses",

            // Operations rather than People: this is a finance report about the
            // company's money, and it lands on the tab beside assets.
            Group = Operations,
            Module = "time-payroll.expenses",

            // Narrowed to the claims the caller already sees on GET /expenses/claims,
            // which is a viewer narrowing rather than a department filter: a manager's
            // expense report covers their team, exactly as their screen does.
            Columns =
            [
                Text("employee", "Employee", filterable: true),
                Text("department", "Department", filterable: true),

                // EXP-2026-00124, and empty on a draft nobody has handed in — the
                // reference is issued at submission, because that is the first moment
                // anybody else has something to quote.
                Text("reference", "Reference"),
                Text("title", "Title"),
                Text("category", "Category", filterable: true),
                Text("merchant", "Merchant"),

                // Not behind employee.pay, unlike an employee's salary. What the company
                // reimbursed for a train fare is not somebody's remuneration, and it is
                // already on the claim everybody who can see the claim can read.
                Number("amount", "Amount"),
                Text("currency", "Currency", filterable: true),
                Date("incurredOn", "Date Incurred", filterable: true),

                // The two ends of a range, as filters only. incurredOn stays an exact
                // day and stays on the grid; these two narrow it and are never drawn.
                // Either may be given alone — "everything since April" is a question.
                Date("incurredFrom", "Incurred From", filterable: true, filterOnly: true),
                Date("incurredTo", "Incurred To", filterable: true, filterOnly: true),

                Text("status", "Status", filterable: true),
                Date("submittedOn", "Submitted"),
                Date("reimbursedOn", "Reimbursed"),
            ],
        },

        new ReportDataset
        {
            Key = "document-acknowledgement",
            Label = "Document Acknowledgement",
            Group = Operations,
            Module = "operations.documents",

            // Keyed to match the reports screen's DocAckRow. One row per document per
            // person it is assigned to, which is what makes "and who hasn't" — the
            // second half of the screen's own description — answerable at all: a list
            // of acknowledgements can only ever show the people who did.
            Columns =
            [
                Text("document", "Document", filterable: true),

                // On the row type but not in the screen's column list. Carried anyway:
                // this is the report somebody exports to chase people, and a name
                // without a number is ambiguous in any company with two Sarah Joneses.
                Text("employeeNumber", "Employee Number"),
                Text("employee", "Employee"),
                Text("department", "Department", filterable: true),
                Date("assignedOn", "Assigned"),
                Text("status", "Status", filterable: true),
                Date("acknowledgedOn", "Acknowledged On"),
            ],
        },
    ];

    public static ReportDataset? Find(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : All.FirstOrDefault(dataset =>
                string.Equals(dataset.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));

    // The columns a caller asked for, or all of them.
    //
    // Unknown keys are dropped rather than refused, matching EmployeeExportColumns: a
    // saved report naming a column that has since gone should still run, minus that
    // column, rather than becoming unopenable.
    public static IReadOnlyList<ReportColumn> Resolve(
        IReadOnlyList<ReportColumn> offered,
        IReadOnlyList<string>? keys)
    {
        // A filter-only column is never a cell, whether or not anybody asked for it by
        // name. Dropped here rather than at each call site, because this one list becomes
        // the table's headers, the export's headers and the keys every row is trimmed to
        // — a filter left in would be an empty column on all three.
        //
        // The dataset listing keeps them: that is where a screen learns the filter exists.
        List<ReportColumn> cells = [.. offered.Where(column => !column.FilterOnly)];

        if (keys is null || keys.Count == 0)
        {
            return cells;
        }

        List<ReportColumn> selected =
        [
            .. keys
                .Select(key => cells.FirstOrDefault(column =>
                    string.Equals(column.Key, key, StringComparison.OrdinalIgnoreCase)))
                .OfType<ReportColumn>(),
        ];

        // Asking only for columns that no longer exist would otherwise produce a table
        // with no columns at all.
        return selected.Count == 0 ? cells : selected;
    }

    // The columns this caller may see, which is not always every column the dataset
    // declares. Resolve and UnfilterableColumn both take a column list rather than a
    // dataset so that they run over this, and a call site cannot forget the gate by
    // reaching for dataset.Columns.
    public static IReadOnlyList<ReportColumn> Visible(
        ReportDataset dataset,
        AccessLevelPermissions? held,
        bool isOwner) =>
        [.. dataset.Columns.Where(column => CanSee(column, held, isOwner))];

    // Same bar as CanRead, for the same reason: the self-service floor grants every
    // signed-in employee View at Self scope on several modules. A scope that reaches
    // only yourself is self-service, not reporting — so a gated column needs a grant
    // wider than Self rather than merely a grant.
    private static bool CanSee(ReportColumn column, AccessLevelPermissions? held, bool isOwner) =>
        column.RequiresModule is not string module
        || isOwner
        || AccessDecision.Resolve(held, module, PermissionAction.View).Kind > DataScopeKind.Self;

    // A filter naming a column that is not filterable, or not in the dataset at all, is
    // refused rather than ignored. Dropping it silently would answer a different
    // question from the one asked — and a report that quietly ignores "department =
    // Engineering" is worse than one that refuses it.
    //
    // Takes the visible columns, not the dataset's: a filter over a column the caller
    // cannot see leaks it by halves — narrow on salary above 50,000, count the rows,
    // repeat — so a hidden column is "not filterable" rather than "filterable but
    // invisible".
    public static string? UnfilterableColumn(
        IReadOnlyList<ReportColumn> offered,
        IReadOnlyDictionary<string, string?>? filters)
    {
        if (filters is null)
        {
            return null;
        }

        foreach (string key in filters.Keys)
        {
            ReportColumn? column = offered.FirstOrDefault(candidate =>
                string.Equals(candidate.Key, key, StringComparison.OrdinalIgnoreCase));

            if (column is null || !column.Filterable)
            {
                return key;
            }
        }

        return null;
    }

    // How much of a dataset the caller may see, resolved per dataset against its own
    // module rather than against the reports endpoint.
    //
    // That distinction is the whole of report safety and it is easy to get wrong. A
    // controller's GrantedScope() reads the scope the permission handler put in
    // HttpContext.Items for the module named on *that endpoint* — so a reports
    // controller gets the scope for the reports module, which says nothing about how
    // much of the employee list the caller may read. Passing that, or worse passing
    // DataScope.Everything, would hand a team-scoped manager the whole company in CSV
    // form, which is the same data their own screen correctly narrows.
    //
    // So the scope comes from here, per dataset, and travels into the module's own
    // typed query — which already knows how to narrow by it.
    public static DataScope ScopeFor(
        AccessLevelPermissions? held,
        bool isOwner,
        ReportDataset dataset) =>
        isOwner
            ? new DataScope { Kind = DataScopeKind.All }
            : AccessDecision.Resolve(held, dataset.Module, PermissionAction.View);

    // Whether a dataset is worth offering them. Datasets they cannot read are left out
    // of the catalogue rather than listed and refused on use.
    //
    // The bar is a scope *broader than Self*, which is not the obvious choice and is
    // the right one. SelfServicePolicy grants every signed-in employee View at Self
    // scope on several of these modules — employees, leave, attendance, assets — so a
    // test of "any scope at all" lists every one of them to everybody.
    //
    // Nothing leaks if it does: Self narrows to the one person asking, which is the
    // same data their own screens already show them. But a reports catalogue offering
    // "Employees — 1 record" is noise, and a report of yourself is not what the screen
    // is for. Somebody who can only see themselves has self-service, not reporting.
    public static bool CanRead(AccessLevelPermissions? held, bool isOwner, ReportDataset dataset) =>
        ScopeFor(held, isOwner, dataset).Kind > DataScopeKind.Self;

    // Whether this dataset has totals to send. Asked before a summary runs, so that a
    // dataset with none is refused by name rather than answered with an empty envelope a
    // client would draw as "every department has nobody in it".
    public static bool Summarises(ReportDataset dataset) =>
        dataset.Measures.Count > 0 || dataset.Series.Count > 0;

    private static ReportColumn Text(string key, string header, bool filterable = false) =>
        new() { Key = key, Header = header, Kind = ReportColumnKind.Text, Filterable = filterable };

    private static ReportColumn Number(string key, string header, bool filterable = false) =>
        new()
        {
            Key = key,
            Header = header,
            Kind = ReportColumnKind.Number,
            Filterable = filterable,
        };

    private static ReportColumn Date(
        string key, string header, bool filterable = false, bool filterOnly = false) =>
        new()
        {
            Key = key,
            Header = header,
            Kind = ReportColumnKind.Date,
            Filterable = filterable,
            FilterOnly = filterOnly,
        };

    // An amount, behind its own permission. Never filterable: see RequiresModule.
    private static ReportColumn Money(string key, string header, string requiresModule) =>
        new()
        {
            Key = key,
            Header = header,
            Kind = ReportColumnKind.Number,
            RequiresModule = requiresModule,
        };

    private static ReportColumn Boolean(string key, string header, bool filterable = false) =>
        new()
        {
            Key = key,
            Header = header,
            Kind = ReportColumnKind.Boolean,
            Filterable = filterable,
        };

    private static ReportFigure Count(string key, string header, string? note = null) =>
        new() { Key = key, Header = header, Kind = ReportFigureKind.Count, Note = note };

    private static ReportFigure Days(string key, string header, string? note = null) =>
        new() { Key = key, Header = header, Kind = ReportFigureKind.Days, Note = note };

    private static ReportFigure Years(string key, string header, string? note = null) =>
        new() { Key = key, Header = header, Kind = ReportFigureKind.Years, Note = note };
}
