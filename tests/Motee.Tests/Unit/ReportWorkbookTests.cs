using ClosedXML.Excel;
using Motee.Application.Reports;
using Motee.Infrastructure.Exports;

namespace Motee.Tests.Unit;

// A report export as a spreadsheet.
//
// The frontend asked for xlsx and pdf. xlsx is here; pdf is not, and the reason is that
// a report is a table — a PDF of a table is a picture of one, with page breaks and
// column widths to get right per dataset and nothing you can sort or total afterwards.
// CSV opens in Excel already, so the only thing a real workbook adds over CSV is types:
// a number that sums, a date that sorts chronologically rather than alphabetically, and
// no green triangles. That is the whole point of this writer, and it is what these pin.
//
// Report cells are strings everywhere else in reporting, deliberately — the row shape is
// a dictionary and the column's Kind says how to read it. This is the one place that
// reads the Kind and converts, because a spreadsheet is the one consumer that cares.
public class ReportWorkbookTests
{
    private static ReportColumn Column(string key, string header, ReportColumnKind kind) =>
        new() { Key = key, Header = header, Kind = kind };

    private static IReadOnlyDictionary<string, string?> Row(
        params (string Key, string? Value)[] cells) =>
        cells.ToDictionary(cell => cell.Key, cell => cell.Value);

    private static IXLWorksheet SheetOf(
        IReadOnlyList<ReportColumn> columns,
        IReadOnlyList<IReadOnlyDictionary<string, string?>> rows,
        string label = "Employees")
    {
        byte[] bytes = ReportWorkbookWriter.Write(label, columns, rows);

        // Read back through ClosedXML rather than asserting on the bytes. What matters is
        // that Excel sees a number where a number was meant, and only a reader can say.
        return new XLWorkbook(new MemoryStream(bytes)).Worksheets.First();
    }

    // ── the shape ───────────────────────────────────────────────────────────

    [Fact]
    public void TheHeaderCarriesTheColumnLabelsInOrder()
    {
        IXLWorksheet sheet = SheetOf(
            [
                Column("department", "Department", ReportColumnKind.Text),
                Column("fullName", "Name", ReportColumnKind.Text),
            ],
            [Row(("department", "Engineering"), ("fullName", "Ada Adeyemi"))]);

        Assert.Equal("Department", sheet.Cell(1, 1).GetString());
        Assert.Equal("Name", sheet.Cell(1, 2).GetString());
    }

    [Fact]
    public void OneRowPerRecordUnderTheHeader()
    {
        IXLWorksheet sheet = SheetOf(
            [Column("fullName", "Name", ReportColumnKind.Text)],
            [
                Row(("fullName", "Ada")),
                Row(("fullName", "Ben")),
                Row(("fullName", "Cara")),
            ]);

        Assert.Equal(4, sheet.LastRowUsed()!.RowNumber());
        Assert.Equal("Ada", sheet.Cell(2, 1).GetString());
        Assert.Equal("Cara", sheet.Cell(4, 1).GetString());
    }

    // A column the row does not carry leaves a gap rather than throwing, matching the
    // CSV writer. The row comes from a provider and the columns from the catalogue; a
    // provider that stops emitting one should cost a cell, not an export somebody has
    // been waiting on.
    [Fact]
    public void AColumnTheRowDoesNotCarryLeavesAGap()
    {
        IXLWorksheet sheet = SheetOf(
            [
                Column("fullName", "Name", ReportColumnKind.Text),
                Column("grade", "Grade", ReportColumnKind.Text),
            ],
            [Row(("fullName", "Ada"))]);

        Assert.True(sheet.Cell(2, 2).IsEmpty());
    }

    // No rows is a header and nothing else, not a workbook with no sheets. Somebody
    // opening it should see the columns they asked for and no data, which is an answer.
    [Fact]
    public void AnEmptyReportIsStillAWorkbookWithItsHeader()
    {
        IXLWorksheet sheet = SheetOf(
            [Column("fullName", "Name", ReportColumnKind.Text)], []);

        Assert.Equal("Name", sheet.Cell(1, 1).GetString());
        Assert.Equal(1, sheet.LastRowUsed()!.RowNumber());
    }

    // ── types, which is the point ───────────────────────────────────────────

