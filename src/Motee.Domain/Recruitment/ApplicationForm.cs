namespace Motee.Domain.Recruitment;

public enum FormFieldType
{
    ShortText,
    LongText,
    Email,
    Phone,
    Number,
    Date,
    Dropdown,
    Radio,
    Checkboxes,
    YesNo,
    File,
}

public sealed record FormFieldConstraints
{
    // Minimum value for a number, minimum length for text.
    public decimal? Min { get; init; }

    public decimal? Max { get; init; }

    // Values the answer is checked against, for a choice field whose options are a
    // filter rather than a prompt.
    public IReadOnlyList<string>? AllowedValues { get; init; }
}

// One question on the form HR built.
//
// The id is the client's, not ours, and that is deliberate: the builder creates fields in
// the browser and an answer refers to one by id, so renumbering them here would detach
// every answer already recorded from the question it answered.
public sealed record ApplicationFormField
{
    public required string Id { get; init; }

    public FormFieldType Type { get; init; } = FormFieldType.ShortText;

    public required string Label { get; init; }

    public bool Required { get; init; }

    // Options for a dropdown, radio or checkbox field.
    public IReadOnlyList<string>? Options { get; init; }

    public FormFieldConstraints? Constraints { get; init; }
}

// An answer somebody gave, with the question as it stood when they gave it.
//
// The label and the type are copied in rather than read back off the form. HR edits the
// form while applications are arriving, and an answer whose question has since been
// reworded or deleted still has to read as what was actually asked — otherwise a
// shortlist shows yesterday's answers under today's questions.
public sealed record ApplicationAnswer
{
    public required string FieldId { get; init; }

    public required string Label { get; init; }

    public FormFieldType Type { get; init; } = FormFieldType.ShortText;

    // One value, or several for a checkbox field. A file question stores the file's id.
    public string? Value { get; init; }

    public IReadOnlyList<string>? Values { get; init; }

    // File questions only, so HR reads a name rather than a guid.
    public string? FileName { get; init; }
}

// One answer as it arrived, before the form has been consulted about it. The values are a
// list whatever the question's type, because that is the only shape that covers a
// checkbox question and a text one without a second record.
public sealed record SubmittedAnswer
{
    public required string FieldId { get; init; }

    public required IReadOnlyList<string> Values { get; init; }
}

public static class ApplicationForms
{
    // Choice fields, where Options is what the answer has to be one of.
    public static bool IsChoice(FormFieldType type) =>
        type is FormFieldType.Dropdown or FormFieldType.Radio or FormFieldType.Checkboxes;

    // Fields that take several answers rather than one.
    public static bool IsMultiple(FormFieldType type) => type == FormFieldType.Checkboxes;

    // Why an answer cannot be accepted, or null.
    //
    // The same rules the form in the browser applies, enforced again here because the
    // browser is not where the decision is made: an application arrives over HTTP, and the
    // form it claims to answer is this company's.
    public static string? Problem(
        ApplicationFormField field,
        IReadOnlyList<string> values)
    {
        string[] given = [.. values
            .Select(value => value.Trim())
            .Where(value => value.Length > 0)];

        if (given.Length == 0)
        {
            return field.Required
                ? field.Type == FormFieldType.File
                    ? $"\"{field.Label}\" needs a file."
                    : $"\"{field.Label}\" has to be answered."
                : null;
        }

        if (given.Length > 1 && !IsMultiple(field.Type))
        {
            return $"\"{field.Label}\" takes one answer.";
        }

        if (IsChoice(field.Type) && field.Options is { Count: > 0 } options)
        {
            string? stray = given.FirstOrDefault(
                value => !options.Contains(value, StringComparer.Ordinal));

            if (stray is not null)
            {
                return $"\"{stray}\" is not one of the choices for \"{field.Label}\".";
            }
        }

        if (field.Constraints is not FormFieldConstraints limits)
        {
            return null;
        }

        if (limits.AllowedValues is { Count: > 0 } allowed)
        {
            string? stray = given.FirstOrDefault(
                value => !allowed.Contains(value, StringComparer.Ordinal));

            if (stray is not null)
            {
                return $"\"{stray}\" is not an accepted answer to \"{field.Label}\".";
            }
        }

        string single = given[0];

        // A number's limits are its value; everything else's are its length. The same
        // reading the form in the browser makes, and the reason the two fields share one
        // constraints record.
        if (field.Type == FormFieldType.Number)
        {
            if (!decimal.TryParse(single, out decimal number))
            {
                return $"\"{field.Label}\" takes a number.";
            }

            if (limits.Min is decimal least && number < least)
            {
                return $"\"{field.Label}\" has to be {least} or more.";
            }

            return limits.Max is decimal most && number > most
                ? $"\"{field.Label}\" has to be {most} or less."
                : null;
        }

        if (limits.Min is decimal shortest && single.Length < shortest)
        {
            return $"\"{field.Label}\" needs at least {shortest} characters.";
        }

        return limits.Max is decimal longest && single.Length > longest
            ? $"\"{field.Label}\" has to be {longest} characters or fewer."
            : null;
    }

    // The answers as they will be stored, or null with the reason they were refused.
    //
    // Walks the form rather than the submission, which is the half that matters: an answer
    // to a question that is not on the form is dropped, and a required question with no
    // answer is caught. The other way round would accept a submission that simply left out
    // every question it did not want to answer.
    //
    // Shared by the public careers form and by staff applying, because both answer the
    // same questions — two copies of this would be two readings of one form.
    public static List<ApplicationAnswer>? Build(
        IReadOnlyList<ApplicationFormField> form,
        IReadOnlyList<SubmittedAnswer> submitted,
        IReadOnlyDictionary<Guid, string> fileNames,
        out string? refusal)
    {
        refusal = null;

        Dictionary<string, SubmittedAnswer> byField = submitted
            .GroupBy(answer => answer.FieldId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);

        List<ApplicationAnswer> answers = [];

        foreach (ApplicationFormField field in form)
        {
            IReadOnlyList<string> values = byField.TryGetValue(field.Id, out SubmittedAnswer? given)
                ? given.Values
                : [];

            if (Problem(field, values) is string problem)
            {
                refusal = problem;
                return null;
            }

            string[] kept = [.. values
                .Select(value => value.Trim())
                .Where(value => value.Length > 0)];

            if (kept.Length == 0)
            {
                continue;
            }

            answers.Add(new ApplicationAnswer
            {
                FieldId = field.Id,

                // The question as it stood, copied in. HR edits the form while
                // applications arrive, and an answer has to keep reading as what was
                // actually asked.
                Label = field.Label,
                Type = field.Type,
                Value = IsMultiple(field.Type) ? null : kept[0],
                Values = IsMultiple(field.Type) ? kept : null,
                FileName = field.Type == FormFieldType.File
                    && Guid.TryParse(kept[0], out Guid fileId)
                        ? fileNames.GetValueOrDefault(fileId)
                        : null,
            });
        }

        return answers;
    }
}
