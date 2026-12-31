using Motee.Domain.Common;

namespace Motee.Domain.Organisation;

// The codes Finance books spend against — payroll, recruitment, training.
//
// An entity because the alternative is what the product had: CostCentreCode is free
// text on a workforce request, a project and a vacancy, so a mistyped HR0O1 lands the
// cost nowhere and nobody finds out until the month closes. A list that is maintained
// once and picked from a dropdown is the whole point of the client's §7.3.
//
// Separate from Department on purpose. A department is who people report into; a cost
// centre is which budget line pays for them, and the two part company the moment a
// company runs a shared services centre or bills a project to a client.
public class CostCentre : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // What Finance actually books against, e.g. HR001. Uppercased on write: a list
    // where hr001 and HR001 are two rows is a list that has already failed.
    public required string Code { get; set; }

    public required string Name { get; set; }

    // The grouping this rolls up to for reporting — Corporate Services, Commercial.
    //
    // A label, not a reference to the BusinessUnit entity, which exists for a different
    // job: who an access level reaches. Pointing at it would force one of two bad
    // outcomes — seeding a company four divisions it never described, which is the harm
    // OrganisationSeeder's comment is about, or shipping the starter list with this
    // column blank.
    public string? BusinessUnit { get; set; }

    // The department this centre is the default for, when there is one. Optional: a
    // centre can serve several departments, and a department can have none of its own.
    public Guid? DepartmentId { get; set; }

    // Retired rather than deleted. Requests, projects and vacancies already booked
    // against a code outlive the decision to stop using it, so an inactive centre still
    // resolves on old records while dropping out of the picker.
    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public static class CostCentres
{
    public const int LongestCode = 20;

    public const int LongestName = 150;

    public const int LongestBusinessUnit = 150;

    // The mapping the client supplied in §7.3, which the web app currently hardcodes as
    // DEFAULT_COST_CENTRES. Seeded so the dropdown has real rows to offer on day one
    // rather than five ids that exist only in the browser.
    public static readonly IReadOnlyList<(string Code, string Name, string BusinessUnit)> Seeds =
    [
        ("HR001", "Human Resources", "Corporate Services"),
        ("FIN001", "Finance", "Corporate Services"),
        ("SAL100", "Sales", "Commercial"),
        // Spelled out where the client's §7.3 wrote "IT". Two letters is too short to
        // read in a dropdown beside "Human Resources", and a bare 'IT' in the seed script
        // is indistinguishable from the mis-cased ChecklistCategory.It that
        // SchemaScriptTests exists to catch.
        ("IT200", "Information Technology", "Technology"),
        ("OPS300", "Operations", "Logistics"),
    ];
}
