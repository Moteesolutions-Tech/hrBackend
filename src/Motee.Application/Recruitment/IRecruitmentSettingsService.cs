namespace Motee.Application.Recruitment;

// What a company wants to happen automatically once a candidate says yes.
//
// Read on every acceptance, so it answers for a tenant that has never opened
// the screen rather than making the caller cope with nothing being there.
public interface IRecruitmentSettingsService
{
    Task<RecruitmentSettingsDto> GetAsync(CancellationToken cancellationToken = default);

    Task<RecruitmentSettingsDto> SaveAsync(
        RecruitmentSettingsRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record RecruitmentSettingsDto
{
    // Whether accepting an offer also hires the candidate and hands them to
    // onboarding in the same call.
    public required bool AutoOnboardOnAccept { get; init; }
}

public sealed record RecruitmentSettingsRequest
{
    public required bool AutoOnboardOnAccept { get; init; }
}
