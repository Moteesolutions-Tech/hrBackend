using Motee.Domain.Employees;

namespace Motee.Tests.Unit;

// The same answer, written by two screens, counted twice.
//
// Found on a real dashboard: "Prefer not to say" appeared as two slices of one pie,
// because the joiner form sent prefer_not_to_say and the employee wizard sent
// Prefer_not_to_say. Nothing was wrong with either row.
public class GendersTests
{
    [Theory]
    [InlineData("prefer_not_to_say")]
    [InlineData("Prefer_not_to_say")]
    [InlineData("Prefer not to say")]
    [InlineData("PREFER NOT TO SAY")]
    [InlineData("prefer-not-to-say")]
    [InlineData("  Prefer Not To Say  ")]
    public void EveryWayOfSayingItLandsOnOneSpelling(string written) =>
        Assert.Equal(Genders.PreferNotToSay, Genders.Canonical(written));

    [Theory]
    [InlineData("Male", Genders.Male)]
    [InlineData("FEMALE", Genders.Female)]
    [InlineData("Non-binary", Genders.NonBinary)]
    [InlineData("non binary", Genders.NonBinary)]
    [InlineData("Other", Genders.Other)]
    public void TheRestOfTheVocabularyFoldsTheSameWay(string written, string expected) =>
        Assert.Equal(expected, Genders.Canonical(written));

    // The part that is not a tidy-up: somebody's own words stay their own words. A
    // fixed list would refuse this, and refusing it is not what a spelling fix is for.
    [Fact]
    public void AnAnswerTheListDoesNotKnowIsKeptAsItWasTyped()
    {
        Assert.Equal("Agender", Genders.Canonical("  Agender  "));
        Assert.Equal("Woman (trans)", Genders.Canonical("Woman (trans)"));
    }

    [Fact]
    public void NothingSaidIsNothingStored()
    {
        Assert.Null(Genders.Canonical(null));
        Assert.Null(Genders.Canonical(""));
        Assert.Null(Genders.Canonical("   "));
    }
}
