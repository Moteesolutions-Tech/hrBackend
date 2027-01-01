using FluentValidation.Results;
using Motee.Application.Employees;
using Motee.Domain.Organisation;

namespace Motee.Tests.Unit;

public sealed class EmployeeValidatorTests
{
    private static readonly EmployeeValidator Validator = new();

    private static EmployeeRequest Request(string? phone) =>
        new()
        {
            FirstName = "Bola",
            LastName = "Ade",
            Email = "bola@example.com",
            JobTitle = "Analyst",
            DepartmentId = Guid.NewGuid(),
            EmploymentType = EmploymentType.FullTime,
            Phone = phone,
        };

    private static IEnumerable<string> Complaints(string? phone) =>
        Validator.Validate(Request(phone)).Errors.Select(error => error.PropertyName);

    // An invited or imported person is created with a blank number. Requiring one on
    // the way back out meant every other edit to that record was refused.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void SomebodyWithNoPhoneNumberCanStillBeEdited(string? phone) =>
        Assert.DoesNotContain(Complaints(phone), name => name == nameof(EmployeeRequest.Phone));

    [Theory]
    [InlineData("08012345678")]
    [InlineData("+44 7700 900123")]
    public void ANumberThatIsThereIsAccepted(string phone) =>
        Assert.DoesNotContain(Complaints(phone), name => name == nameof(EmployeeRequest.Phone));

    // Still checked when one is given - a blank is a gap, "0801" is a typo.
    [Fact]
    public void ButATypedNumberMustLookLikeOne()
    {
        ValidationResult result = Validator.Validate(Request("0801"));

        Assert.Contains(
            result.Errors,
            error => error.PropertyName == nameof(EmployeeRequest.Phone)
                && error.ErrorMessage == "Enter at least 7 digits.");
    }

    [Fact]
    public void TheFieldsThatIdentifySomebodyAreStillRequired()
    {
        EmployeeRequest blank = Request("08012345678") with
        {
            FirstName = "",
            LastName = "",
            Email = "",
            JobTitle = "",
            DepartmentId = Guid.Empty,
        };

        IEnumerable<string> complaints =
            Validator.Validate(blank).Errors.Select(error => error.PropertyName);

        Assert.Contains(nameof(EmployeeRequest.FirstName), complaints);
        Assert.Contains(nameof(EmployeeRequest.LastName), complaints);
        Assert.Contains(nameof(EmployeeRequest.Email), complaints);
        Assert.Contains(nameof(EmployeeRequest.JobTitle), complaints);
        Assert.Contains(nameof(EmployeeRequest.DepartmentId), complaints);
    }
}
