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

    // Private to its author, or the company's. Shared by default, because a company's
    // reports are the company's; private is somebody's working draft.
    public bool IsShared { get; set; } = true;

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
}

public static class SavedReports
{
    public const int LongestName = 150;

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
