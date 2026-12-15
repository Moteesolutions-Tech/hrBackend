using Motee.Domain.Skills;

namespace Motee.Tests.Unit;

// The starter skill catalogue every new company begins with.
//
// Seeded because the catalogue is the only thing a joiner's skills can be matched
// against, and nothing else fills it: POST /skills exists but no screen calls it, so
// an unseeded company's catalogue is empty on the first day and stays empty. The
// joiner's wizard then has no suggestions to offer, every skill they list matches
// nothing, and they finish onboarding being told "HR can add the skill X to your
// profile for you" — about a company list nobody can add to.
//
// A starting point, not a taxonomy. These are the tenant's own rows from the moment
// they are written: rename them, retire them, add to them.
public class SkillCatalogueSeedTests
{
    [Fact]
    public void EverySeedHasANameAndADescription() =>
        Assert.All(SkillCatalogueSeeds.All, seed =>
        {
            Assert.False(string.IsNullOrWhiteSpace(seed.Name));
            Assert.False(string.IsNullOrWhiteSpace(seed.Description));
        });

    // The table is unique on (tenant_id, name), so a repeated name is not a tidiness
    // problem — it is a registration that throws halfway through seeding a company.
    [Fact]
    public void NoNameIsRepeated()
    {
        List<string> names = [.. SkillCatalogueSeeds.All.Select(seed => seed.Name)];

        Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    // The columns are varchar(150) and varchar(1000). A seed that overruns one is a
    // truncation or a throw at registration rather than anything a company can fix.
    [Fact]
    public void NothingOverrunsItsColumn() =>
        Assert.All(SkillCatalogueSeeds.All, seed =>
        {
            Assert.InRange(seed.Name.Length, 1, 150);
            Assert.InRange(seed.Description.Length, 1, 1000);
        });

    // Every category, because the catalogue screen groups by it and a category with
    // nothing in it reads as a product that forgot about it.
    [Fact]
    public void EveryCategoryIsRepresented() =>
        Assert.Equal(
            [.. Enum.GetValues<SkillCategory>().Order()],
            [.. SkillCatalogueSeeds.All.Select(seed => seed.Category).Distinct().Order()]);

    // Deliberately not industry-specific. A new company has not told us what it does —
    // the industry is asked for in the setup wizard, which runs after registration — so
    // anything narrower than "work" would be a guess, and a wrong guess is worse than a
    // short list because somebody has to find and delete it.
    [Fact]
    public void TheListStaysShortEnoughToCurate() =>
        Assert.InRange(SkillCatalogueSeeds.All.Count, 12, 40);
}
