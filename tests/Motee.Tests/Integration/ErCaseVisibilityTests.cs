using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Application.Relations;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Relations;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// What the subject of a case may read about it.
//
// A case reached the person it was about the moment somebody raised it. Every level but
// Restricted, and Standard is the default - so on most cases the subject could read the
// full description of the allegation, the name of the colleague who made it, and the
// witnesses' names and statements, straight away and before anybody had looked into any
// of it. That exposes a whistleblower, and it warns the subject in time to act on the
// warning.
//
// Found on the hosted API by the people building the screen, who then had to hide cases
// client-side to make the page safe. The server was still answering with everything.
//
// Two rules, and they are separate. A case somebody else raised about you is not yours
// until HR shares it - an employee-visible note is the sharing, because it is the one
// thing on a case written deliberately for the person it is about. And once shared, what
// comes back is the case number, its kind, where it has got to, those notes, the hearing
// date once there is a hearing, and the outcome once one is issued. Nothing else.
//
// Written before the fix.
[Collection(PostgresCollection.Name)]
public class ErCaseVisibilityTests(PostgresFixture fixture)
{
    private readonly MovableClock _clock = new(
        new DateTimeOffset(2026, 6, 15, 9, 0, 0, TimeSpan.Zero));

    private static readonly DateOnly Today = new(2026, 6, 15);

    private Guid _tenantId;
    private Guid _departmentId;
    private Guid _hrId;
    private Guid _subjectId;
    private Guid _complainantId;
    private Guid _hrUserId;

    // ── whether it reaches them at all ──────────────────────────────────────

    // The fault, in the list.
    [SkippableFact]
    public async Task ACaseRaisedAboutSomebodyIsNotInTheirListUntilItIsShared()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await RaisedAboutSubjectAsync(provider);

        ActAs(provider, await UserForAsync(_subjectId));

        PagedResult<CaseRowDto> mine = await Cases(provider).MineAsync(new CaseQuery());