    [Fact]
    public void ANumberLandsAsANumberNotText()
    {
        IXLWorksheet sheet = SheetOf(
            [Column("directReports", "Direct Reports", ReportColumnKind.Number)],
            [Row(("directReports", "7"))]);

        IXLCell cell = sheet.Cell(2, 1);

        Assert.Equal(XLDataType.Number, cell.DataType);
        Assert.Equal(7d, cell.GetDouble());
    }

    // Money keeps its decimals. Rounding pay to the nearest whole unit in an export
    // somebody reconciles against payroll would be quietly wrong.
    [Fact]
    public void ADecimalKeepsItsFraction()
    {
        IXLWorksheet sheet = SheetOf(
            [Column("salary", "Annual Salary", ReportColumnKind.Number)],
            [Row(("salary", "4200000.75"))]);

        Assert.Equal(4_200_000.75d, sheet.Cell(2, 1).GetDouble());
    }

    [Fact]
    public void ADateLandsAsADateNotText()
    {
        IXLWorksheet sheet = SheetOf(
            [Column("startDate", "Start Date", ReportColumnKind.Date)],
            [Row(("startDate", "2021-01-10"))]);

        IXLCell cell = sheet.Cell(2, 1);

        Assert.Equal(XLDataType.DateTime, cell.DataType);
        Assert.Equal(new DateTime(2021, 1, 10), cell.GetDateTime());
    }

