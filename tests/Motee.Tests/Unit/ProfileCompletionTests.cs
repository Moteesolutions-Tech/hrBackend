using Motee.Domain.Common;
using Motee.Domain.Employees;

namespace Motee.Tests.Unit;

// How complete an employee's record is.
//
// A pure function of what was found, which is the point: the HR dashboard and the
// profile card score the same person the same way, and neither needs a database to be
// tested. The web app computed this in the browser off whatever employees happened to
// be loaded, so a company's average came from a page's worth of them.
public class ProfileCompletionTests
{
    private static ProfileCompletionInput Nothing(CountryCode? country = null) =>
        new() { Country = country ?? CountryCode.Nigeria };

    private static ProfileCompletionInput Everything(CountryCode? country = null) => new()
    {
        Country = country ?? CountryCode.Nigeria,
        HasDateOfBirth = true,
        HasGender = true,
        HasNationality = true,
        HasMaritalStatus = true,
        HasEmail = true,
        HasPhone = true,
        HasAddress = true,
        HasState = true,
        HasEmergencyContact = true,
        HasBankAccount = true,
        HasNationalId = true,
        HasTaxId = true,
        HasPensionId = true,
        Guarantors = 2,
        HasIdentityDocument = true,
        HasRightToWorkCheck = true,
        Degrees = 1,
        HasDegreeCertificate = true,
        EducationEntries = 1,
        Memberships = 1,
        Languages = 1,
        Skills = 3,
    };

    [Fact]
    public void AnEmptyRecordScoresNoughtAndNamesEverythingMissing()
    {
        ProfileCompletionResult result = ProfileCompletion.Score(Nothing());

        Assert.Equal(0, result.Score);
        Assert.Equal(result.Checks.Count, result.Missing.Count);
        Assert.All(result.Missing, check => Assert.False(check.Done));

        // Named rather than counted. "Six items outstanding" is a verdict; a list of
        // which six is a to-do list.
        Assert.All(result.Missing, check => Assert.NotEmpty(check.Detail));
    }

    [Fact]
    public void AFullRecordScoresAHundred()
    {
        Assert.Equal(100, ProfileCompletion.Score(Everything()).Score);
        Assert.Empty(ProfileCompletion.Score(Everything()).Missing);

        Assert.Equal(
            100,
            ProfileCompletion.Score(Everything(CountryCode.UnitedKingdom)).Score);
    }

    [Fact]
    public void ANigerianRecordIsNotJudgedOnRightToWork()
    {
        IReadOnlyList<ProfileCompletionCheck> checks =
            ProfileCompletion.Score(Nothing()).Checks;

        // Nigerians do not need right-to-work evidence to work in Nigeria, and scoring
        // them against it would mark every profile short of a check nobody can satisfy.
        Assert.DoesNotContain(checks, check => check.Key == "doc-rtw");
        Assert.Contains(checks, check => check.Key == "guarantors");
    }

    [Fact]
    public void ABritishRecordIsNotJudgedOnGuarantors()
    {
        IReadOnlyList<ProfileCompletionCheck> checks =
            ProfileCompletion.Score(Nothing(CountryCode.UnitedKingdom)).Checks;

        Assert.Contains(checks, check => check.Key == "doc-rtw");
        Assert.DoesNotContain(checks, check => check.Key == "guarantors");
    }

    [Fact]
    public void TheIdentifiersAskedForDependOnTheCountry()
    {
        Assert.Equal(
            "NIN, TIN & pension ID",
            Single(ProfileCompletion.Score(Nothing()), "tax-ids").Label);

        Assert.Equal(
            "NI number & tax code",
            Single(ProfileCompletion.Score(Nothing(CountryCode.UnitedKingdom)), "tax-ids").Label);
    }

    [Fact]
    public void AHalfFilledFieldGroupSaysWhichHalfIsMissing()
    {
        ProfileCompletionInput input = Nothing() with
        {
            HasDateOfBirth = true,
            HasGender = true,
        };

        ProfileCompletionCheck personal = Single(ProfileCompletion.Score(input), "personal");

        Assert.False(personal.Done);

        // The whole value of the detail: without the names somebody opens four tabs
        // looking for the one blank box.
        Assert.Equal("Missing nationality and marital status", personal.Detail);
    }

    [Fact]
    public void AFilledGroupConfirmsWhatIsThere()
    {
        ProfileCompletionCheck contact = Single(ProfileCompletion.Score(Everything()), "contact");

        Assert.True(contact.Done);
        Assert.Equal("Email and phone recorded", contact.Detail);
    }

