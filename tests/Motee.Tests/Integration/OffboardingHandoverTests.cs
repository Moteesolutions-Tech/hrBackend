using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Offboarding;
using Motee.Application.Settings;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Offboarding;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// C5 — the exit handover.
//
// The clearance checklist beside it is about returning possessions. This is about
// knowledge: the document nobody else could write, the systems only this person has
// logged into, the stakeholder who will ring the week after they have gone. A company
// can tick every clearance item and still be unable to do the job.
//
// Handovers.Blocks is tested on its own in Offboarding/HandoverTests. These cover what
// the gate does to a real exit, and who it applies to — which used to be decided in the
// browser by looking for words like "manager" in the job title, and is now the company's
// own rule, read when the exit starts.
[Collection(PostgresCollection.Name)]
public class OffboardingHandoverTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _leaverId;
    private Guid _successorId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        _tenantId = Guid.NewGuid();
        _leaverId = Guid.NewGuid();
        _successorId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = _tenantId,
                Name = "Acme",
                Slug = $"acme-{_tenantId:N}",
                CountryCode = CountryCode.Nigeria,
            });

            await seed.SaveChangesAsync();
        }

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Employees.Add(Hire(_leaverId, "Ada", "Okafor", "Head of Data"));
            seed.Employees.Add(Hire(_successorId, "Bola", "Adeyemi", "Senior Analyst"));

            await seed.SaveChangesAsync();
        }

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        return provider;
    }

    private Employee Hire(Guid id, string firstName, string lastName, string jobTitle) => new()
    {
        Id = id,
        TenantId = _tenantId,
        FirstName = firstName,
        LastName = lastName,
        Email = $"{firstName.ToLowerInvariant()}@acme.com",
        JobTitle = jobTitle,
        Status = EmployeeStatus.Active,
        OnboardingMethod = OnboardingMethod.Manual,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static IOffboardingService Service(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IOffboardingService>();

    private static ISettingsService Settings(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<ISettingsService>();

    // Somebody else leaving, so a test can ask what the rule makes of a particular job
    // title or grade without rewriting the one the fixture hires.
    private async Task<Guid> ExitOfAsync(
        ServiceProvider provider,
        string jobTitle,
        string? grade = null)
    {
        Guid employeeId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Employee person = Hire(employeeId, $"Leaver{employeeId:N}"[..10], "Eze", jobTitle);
            person.Grade = grade;

            seed.Employees.Add(person);

            await seed.SaveChangesAsync();
        }

        return (await Service(provider).InitiateAsync(new InitiateOffboardingRequest
        {
            EmployeeId = employeeId,
            ExitReason = ExitReason.Resignation,
            LastWorkingDate = new DateOnly(2026, 9, 30),
        })).Record!.Id;
    }

    private Task<OffboardingResult> InitiateAsync(ServiceProvider provider) =>
        Service(provider).InitiateAsync(new InitiateOffboardingRequest
        {
            EmployeeId = _leaverId,
            ExitReason = ExitReason.Resignation,
            LastWorkingDate = new DateOnly(2026, 9, 30),
        });

    // An exit far enough along that Complete is the next legal move, with the handover
    // marked required and every step still outstanding.
    private async Task<Guid> RequiredHandoverAsync(ServiceProvider provider, bool required = true)
    {
        Guid id = (await InitiateAsync(provider)).Record!.Id;

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);

        await Service(provider).UpdateHandoverAsync(id, new HandoverRequest { Required = required });

        return id;
    }

    // An exit as it would have been before handovers existed: the record, and nothing
    // hanging off it. The only way to have no handover now that one is created with the
    // exit, and the state several of these tests are actually about.
    private async Task ForgetTheHandoverAsync(Guid recordId)
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        await context.OffboardingHandoverSteps
            .Where(step => context.OffboardingHandovers
                .Where(handover => handover.OffboardingRecordId == recordId)
                .Select(handover => handover.Id)
                .Contains(step.HandoverId))
            .ExecuteDeleteAsync();

        await context.OffboardingHandovers
            .Where(handover => handover.OffboardingRecordId == recordId)
            .ExecuteDeleteAsync();
    }

    private async Task TickEveryStepAsync(ServiceProvider provider, Guid id)
    {
        HandoverDto handover = (await Service(provider).HandoverAsync(id))!;

        foreach (HandoverStepDto step in handover.Steps)
        {
            await Service(provider).SetHandoverStepAsync(id, step.Id, completed: true);
        }
    }

    // Signs the provider in as an account on this company, so CompletedByUserId has
    // somebody to point at.
    private async Task<Guid> ActAsync(ServiceProvider provider)
    {
        Guid userId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Users.Add(new Infrastructure.Identity.ApplicationUser
            {
                Id = userId,
                FirstName = "Chidi",
                LastName = "Nwosu",
                Email = $"user-{userId:N}@acme.com",
                NormalizedEmail = $"USER-{userId:N}@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            seed.TenantMemberships.Add(new TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = _tenantId,
                Status = MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

        return userId;
    }

    // ── created on first touch ───────────────────────────────────────────────

    // The handover is created with the exit, so that whether this leaver hands over is
    // decided the moment their notice is recorded rather than whenever somebody happens
    // to open the tab. Ada is Head of Data, which the company's rule catches.
    [SkippableFact]
    public async Task AnExitStartsWithAHandoverAndTheFiveStandardSteps()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        HandoverDto handover = (await Service(provider).HandoverAsync(id))!;

        Assert.True(handover.Required);
        Assert.Null(handover.CompletedAt);
        Assert.True(handover.BlocksCompletion);
        Assert.Equal(Handovers.Standard, handover.Steps.Select(step => step.Label));
        Assert.Equal<IEnumerable<int>>(
            [0, 1, 2, 3, 4], handover.Steps.Select(step => step.Sequence));
        Assert.All(handover.Steps, step => Assert.False(step.Completed));
    }

    // Reading twice must not give five more steps. The unique index on the record is the
    // backstop; this is the check in front of it doing its job.
    [SkippableFact]
    public async Task ReadingTwiceGivesTheSameHandoverAndNoExtraSteps()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        HandoverDto first = (await Service(provider).HandoverAsync(id))!;
        HandoverDto second = (await Service(provider).HandoverAsync(id))!;

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(5, second.Steps.Count);

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        Assert.Equal(1, await context.OffboardingHandovers.CountAsync());
        Assert.Equal(5, await context.OffboardingHandoverSteps.CountAsync());
    }

    // Writing before anybody has read also has to create it, or the first thing the
    // screen does — switch the gate on — would fail on a record that has no handover.
    [SkippableFact]
    public async Task UpdatingAHandoverNobodyHasReadCreatesItToo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        HandoverResult result = await Service(provider)
            .UpdateHandoverAsync(id, new HandoverRequest { Required = true });

        Assert.True(result.Succeeded);
        Assert.True(result.Handover!.Required);
        Assert.Equal(5, result.Handover.Steps.Count);
    }

    [SkippableFact]
    public async Task AnExitThatIsNotThereHasNoHandover()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Null(await Service(provider).HandoverAsync(Guid.NewGuid()));

        Assert.Equal(
            OffboardingOutcome.NotFound,
            (await Service(provider).UpdateHandoverAsync(
                Guid.NewGuid(), new HandoverRequest { Required = true })).Outcome);
    }

    // ── the gate ─────────────────────────────────────────────────────────────

    // The whole point of the feature. Signing off an exit while the steps are
    // outstanding is the thing a handover exists to prevent.
    [SkippableFact]
    public async Task ARequiredHandoverStopsTheExitBeingCompleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider);

        OffboardingResult result = await Service(provider)
            .ApplyAsync(id, OffboardingAction.Complete);

        Assert.Equal(OffboardingOutcome.HandoverIncomplete, result.Outcome);

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        Assert.Equal(
            OffboardingStatus.Approved,
            (await context.OffboardingRecords.FirstAsync(record => record.Id == id)).Status);
    }

    [SkippableFact]
    public async Task AHandoverNobodyRequiredDoesNotStopTheExit()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider, required: false);

        Assert.True((await Service(provider).ApplyAsync(id, OffboardingAction.Complete))
            .Succeeded);
    }

    // The exits already in the table when handovers shipped, which have no row at all.
    // They must complete exactly as they did before — a gate cannot appear in front of
    // somebody whose last day has already been agreed.
    [SkippableFact]
    public async Task AnExitWithNoHandoverAtAllCompletesAsBefore()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        await ForgetTheHandoverAsync(id);

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);

        Assert.True((await Service(provider).ApplyAsync(id, OffboardingAction.Complete))
            .Succeeded);

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        Assert.False(await context.OffboardingHandovers.AnyAsync());
    }

    [SkippableFact]
    public async Task WorkingThroughEveryStepLetsTheExitComplete()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider);

        await TickEveryStepAsync(provider, id);

        Assert.True((await Service(provider).ApplyAsync(id, OffboardingAction.Complete))
            .Succeeded);
    }

    // Four of five is not a handover. The off-by-one here is the one that would quietly
    // let an exit through with the credentials step outstanding.
    [SkippableFact]
    public async Task OneStepShortIsStillBlocked()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider);

        HandoverDto handover = (await Service(provider).HandoverAsync(id))!;

        foreach (HandoverStepDto step in handover.Steps.Take(4))
        {
            await Service(provider).SetHandoverStepAsync(id, step.Id, completed: true);
        }

        Assert.Equal(
            OffboardingOutcome.HandoverIncomplete,
            (await Service(provider).ApplyAsync(id, OffboardingAction.Complete)).Outcome);
    }

    // Withdrawing notice must never be held up by an unfinished handover: the whole
    // point of reactivating is that there is nothing left to hand over.
    [SkippableFact]
    public async Task AnUnfinishedHandoverDoesNotStopSomebodyWithdrawingTheirNotice()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider);

        Assert.True((await Service(provider).ApplyAsync(id, OffboardingAction.Reactivate))
            .Succeeded);
    }

    // Nor does it stop clearance starting — that is when the handover gets worked.
    [SkippableFact]
    public async Task AnUnfinishedHandoverDoesNotStopClearanceStarting()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider);

        Assert.True((await Service(provider).ApplyAsync(id, OffboardingAction.StartClearance))
            .Succeeded);
    }

    // Sent so the screen can say why the complete button is disabled, rather than
    // offering it and having the request refused.
    [SkippableFact]
    public async Task TheHandoverSaysWhetherItIsBlocking()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider);

        Assert.True((await Service(provider).HandoverAsync(id))!.BlocksCompletion);

        await TickEveryStepAsync(provider, id);

        Assert.False((await Service(provider).HandoverAsync(id))!.BlocksCompletion);
    }

    // ── steps ────────────────────────────────────────────────────────────────

    // CompletedAt on the handover is a function of the steps, not a fourth field somebody
    // sets. A handover that still reported itself complete after a step was unticked
    // would be a second opinion on the same question.
    [SkippableFact]
    public async Task TheHandoverCompletesWithItsLastStepAndUncompletesWithIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider);

        await TickEveryStepAsync(provider, id);

        HandoverDto complete = (await Service(provider).HandoverAsync(id))!;

        Assert.NotNull(complete.CompletedAt);

        HandoverResult undone = await Service(provider)
            .SetHandoverStepAsync(id, complete.Steps[2].Id, completed: false);

        Assert.Null(undone.Handover!.CompletedAt);
        Assert.True(undone.Handover.BlocksCompletion);
    }

    // Who ticked it and when, which is the reason these are rows rather than a jsonb
    // list. "Who signed off that the credentials were documented" is asked months later,
    // after the person who ticked it has themselves left.
    [SkippableFact]
    public async Task AStepRecordsWhoTickedItAndWhen()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider);

        await ActAsync(provider);

        HandoverDto before = (await Service(provider).HandoverAsync(id))!;

        HandoverDto after = (await Service(provider)
            .SetHandoverStepAsync(id, before.Steps[0].Id, completed: true)).Handover!;

        Assert.True(after.Steps[0].Completed);
        Assert.NotNull(after.Steps[0].CompletedAt);
        Assert.Equal("Chidi Nwosu", after.Steps[0].CompletedBy);
    }

    // Unticking clears the attribution too. Leaving the old name on an untick would read
    // as "Chidi did this" beside an empty box.
    [SkippableFact]
    public async Task UntickingAStepClearsWhoTickedIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider);

        await ActAsync(provider);

        Guid stepId = (await Service(provider).HandoverAsync(id))!.Steps[0].Id;

        await Service(provider).SetHandoverStepAsync(id, stepId, completed: true);

        HandoverDto after = (await Service(provider)
            .SetHandoverStepAsync(id, stepId, completed: false)).Handover!;

        Assert.False(after.Steps[0].Completed);
        Assert.Null(after.Steps[0].CompletedAt);
        Assert.Null(after.Steps[0].CompletedBy);
    }

    // Completed is sent rather than toggled, so the same request twice is the same
    // answer. A toggle would make two clicks on a slow connection land as none.
    [SkippableFact]
    public async Task TickingAStepTwiceLeavesItTicked()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider);

        Guid stepId = (await Service(provider).HandoverAsync(id))!.Steps[0].Id;

        await Service(provider).SetHandoverStepAsync(id, stepId, completed: true);

        HandoverDto after = (await Service(provider)
            .SetHandoverStepAsync(id, stepId, completed: true)).Handover!;

        Assert.True(after.Steps[0].Completed);
    }

    // A step id from somewhere else is not a step of this handover. Without the
    // HandoverId in the lookup, HR working two exits side by side could tick a step on
    // the wrong one and the gate would open for a handover nobody had worked.
    [SkippableFact]
    public async Task AStepBelongingToAnotherExitIsNotFound()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid leaversExit = await RequiredHandoverAsync(provider);

        Guid othersExit = (await Service(provider).InitiateAsync(new InitiateOffboardingRequest
        {
            EmployeeId = _successorId,
            ExitReason = ExitReason.Resignation,
            LastWorkingDate = new DateOnly(2026, 10, 31),
        })).Record!.Id;

        Guid foreignStep = (await Service(provider).HandoverAsync(othersExit))!.Steps[0].Id;

        Assert.Equal(
            OffboardingOutcome.HandoverStepNotFound,
            (await Service(provider)
                .SetHandoverStepAsync(leaversExit, foreignStep, completed: true)).Outcome);
    }

    // ── successor ────────────────────────────────────────────────────────────

    // Resolved on read rather than copied onto the row, so somebody who marries between
    // taking the work on and the exit being signed off is not filed under the old name.
    [SkippableFact]
    public async Task ASuccessorIsNamedAndResolvedOnRead()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        await Service(provider).UpdateHandoverAsync(
            id, new HandoverRequest { SuccessorEmployeeId = _successorId });

        HandoverDto handover = (await Service(provider).HandoverAsync(id))!;

        Assert.Equal(_successorId, handover.SuccessorEmployeeId);
        Assert.Equal("Bola Adeyemi", handover.SuccessorName);
    }

    // A handover often starts before the backfill is hired, and blocking on a successor
    // would mean the steps could not be worked until somebody was.
    [SkippableFact]
    public async Task AHandoverWithNoSuccessorStillCompletes()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider);

        await TickEveryStepAsync(provider, id);

        Assert.Null((await Service(provider).HandoverAsync(id))!.SuccessorEmployeeId);
        Assert.True((await Service(provider).ApplyAsync(id, OffboardingAction.Complete))
            .Succeeded);
    }

    [SkippableFact]
    public async Task TheLeaverCannotBeTheirOwnSuccessor()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        Assert.Equal(
            OffboardingOutcome.SuccessorIsTheLeaver,
            (await Service(provider).UpdateHandoverAsync(
                id, new HandoverRequest { SuccessorEmployeeId = _leaverId })).Outcome);
    }

    // Checked before the row is written rather than left to the foreign key, so the
    // answer is a 404 about a successor and not a 500 about a constraint.
    [SkippableFact]
    public async Task ASuccessorWhoIsNotAnEmployeeHereIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        Assert.Equal(
            OffboardingOutcome.SuccessorNotFound,
            (await Service(provider).UpdateHandoverAsync(
                id, new HandoverRequest { SuccessorEmployeeId = Guid.NewGuid() })).Outcome);
    }

    // "Unset" and "not mentioned" cannot both be null, so clearing is said explicitly.
    [SkippableFact]
    public async Task ClearSuccessorUnsetsTheSuccessor()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        await Service(provider).UpdateHandoverAsync(
            id, new HandoverRequest { SuccessorEmployeeId = _successorId });

        HandoverDto cleared = (await Service(provider).UpdateHandoverAsync(
            id, new HandoverRequest { ClearSuccessor = true })).Handover!;

        Assert.Null(cleared.SuccessorEmployeeId);
        Assert.Null(cleared.SuccessorName);
    }

    // Both at once is an incoherent request, and clearing is the reading that cannot be
    // a leftover field on a form.
    [SkippableFact]
    public async Task ClearSuccessorWinsOverAnIdSentBesideIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        HandoverDto handover = (await Service(provider).UpdateHandoverAsync(
            id,
            new HandoverRequest
            {
                SuccessorEmployeeId = _successorId,
                ClearSuccessor = true,
            })).Handover!;

        Assert.Null(handover.SuccessorEmployeeId);
    }

    // ── patch semantics ──────────────────────────────────────────────────────

    // The screen sets required, names a successor and writes notes as three separate
    // acts. Sending the whole handover on each would make two people working one exit
    // overwrite each other.
    [SkippableFact]
    public async Task FieldsNotSentAreLeftAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        await Service(provider).UpdateHandoverAsync(
            id,
            new HandoverRequest
            {
                Required = true,
                SuccessorEmployeeId = _successorId,
                Notes = "Three weeks of overlap agreed.",
            });

        HandoverDto after = (await Service(provider)
            .UpdateHandoverAsync(id, new HandoverRequest())).Handover!;

        Assert.True(after.Required);
        Assert.Equal(_successorId, after.SuccessorEmployeeId);
        Assert.Equal("Three weeks of overlap agreed.", after.Notes);
    }

    [SkippableFact]
    public async Task TheGateCanBeSwitchedBackOff()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider);

        await Service(provider).UpdateHandoverAsync(id, new HandoverRequest { Required = false });

        Assert.True((await Service(provider).ApplyAsync(id, OffboardingAction.Complete))
            .Succeeded);
    }

    [SkippableFact]
    public async Task NotesAreTrimmedAndBlankNotesBecomeNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        Assert.Equal(
            "Ring Bola before the board pack goes out.",
            (await Service(provider).UpdateHandoverAsync(
                id,
                new HandoverRequest
                {
                    Notes = "  Ring Bola before the board pack goes out.  ",
                })).Handover!.Notes);

        Assert.Null((await Service(provider)
            .UpdateHandoverAsync(id, new HandoverRequest { Notes = "   " })).Handover!.Notes);
    }

    // ── the register's badge ─────────────────────────────────────────────────

    // The register renders a handover badge on every row and disables the complete
    // button from it. Without a summary on the row that is a call per row, or a badge
    // that guesses from the job title.
    [SkippableFact]
    public async Task TheRegisterRowCarriesTheHandoverAsCounts()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider);

        Guid stepId = (await Service(provider).HandoverAsync(id))!.Steps[0].Id;

        await Service(provider).SetHandoverStepAsync(id, stepId, completed: true);

        HandoverSummaryDto summary = (await Service(provider)
            .ListAsync(new OffboardingQuery()))
            .Items
            .Single(item => item.Id == id)
            .Handover!;

        Assert.True(summary.Required);
        Assert.Equal(1, summary.StepsCompleted);
        Assert.Equal(5, summary.StepsTotal);
        Assert.True(summary.BlocksCompletion);
        Assert.Null(summary.CompletedAt);
    }

    // Absent, not an empty summary. The register reads a missing handover as "not
    // required", which is the truth for the exits that predate the feature: nobody ever
    // said one was needed.
    [SkippableFact]
    public async Task ARowWithNoHandoverCarriesNoSummary()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        await ForgetTheHandoverAsync(id);

        Assert.Null((await Service(provider).ListAsync(new OffboardingQuery()))
            .Items
            .Single(item => item.Id == id)
            .Handover);
    }

    // The badge and the gate have to agree. A row that says "complete" beside a button
    // the service then refuses is the failure this summary exists to prevent.
    [SkippableFact]
    public async Task TheRowStopsBlockingExactlyWhenTheExitCanComplete()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider);

        await TickEveryStepAsync(provider, id);

        OffboardingListItemDto row = (await Service(provider).ListAsync(new OffboardingQuery()))
            .Items
            .Single(item => item.Id == id);

        Assert.False(row.Handover!.BlocksCompletion);
        Assert.Equal(5, row.Handover.StepsCompleted);
        Assert.NotNull(row.Handover.CompletedAt);
        Assert.True((await Service(provider).ApplyAsync(id, OffboardingAction.Complete))
            .Succeeded);
    }

    // The exit form opens from a register row but reloads the record, so the same four
    // numbers have to be on the single read too.
    [SkippableFact]
    public async Task TheSingleReadCarriesTheSameSummary()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await RequiredHandoverAsync(provider);

        await Service(provider).UpdateHandoverAsync(
            id, new HandoverRequest { SuccessorEmployeeId = _successorId });

        HandoverSummaryDto summary = (await Service(provider).GetAsync(id))!.Handover!;

        Assert.True(summary.Required);
        Assert.Equal(0, summary.StepsCompleted);
        Assert.Equal(5, summary.StepsTotal);
        Assert.Equal(_successorId, summary.SuccessorEmployeeId);
        Assert.True(summary.BlocksCompletion);
    }

    // Reading the record must not create one for an exit that has none. Every action
    // response comes through the same projection, so if it did, approving one of the old
    // exits would quietly hand it a gate nobody asked for.
    [SkippableFact]
    public async Task ReadingTheRecordDoesNotCreateAHandover()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        await ForgetTheHandoverAsync(id);

        Assert.Null((await Service(provider).GetAsync(id))!.Handover);

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);
        await Service(provider).ListAsync(new OffboardingQuery());

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        Assert.False(await context.OffboardingHandovers.AnyAsync());
    }

    // ── who hands over ───────────────────────────────────────────────────────

    // B43. The browser decided this by looking for words like "manager" and "engineer"
    // in the job title, against two regular expressions compiled into the client: nobody
    // could see the rule and no company could change it. A company whose titles do not
    // read like that — "Site Agent", "Charge Hand" — got a handover on nobody, and one
    // that calls everybody an engineer got one on everybody.

    // The default list is the browser's own, so the day this became settable is not also
    // the day every company's requirement moved underneath them.
    [SkippableFact]
    public async Task TheRuleStartsAsTheListTheBrowserHadCompiledIn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        HandoverPolicyView view = await Settings(provider).HandoverPolicyAsync();

        Assert.False(view.EveryLeaver);
        Assert.Empty(view.Grades);
        Assert.Equal(HandoverPolicy.DefaultJobTitleWords, view.JobTitleWords);
        Assert.Contains("manager", view.JobTitleWords, StringComparer.Ordinal);
        Assert.Contains("engineer", view.JobTitleWords, StringComparer.Ordinal);
    }

    [SkippableFact]
    public async Task SomebodyTheRuleDoesNotCatchHandsNothingOver()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // No word in the default list appears in "Site Agent".
        Guid id = await ExitOfAsync(provider, "Site Agent");

        Assert.False((await Service(provider).HandoverAsync(id))!.Required);
    }

    [SkippableFact]
    public async Task ACompanyCanGoByGradeInstead()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.True((await Settings(provider).SaveHandoverPolicyAsync(new HandoverPolicyRequest
        {
            Grades = ["M3", "M4"],
            JobTitleWords = [],
        })).Succeeded);

        Assert.True((await Service(provider)
            .HandoverAsync(await ExitOfAsync(provider, "Site Agent", grade: "m3")))!.Required);

        Assert.False((await Service(provider)
            .HandoverAsync(await ExitOfAsync(provider, "Head of Data", grade: "M2")))!.Required);
    }

    // Whole value, not a fragment: grade is free text, and "M3" matching "M30" would put
    // a gate in front of the wrong people with nothing to show why.
    [SkippableFact]
    public async Task AGradeIsMatchedWholeAndNotInPart()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Settings(provider).SaveHandoverPolicyAsync(new HandoverPolicyRequest
        {
            Grades = ["M3"],
            JobTitleWords = [],
        });

        Assert.False((await Service(provider)
            .HandoverAsync(await ExitOfAsync(provider, "Site Agent", grade: "M30")))!.Required);
    }

    [SkippableFact]
    public async Task ACompanyCanAskEveryLeaverToHandOver()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Settings(provider).SaveHandoverPolicyAsync(new HandoverPolicyRequest
        {
            EveryLeaver = true,
            JobTitleWords = [],
        });

        Assert.True((await Service(provider)
            .HandoverAsync(await ExitOfAsync(provider, "Site Agent")))!.Required);
    }

    // Clearing everything is a company saying "nobody, unless we say so on the exit
    // itself" — which is what the backend did before any of this, and has to stay
    // sayable.
    [SkippableFact]
    public async Task ACompanyCanTurnTheRuleOffAltogether()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Settings(provider).SaveHandoverPolicyAsync(new HandoverPolicyRequest());

        Assert.False((await Service(provider)
            .HandoverAsync(await ExitOfAsync(provider, "Head of Data")))!.Required);
    }

    // The exception every rule written in advance needs. HR sees the exit in front of
    // them; the rule only ever saw a job title.
    [SkippableFact]
    public async Task HrCanStillTurnItOnForSomebodyTheRuleMissed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await ExitOfAsync(provider, "Site Agent");

        Assert.True((await Service(provider)
            .UpdateHandoverAsync(id, new HandoverRequest { Required = true }))
            .Handover!.Required);
    }

    [SkippableFact]
    public async Task AndOffForSomebodyItCaught()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await ExitOfAsync(provider, "Head of Data");

        Assert.False((await Service(provider)
            .UpdateHandoverAsync(id, new HandoverRequest { Required = false }))
            .Handover!.Required);
    }

    // The rule is read when the exit starts and stored on it. Editing it afterwards
    // governs the exits opened next, and must not put a gate in front of somebody whose
    // last day is Friday — nor take one away from an exit whose handover is half done.
    [SkippableFact]
    public async Task ChangingTheRuleDoesNotReachBackIntoAnExitAlreadyOpen()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid open = await ExitOfAsync(provider, "Head of Data");

        Assert.True((await Service(provider).HandoverAsync(open))!.Required);

        await Settings(provider).SaveHandoverPolicyAsync(new HandoverPolicyRequest());

        Assert.True((await Service(provider).HandoverAsync(open))!.Required);

        // And the next exit is judged by the new rule.
        Assert.False((await Service(provider)
            .HandoverAsync(await ExitOfAsync(provider, "Head of Sales")))!.Required);
    }

    // An exit from before handovers existed, where the row has to be built on first
    // touch. Judged by the rule as it stands, because the alternative is to leave it off
    // for ever on every exit the company is working right now.
    [SkippableFact]
    public async Task AnOlderExitIsJudgedByTheRuleWhenItsHandoverIsFirstBuilt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        await ForgetTheHandoverAsync(id);

        Assert.True((await Service(provider).HandoverAsync(id))!.Required);
    }

    // ── what a company may save ──────────────────────────────────────────────

    [SkippableFact]
    public async Task RulesAreTrimmedEmptiedOfBlanksAndDeduplicated()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        HandoverPolicyView saved = (await Settings(provider)
            .SaveHandoverPolicyAsync(new HandoverPolicyRequest
            {
                Grades = [" M3 ", "m3", "", "   ", "M4"],
                JobTitleWords = ["Manager ", "manager"],
            }))
            .Value!;

        Assert.Equal<IEnumerable<string>>(["M3", "M4"], saved.Grades);
        Assert.Equal("Manager", Assert.Single(saved.JobTitleWords));
    }

    [SkippableFact]
    public async Task AListNobodyCouldHaveMeantIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SettingsResult<HandoverPolicyView> refused = await Settings(provider)
            .SaveHandoverPolicyAsync(new HandoverPolicyRequest
            {
                JobTitleWords =
                    [.. Enumerable.Range(0, HandoverPolicy.MaxRules + 1).Select(n => $"word{n}")],
            });

        Assert.False(refused.Succeeded);
        Assert.Equal(SettingsRefusal.TooManyHandoverRules, refused.Refusal);
    }

    [SkippableFact]
    public async Task AndSoIsOneNobodyCouldRead()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SettingsResult<HandoverPolicyView> refused = await Settings(provider)
            .SaveHandoverPolicyAsync(new HandoverPolicyRequest
            {
                Grades = [new string('g', HandoverPolicy.MaxRuleLength + 1)],
            });

        Assert.False(refused.Succeeded);
        Assert.Equal(SettingsRefusal.TooManyHandoverRules, refused.Refusal);
    }

    // ── cleanup ──────────────────────────────────────────────────────────────

    // The steps hang off the handover rather than off the record, so removing the record
    // alone would leave them behind a foreign key that no longer resolves.
    [SkippableFact]
    public async Task DeletingTheExitTakesTheHandoverAndItsStepsWithIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        await Service(provider).HandoverAsync(id);

        Assert.Equal(OffboardingOutcome.Succeeded, await Service(provider).DeleteAsync(id));

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        Assert.False(await context.OffboardingHandovers.AnyAsync());
        Assert.False(await context.OffboardingHandoverSteps.AnyAsync());
    }

    // ── isolation ────────────────────────────────────────────────────────────

    // Every other table here is behind the tenant filter and this one has to be too: a
    // handover names a successor, and a successor is a name and a job.
    [SkippableFact]
    public async Task AnotherCompanyCannotSeeThisHandover()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        await Service(provider).HandoverAsync(id);

        Guid other = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = other,
                Name = "Rival",
                Slug = $"rival-{other:N}",
                CountryCode = CountryCode.Nigeria,
            });

            await seed.SaveChangesAsync();
        }

        await using MoteeDbContext context = fixture.CreateContext(other);

        Assert.False(await context.OffboardingHandovers.AnyAsync());
        Assert.False(await context.OffboardingHandoverSteps.AnyAsync());
    }
}
