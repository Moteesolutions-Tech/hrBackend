using Motee.Domain.Common;

namespace Motee.Domain.Employees;

// How complete an employee's record is against what HR needs it to hold.
//
// Each requirement is one equally weighted check, and every missing one names the
// screen that fixes it — so "missing items" is a to-do list rather than a verdict. The
// web app scored this in the browser off the locale bundle, which meant the HR
// dashboard's figure was derived from whatever happened to be loaded; a company with
// four hundred people got a percentage computed from the page's own sample.
//
// Country-aware, because the requirement genuinely differs: a Nigerian record needs two
// guarantors and a pension id, a British one needs right-to-work evidence. Scoring both
// against one list would mark every Nigerian profile short of a check nobody can satisfy.
public static class ProfileCompletion
{
    // Below this a profile is flagged on the dashboard. The same number the web app
    // uses, named here so the two cannot drift.
    public const int Target = 80;

    // How many skills count as an assessment. Three, because one is a tag and two is a
    // pair of tags.
    public const int SkillsWanted = 3;

    public const int GuarantorsWanted = 2;

    public static ProfileCompletionResult Score(ProfileCompletionInput input)
    {
        List<ProfileCompletionCheck> checks =
        [
            Fields(
                "personal",
                "Personal details",
                "profile",
                "details",
                CompletionGroup.Personal,
                [
                    ("Date of birth", input.HasDateOfBirth),
                    ("gender", input.HasGender),
                    ("nationality", input.HasNationality),
                    ("marital status", input.HasMaritalStatus),
                ]),
            Fields(
                "contact",
                "Email & phone",
                "profile",
                "contact",
                CompletionGroup.Personal,
                [("Email", input.HasEmail), ("phone", input.HasPhone)]),
            Fields(
                "address",
                "Home address",
                "profile",
                "address",
                CompletionGroup.Personal,
                [("Street address", input.HasAddress), ("state", input.HasState)]),
            new()
            {
                Key = "emergency",
                Label = "Emergency contact",
                Module = "emergency",
                Group = CompletionGroup.Personal,
                Done = input.HasEmergencyContact,
                Detail = input.HasEmergencyContact
                    ? "Contact on file"
                    : "No emergency contact added",
            },
            new()
            {
                Key = "bank",
                Label = "Bank details",
                Module = "profile",
                Tab = "bank",
                Group = CompletionGroup.Personal,
                Done = input.HasBankAccount,
                Detail = input.HasBankAccount ? "Account number recorded" : "No account number",
            },
            TaxIds(input),
        ];

        if (input.Country == CountryCode.Nigeria)
        {
            checks.Add(new ProfileCompletionCheck
            {
                Key = "guarantors",
                Label = "Two guarantors",
                Module = "guarantors",
                Group = CompletionGroup.Personal,
                Done = input.Guarantors >= GuarantorsWanted,
                Detail = $"{input.Guarantors} of {GuarantorsWanted} guarantors added",
            });
        }

        checks.Add(Document(
            "doc-identity",
            "Identity document",
            "identity",
            input.HasIdentityDocument,
            input.IdentityDocumentWasRejected));

        if (input.Country == CountryCode.UnitedKingdom)
        {
            checks.Add(new ProfileCompletionCheck
            {
                Key = "doc-rtw",
                Label = "Right to work evidence",
                Module = "documents",
                Tab = "right_to_work",
                Group = CompletionGroup.Documents,
                IsDocument = true,
                Done = input.HasRightToWorkCheck,

                // Named rather than generic, because the two failures need different
                // work: a check that has lapsed needs renewing, and one that was never
                // taken needs doing.
                Detail = input.HasRightToWorkCheck
                    ? "Right to work checked"
                    : input.RightToWorkHasLapsed
                        ? "The recorded check has expired"
                        : "No right to work check recorded",
            });
        }

        checks.Add(new ProfileCompletionCheck
        {
            Key = "doc-degree",
            Label = "Degree certificate",
            Module = "qualifications",
            Group = CompletionGroup.Documents,
            IsDocument = true,
            Done = input.HasDegreeCertificate,

            // Says which half is missing. A degree recorded with no certificate behind
            // it is a claim, and telling somebody to "upload a degree certificate" when
            // the degree itself was never entered sends them to the wrong screen.
            Detail = input.HasDegreeCertificate
                ? "Certificate on file"
                : input.Degrees > 0
                    ? "Degree recorded with no certificate attached"
                    : "No degree recorded",
        });

        checks.Add(Count(
            "education",
            "Education history",
            input.EducationEntries,
            "education entry",
            "education entries"));

        checks.Add(Count(
            "membership",
            "Professional membership",
            input.Memberships,
            "membership",
            "memberships"));

        checks.Add(Count("languages", "Languages", input.Languages, "language", "languages"));

        checks.Add(new ProfileCompletionCheck
        {
            Key = "skills",
            Label = $"Skills assessment ({SkillsWanted}+ skills)",
            Module = "skills",
            Group = CompletionGroup.Qualifications,
            Done = input.Skills >= SkillsWanted,
            Detail = input.Skills >= SkillsWanted
                ? $"{input.Skills} skills assessed"
                : $"{input.Skills} of {SkillsWanted} skills assessed",
        });

        int done = checks.Count(check => check.Done);

        return new ProfileCompletionResult
        {
            Score = (int)Math.Round(done * 100m / checks.Count, MidpointRounding.AwayFromZero),
            Checks = checks,
            Missing = [.. checks.Where(check => !check.Done)],
        };
    }