    [Fact]
    public void ADegreeWithNoCertificateIsADifferentGapFromNoDegree()
    {
        Assert.Equal(
            "No degree recorded",
            Single(ProfileCompletion.Score(Nothing()), "doc-degree").Detail);

        Assert.Equal(
            "Degree recorded with no certificate attached",
            Single(ProfileCompletion.Score(Nothing() with { Degrees = 1 }), "doc-degree").Detail);
    }

    [Fact]
    public void ALapsedRightToWorkCheckIsNotTheSameAsNoneAtAll()
    {
        ProfileCompletionInput lapsed = Nothing(CountryCode.UnitedKingdom) with
        {
            RightToWorkHasLapsed = true,
        };

        // Different work: one needs renewing, the other needs doing.
        Assert.Equal(
            "The recorded check has expired",
            Single(ProfileCompletion.Score(lapsed), "doc-rtw").Detail);

        Assert.Equal(
            "No right to work check recorded",
            Single(ProfileCompletion.Score(Nothing(CountryCode.UnitedKingdom)), "doc-rtw").Detail);
    }

    [Fact]
    public void ARejectedUploadSaysSoRatherThanReadingAsNeverSent()
    {
        ProfileCompletionInput rejected = Nothing() with { IdentityDocumentWasRejected = true };

        Assert.Equal(
            "Last upload was rejected — a new copy is needed",
            Single(ProfileCompletion.Score(rejected), "doc-identity").Detail);
    }

    [Fact]
    public void OneGuarantorOfTwoIsStillShort()
    {
        ProfileCompletionCheck check =
            Single(ProfileCompletion.Score(Nothing() with { Guarantors = 1 }), "guarantors");

        Assert.False(check.Done);
        Assert.Equal("1 of 2 guarantors added", check.Detail);
    }

    [Fact]
    public void TwoSkillsIsAPairOfTagsRatherThanAnAssessment()
    {
        Assert.False(
            Single(ProfileCompletion.Score(Nothing() with { Skills = 2 }), "skills").Done);

        Assert.True(
            Single(ProfileCompletion.Score(Nothing() with { Skills = 3 }), "skills").Done);
    }

    [Fact]
    public void MissingEvidenceIsDistinguishedFromMissingData()
    {
        ProfileCompletionResult result = ProfileCompletion.Score(Nothing());

        // Chasing a scan is different work from typing in a phone number, which is why
        // the dashboard counts the two separately.
        Assert.True(result.MissingADocument);

        ProfileCompletionInput documentsOnly = Everything() with
        {
            HasIdentityDocument = false,
        };

        Assert.True(ProfileCompletion.Score(documentsOnly).MissingADocument);

        ProfileCompletionInput dataOnly = Everything() with { HasPhone = false };

        Assert.False(ProfileCompletion.Score(dataOnly).MissingADocument);
    }

    [Fact]
    public void EveryCheckNamesTheScreenThatFixesIt()
    {
        foreach (CountryCode country in new[] { CountryCode.Nigeria, CountryCode.UnitedKingdom })
        {
            foreach (ProfileCompletionCheck check in ProfileCompletion.Score(Nothing(country)).Checks)
            {
                // A missing item with nowhere to go is a verdict rather than a to-do.
                Assert.False(string.IsNullOrWhiteSpace(check.Module), check.Key);
                Assert.False(string.IsNullOrWhiteSpace(check.Label), check.Key);
            }
        }
    }

    [Fact]
    public void EveryCheckKeyIsUniqueWithinACountry()
    {
        foreach (CountryCode country in new[] { CountryCode.Nigeria, CountryCode.UnitedKingdom })
        {
            IReadOnlyList<ProfileCompletionCheck> checks =
                ProfileCompletion.Score(Nothing(country)).Checks;

            // The client keys its checklist off these, so two alike would render one row
            // and silently drop the other.
            Assert.Equal(checks.Count, checks.Select(check => check.Key).Distinct().Count());
        }
    }

    [Fact]
    public void TheScoreIsTheShareOfChecksPassed()
    {
        ProfileCompletionResult all = ProfileCompletion.Score(Everything());
        ProfileCompletionResult one = ProfileCompletion.Score(Nothing() with { HasPhone = true });

        // Phone alone does not finish the contact check, so nothing passes.
        Assert.Equal(0, one.Score);

        ProfileCompletionResult contactOnly = ProfileCompletion.Score(
            Nothing() with { HasEmail = true, HasPhone = true });

        Assert.Equal(
            (int)Math.Round(100m / all.Checks.Count, MidpointRounding.AwayFromZero),
            contactOnly.Score);
    }

    private static ProfileCompletionCheck Single(ProfileCompletionResult result, string key) =>
        Assert.Single(result.Checks, check => check.Key == key);
}
