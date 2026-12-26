using Motee.Application.Exports;

namespace Motee.Tests.Unit;

// One CSV spelling for every export, and the two things it has to get right: a value
// containing a comma must not shift the columns after it, and a value a spreadsheet
// would run as a formula must not run.
public class CsvTests
{
    [Fact]
    public void ACommaDoesNotShiftTheColumns()
    {
        Assert.Equal(
            "\"Okafor, Ada\",\"Analyst\"\r\n",
            Csv.Line(["Okafor, Ada", "Analyst"]));
    }

    [Fact]
    public void AQuoteIsDoubled()
    {
        Assert.Equal("\"She said \"\"no\"\"\"\r\n", Csv.Line(["She said \"no\""]));
    }

    [Fact]
    public void ANullIsAnEmptyField()
    {
        Assert.Equal("\"\",\"x\"\r\n", Csv.Line([null, "x"]));
    }

    // Excel, Numbers and LibreOffice each read a cell beginning with one of these as a
    // formula however it is quoted. Any free-text field in the product — a name, a leave
    // reason, a job title — then becomes a way to run something on the machine of
    // whoever opens the export.
    [Theory]
    [InlineData("=1+1")]
    [InlineData("=HYPERLINK(\"http://evil.test\",\"Click\")")]
    [InlineData("+1+1")]
    [InlineData("@SUM(A1)")]
    [InlineData("-1+1")]
    [InlineData("\tcmd")]
    [InlineData("\rcmd")]
    public void AValueASpreadsheetWouldRunIsNeutralised(string dangerous)
    {
        string line = Csv.Line([dangerous]);

        Assert.StartsWith("\"'", line, StringComparison.Ordinal);

        // Prefixed, not mangled: the text itself survives, still with its own quotes
        // doubled as the format requires.
        Assert.Contains(
            dangerous.Replace("\"", "\"\"", StringComparison.Ordinal),
            line,
            StringComparison.Ordinal);
    }

    // And the exemption that makes the rule usable: a deduction of -5 has to stay -5, or
    // every numeric column in every export arrives as text and nothing sums.
    [Theory]
    [InlineData("-5")]
    [InlineData("-5.25")]
    [InlineData("+3")]
    [InlineData("-0")]
    public void ANegativeNumberIsLeftAlone(string number)
    {
        Assert.Equal($"\"{number}\"\r\n", Csv.Line([number]));
    }

    [Fact]
    public void AnOrdinaryValueIsUntouched()
    {
        Assert.Equal("\"Ada Okafor\"\r\n", Csv.Line(["Ada Okafor"]));
    }

    // A formula trigger in the middle is not one: only the first character decides how a
    // spreadsheet reads the cell.
    [Fact]
    public void AnEqualsSignInsideAValueIsNotTouched()
    {
        Assert.Equal("\"a=b\"\r\n", Csv.Line(["a=b"]));
    }
}
