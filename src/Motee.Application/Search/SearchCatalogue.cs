using Motee.Domain.Authorization;

namespace Motee.Application.Search;

// What the navbar search spans.
//
// A declared catalogue, like ReportCatalogue and ProfileFields, so that what the box
// reaches is one list rather than six services' worth of implication.
//
// There is deliberately no permission gate here, and that is a correction rather than
// an omission. The first version of this gated each kind on its module, which gave the
// wrong answer for nearly every one of them: operations.documents is on the
// self-service floor, so a gate there admits everybody and means nothing — while
// announcements, knowledge, help desk and projects are *not* on the floor, so the same
// gate would have hidden the company's own announcements and knowledge base from every
// employee without an access level. A search box that cannot find the staff handbook is
// not a safer product.
//
// So the rule is: the catalogue says what exists, and **each kind narrows its own query
// to what the caller can already see**. Narrowing is the safety mechanism here, not a
// gate, because every one of these kinds contains things an ordinary employee is
// supposed to find — their own documents, their own tickets, a project they are on, an
// announcement addressed to them.
//
// The directory is the one kind with nothing to narrow, and what keeps it safe is the
// fields a hit carries rather than who may ask: name, job title, department, employee
// number — the things printed on a pass. No pay, no date of birth, no address. A staff
// search that hid colleagues at other sites would be worse than no search, and the
// frontend's own comment says exactly that.
public enum SearchKind
{
    // The staff directory. Nothing to narrow; safe because of the fields it returns.
    Employee,

    // Narrowed to what the caller can reach.
    Document,

    // Narrowed to what is published and addressed to them.
    Announcement,

    // Narrowed to what is published, which is what the whole company may read.
    Knowledge,

    // Narrowed to the caller's own tickets.
    Ticket,
}

public sealed record SearchableKind
{
    // What the client sends in `types` and gets back on each hit, so one spelling
    // serves the request and the response.
    public required string Key { get; init; }

    public required SearchKind Kind { get; init; }

    // How the results group on screen.
    public required string Group { get; init; }

    // The module whose permission says *how much* of this kind the caller can see.
    //
    // Not a gate. Nothing is refused for want of it — the kinds a caller may search are
    // all of them. This is the module the data scope is resolved against, so that a
    // department-scoped HR user searching documents gets their departments and an
    // employee holding nothing gets what is addressed to them.
    //
    // Null for the directory, which is deliberately unnarrowed.
    public string? ScopeModule { get; init; }
}

public static class SearchCatalogue
{
    // Five, each narrowed by a rule that already exists on its own module.
    //
    // Projects are the one kind still absent, and for the reason this file states
    // rather than for want of attention: ProjectService.ListAsync narrows nothing at
    // all — no viewer, no reach — so the register hands back every project in the
    // tenant. A search kind over that would return other people's work, which is the
    // one failure this catalogue exists to prevent. Projects belong here the day the
    // projects register itself narrows, and not before.
    public static readonly IReadOnlyList<SearchableKind> All =
    [
        new SearchableKind
        {
            Key = "employee",
            Kind = SearchKind.Employee,
            Group = "Employees",
        },

        new SearchableKind
        {
            Key = "document",
            Kind = SearchKind.Document,
            Group = "Documents",
            ScopeModule = "operations.documents",
        },

        new SearchableKind
        {
            Key = "announcement",
            Kind = SearchKind.Announcement,
            Group = "Announcements",
        },

        // Published articles only, which is what the whole company may read. No
        // ScopeModule: the knowledge base is deliberately not gated — the module is
        // not on the self-service floor, so a gate here would hide the staff handbook
        // from every employee without an access level, which is the mistake the
        // comment at the top of this file records.
        new SearchableKind
        {
            Key = "knowledge",
            Kind = SearchKind.Knowledge,
            Group = "Knowledge Base",
        },

        // The caller's own tickets. Narrowed by being read through MineAsync rather
        // than by a scope, for the same reason announcements are read through the
        // feed: the module already knows what "mine" means, and working it out a
        // second time here is the copy that drifts.
        new SearchableKind
        {
            Key = "ticket",
            Kind = SearchKind.Ticket,
            Group = "Help Desk",
        },
    ];

    public static SearchableKind? Find(string key) =>
        All.FirstOrDefault(kind =>
            string.Equals(kind.Key, key, StringComparison.OrdinalIgnoreCase));

    // Which kinds a search covers. Empty or absent means all of them, which is the
    // ordinary case for a navbar box: somebody is typing a name without having decided
    // first what sort of thing it is.
    //
    // An unknown key is ignored rather than refused. A client sending a kind we have
    // not built yet — knowledge, say — should get the kinds that do exist rather than
    // a 400 for the whole search.
    // How much of one kind this caller may see, resolved against that kind's own
    // module — never against the search endpoint, which has no module of its own.
    //
    // The directory returns Everything deliberately: it is the one unnarrowed kind, and
    // what keeps it safe is the four fields a hit carries rather than a scope.
    public static DataScope ScopeFor(
        SearchableKind kind,
        AccessLevelPermissions? held,
        bool isOwner)
    {
        if (kind.ScopeModule is not string module)
        {
            return DataScope.Everything;
        }

        return isOwner
            ? DataScope.Everything
            : AccessDecision.Resolve(held, module, PermissionAction.View);
    }

    public static IReadOnlyList<SearchableKind> Resolve(IReadOnlyList<string>? requested) =>
        requested is null || requested.Count == 0
            ? All
            : [.. All.Where(kind => requested.Any(key =>
                string.Equals(key, kind.Key, StringComparison.OrdinalIgnoreCase)))];
}