    // Shown the way it was written rather than the way the opener's machine is set up. A
    // workbook that reads 10/01/2021 in Lagos and 01/10/2021 in New York is a date
    // somebody will get wrong.
    [Fact]
    public void ADateIsFormattedUnambiguously()
    {
        IXLWorksheet sheet = SheetOf(
            [Column("startDate", "Start Date", ReportColumnKind.Date)],
            [Row(("startDate", "2021-01-10"))]);

        Assert.Equal("yyyy-mm-dd", sheet.Cell(2, 1).Style.NumberFormat.Format);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void ABooleanLandsAsABoolean(string written, bool expected)
    {
        IXLWorksheet sheet = SheetOf(
            [Column("isHalfDay", "Half Day", ReportColumnKind.Boolean)],
            [Row(("isHalfDay", written))]);

        IXLCell cell = sheet.Cell(2, 1);

        Assert.Equal(XLDataType.Boolean, cell.DataType);
        Assert.Equal(expected, cell.GetBoolean());
    }

    // Text stays text even when it looks like a number. An employee number of 00123, or
    // a phone number, loses its leading zeros the moment Excel decides it is a quantity —
    // and these are keys people search on.
    [Theory]
    [InlineData("00123")]
    [InlineData("08012345678")]
    public void TextThatLooksNumericStaysText(string value)
    {
        IXLWorksheet sheet = SheetOf(
            [Column("employeeNumber", "Employee ID", ReportColumnKind.Text)],
            [Row(("employeeNumber", value))]);

        IXLCell cell = sheet.Cell(2, 1);

        Assert.Equal(XLDataType.Text, cell.DataType);
        Assert.Equal(value, cell.GetString());
    }

    // ── when the value does not match its kind ──────────────────────────────

    // Written as text rather than dropped or guessed at. A Number column carrying "3 of
    // 7" or "N/A" is a provider emitting something the catalogue did not describe, and
    // the honest response is to put what it said in the cell. Converting it to 0 would
    // put a figure in a total that nobody entered.
    [Theory]
    [InlineData(ReportColumnKind.Number, "N/A")]
    [InlineData(ReportColumnKind.Number, "3 of 7")]
    [InlineData(ReportColumnKind.Date, "sometime in March")]
    [InlineData(ReportColumnKind.Boolean, "maybe")]
    public void AValueThatIsNotItsDeclaredKindIsWrittenAsText(
        ReportColumnKind kind, string value)
    {
        IXLWorksheet sheet = SheetOf(
            [Column("odd", "Odd", kind)], [Row(("odd", value))]);

        IXLCell cell = sheet.Cell(2, 1);

        Assert.Equal(XLDataType.Text, cell.DataType);
        Assert.Equal(value, cell.GetString());
    }

    // Empty is empty, in every kind. Not 0 for a number, which reads as earning nothing,
    // and not 1900-01-00 for a date. The three datasets that carry an unscored candidate,
    // an unheld exit interview and an employee with no contract all depend on this.
    [Theory]
    [InlineData(ReportColumnKind.Number)]
    [InlineData(ReportColumnKind.Date)]
    [InlineData(ReportColumnKind.Boolean)]
    [InlineData(ReportColumnKind.Text)]
    public void AnEmptyCellStaysEmptyWhateverTheKind(ReportColumnKind kind)
    {
        IXLWorksheet blank = SheetOf([Column("v", "V", kind)], [Row(("v", string.Empty))]);
        IXLWorksheet missing = SheetOf([Column("v", "V", kind)], [Row(("v", null))]);

        Assert.True(blank.Cell(2, 1).IsEmpty());
        Assert.True(missing.Cell(2, 1).IsEmpty());
    }

    // ── the sheet itself ────────────────────────────────────────────────────

    [Fact]
    public void TheSheetIsNamedAfterTheReport()
    {
        byte[] bytes = ReportWorkbookWriter.Write(
            "Attendance", [Column("date", "Date", ReportColumnKind.Date)], []);

        Assert.Equal(
            "Attendance",
            new XLWorkbook(new MemoryStream(bytes)).Worksheets.First().Name);
    }

    // Excel forbids : \ / ? * [ ] in a sheet name and caps it at 31 characters, and the
    // catalogue's own labels break both rules — "Employees / Headcount" has a slash in
    // it. An unsanitised name does not produce an odd tab; it throws, and the export
    // fails for the one dataset people use most.
    [Theory]
    [InlineData("Employees / Headcount", "Employees - Headcount")]
    [InlineData("Leave: 2026", "Leave- 2026")]
    [InlineData("A*B?C[D]E\\F", "A-B-C-D-E-F")]
    public void AnIllegalSheetNameIsMadeLegal(string label, string expected)
    {
        byte[] bytes = ReportWorkbookWriter.Write(
            label, [Column("v", "V", ReportColumnKind.Text)], []);

        Assert.Equal(
            expected,
            new XLWorkbook(new MemoryStream(bytes)).Worksheets.First().Name);
    }

    [Fact]
    public void AVeryLongSheetNameIsTruncated()
    {
        byte[] bytes = ReportWorkbookWriter.Write(
            new string('x', 60), [Column("v", "V", ReportColumnKind.Text)], []);

        Assert.Equal(
            31, new XLWorkbook(new MemoryStream(bytes)).Worksheets.First().Name.Length);
    }

    [Fact]
    public void AnEmptyLabelStillProducesANamedSheet()
    {
        byte[] bytes = ReportWorkbookWriter.Write(
            "   ", [Column("v", "V", ReportColumnKind.Text)], []);

        Assert.Equal(
            "Report",
            new XLWorkbook(new MemoryStream(bytes)).Worksheets.First().Name);
    }

    // The header stays put while you scroll a few thousand rows, and the columns can be
    // filtered. Small things, but they are the difference between a spreadsheet somebody
    // works in and one they re-export from CSV anyway.
    [Fact]
    public void TheHeaderIsFrozenAndFilterable()
    {
        IXLWorksheet sheet = SheetOf(
            [Column("fullName", "Name", ReportColumnKind.Text)],
            [Row(("fullName", "Ada"))]);

        Assert.Equal(1, sheet.SheetView.SplitRow);
        Assert.True(sheet.AutoFilter.IsEnabled);
        Assert.True(sheet.Cell(1, 1).Style.Font.Bold);
    }

    // A formula is not run. A cell beginning with = in somebody's name or a free-text
    // reason is the payload Excel executes on open, in a file emailed to whoever asked
    // for the report.
    //
    // ClosedXML does not parse one into a formula whichever way the cell is set, so this
    // pins behaviour rather than guarding a choice the writer makes — but it is the
    // behaviour the writer relies on, and the kind that changes in a library upgrade
    // without anybody reading the release notes.
    [Fact]
    public void AValueBeginningWithAnEqualsSignIsNotAFormula()
    {
        IXLWorksheet sheet = SheetOf(
            [Column("reason", "Reason", ReportColumnKind.Text)],
            [Row(("reason", "=1+1"))]);

        IXLCell cell = sheet.Cell(2, 1);

        Assert.Equal(XLDataType.Text, cell.DataType);
        Assert.Equal("=1+1", cell.GetString());
        Assert.False(cell.HasFormula);
    }
}
