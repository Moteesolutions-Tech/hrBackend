using System.Globalization;

namespace Motee.Application.Exports;

// One CSV spelling for every export.
//
// Shared rather than written twice because the failure mode is invisible: a writer that
// forgets to quote produces a file that opens fine until one row contains a comma, and
// then every column after it is shifted by one in a spreadsheet somebody believes.
public static class Csv
{
    // Excel, Numbers and LibreOffice all read a cell beginning with one of these as a
    // formula, whatever quoting is around it.
    private static readonly char[] FormulaStarts = ['=', '+', '-', '@', '\t', '\r'];

    public static string Line(IEnumerable<string?> values) =>
        string.Join(",", values.Select(Escape)) + "\r\n";

    // Quote everything and double any embedded quote. A name containing a comma
    // would otherwise shift every later column by one.
    private static string Escape(string? value) =>
        $"\"{Neutralise(value ?? string.Empty).Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    // A leading =, +, -, @, tab or carriage return makes the cell a formula when the
    // file is opened, so any free-text field in the product — a name, a leave reason, a
    // job title — is a way to run something on the machine of whoever downloads the
    // export. Quoting does not help: the quotes belong to the CSV, and the spreadsheet
    // reads what is inside them.
    //
    // Prefixed with an apostrophe, which all three read as "this is text" and none of
    // them display. The value itself is untouched, so a person and a parser both still
    // see what was exported.
    //
    // Numbers are exempt, and have to be: a deduction of -5 must stay -5, or every
    // numeric column in every export arrives as text and nothing sums.
    //
    // The xlsx exports need none of this — ReportWorkbook writes a string cell, which
    // carries the type with the value and is tested separately.
    private static string Neutralise(string value) =>
        value.Length > 0
            && Array.IndexOf(FormulaStarts, value[0]) >= 0
            && !decimal.TryParse(value, CultureInfo.InvariantCulture, out _)
                ? "'" + value
                : value;
}