    private static ProfileCompletionCheck TaxIds(ProfileCompletionInput input) =>
        input.Country == CountryCode.Nigeria
            ? Fields(
                "tax-ids",
                "NIN, TIN & pension ID",
                "documents",
                "id-numbers",
                CompletionGroup.Personal,
                [
                    ("NIN", input.HasNationalId),
                    ("TIN", input.HasTaxId),
                    ("pension ID", input.HasPensionId),
                ])
            : Fields(
                "tax-ids",
                "NI number & tax code",
                "documents",
                "id-numbers",
                CompletionGroup.Personal,
                [("NI number", input.HasNationalId), ("tax code", input.HasTaxId)]);

    // Names the fields that are empty, or confirms all are recorded. A check that only
    // says "incomplete" makes somebody open four tabs to find the one blank box.
    private static ProfileCompletionCheck Fields(
        string key,
        string label,
        string module,
        string? tab,
        CompletionGroup group,
        IReadOnlyList<(string Name, bool Present)> fields)
    {
        List<string> missing = [.. fields.Where(field => !field.Present).Select(field => field.Name)];

        return new ProfileCompletionCheck
        {
            Key = key,
            Label = label,
            Module = module,
            Tab = tab,
            Group = group,
            Done = missing.Count == 0,
            Detail = missing.Count > 0
                ? $"Missing {Listed(missing)}"
                : $"{Listed([.. fields.Select(field => field.Name)])} recorded",
        };
    }

    private static ProfileCompletionCheck Document(
        string key,
        string label,
        string tab,
        bool present,
        bool rejected) =>
        new()
        {
            Key = key,
            Label = label,
            Module = "documents",
            Tab = tab,
            Group = CompletionGroup.Documents,
            IsDocument = true,
            Done = present,
            Detail = present
                ? "On file"
                : rejected
                    ? "Last upload was rejected — a new copy is needed"
                    : "Not uploaded yet",
        };

    private static ProfileCompletionCheck Count(
        string key,
        string label,
        int count,
        string one,
        string many) =>
        new()
        {
            Key = key,
            Label = label,
            Module = "qualifications",
            Group = CompletionGroup.Qualifications,
            Done = count > 0,
            Detail = count > 0
                ? $"{count} {(count == 1 ? one : many)} recorded"
                : $"No {many} recorded",
        };

    // "a, b and c" — so the detail reads as a sentence rather than a dump.
    private static string Listed(IReadOnlyList<string> items) => items.Count switch
    {
        0 => string.Empty,
        1 => items[0],
        _ => $"{string.Join(", ", items.Take(items.Count - 1))} and {items[^1]}",
    };
}

public enum CompletionGroup
{
    Personal,
    Documents,
    Qualifications,
}

public sealed record ProfileCompletionCheck
{
    public required string Key { get; init; }

    public required string Label { get; init; }

    // The profile module that holds, and fixes, this item.
    public required string Module { get; init; }

    // The tab inside that module, where it has tabs.
    public string? Tab { get; init; }

    public required CompletionGroup Group { get; init; }

    public required bool Done { get; init; }

    // Missing evidence rather than missing data. The dashboard counts profiles short of
    // a document separately, because chasing a scan is different work from typing in a
    // phone number.
    public bool IsDocument { get; init; }

    // What was found, or exactly what is still needed.
    public required string Detail { get; init; }
}

public sealed record ProfileCompletionResult
{
    // 0–100.
    public required int Score { get; init; }

    public required IReadOnlyList<ProfileCompletionCheck> Checks { get; init; }

    public required IReadOnlyList<ProfileCompletionCheck> Missing { get; init; }

    public bool MissingADocument => Missing.Any(check => check.IsDocument);
}

// The facts about one employee that the score is worked out from.
//
// Booleans rather than the entities themselves, so the scoring is a pure function of
// what was found — the thing that makes it testable without a database, and the reason
// it can say the same thing on the dashboard as on the profile.
public sealed record ProfileCompletionInput
{
    public required CountryCode Country { get; init; }

    public bool HasDateOfBirth { get; init; }

    public bool HasGender { get; init; }

    public bool HasNationality { get; init; }

    public bool HasMaritalStatus { get; init; }

    public bool HasEmail { get; init; }

    public bool HasPhone { get; init; }

    public bool HasAddress { get; init; }

    public bool HasState { get; init; }

    public bool HasEmergencyContact { get; init; }

    public bool HasBankAccount { get; init; }

    public bool HasNationalId { get; init; }

    public bool HasTaxId { get; init; }

    public bool HasPensionId { get; init; }

    public int Guarantors { get; init; }

    public bool HasIdentityDocument { get; init; }

    public bool IdentityDocumentWasRejected { get; init; }

    public bool HasRightToWorkCheck { get; init; }

    public bool RightToWorkHasLapsed { get; init; }

    public int Degrees { get; init; }

    public bool HasDegreeCertificate { get; init; }

    public int EducationEntries { get; init; }

    public int Memberships { get; init; }

    public int Languages { get; init; }

    public int Skills { get; init; }
}
