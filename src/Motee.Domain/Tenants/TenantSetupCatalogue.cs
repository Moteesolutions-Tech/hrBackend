namespace Motee.Domain.Tenants;

public sealed record CompanySizeOption
{
    // The stored value.
    public required string Id { get; init; }

    // What the dropdown shows.
    public required string Label { get; init; }
}

public sealed record ModuleOption
{
    public required string Id { get; init; }

    public required string Label { get; init; }

    // The line the wizard prints under the name.
    public required string Description { get; init; }

    public bool EnabledByDefault { get; init; }

    // Cannot be unticked. FeatureState forces essentials on whatever was
    // posted, so a card that accepts the click and changes nothing is worse
    // than one that declines it.
    public bool Essential { get; init; }
}


public static class TenantSetupCatalogue
{
    public static readonly IReadOnlyList<string> Industries =
    [
        "Technology",
        "Finance & Banking",
        "Healthcare",
        "Education",
        "Manufacturing",
        "Retail & E-commerce",
        "Real Estate",
        "Legal Services",
        "Hospitality & Tourism",
        "Media & Entertainment",
        "Logistics & Supply Chain",
        "Energy & Utilities",
        "Government & Public Sector",
        "Non-Profit",
        "Other",
    ];

    public static readonly IReadOnlyList<CompanySizeOption> CompanySizes =
        [.. CompanySizes_All()];

    private static IEnumerable<CompanySizeOption> CompanySizes_All() =>
        Tenants.CompanySizes.All.Select(size => new CompanySizeOption
        {
            Id = size.ToString(),
            Label = Tenants.CompanySizes.ToLabel(size),
        });


    // Derived, not written out again.
    //
    // This list and the feature catalogue were maintained separately and
    // drifted: the wizard offered eight of the thirteen switches. Finishing
    // setup stores whatever was picked, and a stored list means exactly itself
    // where an empty one means the defaults — so completing the wizard is
    // precisely what closed onboarding, offboarding, employee-checklist,
    // assets, helpdesk, knowledge, community, announcements, kudos,
    // suggestions, surveys and projects on every endpoint. The only way back
    // was Settings → Modules, which a new company has no reason to open.
    //
    // Kept in the catalogue's order so the wizard and the settings panel name
    // the same switches, in the same words, in the same order.
    public static readonly IReadOnlyList<ModuleOption> ModuleOptions =
        [.. Settings.FeatureCatalogue.All.Select(feature => new ModuleOption
        {
            Id = feature.Id,
            Label = feature.Label,
            Description = feature.Description,
            EnabledByDefault = feature.OnByDefault || feature.Essential,
            Essential = feature.Essential,
        })];


    public static readonly IReadOnlyList<string> DefaultModules =
        [.. ModuleOptions.Where(option => option.EnabledByDefault).Select(option => option.Id)];

    public static readonly IReadOnlyList<string> Modules =
        [.. ModuleOptions.Select(option => option.Id)];


    public static readonly IReadOnlyList<StructureTypeCapability> StructureTypes =
        Domain.Tenants.StructureTypes.All;

    public static readonly IReadOnlyList<string> ManagerTitleSuggestions =
        ["Line Manager", "Reporting Manager", "Team Lead", "Supervisor"];

    public static readonly IReadOnlyList<string> DepartmentLabelSuggestions =
        ["Department", "Unit", "Division", "Team"];
}