        // The total as well as the items: a page of nothing that says "1 of 1" tells
        // somebody there is a case about them, which is most of what they wanted to
        // know.
        Assert.Empty(mine.Items);
        Assert.Equal(0, mine.TotalItems);
    }

    // And in the record, where the leak was worst - the description, the complainant and
    // the witness statements all came back in full.
    [SkippableFact]
    public async Task NorIsItReachableByItsId()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RaisedAboutSubjectAsync(provider);

        ActAs(provider, await UserForAsync(_subjectId));

        // Null rather than a refusal, deliberately: "you may not read this yet" confirms
        // there is something to read.
        Assert.Null(await Cases(provider).MineByIdAsync(id));
    }

    // Confidential was the other half of what was reported. It is tighter than Standard,
    // not looser, so nothing about it made this better.
    [SkippableFact]
    public async Task AConfidentialOneIsNoDifferent()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RaisedAboutSubjectAsync(
            provider, ConfidentialityLevel.Confidential);

        ActAs(provider, await UserForAsync(_subjectId));

        Assert.Empty((await Cases(provider).MineAsync(new CaseQuery())).Items);
        Assert.Null(await Cases(provider).MineByIdAsync(id));
    }

    // Sharing is an act. HR writing a note for the person the case is about is that act.
    [SkippableFact]
    public async Task AnEmployeeVisibleNoteSharesIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RaisedAboutSubjectAsync(provider);

        await ShareAsync(provider, id);

        ActAs(provider, await UserForAsync(_subjectId));

        Assert.Equal(id, Assert.Single((await Cases(provider).MineAsync(new CaseQuery())).Items).Id);
        Assert.NotNull(await Cases(provider).MineByIdAsync(id));
    }

    // A note for the case team is not a note for them, and does not share it. The middle
    // ground is the whole reason the visibility is three values rather than a flag.
    [SkippableFact]
    public async Task ButACaseTeamNoteDoesNot()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RaisedAboutSubjectAsync(provider);

        await Cases(provider).AddNoteAsync(
            id,
            new NoteRequest
            {
                Content = "Pull the door logs before the interview.",
                Visibility = NoteVisibility.CaseTeam,
            });

        ActAs(provider, await UserForAsync(_subjectId));

        Assert.Empty((await Cases(provider).MineAsync(new CaseQuery())).Items);
        Assert.Null(await Cases(provider).MineByIdAsync(id));
    }

    // Restricted stays where it was: not theirs at all, shared or not. Nothing here
    // loosens anything.
    [SkippableFact]
    public async Task ARestrictedCaseStaysOutEvenOnceShared()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RaisedAboutSubjectAsync(provider, ConfidentialityLevel.Restricted);

        // Seeded rather than added through the service, because on a Restricted case
        // nobody but the people named on it can write a note at all — which is itself
        // correct, and would have this test proving the write rule instead of the read
        // one. The row is what the read has to cope with however it got there.
        await SeedSharedNoteAsync(id);

        ActAs(provider, await UserForAsync(_subjectId));

        Assert.Empty((await Cases(provider).MineAsync(new CaseQuery())).Items);
        Assert.Null(await Cases(provider).MineByIdAsync(id));
    }

    // A grievance somebody raised themselves is theirs throughout. They wrote the
    // description, so there is nothing here to keep from them — and a person who cannot
    // follow their own grievance has no way to follow it up.
    [SkippableFact]
    public async Task ACaseSomebodyRaisedThemselvesIsUntouched()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, await UserForAsync(_complainantId));

        Guid id = (await Cases(provider).RaiseAsync(
            Raising(subject: _subjectId, type: CaseComplaintType.Grievance)))
            .Case!.Case.Id;

        CaseRowDto row = Assert.Single(
            (await Cases(provider).MineAsync(new CaseQuery())).Items);

        Assert.Equal(id, row.Id);
        Assert.Equal(_complainantId, row.RaisedByEmployeeId);
        Assert.Equal(Allegation, row.Description);
        Assert.Equal(CasePriority.Medium, row.Priority);

        CaseDto detail = (await Cases(provider).MineByIdAsync(id))!;

        Assert.Equal(Allegation, detail.Description);
        Assert.Single(detail.Witnesses);
    }

    // And a grievance somebody raised about themselves — the common case, where the
    // subject and the complainant are the same person — is theirs on both counts.
    [SkippableFact]
    public async Task AsIsOneTheyRaisedAboutThemselves()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, await UserForAsync(_subjectId));

        Guid id = (await Cases(provider).RaiseAsync(
            Raising(subject: _subjectId, type: CaseComplaintType.Grievance)))
            .Case!.Case.Id;

        CaseRowDto row = Assert.Single(
            (await Cases(provider).MineAsync(new CaseQuery())).Items);

        Assert.Equal(id, row.Id);
        Assert.Equal(Allegation, row.Description);
        Assert.NotNull(row.Priority);
    }

    // HR's own register is not narrowed by any of this. The whole point is that one read
    // changed and the other did not.
    [SkippableFact]
    public async Task TheRegisterStillShowsHrEverything()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await RaisedAboutSubjectAsync(provider);

        CaseRowDto row = Assert.Single((await Cases(provider).ListAsync(new CaseQuery())).Items);

        Assert.Equal(_complainantId, row.RaisedByEmployeeId);
        Assert.Equal(Allegation, row.Description);
        Assert.Equal(CasePriority.Medium, row.Priority);
        Assert.Single(row.Witnesses);
    }

    // ── what a shared case says ─────────────────────────────────────────────

    [SkippableFact]
    public async Task ASharedCaseSaysWhatItIsAndNothingAboutTheAllegation()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RaisedAboutSubjectAsync(provider);

        // HR takes it on, sets a target and writes to the employee.
        await Cases(provider).UpdateAsync(
            id,
            Raising(subject: _subjectId) with
            {
                Priority = CasePriority.Urgent,
                TargetResolutionOn = Today.AddDays(14),
                InvestigatorEmployeeId = _hrId,
                CaseOwnerEmployeeId = _hrId,
                IncidentOn = Today.AddDays(-3),
            });

        await ShareAsync(provider, id);

        ActAs(provider, await UserForAsync(_subjectId));

        CaseRowDto row = Assert.Single(
            (await Cases(provider).MineAsync(new CaseQuery())).Items);

        // What they get.
        Assert.Equal(id, row.Id);
        Assert.Equal("ERC-001", row.CaseNumber);
        Assert.Equal(CaseComplaintType.Disciplinary, row.ComplaintType);
        Assert.Equal(CaseStage.Raised, row.Stage);
        Assert.Equal(_subjectId, row.SubjectEmployeeId);

        // What they do not. Every one of these came back before.
        Assert.Null(row.RaisedByEmployeeId);
        Assert.Null(row.RaisedByName);
        Assert.Equal(string.Empty, row.Description);
        Assert.Empty(row.Witnesses);
        Assert.Equal(0, row.WitnessCount);
        Assert.Null(row.IncidentOn);
        Assert.Null(row.Priority);
        Assert.Null(row.InvestigatorEmployeeId);
        Assert.Null(row.InvestigatorName);
        Assert.Null(row.CaseOwnerEmployeeId);
        Assert.Null(row.CaseOwnerName);
        Assert.Null(row.TargetResolutionOn);
        Assert.Equal(SlaState.None, row.SlaState);
        Assert.Equal(0, row.MeetingCount);
        Assert.Equal(0, row.EvidenceCount);

        // The note count is the notes they can read, not the notes there are.
        Assert.Equal(1, row.NoteCount);
    }

    [SkippableFact]
    public async Task AndTheRecordCarriesOnlyWhatWasWrittenForThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RaisedAboutSubjectAsync(provider);

        await Cases(provider).UpdateAsync(
            id,
            Raising(subject: _subjectId) with
            {
                TargetResolutionOn = Today.AddDays(14),
                InvestigatorEmployeeId = _hrId,
                CaseOwnerEmployeeId = _hrId,
                HearingOn = Today.AddDays(7),
                HearingPanelEmployeeIds = [_hrId],
                AppealReviewerEmployeeId = _hrId,
            });

        await Cases(provider).AddNoteAsync(
            id,
            new NoteRequest
            {
                Content = "Previous warning on file.",
                Visibility = NoteVisibility.HrOnly,
            });

        await ShareAsync(provider, id);

        ActAs(provider, await UserForAsync(_subjectId));

        CaseDto detail = (await Cases(provider).MineByIdAsync(id))!;

        Assert.Equal(string.Empty, detail.Description);
        Assert.Empty(detail.Witnesses);
        Assert.Empty(detail.HearingPanel);
        Assert.Empty(detail.Meetings);
        Assert.Empty(detail.Evidence);
        Assert.Null(detail.InvestigationDueOn);
        Assert.Null(detail.OutcomeDueOn);
        Assert.Null(detail.AppealReviewerEmployeeId);
        Assert.Null(detail.AppealReviewerName);

        // The stage list stays — every case of this kind walks it, so it says nothing
        // about this one. The options go, because their blockers narrate what the case
        // is waiting for in sentences.
        Assert.NotEmpty(detail.Flow);
        Assert.Empty(detail.Stages);

        // Only the note written for them.
        CaseNoteDto note = Assert.Single(detail.Notes);

        Assert.Equal(NoteVisibility.EmployeeVisible, note.Visibility);
        Assert.Equal(Shared, note.Content);
    }

    // The hearing date, once there is a hearing to attend. Before that it is a plan, and
    // a date that moves is worse than no date.
    [SkippableFact]
    public async Task TheHearingDateArrivesWhenTheCaseReachesTheHearing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RaisedAboutSubjectAsync(provider);

        await Cases(provider).UpdateAsync(
            id,
            Raising(subject: _subjectId) with
            {
                TargetResolutionOn = Today.AddDays(14),
                InvestigatorEmployeeId = _hrId,
                CaseOwnerEmployeeId = _hrId,
                HearingOn = Today.AddDays(7),
                HearingPanelEmployeeIds = [_hrId],
            });

        await ShareAsync(provider, id);

        Guid subjectUserId = await UserForAsync(_subjectId);

        ActAs(provider, subjectUserId);

        Assert.Null((await Cases(provider).MineByIdAsync(id))!.HearingOn);

        ActAs(provider, _hrUserId);

        await AdvanceToHearingAsync(provider, id);

        ActAs(provider, subjectUserId);

        CaseDto detail = (await Cases(provider).MineByIdAsync(id))!;

        Assert.Equal(CaseStage.Hearing, detail.Case.Stage);
        Assert.Equal(Today.AddDays(7), detail.HearingOn);
    }

    // ── the inventory ───────────────────────────────────────────────────────

    // Every field on a row the subject gets, named once.
    //
    // This is the guard rather than the rule: the rule is a subtraction from the
    // register's own shape, so a field added to CaseRowDto reaches the subject by
    // default. That is exactly how this went wrong. A new field fails here by name until
    // somebody has decided which list it belongs on.
    [SkippableFact]
    public async Task EveryFieldOnASharedRowHasBeenDecidedOn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        // What a case shared with its subject says.
        HashSet<string> kept =
        [
            nameof(CaseRowDto.Id),
            nameof(CaseRowDto.CaseNumber),
            nameof(CaseRowDto.ComplaintType),
            nameof(CaseRowDto.Stage),
            nameof(CaseRowDto.ConfidentialityLevel),
            nameof(CaseRowDto.SubjectEmployeeId),
            nameof(CaseRowDto.SubjectName),
            nameof(CaseRowDto.SubjectDepartmentName),
            nameof(CaseRowDto.RaisedOn),
            nameof(CaseRowDto.DaysOpen),
            nameof(CaseRowDto.Outcome),
            nameof(CaseRowDto.OutcomeOn),
            nameof(CaseRowDto.HasAppeal),
            nameof(CaseRowDto.ClosedOn),
            nameof(CaseRowDto.NoteCount),
            nameof(CaseRowDto.ArchivedAt),
            nameof(CaseRowDto.UpdatedAt),
        ];

        // And what it leaves off, each blanked in Shared.
        HashSet<string> withheld =
        [
            nameof(CaseRowDto.RaisedByEmployeeId),
            nameof(CaseRowDto.RaisedByName),
            nameof(CaseRowDto.IncidentOn),
            nameof(CaseRowDto.Description),
            nameof(CaseRowDto.Witnesses),
            nameof(CaseRowDto.WitnessCount),
            nameof(CaseRowDto.Priority),
            nameof(CaseRowDto.InvestigatorEmployeeId),
            nameof(CaseRowDto.InvestigatorName),
            nameof(CaseRowDto.CaseOwnerEmployeeId),
            nameof(CaseRowDto.CaseOwnerName),
            nameof(CaseRowDto.TargetResolutionOn),
            nameof(CaseRowDto.SlaState),
            nameof(CaseRowDto.MeetingCount),
            nameof(CaseRowDto.EvidenceCount),
        ];

        List<string> undecided =
        [
            .. typeof(CaseRowDto)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(property => property.Name)

                // The compiler's own, not a field anybody added.
                .Where(name => name != "EqualityContract")
                .Where(name => !kept.Contains(name) && !withheld.Contains(name)),
        ];

        Assert.True(
            undecided.Count == 0,
            "CaseRowDto has fields nobody has decided about for the subject of a case: "
                + string.Join(", ", undecided)
                + ". Add each to kept or to withheld in this test, and blank the withheld"
                + " ones in ErCaseService.Shared.");
    }

    // ── arrangement ─────────────────────────────────────────────────────────

    private const string Allegation = "Repeated lateness over six weeks, unexplained.";

    private const string Shared = "The allegation is set out in the letter attached.";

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

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _hrId = await HireAsync(provider, "ada");
        _subjectId = await HireAsync(provider, "bola");
        _complainantId = await HireAsync(provider, "chidi");

        _hrUserId = await AccountAsync(_hrId, "ada");
        await AccountAsync(_subjectId, "bola");
        await AccountAsync(_complainantId, "chidi");

        ActAs(provider, _hrUserId);

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IErCaseService Cases(ServiceProvider provider) =>
        Resolve<IErCaseService>(provider);

    private static void ActAs(ServiceProvider provider, Guid userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

    private CaseRequest Raising(
        Guid subject,
        CaseComplaintType type = CaseComplaintType.Disciplinary,
        ConfidentialityLevel level = ConfidentialityLevel.Standard) => new()
        {
            ComplaintType = type,
            SubjectEmployeeId = subject,
            Description = Allegation,
            Priority = CasePriority.Medium,
            ConfidentialityLevel = level,
            Witnesses = [new CaseWitness { Name = "Ngozi", Statement = "Saw it happen." }],
        };

    // A colleague raising a case about the subject. The complainant rather than HR,
    // because a whistleblower is the person this protects.
    private async Task<Guid> RaisedAboutSubjectAsync(
        ServiceProvider provider,
        ConfidentialityLevel level = ConfidentialityLevel.Standard)
    {
        ActAs(provider, await UserForAsync(_complainantId));

        CaseResult raised = await Cases(provider).RaiseAsync(
            Raising(_subjectId, level: level));

        Assert.True(raised.Succeeded, $"{raised.Outcome} / {raised.Refusal}");

        ActAs(provider, _hrUserId);

        return raised.Case!.Case.Id;
    }

    // HR putting the allegation to the person it is about, which is the sharing.
    private static async Task ShareAsync(ServiceProvider provider, Guid id)
    {
        CaseResult added = await Cases(provider).AddNoteAsync(
            id,
            new NoteRequest
            {
                Content = Shared,
                Visibility = NoteVisibility.EmployeeVisible,
            });

        Assert.True(added.Succeeded, $"{added.Outcome} / {added.Refusal}");
    }

    private async Task SeedSharedNoteAsync(Guid id)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.CaseNotes.Add(new CaseNote
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            CaseId = id,
            Content = Shared,
            Visibility = NoteVisibility.EmployeeVisible,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    private static async Task AdvanceToHearingAsync(ServiceProvider provider, Guid id)
    {
        foreach (CaseStage stage in
            (CaseStage[])[CaseStage.Triage, CaseStage.Assigned, CaseStage.Investigation, CaseStage.Hearing])
        {
            CaseResult moved = await Cases(provider).MoveAsync(id, stage);

            Assert.True(moved.Succeeded, $"{stage}: {moved.Outcome} / {moved.Refusal}");
        }
    }

    private async Task<Guid> HireAsync(ServiceProvider provider, string handle) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = char.ToUpperInvariant(handle[0]) + handle[1..],
            LastName = "Okafor",
            Email = $"{handle}@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = _departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2024, 1, 10),
        })).Employee!.Id;

    private async Task<Guid> AccountAsync(Guid employeeId, string handle)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid userId = Guid.NewGuid();

        seed.Users.Add(new Infrastructure.Identity.ApplicationUser
        {
            Id = userId,
            FirstName = char.ToUpperInvariant(handle[0]) + handle[1..],
            LastName = "Okafor",
            Email = $"{handle}-login@acme.com",
            NormalizedEmail = $"{handle.ToUpperInvariant()}-LOGIN@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new Domain.Tenants.TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Status = Domain.Tenants.MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return userId;
    }

    private async Task<Guid> UserForAsync(Guid employeeId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.TenantMemberships
            .Where(membership => membership.EmployeeId == employeeId
                && membership.TenantId == _tenantId)
            .Select(membership => membership.UserId)
            .FirstAsync();
    }
}
