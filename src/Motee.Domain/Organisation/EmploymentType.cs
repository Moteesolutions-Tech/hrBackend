namespace Motee.Domain.Organisation;


public enum EmploymentType
{
    FullTime,
    PartTime,
    Temporary,
    Contract,
    Freelance,
    Internship,
    Apprenticeship,
    Casual,
    Seasonal,
    Remote,
    FieldBased,
    
}

public static class EmploymentTypes
{

    public static bool TryParse(string? value, out EmploymentType type)
    {
        type = default;

        if (string.IsNullOrWhiteSpace(value) || int.TryParse(value, out _))
        {
            return false;
        }

        return Enum.TryParse(value.Trim(), ignoreCase: true, out type) && Enum.IsDefined(type);
    }

    // Whether the engagement has an end in it.
    //
    // Listed rather than inverted from the permanent ones, so adding a type to
    // the enum does not silently make it fixed-term. Remote and FieldBased are
    // places of work that ended up in this enum and say nothing about duration;
    // Casual is ongoing but irregular, which is not the same as time-limited.
    public static bool Ends(EmploymentType type) => type
        is EmploymentType.Temporary
        or EmploymentType.Contract
        or EmploymentType.Freelance
        or EmploymentType.Internship
        or EmploymentType.Apprenticeship
        or EmploymentType.Seasonal;
}
