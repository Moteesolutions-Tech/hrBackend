using System.Text.RegularExpressions;
using Motee.Domain.Common;

namespace Motee.Domain.Employees;

// The one identity field whose shape is worth checking: the number the state knows
// somebody by.
//
// One column serves both countries — Nigeria's NIN and the UK's National Insurance
// number — because it answers the same question and the profile screen labels it per
// country. It was accepted as any fifty characters, so a mistyped NI number went in
// silently and surfaced on the first RTI submission, months later, as a figure HMRC
// cannot match to a person.
//
// Only the shape, never a checksum. Neither number carries one, so a typo inside the
// digits is undetectable here and the only honest check is the form.
public static partial class NationalIdentifiers
{
    // Two prefix letters, six digits, a final letter A to D. The excluded letters are
    // the real rule rather than a simplification: D, F, I, Q, U and V are never a first
    // letter, and O is additionally never a second, so "IO123456A" is not a number
    // somebody has — it is a mistyping of one.
    [GeneratedRegex(
        "^[A-CEGHJ-PR-TW-Z][A-CEGHJ-NPR-TW-Z][0-9]{6}[A-D]$",
        RegexOptions.CultureInvariant)]
    private static partial Regex NationalInsurance { get; }

    [GeneratedRegex("^[0-9]{11}$", RegexOptions.CultureInvariant)]
    private static partial Regex NigerianNin { get; }

    // Prefixes the department has never issued and never will. Each is kept out because
    // it collides with something else printed on the same forms.
    private static readonly string[] NeverIssued =
        ["BG", "GB", "KN", "NK", "NT", "TN", "ZZ"];

    // Spaces and hyphens are how the number is printed on a card and therefore how it
    // gets typed. Folded before matching rather than refused, because refusing the
    // printed form is a validation message about punctuation.
    public static string? Normalise(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : value.Replace(" ", string.Empty, StringComparison.Ordinal)
                .Replace("-", string.Empty, StringComparison.Ordinal)
                .ToUpperInvariant();

    public static bool IsNationalInsurance(string? value)
    {
        string? trimmed = Normalise(value);

        return trimmed is not null
            && NationalInsurance.IsMatch(trimmed)
            && !NeverIssued.Contains(trimmed[..2]);
    }

    public static bool IsNigerianNin(string? value) =>
        Normalise(value) is string trimmed && NigerianNin.IsMatch(trimmed);

    // Country-aware, for the paths that know which country they are in.
    //
    // An empty value is not a problem here. Whether the number is required at all is a
    // question about completeness, which ProfileCompletion answers — this only says
    // whether what was typed could be a number.
    public static string? Problem(CountryCode country, string? value)
    {
        if (Normalise(value) is null)
        {
            return null;
        }

        if (country == CountryCode.UnitedKingdom)
        {
            return IsNationalInsurance(value)
                ? null
                : "That is not a National Insurance number. It is two letters, six "
                    + $"digits and a final letter A to D, like {Example}.";
        }

        return IsNigerianNin(value) ? null : "A NIN is 11 digits.";
    }

    // The same question where the country is not to hand — every shared write path, the
    // joiner form included. Only refuses what could not be either country's number, so a
    // real NIN is never rejected by a UK rule or the other way round.
    public static string? Problem(string? value) =>
        Normalise(value) is null || IsNationalInsurance(value) || IsNigerianNin(value)
            ? null
            : Malformed;

    // Not HMRC's own "QQ 12 34 56 C": that one is printed on their forms precisely
    // because Q is never a first letter, so quoting it would hand somebody an example
    // this check then refuses. A message has to show a number it would accept.
    public const string Example = "AB123456C";

    public const string Malformed =
        "That is not a national identity number. A NIN is 11 digits; a National "
        + "Insurance number is two letters, six digits and a final letter A to D, "
        + $"like {Example}.";
}
