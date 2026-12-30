using Motee.Domain.Common;

namespace Motee.Domain.Reports;

// A report somebody asked for once and wants to ask again.
//
// The definition, never the rows. Storing the answer would mean a report that was true
// in March still reads as March in December — the one thing nobody wants from a report
// screen, and the reason this holds a dataset and its filters rather than a result.
public class SavedReport : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public required string Name { get; set; }

    public string? Description { get; set; }

    // The dataset key from the report catalogue, which is declared in code rather than
    // stored. A saved report naming a dataset that has since been renamed is a report
    // that cannot run, so the service checks the key rather than trusting it.
    public required string Dataset { get; set; }

    public List<string> Columns { get; set; } = [];

    public Dictionary<string, string?> Filters { get; set; } = [];

    // Everything else the report screen can configure: grouping and aggregates, renamed
    // columns, calculated fields, the other filter operators, match-any, sort order, and
    // whether it draws as a table, a chart or a KPI.
    //
    // Raw JSON, held opaquely and never read here. That is deliberate rather than lazy:
    // the shape belongs to the Studio, and parsing it would mean a backend release every
    // time the screen gained a control. Columns and Filters stay as they are above, so a
    // report built by the plainer Build Custom Report path still saves with this null.
    //
    // Storing it does not widen what anybody can read. A run still resolves its columns
    // through the catalogue against the caller's own permissions, so a definition naming
    // a column its author could see and the reader cannot is narrowed at run time, not
    // honoured from here.
    public string? Definition { get; set; }

    // Private to its author, or the company's. Shared by default, because a company's
    // reports are the company's; private is somebody's working draft.
    public bool IsShared { get; set; } = true;

    // Out of the way, not gone. A company accumulates reports somebody built for one
    // quarter and nobody has run since, and the choice between living with the clutter
    // and deleting work is a bad one — the figures behind an old report are often the
    // only record of how a number was arrived at.
    //
    // Archived hides it from the list and stops it being scheduled. Nothing else: it
    // still runs if somebody opens it, because an archived report that refuses to run is
    // a deleted report with extra steps.
    public bool IsArchived { get; set; }

    // A starting point rather than a report. Copied into a new report when somebody picks
    // it, never run or scheduled in place — see STARTER_TEMPLATES in the Studio, which
    // does the same thing with the ones we ship.
    public bool IsTemplate { get; set; }

    public Guid? CreatedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public enum SavedReportRefusal
{
    None,
    NameRequired,

    // Two reports called "Headcount" is a picker nobody can use, and the figures behind
    // them differ.
    DuplicateName,

    // A dataset the catalogue does not offer, so the report could never run.
    UnknownDataset,

    // A column the dataset does not have, or one the caller may not read. Checked when
    // the report is saved as well as when it runs, so a report nobody can run is not
    // left sitting in the list looking usable.
    UnknownColumn,

    // Somebody else's private draft.
    NotYours,

    // The Studio's setup blob is past the cap. Opaque fields are the one place somebody
    // can park anything, so this one has a size and the others do not.
    DefinitionTooLarge,

    // The report has a delivery schedule, and the filters being saved are ones a
    // delivered file cannot carry — see ReportFilters.CannotBeDelivered for the three
    // ways to get there.
    //
    // The same rule ScheduleAsync applies, enforced from the other side. Scheduling such
    // a report was already refused; editing a scheduled report into one was not, and the
    // result was a delivery that stopped arriving with nothing on any screen to say why.
    // Carries the column, so the Studio can point at the row rather than saying the
    // report is unsavable.
    ScheduledReportNeedsPlainFilters,
}

public static class SavedReports
{
    public const int LongestName = 150;

    // Generous for a report definition — the largest the Studio can produce, with every
    // column renamed and a dozen calculated fields, is a few kilobytes. The cap is here
    // because the field is never parsed: nothing else would notice a megabyte going in.
    public const int LongestDefinition = 64 * 1024;

    // Whether a viewer may see a saved report at all.
    //
    // A shared report is the company's; a private one is its author's working draft.
    // Nothing about the author's own permissions is re-checked here — the report is a
    // question, and running it goes through the report service, which narrows the
    // answer to whoever is asking.
    public static bool CanRead(SavedReport report, Guid? viewerUserId) =>
        report.IsShared
        || (viewerUserId is Guid viewer && report.CreatedByUserId == viewer);

    // Editing and deleting are the author's, or anybody's once it is shared — a company
    // report nobody but its author can fix is a report that rots the day they leave.
    public static bool CanWrite(SavedReport report, Guid? viewerUserId) =>
        CanRead(report, viewerUserId);

    public static SavedReportRefusal Refusal(string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? SavedReportRefusal.NameRequired
            : SavedReportRefusal.None;
}
