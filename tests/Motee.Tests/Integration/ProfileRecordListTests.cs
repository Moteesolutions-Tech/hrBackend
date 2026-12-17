using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;

namespace Motee.Tests.Integration;

// Two more profile record lists: languages spoken, and where somebody wants to get to.
//
// The profile had both screens and no endpoint behind either, so each sat blurred behind
// a "not integrated" notice. They are shaped like the qualifications beside them because
// they are the same kind of thing — a list hung off one employee, read through the
// profile, narrowed by the same reach.
//
// What these pin is mostly the reach, because that is where this class of endpoint goes
// wrong: the permission attribute admits every signed-in employee at Self scope, so the
// service narrowing is the only thing standing between somebody and a colleague's record.
//
// Written before the endpoints.
[Collection(PostgresCollection.Name)]
public class ProfileRecordListTests(PostgresFixture fixture)
{
    private Guid _employeeId;
    private Guid _colleagueId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId =
            registration.TenantId;

        Guid departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _employeeId = await HireAsync(provider, "Bola", "bola@acme.com", departmentId);
        _colleagueId = await HireAsync(provider, "Cara", "cara@acme.com", departmentId);

        return provider;
    }

    private static async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        string email,
        Guid departmentId) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Adeyemi",
            Email = email,
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
        })).Employee!.Id;

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IEmployeeProfileRecordService Records(ServiceProvider provider) =>
        Resolve<IEmployeeProfileRecordService>(provider);

    // ── languages ───────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ALanguageIsRecordedAgainstThePerson()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ProfileRecordResult<LanguageDto> added = await Records(provider).SaveLanguageAsync(
            Viewer.Everything,
            _employeeId,
            null,
            new LanguageRequest { Language = "Yoruba", Proficiency = LanguageProficiency.Native });

        Assert.True(added.Succeeded, added.Outcome.ToString());
        Assert.Equal("Yoruba", added.Record!.Language);
        Assert.Equal(LanguageProficiency.Native, added.Record.Proficiency);
    }

    // Strongest first: somebody looking for who can take a call in a language wants the
    // native speakers at the top, not whoever was typed in first.
    [SkippableFact]
    public async Task LanguagesComeBackStrongestFirst()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        foreach ((string language, LanguageProficiency level) in new[]
        {
            ("French", LanguageProficiency.Basic),
            ("Yoruba", LanguageProficiency.Native),
            ("Hausa", LanguageProficiency.Conversational),
        })
        {
            Assert.True((await Records(provider).SaveLanguageAsync(
                Viewer.Everything,
                _employeeId,
                null,
                new LanguageRequest { Language = language, Proficiency = level })).Succeeded);
        }

        IReadOnlyList<LanguageDto> spoken =
            (await Records(provider).LanguagesAsync(Viewer.Everything, _employeeId))!;

        Assert.Equal(["Yoruba", "Hausa", "French"], spoken.Select(row => row.Language).ToArray());
    }

    [SkippableFact]
    public async Task ALanguageWithNoNameIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ProfileRecordResult<LanguageDto> refused = await Records(provider).SaveLanguageAsync(
            Viewer.Everything, _employeeId, null, new LanguageRequest { Language = "  " });

        Assert.Equal(ProfileRecordOutcome.TitleRequired, refused.Outcome);
    }

    [SkippableFact]
    public async Task ALanguageCanBeCorrectedAndRemoved()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Records(provider).SaveLanguageAsync(
            Viewer.Everything,
            _employeeId,
            null,
            new LanguageRequest
            {
                Language = "Yoruba",
                Proficiency = LanguageProficiency.Basic,
            })).Record!.Id;

        ProfileRecordResult<LanguageDto> corrected = await Records(provider).SaveLanguageAsync(
            Viewer.Everything,
            _employeeId,
            id,
            new LanguageRequest
            {
                Language = "Yoruba",
                Proficiency = LanguageProficiency.Fluent,
            });

        Assert.True(corrected.Succeeded, corrected.Outcome.ToString());
        Assert.Equal(LanguageProficiency.Fluent, corrected.Record!.Proficiency);

        Assert.Equal(
            ProfileRecordOutcome.Succeeded,
            await Records(provider).RemoveLanguageAsync(Viewer.Everything, _employeeId, id));

        Assert.Empty((await Records(provider).LanguagesAsync(Viewer.Everything, _employeeId))!);
    }

    // The reach, which is the whole risk on these routes: the attribute lets any
    // signed-in employee through at Self scope, so only this check keeps them off a
    // colleague's record.
    [SkippableFact]
    public async Task AColleaguesLanguagesAreOutOfReach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Null(await Records(provider).LanguagesAsync(
            Viewer.Themselves(_employeeId), _colleagueId));

        Assert.NotNull(await Records(provider).LanguagesAsync(
            Viewer.Themselves(_employeeId), _employeeId));
    }

    [SkippableFact]
    public async Task ALanguageCannotBeWrittenOntoAColleague()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ProfileRecordResult<LanguageDto> refused = await Records(provider).SaveLanguageAsync(
            Viewer.Themselves(_employeeId),
            _colleagueId,
            null,
            new LanguageRequest { Language = "Yoruba" });

        Assert.Equal(ProfileRecordOutcome.NotFound, refused.Outcome);
    }

    // An id belonging to somebody else is refused rather than moved: quietly reassigning
    // a record is worse than failing.
    [SkippableFact]
    public async Task ALanguageIdFromAnotherPersonIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Records(provider).SaveLanguageAsync(
            Viewer.Everything,
            _colleagueId,
            null,
            new LanguageRequest { Language = "Hausa" })).Record!.Id;

        ProfileRecordResult<LanguageDto> refused = await Records(provider).SaveLanguageAsync(
            Viewer.Everything, _employeeId, id, new LanguageRequest { Language = "Hausa" });

        Assert.Equal(ProfileRecordOutcome.WrongEmployee, refused.Outcome);
    }

    // ── career aspirations ──────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnAspirationIsRecordedWithItsTimeframeAndMobility()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ProfileRecordResult<CareerAspirationDto> added =
            await Records(provider).SaveCareerAspirationAsync(
                Viewer.Everything,
                _employeeId,
                null,
                new CareerAspirationRequest
                {
                    Aspiration = "Lead the platform team.",
                    TargetRole = "Engineering Manager",
                    Timeframe = AspirationTimeframe.WithinAYear,
                    Mobility = AspirationMobility.RemoteOrHybridOnly,
                    DevelopmentNeeds = "Running one-to-ones, and a budget.",
                });

        Assert.True(added.Succeeded, added.Outcome.ToString());
        Assert.Equal("Engineering Manager", added.Record!.TargetRole);
        Assert.Equal(AspirationTimeframe.WithinAYear, added.Record.Timeframe);
        Assert.Equal(AspirationMobility.RemoteOrHybridOnly, added.Record.Mobility);
    }

    // Soonest first: what somebody wants within a year is what a development
    // conversation is actually about.
    [SkippableFact]
    public async Task AspirationsComeBackSoonestFirst()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        foreach ((string aspiration, AspirationTimeframe when) in new[]
        {
            ("Run a department.", AspirationTimeframe.ThreeToFiveYears),
            ("Lead the platform team.", AspirationTimeframe.WithinAYear),
        })
        {
            Assert.True((await Records(provider).SaveCareerAspirationAsync(
                Viewer.Everything,
                _employeeId,
                null,
                new CareerAspirationRequest
                {
                    Aspiration = aspiration,
                    Timeframe = when,
                })).Succeeded);
        }

        IReadOnlyList<CareerAspirationDto> wanted =
            (await Records(provider).CareerAspirationsAsync(Viewer.Everything, _employeeId))!;

        Assert.Equal(
            ["Lead the platform team.", "Run a department."],
            wanted.Select(row => row.Aspiration).ToArray());
    }

    // An employee writes their own: self-service grants Edit on this module at Self
    // scope, and the reach narrows it to themselves. That is the point of the record.
    [SkippableFact]
    public async Task SomebodyCanWriteTheirOwnAspiration()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ProfileRecordResult<CareerAspirationDto> mine =
            await Records(provider).SaveCareerAspirationAsync(
                Viewer.Themselves(_employeeId),
                _employeeId,
                null,
                new CareerAspirationRequest { Aspiration = "Lead the platform team." });

        Assert.True(mine.Succeeded, mine.Outcome.ToString());
    }

    [SkippableFact]
    public async Task AColleaguesAspirationsAreOutOfReach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Null(await Records(provider).CareerAspirationsAsync(
            Viewer.Themselves(_employeeId), _colleagueId));
    }

    [SkippableFact]
    public async Task AnAspirationWithNothingWrittenIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ProfileRecordResult<CareerAspirationDto> refused =
            await Records(provider).SaveCareerAspirationAsync(
                Viewer.Everything,
                _employeeId,
                null,
                new CareerAspirationRequest { Aspiration = "   " });

        Assert.Equal(ProfileRecordOutcome.TitleRequired, refused.Outcome);
    }
}
