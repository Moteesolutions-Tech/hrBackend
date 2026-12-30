using System.Globalization;
using ClosedXML.Excel;
using Motee.Application.Reports;

namespace Motee.Infrastructure.Exports;

// A report as an .xlsx workbook.
//
// In Infrastructure rather than beside ReportCsvWriter because this is the only part of
// reporting with a third-party library behind it, and Application has none. The CSV
// writer needs nothing; this needs ClosedXML.
//
// Report cells are strings everywhere else in reporting, deliberately — a row is a
// dictionary keyed by column and the column's Kind says how to read it. This is the one
// place that reads the Kind and converts, because a spreadsheet is the one consumer that
// cares. CSV already opens in Excel, so types are the entire reason this format exists:
// a number that sums rather than one stored as text summing to zero, a date that sorts
// chronologically rather than alphabetically, and an employee number that keeps its
// leading zeros.
internal static class ReportWorkbookWriter
{
    // Excel's own limits. A sheet name may not carry : \ / ? * [ ] and may not exceed 31
    // characters, and the catalogue's labels break both — "Employees / Headcount" has a
    // slash in it. An unsanitised name does not produce an odd tab; ClosedXML throws, and
    // the export fails for the dataset people use most.
    private const int MaxSheetName = 31;

    private static readonly char[] Forbidden = [':', '\\', '/', '?', '*', '[', ']'];

    private const string Fallback = "Report";

    // A workbook from plain headings and rows, for a sheet with no column catalogue
    // behind it — the branch KPI summary, whose figures are derived rather than selected
    // from a dataset.
    //
    // Every cell is written through the same typing as above, with the first column as
    // text and the rest as numbers: a branch name is never a figure, and an attendance
    // rate that lands in a cell as text neither sums nor sorts.
    public static byte[] WriteRows(
        string label,
        IReadOnlyList<string> header,
        IReadOnlyList<IReadOnlyList<string?>> rows) =>
        Write(
            label,
            [
                .. header.Select((heading, index) => new ReportColumn
                {
                    Key = index.ToString(CultureInfo.InvariantCulture),
                    Header = heading,
                    Kind = index == 0 ? ReportColumnKind.Text : ReportColumnKind.Number,
                }),
            ],
            [
                .. rows.Select(row => (IReadOnlyDictionary<string, string?>)row
                    .Select((cell, index) => (Index: index, Cell: cell))
                    .ToDictionary(
                        pair => pair.Index.ToString(CultureInfo.InvariantCulture),
                        pair => pair.Cell)),
            ]);

    public static byte[] Write(
        string label,
        IReadOnlyList<ReportColumn> columns,
        IReadOnlyList<IReadOnlyDictionary<string, string?>> rows)
    {
        using XLWorkbook workbook = new();

        IXLWorksheet sheet = workbook.AddWorksheet(SheetName(label));

        for (int column = 0; column < columns.Count; column++)
        {
            // The catalogue's own labels, so the file reads the way the screen did rather
            // than exposing column keys.
            sheet.Cell(1, column + 1).Value = columns[column].Header;
        }

        sheet.Row(1).Style.Font.Bold = true;

        for (int row = 0; row < rows.Count; row++)
        {
            for (int column = 0; column < columns.Count; column++)
            {
                ReportColumn declared = columns[column];

                // A column the row does not carry leaves a gap rather than throwing,
                // matching the CSV writer. The row comes from a provider and the columns
                // from the catalogue; a provider that stops emitting one should cost a
                // cell, not an export somebody has been waiting on.
                Set(
                    sheet.Cell(row + 2, column + 1),
                    rows[row].GetValueOrDefault(declared.Key),
                    declared.Kind);
            }
        }

        // The header stays put while you scroll a few thousand rows, and the columns can
        // be filtered. Small things, and they are the difference between a workbook
        // somebody works in and one they re-export from CSV anyway.
        sheet.SheetView.FreezeRows(1);

        if (columns.Count > 0)
        {
            sheet.Range(1, 1, rows.Count + 1, columns.Count).SetAutoFilter();

            // Over the header and the first page of rows only. Fitting a column to its
            // contents means measuring every cell in it, and on a 40,000-row export that
            // is the slowest part of the job by a wide margin — for a width nobody
            // inspects past the top of the sheet.
            sheet.Columns().AdjustToContents(1, Math.Min(rows.Count + 1, 100));
        }

        using MemoryStream buffer = new();
        workbook.SaveAs(buffer);

        return buffer.ToArray();
    }

    // One cell, typed by what its column says it is.
    //
    // A value that will not parse as its declared kind is written as text rather than
    // dropped or coerced. A Number column carrying "3 of 7" or "N/A" is a provider
    // emitting something the catalogue did not describe, and the honest response is to
    // put what it said in the cell — converting it to 0 would add a figure nobody
    // entered to a column somebody totals.
    private static void Set(IXLCell cell, string? value, ReportColumnKind kind)
    {
        // Empty stays empty, in every kind. Not 0 for a number, which reads as earning
        // nothing, and not 1900-01-00 for a date. An unscored candidate, an exit
        // interview not yet held and an employee with no contract on file all land here.
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        switch (kind)
        {
            case ReportColumnKind.Number
                when decimal.TryParse(
                    value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal number):
                cell.Value = number;
                return;

            case ReportColumnKind.Date
                when DateOnly.TryParse(
                    value, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day):
                cell.Value = day.ToDateTime(TimeOnly.MinValue);

                // Written the way it was stored rather than the way the opener's machine
                // is set up. A workbook that reads 10/01/2021 in Lagos and 01/10/2021 in
                // New York is a date somebody will act on wrongly.
                cell.Style.NumberFormat.Format = "yyyy-mm-dd";
                return;

            case ReportColumnKind.Boolean when bool.TryParse(value, out bool flag):
                cell.Value = flag;
                return;

            default:
                // SetValue rather than an assignment to Value, so the intent is on the
                // page: this is a value, never a formula. Neither parses a leading = as
                // one today — a cell holding "=1+1" stays the text "=1+1", and a test
                // pins that — but a formula here would be one Excel runs on open, in a
                // file emailed to whoever asked for the report, and the free-text columns
                // this writes are somebody's name and somebody's reason for being off.
                //
                // Text columns are text whatever they look like, which is also what keeps
                // an employee number of 00123 from losing its zeros.
                cell.SetValue(value);
                return;
        }
    }

    private static string SheetName(string label)
    {
        string trimmed = (label ?? string.Empty).Trim();

        if (trimmed.Length == 0)
        {
            return Fallback;
        }

        string legal = string.Concat(
            trimmed.Select(character => Forbidden.Contains(character) ? '-' : character));

        return legal.Length > MaxSheetName ? legal[..MaxSheetName] : legal;
    }
}
