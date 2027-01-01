using Motee.Domain.Common;
using Motee.Domain.Employees;

namespace Motee.Tests.Unit;

// One column holds Nigeria's NIN and the UK's National Insurance number, and until this
// it held any fifty characters. A mistyped NI number is invisible until the first RTI
// submission, which is months later and reads as a person HMRC cannot find.
//
// Written before the check.
public class NationalIdentifiersTests
{
    [Theory]
    [InlineData("AB123456C")]
    [InlineData("ab123456c")]
    [InlineData("AB 12 34 56 C")]
    [InlineData("AB-12-34-56-A")]
    public void AcceptsANationalInsuranceNumberHoweverItIsTyped(string value) =>
        Assert.True(NationalIdentifiers.IsNationalInsurance(value));

    // The refusal message names an example. An example the check itself refuses is
    // worse than none, and HMRC's own "QQ 12 34 56 C" is exactly that.
    [Fact]
    public void TheExampleInTheMessageIsOneItWouldAccept() =>
        Assert.True(NationalIdentifiers.IsNationalInsurance(NationalIdentifiers.Example));

    [Theory]
    // D, F, I, Q, U and V are never a first letter.
    [InlineData("DA123456A")]
    [InlineData("FA123456A")]
    [InlineData("QQ123456C")]

    // O is never a second.
    [InlineData("AO123456A")]

    // Never issued: each collides with something else printed on the same forms.
    [InlineData("GB123456A")]
    [InlineData("NK123456A")]
    [InlineData("ZZ123456A")]

    // The suffix runs A to D.
    [InlineData("AB123456E")]

    // Shape.
    [InlineData("AB12345C")]
    [InlineData("AB1234567C")]
    [InlineData("A1234567C")]
    [InlineData("ABC12345C")]
    public void RefusesSomethingThatIsNotOne(string value) =>
        Assert.False(NationalIdentifiers.IsNationalInsurance(value));

    [Theory]
    [InlineData("01234567890")]
    [InlineData("12345678901")]
    public void ANinIsElevenDigits(string value) =>
        Assert.True(NationalIdentifiers.IsNigerianNin(value));

    [Theory]
    [InlineData("1234567890")]
    [InlineData("123456789012")]
    [InlineData("0123456789A")]
    public void AndNothingElse(string value) =>
        Assert.False(NationalIdentifiers.IsNigerianNin(value));

    // Leading zeros are the reason the column is text, so they must survive the fold.
    [Fact]
    public void KeepsALeadingZero() =>
        Assert.Equal("01234567890", NationalIdentifiers.Normalise("0123456789 0"));

    // Blank is not a problem to report. Whether the number is required at all is a
    // question about completeness and ProfileCompletion answers it.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void SaysNothingAboutAnEmptyValue(string? value)
    {
        Assert.Null(NationalIdentifiers.Problem(value));
        Assert.Null(NationalIdentifiers.Problem(CountryCode.UnitedKingdom, value));
        Assert.Null(NationalIdentifiers.Problem(CountryCode.Nigeria, value));
    }

    // The shared check is deliberately the looser of the two: one column, two countries,
    // and a validator with no tenant to ask which. It has to catch a typo without
    // refusing the other country's perfectly good number.
    [Fact]
    public void TheSharedCheckTakesEitherCountrysNumber()
    {
        Assert.Null(NationalIdentifiers.Problem("AB123456C"));
        Assert.Null(NationalIdentifiers.Problem("01234567890"));
        Assert.NotNull(NationalIdentifiers.Problem("AB12345"));
    }

    // And the country-aware one refuses the other country's, which is the case the
    // shared check cannot see: a NIN typed into a UK joiner form.
    [Fact]
    public void TheCountryAwareCheckDoesNot()
    {
        Assert.NotNull(
            NationalIdentifiers.Problem(CountryCode.UnitedKingdom, "01234567890"));
        Assert.NotNull(NationalIdentifiers.Problem(CountryCode.Nigeria, "AB123456C"));

        Assert.Null(NationalIdentifiers.Problem(CountryCode.UnitedKingdom, "AB123456C"));
        Assert.Null(NationalIdentifiers.Problem(CountryCode.Nigeria, "01234567890"));
    }
}
