using Motee.Application.Tenancy;
using Motee.Domain.Tenants;

namespace Motee.Tests.Integration;

// The wizard renders its dropdowns from these, and the validator accepts exactly
// these. Anything served here that the validator rejects is an option the user can
// pick and then be told is invalid.
public class TenantSetupOptionsTests
{
    private readonly TenantSetupValidator _validator = new();

    private static TenantSetupRequest With(
        string? industry = null,
        string? size = null,
        string? structure = null,
        IReadOnlyList<string>? modules = null) => new()
    {
        Industry = industry ?? "Technology",
        CompanySize = size ?? "1–10",
        ManagerTitle = "Line Manager",
        DepartmentLabel = "Department",
        StructureType = structure ?? "hierarchical",
        // A module is required now, so the baseline carries one — these helpers
        // exist to isolate the field under test, not to exercise the minimum.
        EnabledModules = modules ?? ["employee-management"],
    };

    [Fact]
    public void EveryOfferedIndustryIsAccepted()
    {
        Assert.All(TenantSetupOptions.Current.Industries, industry =>
            Assert.True(_validator.Validate(With(industry: industry)).IsValid, industry));
    }

    [Fact]
    public void EveryOfferedSizeIsAccepted()
    {
        Assert.All(TenantSetupOptions.Current.CompanySizes, size =>
            Assert.True(_validator.Validate(With(size: size.Id)).IsValid, size.Id));
    }

    [Fact]
    public void EveryOfferedStructureIsAccepted()
    {
        Assert.All(TenantSetupOptions.Current.StructureTypes, structure =>
            Assert.True(
                _validator.Validate(With(structure: structure.Id.ToString())).IsValid,
                structure.Id.ToString()));
    }

    [Fact]
    public void EveryOfferedModuleIsAccepted()
    {
        Assert.All(TenantSetupOptions.Current.Modules, module =>
            Assert.True(_validator.Validate(With(modules: [module.Id])).IsValid, module.Id));
    }

    [Fact]
    public void AllModulesTogetherAreAccepted()
    {
        IReadOnlyList<string> everything =
            [.. TenantSetupOptions.Current.Modules.Select(module => module.Id)];

        Assert.True(_validator.Validate(With(modules: everything)).IsValid);
    }

    // The en dash in "10–50" is the trap: a hyphen typed by hand fails validation.
    [Fact]
    public void SizesAreServedWithTheExactCharactersTheValidatorExpects()
    {
        Assert.Contains("10–50", TenantSetupOptions.Current.CompanySizes.Select(size => size.Label));
        Assert.DoesNotContain("10-50", TenantSetupOptions.Current.CompanySizes.Select(size => size.Label));
    }

    [Fact]
    public void ModulesCarryALabelForDisplay()
    {
        Assert.All(TenantSetupOptions.Current.Modules, module =>
        {
            Assert.False(string.IsNullOrWhiteSpace(module.Id));
            Assert.False(string.IsNullOrWhiteSpace(module.Label));
        });

        Assert.Equal(
            "Employee Management",
            TenantSetupOptions.Current.Modules.First(m => m.Id == "employee-management").Label);
    }

    // The wizard draws a card per module with a line of explanation under the
    // name. It was carrying its own copy of all three — id, name and that line —
    // which is how it came to offer eight of thirteen.
    [Fact]
    public void ModulesCarryADescriptionForTheCard()
    {
        Assert.All(TenantSetupOptions.Current.Modules, module =>
            Assert.False(string.IsNullOrWhiteSpace(module.Description), module.Id));
    }

    // Marked rather than merely defaulted on. FeatureState forces essentials on
    // whatever the payload said, so a card that can be unticked is a card that
    // lies about what unticking it does.
    [Fact]
    public void EmployeeRecordsAreServedAsEssential()
    {
        Assert.True(
            TenantSetupOptions.Current.Modules
                .First(module => module.Id == "employee-management")
                .Essential);
    }

    [Theory]
    [InlineData("onboarding")]
    [InlineData("assets")]
    [InlineData("helpdesk")]
    [InlineData("community")]
    [InlineData("projects")]
    public void TheModulesTheWizardUsedToOmitAreOffered(string moduleId)
    {
        Assert.Contains(moduleId, TenantSetupOptions.Current.Modules.Select(module => module.Id));
        Assert.True(_validator.Validate(With(modules: [moduleId])).IsValid, moduleId);
    }

    [Fact]
    public void ServesTheWholeCatalogue()
    {
        Assert.Equal(TenantSetupCatalogue.Industries, TenantSetupOptions.Current.Industries);
        Assert.Equal(TenantSetupCatalogue.CompanySizes, TenantSetupOptions.Current.CompanySizes);
        Assert.Equal(TenantSetupCatalogue.StructureTypes, TenantSetupOptions.Current.StructureTypes);
        Assert.Equal(TenantSetupCatalogue.Modules.Count, TenantSetupOptions.Current.Modules.Count);
    }
}
