namespace Motee.Domain.Employees;

// One spelling per answer.
//
// Gender is free text, and two screens of the same product sent "prefer_not_to_say"
// and "Prefer_not_to_say". Postgres compares text case-sensitively and so does any
// grouping done over it, so the people dashboard showed that single answer as two
// slices of its own pie - one for each screen the staff had been recorded through.
//
// Folded rather than constrained. A value the list does not recognise is kept exactly
// as it was typed: pinning the column to a fixed set would refuse somebody's own
// description of themselves, and that is not a decision a spelling fix gets to make.
//
// The canonical spellings are the lower-case tokens the client already maps to labels,
// so nothing has to change on the way out.
public static class Genders
{
    public const string Male = "male";

    public const string Female = "female";

    public const string NonBinary = "non_binary";

    public const string Other = "other";

    public const string PreferNotToSay = "prefer_not_to_say";

    private static readonly string[] Vocabulary =
        [Male, Female, NonBinary, Other, PreferNotToSay];

    public static string? Canonical(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string folded = Fold(value);

        return Array.Find(Vocabulary, known => known == folded) ?? value.Trim();
    }

    // The same answer written for a person to read.
    //
    // Canonical() is what gets stored and what the API hands back on a record, because a
    // client matching on "female" must not have to know about "Female" as well — the
    // reports row shape names the tokens, and the screens map them. This is for the one
    // place that cannot: a figure whose label is printed verbatim on a chart, beside
    // "Engineering", "35–44" and "Contract", where a raw "non_binary" is what the reader
    // sees.
    //
    // A value outside the vocabulary comes back as it was stored. Somebody typed it, it
    // was kept rather than folded away, and guessing at capitalisation for free text is
    // how "MD" becomes "Md".
    public static string? Label(string? value) => Canonical(value) switch
    {
        null => null,
        Male => "Male",
        Female => "Female",
        NonBinary => "Non-binary",
        Other => "Other",
        PreferNotToSay => "Prefer not to say",
        string stored => stored,
    };

    // Lower case, with spaces and hyphens read as underscores: "Prefer not to say",
    // "Prefer_not_to_say" and "prefer-not-to-say" are one answer written three ways.
    private static string Fold(string value)
    {
        Span<char> buffer = stackalloc char[value.Length];
        int length = 0;

        foreach (char character in value.Trim())
        {
            char folded = character is ' ' or '-' ? '_' : char.ToLowerInvariant(character);

            // Runs collapse, so "non - binary" does not become "non__binary".
            if (folded == '_' && (length == 0 || buffer[length - 1] == '_'))
            {
                continue;
            }

            buffer[length++] = folded;
        }

        return new string(buffer[..length]).TrimEnd('_');
    }
}
