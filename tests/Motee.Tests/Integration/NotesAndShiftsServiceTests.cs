using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Attendance;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Attendance;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// HR notes and the shift roster, out of the database.
//
// The two things worth proving. A note's audience actually withholds it — the
// screen renders that field as a pill and filters on nothing. And an unrostered
// day comes back unrostered, where the client invents a default shift "so the
// schedule always reads as populated", which makes a manager read coverage that
// does not exist.
//
// Written before the services.
[Collection(PostgresCollection.Name)]
public class NotesAndShiftsServiceTests(PostgresFixture fixture)
{
    private readonly MovableClock _clock = new(
        new DateTimeOffset(2026, 9, 22, 9, 0, 0, TimeSpan.Zero));

    // A Tuesday, so the default Monday-to-Friday pattern runs.
    private static readonly DateOnly Today = new(2026, 9, 22);

    private Guid _tenantId;
    private Guid _departmentId;
    private Guid _adaId;
    private Guid _boluId;
    private Guid _scheduleId;

    // ── notes ──────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AddsANote()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        NoteResult result = await Notes(provider).AddAsync(_adaId, Writing(), Viewer.Everything);

        Assert.True(result.Succeeded, $"{result.Outcome} / {result.Refusal}");
        Assert.Equal(NoteAudience.HrOnly, result.Note!.Audience);

        // Taken from the request, not the payload.
        Assert.Equal("Owner Okafor", result.Note.AuthorName);
    }

    // The pill the screen renders and nothing filters on.
    [SkippableFact]
    public async Task AnHrOnlyNoteIsWithheldFromAManager()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Notes(provider).AddAsync(_adaId, Writing(), Viewer.Everything);
        await Notes(provider).AddAsync(
            _adaId, Writing("Agreed a later start on Mondays.", NoteAudience.ManagerAndHr), Viewer.Everything);

        Assert.Equal(2, (await Notes(provider).ForAsync(_adaId, includePrivate: true, Viewer.Everything)).Count);

        IReadOnlyList<EmployeeNoteDto> managerSees =
            await Notes(provider).ForAsync(_adaId, includePrivate: false, Viewer.Everything);

        Assert.Single(managerSees);
        Assert.Equal(NoteAudience.ManagerAndHr, managerSees[0].Audience);
    }

    // A note written without thinking about the setting is the one most likely
    // to need protecting.
    [SkippableFact]
    public async Task ANoteIsPrivateUnlessSomebodySaysOtherwise()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Notes(provider).AddAsync(
            _adaId, new EmployeeNoteRequest { Body = "Something frank." }, Viewer.Everything);

        Assert.Empty(await Notes(provider).ForAsync(_adaId, includePrivate: false, Viewer.Everything));
    }

    [SkippableFact]
    public async Task RefusesAnEmptyNote()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            NoteRefusal.BodyRequired,
            (await Notes(provider).AddAsync(_adaId, Writing("   "), Viewer.Everything)).Refusal);
    }

    [SkippableFact]
    public async Task RefusesAReminderWithNoDate()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            NoteRefusal.ReminderNeedsADate,
            (await Notes(provider).AddAsync(
                _adaId, Writing() with { Kind = NoteKind.Reminder }, Viewer.Everything)).Refusal);
    }

    // ── one-to-ones ─────────────────────────────────────────────────────────
    //
    // C9. A third kind on the same table rather than a table of its own, which is what
    // was asked for and is also right: a one-to-one note is a note about a person with a
    // date attached, and the pinning, the audience rule and the reading order all apply
    // to it unchanged.
    //
    // The date is what makes it a one-to-one rather than a note somebody wrote today. It
    // is required for the same reason a reminder's date is — without it the kind claims
    // something the row cannot support.

    [SkippableFact]
    public async Task AOneToOneIsRecordedWithTheDateItHappened()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        NoteResult saved = await Notes(provider).AddAsync(
            _adaId,
            OneToOne(new DateOnly(2026, 5, 12)),
            Viewer.Everything);

        Assert.True(saved.Succeeded, saved.Refusal.ToString());
        Assert.Equal(NoteKind.OneToOne, saved.Note!.Kind);
        Assert.Equal(new DateOnly(2026, 5, 12), saved.Note.MetOn);

        EmployeeNoteDto read = Assert.Single(
            await Notes(provider).ForAsync(_adaId, includePrivate: true, Viewer.Everything));

        Assert.Equal(new DateOnly(2026, 5, 12), read.MetOn);
    }

    [SkippableFact]
    public async Task RefusesAOneToOneWithNoMeetingDate()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            NoteRefusal.OneToOneNeedsADate,
            (await Notes(provider).AddAsync(
                _adaId,
                Writing() with { Kind = NoteKind.OneToOne },
                Viewer.Everything)).Refusal);
    }

    // Unlike a reminder, whose date must not be in the past. A one-to-one is written
    // after the meeting, so a past date is the ordinary case — and a manager writing up
    // last Tuesday's conversation is the whole feature.
    [SkippableFact]
    public async Task AOneToOneIsDatedWhenItHappenedEvenIfThatIsLastMonth()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        NoteResult saved = await Notes(provider).AddAsync(
            _adaId, OneToOne(Today.AddDays(-45)), Viewer.Everything);

        Assert.True(saved.Succeeded, saved.Refusal.ToString());
        Assert.Equal(Today.AddDays(-45), saved.Note!.MetOn);
    }

    // And ahead of it, because a one-to-one is scheduled before it is held and notes get
    // prepared. Nothing fires off this date, so a future one costs nothing.
    [SkippableFact]
    public async Task AOneToOneCanBeDatedForAMeetingStillToCome()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        NoteResult saved = await Notes(provider).AddAsync(
            _adaId, OneToOne(Today.AddDays(7)), Viewer.Everything);

        Assert.True(saved.Succeeded, saved.Refusal.ToString());
    }

    // The audience rule is the existing one, which is why no new value was needed. Worth
    // pinning both ways round: a one-to-one is between the manager and HR, so it is the
    // kind most likely to be written by a manager who then cannot read it back.
    [SkippableFact]
    public async Task AOneToOneMarkedForTheManagerIsReadableByThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Notes(provider).AddAsync(
            _adaId,
            OneToOne(Today) with { Audience = NoteAudience.ManagerAndHr },
            Viewer.Everything);

        Assert.Single(
            await Notes(provider).ForAsync(_adaId, includePrivate: false, Viewer.Everything));
    }

    [SkippableFact]
    public async Task AOneToOneKeptToHrIsNotReadableByAManager()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Notes(provider).AddAsync(_adaId, OneToOne(Today), Viewer.Everything);

        Assert.Empty(
            await Notes(provider).ForAsync(_adaId, includePrivate: false, Viewer.Everything));
    }

    // ── sharing one with the person it is about ─────────────────────────────
    //
    // A manager could write up a one-to-one and the person it was held with could never
    // read a word of it. "We agreed you would do X" that the other person cannot see is
    // not an agreement anybody made — so agreed actions had nowhere to live, and managers
    // were keeping them somewhere else entirely.
    //
    // Off by default and off for every existing note: the audience starts at HrOnly and
    // sharing is something somebody chooses, because a note written without thinking
    // about the setting is the one most likely to need protecting.

    [SkippableFact]
    public async Task ANoteSharedWithTheEmployeeIsReadableByThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Notes(provider).AddAsync(
            _adaId,
            OneToOne(Today) with
            {
                Body = "Agreed: Ada leads the migration, review in four weeks.",
                Audience = NoteAudience.EmployeeVisible,
            },
            Viewer.Everything);

        await ActAsAsync(provider, _adaId);

        EmployeeNoteDto note = Assert.Single(await Notes(provider).SharedWithMeAsync());

        Assert.Equal("Agreed: Ada leads the migration, review in four weeks.", note.Body);
        Assert.Equal(NoteAudience.EmployeeVisible, note.Audience);
        Assert.Equal(NoteKind.OneToOne, note.Kind);
    }

    // The middle setting is the one that matters. A note marked for managers and HR is
    // not a note for the employee, and a reading of "anything but HrOnly" would hand
    // somebody every frank thing their manager has written about them.
    [SkippableFact]
    public async Task ButOneKeptToHrOrTheManagerIsNot()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Notes(provider).AddAsync(_adaId, Writing(), Viewer.Everything);

        await Notes(provider).AddAsync(
            _adaId,
            Writing("Spoke to their manager about the lateness.", NoteAudience.ManagerAndHr),
            Viewer.Everything);

        await ActAsAsync(provider, _adaId);

        Assert.Empty(await Notes(provider).SharedWithMeAsync());
    }

    // Shared with one person is not shared with the next. The read resolves the employee
    // from the session, so there is no id anybody could put in a URL — this pins that the
    // resolution is doing the narrowing and not just the route shape.
    [SkippableFact]
    public async Task AndANoteSharedWithSomebodyElseIsNotTheirs()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Notes(provider).AddAsync(
            _adaId,
            Writing("Agreed actions from today.", NoteAudience.EmployeeVisible),
            Viewer.Everything);

        await ActAsAsync(provider, _boluId);

        Assert.Empty(await Notes(provider).SharedWithMeAsync());
    }

    // A manager who can write something the employee will read has to be able to see it
    // themselves. The alternative is worse than no sharing at all.
    [SkippableFact]
    public async Task ASharedNoteIsReadableByTheManagerToo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Notes(provider).AddAsync(
            _adaId,
            Writing("Agreed actions from today.", NoteAudience.EmployeeVisible),
            Viewer.Everything);

        EmployeeNoteDto note = Assert.Single(
            await Notes(provider).ForAsync(_adaId, includePrivate: false, Viewer.Everything));

        Assert.Equal(NoteAudience.EmployeeVisible, note.Audience);
    }

    // An account with no employee record behind it — one that has not joined a company.
    // Empty rather than an error: there is nothing about them to share.
    [SkippableFact]
    public async Task SomebodyWithNoEmployeeRecordGetsNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Notes(provider).AddAsync(
            _adaId,
            Writing("Agreed actions from today.", NoteAudience.EmployeeVisible),
            Viewer.Everything);

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            Guid.NewGuid().ToString();

        Assert.Empty(await Notes(provider).SharedWithMeAsync());
    }

    // A meeting date is not a reminder date. Without this the nightly sweep would treat
    // every one-to-one as due and tell somebody about a conversation they had already had.
    [SkippableFact]
    public async Task AOneToOneNeverComesDueAsAReminder()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        NoteResult saved = await Notes(provider).AddAsync(
            _adaId, OneToOne(Today.AddDays(-1)), Viewer.Everything);

        Assert.True(saved.Succeeded, saved.Refusal.ToString());
        Assert.False(saved.Note!.ReminderIsDue);
        Assert.Null(saved.Note.RemindAt);

        Assert.Empty(await Notes(provider).MyRemindersAsync());
    }

    [SkippableFact]
    public async Task TheMeetingDateSurvivesAnEdit()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Notes(provider).AddAsync(
            _adaId, OneToOne(new DateOnly(2026, 5, 12)), Viewer.Everything)).Note!.Id;

        NoteResult edited = await Notes(provider).UpdateAsync(
            _adaId,
            id,
            OneToOne(new DateOnly(2026, 5, 19)) with { Body = "Moved to the Tuesday." },
            Viewer.Everything);

        Assert.True(edited.Succeeded, edited.Refusal.ToString());
        Assert.Equal(new DateOnly(2026, 5, 19), edited.Note!.MetOn);
        Assert.Equal("Moved to the Tuesday.", edited.Note.Body);
    }

    private static EmployeeNoteRequest OneToOne(DateOnly metOn) =>
        Writing("Talked about the move to the platform team.") with
        {
            Kind = NoteKind.OneToOne,
            MetOn = metOn,
        };

    // The screen renders the pin icon without sorting by it, so a pinned note
    // sinks down the list as others are added.
    [SkippableFact]
    public async Task APinnedNoteComesFirstHoweverOldItIs()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid oldId = (await Notes(provider).AddAsync(_adaId, Writing("Older."), Viewer.Everything)).Note!.Id;

        _clock.Advance(TimeSpan.FromDays(30));

        await Notes(provider).AddAsync(_adaId, Writing("Newer."), Viewer.Everything);

        await Notes(provider).PinAsync(_adaId, oldId, pinned: true, Viewer.Everything);

        IReadOnlyList<EmployeeNoteDto> ordered =
            await Notes(provider).ForAsync(_adaId, includePrivate: true, Viewer.Everything);

        Assert.Equal(oldId, ordered[0].Id);
    }

    // Otherwise pushing a reminder out would leave it already raised and it
    // would never fire again.
    [SkippableFact]
    public async Task MovingAReminderReArmsIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Notes(provider).AddAsync(
            _adaId,
            Writing() with { Kind = NoteKind.Reminder, RemindAt = Today }, Viewer.Everything)).Note!.Id;

        await using (MoteeDbContext context = fixture.CreateContext(_tenantId))
        {
            await context.EmployeeNotes
                .Where(note => note.Id == id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(
                    note => note.RemindedAt, _clock.GetUtcNow()));
        }

        await Notes(provider).UpdateAsync(
            _adaId,
            id,
            Writing() with { Kind = NoteKind.Reminder, RemindAt = Today.AddDays(30) }, Viewer.Everything);

        await using MoteeDbContext check = fixture.CreateContext(_tenantId);

        Assert.Null((await check.EmployeeNotes.SingleAsync(note => note.Id == id)).RemindedAt);
    }

    [SkippableFact]
    public async Task MyRemindersAreTheOnesIHaveSetAndThatAreDue()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Notes(provider).AddAsync(
            _adaId, Writing() with { Kind = NoteKind.Reminder, RemindAt = Today }, Viewer.Everything);
        await Notes(provider).AddAsync(
            _boluId,
            Writing() with { Kind = NoteKind.Reminder, RemindAt = Today.AddDays(60) }, Viewer.Everything);

        IReadOnlyList<EmployeeNoteDto> mine = await Notes(provider).MyRemindersAsync();

        Assert.Single(mine);
        Assert.Equal(_adaId, mine[0].EmployeeId);
        Assert.True(mine[0].ReminderIsDue);
    }

    // These are the notes somebody writes before a difficult conversation.
    // Reproducing one into the audit trail would put it in a table this module
    // does not gate.
    [SkippableFact]
    public async Task TheAuditTrailDoesNotReproduceWhatANoteSaid()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Notes(provider).AddAsync(_adaId, Writing("Something nobody else should read."), Viewer.Everything);

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        // Projected as two columns and joined here. Changes is jsonb, so
        // coalescing it to an empty string in SQL asks Postgres to read "" as
        // json and it refuses.
        var entries = await context.AuditEntries
            .Where(entry => entry.EntityType == nameof(EmployeeNote))
            .Select(entry => new { entry.Description, entry.Changes })
            .ToListAsync();

        Assert.NotEmpty(entries);
        Assert.All(
            entries,
            entry => Assert.DoesNotContain(
                "nobody else should read",
                $"{entry.Description} {entry.Changes}",
                StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task RemovesANote()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Notes(provider).AddAsync(_adaId, Writing(), Viewer.Everything)).Note!.Id;

        Assert.Equal(NoteOutcome.Succeeded, await Notes(provider).RemoveAsync(_adaId, id, Viewer.Everything));
        Assert.Empty(await Notes(provider).ForAsync(_adaId, includePrivate: true, Viewer.Everything));
    }

    // ── shifts ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task RostersSomebodyOntoAShift()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ShiftResult result = await Shifts(provider).AssignAsync(Rostering());

        Assert.True(result.Succeeded, $"{result.Outcome} / {result.Refusal}");
        Assert.Equal("Day shift", result.Assignment!.ShiftName);
        Assert.Equal(ShiftState.Scheduled, result.Assignment.State);
    }

    // The defect: an empty square is an empty square.
    [SkippableFact]
    public async Task AnUnrosteredDayComesBackUnrostered()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        RosterResult roster = await Shifts(provider).RosterAsync(new RosterQuery
        {
            From = Today,
            To = Today.AddDays(4),
        });

        Assert.True(roster.Succeeded, $"{roster.Refusal}");

        RosterRow row = roster.Rows.Single(candidate => candidate.EmployeeId == _adaId);

        Assert.All(row.Days, day => Assert.False(day.IsRostered));
        Assert.All(row.Days, day => Assert.Null(day.State));
        Assert.Equal(5, row.UnrosteredDays);
    }

    [SkippableFact]
    public async Task ARosteredDayCarriesTheShiftsHours()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Shifts(provider).AssignAsync(Rostering());

        RosterRow row = (await Shifts(provider).RosterAsync(new RosterQuery
        {
            From = Today,
            To = Today,
            EmployeeId = _adaId,
        })).Rows.Single();

        RosterDay day = Assert.Single(row.Days);

        Assert.True(day.IsRostered);
        Assert.Equal(new TimeOnly(9, 0), day.StartTime);
        Assert.Equal(new TimeOnly(17, 0), day.EndTime);
        Assert.Equal(7m, day.PaidHours);
    }

    // The figure a manager checking cover actually needs.
    [SkippableFact]
    public async Task TheGapsAcrossTheGridAreCounted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Shifts(provider).AssignAsync(Rostering());

        RosterResult roster = await Shifts(provider).RosterAsync(new RosterQuery
        {
            From = Today,
            To = Today.AddDays(1),
        });

        // Three people, two days, one shift rostered.
        Assert.Equal(5, roster.UnrosteredDays);
    }

    [SkippableFact]
    public async Task TheRosterCanBeNarrowedToWhoHasGaps()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Shifts(provider).AssignAsync(Rostering());

        RosterResult roster = await Shifts(provider).RosterAsync(new RosterQuery
        {
            From = Today,
            To = Today,
            WithGaps = true,
        });

        Assert.DoesNotContain(roster.Rows, row => row.EmployeeId == _adaId);
    }

    // Rostering onto a pattern that does not run that day is a shift nobody can
    // work. 26 September 2026 is a Saturday.
    [SkippableFact]
    public async Task RefusesADayThePatternDoesNotRun()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            ShiftRefusal.NotAWorkingDay,
            (await Shifts(provider).AssignAsync(
                Rostering() with { Date = new DateOnly(2026, 9, 26) })).Refusal);
    }

    [SkippableFact]
    public async Task RefusesToRosterIntoThePast()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            ShiftRefusal.DateInThePast,
            (await Shifts(provider).AssignAsync(
                Rostering() with { Date = Today.AddDays(-7) })).Refusal);
    }

    // What dragging a different shift onto a filled cell means.
    [SkippableFact]
    public async Task RosteringADayTwiceChangesThePattern()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Shifts(provider).AssignAsync(Rostering());

        Guid lateId = await ScheduleAsync(provider, "Late shift", new TimeOnly(12, 0));

        ShiftResult again = await Shifts(provider).AssignAsync(
            Rostering() with { WorkScheduleId = lateId });

        Assert.True(again.Succeeded, $"{again.Outcome} / {again.Refusal}");
        Assert.Equal("Late shift", again.Assignment!.ShiftName);

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        Assert.Equal(1, await context.ShiftAssignments.CountAsync());
    }

    // Cancelled says somebody was meant to be there and is not; cleared says
    // nobody was ever put down for it.
    [SkippableFact]
    public async Task ACancelledShiftIsStillOnTheRota()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Shifts(provider).AssignAsync(Rostering())).Assignment!.Id;

        ShiftResult cancelled = await Shifts(provider).CancelAsync(id);

        Assert.True(cancelled.Succeeded, $"{cancelled.Outcome} / {cancelled.Refusal}");
        Assert.Equal(ShiftState.Cancelled, cancelled.Assignment!.State);

        RosterRow row = (await Shifts(provider).RosterAsync(new RosterQuery
        {
            From = Today,
            To = Today,
            EmployeeId = _adaId,
        })).Rows.Single();

        Assert.True(row.Days[0].IsRostered);
        Assert.Equal(0, row.UnrosteredDays);
        Assert.Equal(0m, row.RosteredHours);
    }

    [SkippableFact]
    public async Task ClearingAShiftLeavesTheDayUnrostered()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Shifts(provider).AssignAsync(Rostering())).Assignment!.Id;

        Assert.Equal(ShiftOutcome.Succeeded, await Shifts(provider).ClearAsync(id));

        RosterRow row = (await Shifts(provider).RosterAsync(new RosterQuery
        {
            From = Today,
            To = Today,
            EmployeeId = _adaId,
        })).Rows.Single();

        Assert.False(row.Days[0].IsRostered);
    }

    // Putting somebody back on a shift that was called off is the ordinary way
    // a cancellation is reversed.
    [SkippableFact]
    public async Task RosteringACancelledDayAgainUncancelsIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Shifts(provider).AssignAsync(Rostering())).Assignment!.Id;

        await Shifts(provider).CancelAsync(id);

        ShiftResult again = await Shifts(provider).AssignAsync(Rostering());

        Assert.Equal(ShiftState.Scheduled, again.Assignment!.State);
        Assert.Null(again.Assignment.CancelledOn);
    }

    // Whether somebody worked is the attendance module's fact, and the one
    // thing separating a shift that was worked from one that was missed.
    [SkippableFact]
    public async Task APastShiftNobodyWorkedReadsAsMissed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Shifts(provider).AssignAsync(Rostering());

        _clock.Advance(TimeSpan.FromDays(2));

        RosterRow row = (await Shifts(provider).RosterAsync(new RosterQuery
        {
            From = Today,
            To = Today,
            EmployeeId = _adaId,
        })).Rows.Single();

        Assert.Equal(ShiftState.Missed, row.Days[0].State);
    }

    [SkippableFact]
    public async Task APastShiftSomebodyClockedIntoReadsAsWorked()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Shifts(provider).AssignAsync(Rostering());
        await ClockedInAsync(_adaId, Today);

        _clock.Advance(TimeSpan.FromDays(2));

        RosterRow row = (await Shifts(provider).RosterAsync(new RosterQuery
        {
            From = Today,
            To = Today,
            EmployeeId = _adaId,
        })).Rows.Single();

        Assert.Equal(ShiftState.Worked, row.Days[0].State);
    }

    // One call must not try to render a year of grid for every employee.
    [SkippableFact]
    public async Task RefusesARangeBeyondAQuarter()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        RosterResult roster = await Shifts(provider).RosterAsync(new RosterQuery
        {
            From = Today,
            To = Today.AddDays(Shifts_MaximumDays),
        });

        Assert.Equal(ShiftRefusal.RangeTooWide, roster.Refusal);
    }

    // ── tenancy ────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task OneCompanysNotesAreNotAnothers()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Notes(provider).AddAsync(_adaId, Writing(), Viewer.Everything);

        RegisterTenantResult other = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Other",
            LastName = "Owner",
            Email = "owner@other.com",
            CompanyName = "Other Limited",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = other.TenantId;

        Assert.Empty(await Notes(provider).ForAsync(_adaId, includePrivate: true, Viewer.Everything));
    }

    // ── arrange ────────────────────────────────────────────────────────────

    private const int Shifts_MaximumDays = Domain.Attendance.Shifts.MaximumRosterDays;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Okafor",
            Email = "owner@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            registration.UserId.ToString();

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _adaId = await HireAsync(provider, "Ada");
        _boluId = await HireAsync(provider, "Bolu");
        await HireAsync(provider, "Chidi");

        _scheduleId = await ScheduleAsync(provider, "Day shift", new TimeOnly(9, 0));

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IEmployeeNoteService Notes(ServiceProvider provider) =>
        Resolve<IEmployeeNoteService>(provider);

    private static IShiftService Shifts(ServiceProvider provider) =>
        Resolve<IShiftService>(provider);

    // Gives an employee a login and makes the rest of the test run as them.
    // The shared-notes read takes no employee id - it resolves the caller from
    // the session - so without a membership carrying EmployeeId there is nobody
    // asking, which is its own test below.
    private async Task ActAsAsync(ServiceProvider provider, Guid employeeId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid userId = Guid.NewGuid();
        string handle = employeeId.ToString("N")[..8];

        seed.Users.Add(new Infrastructure.Identity.ApplicationUser
        {
            Id = userId,
            FirstName = "Login",
            LastName = "Okafor",
            Email = $"{handle}@acme.com",
            NormalizedEmail = $"{handle.ToUpperInvariant()}@ACME.COM",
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

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();
    }

    private static EmployeeNoteRequest Writing(
        string body = "Third late start this month — worth asking if something is going on.",
        NoteAudience audience = NoteAudience.HrOnly) => new()
        {
            Body = body,
            Audience = audience,
        };

    private ShiftAssignmentRequest Rostering() => new()
    {
        EmployeeId = _adaId,
        WorkScheduleId = _scheduleId,
        Date = Today,
    };

    private static async Task<Guid> ScheduleAsync(
        ServiceProvider provider,
        string name,
        TimeOnly start)
    {
        // The request takes day names as strings, not the domain's DayOfWeek
        // dictionary — so this builds Monday to Friday in the shape the service
        // actually accepts rather than the one the domain uses internally.
        Dictionary<string, WorkingHoursDto> days = new(StringComparer.Ordinal);

        foreach (DayOfWeek day in (DayOfWeek[])
        [
            DayOfWeek.Monday,
            DayOfWeek.Tuesday,
            DayOfWeek.Wednesday,
            DayOfWeek.Thursday,
            DayOfWeek.Friday,
        ])
        {
            days[day.ToString()] = new WorkingHoursDto
            {
                Start = start,
                End = start.AddHours(8),
            };
        }

        WorkScheduleResult result = await Resolve<IWorkScheduleService>(provider).CreateAsync(
            new WorkScheduleRequest
            {
                Name = name,
                Days = days,
                BreakMinutes = 60,
            });

        Assert.True(result.Succeeded, $"{result.Outcome}");

        return result.Schedule!.Id;
    }

    private async Task ClockedInAsync(Guid employeeId, DateOnly date)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.AttendanceRecords.Add(new AttendanceRecord
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Date = date,
            ClockInAt = new DateTimeOffset(
                date.Year, date.Month, date.Day, 9, 0, 0, TimeSpan.Zero),
        });

        await seed.SaveChangesAsync();
    }

    private async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        Guid? managerId = null) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = first,
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = _departmentId,
            ManagerId = managerId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2024, 1, 10),
        })).Employee!.Id;

    // ── whose notes a caller may read and write ─────────────────────────────
    //
    // employee.notes is seeded to HR Admin and SuperAdmin, and both of those hold
    // Everything — so nothing here is reachable with the levels a new tenant gets. It is
    // reachable the moment a company builds its own level, because AccessLevelPermissions
    // carries **one Scope for the whole level**: a "Regional HR" level scoped to a branch
    // applies that scope to every module in it, including this one.
    //
    // Which this register ignored. The controller already decides *what* — private notes
    // need their own grant, through CanReadPrivateAsync — and nothing decided *whose*, so
    // a branch-scoped HR level could read and write notes on anybody in the company.
    //
    // Every method here takes the employee first, so the narrowing is one reach check
    // rather than a row filter: either the employee is in reach or the call is not theirs
    // to make.

    private static Viewer Managing(Guid employeeId) =>
        Viewer.Of(new DataScope { Kind = DataScopeKind.DirectReports }, employeeId);

    [SkippableFact]
    public async Task NotesOnSomebodyOutOfReachAreNotReadable()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid managerId = await HireAsync(provider, "Mide");
        Guid theirsId = await HireAsync(provider, "Tunde", managerId);

        await Notes(provider).AddAsync(theirsId, Writing(), Viewer.Everything);
        await Notes(provider).AddAsync(_boluId, Writing(), Viewer.Everything);

        Viewer manager = Managing(managerId);

        Assert.Single(await Notes(provider).ForAsync(theirsId, true, manager));

        // Empty rather than refused, for the same reason the sickness reads answer not
        // found: a refusal would confirm there are notes on this person.
        Assert.Empty(await Notes(provider).ForAsync(_boluId, true, manager));
    }

    // Writing matters more than reading. A note is a permanent record on somebody's file
    // that they cannot see, so putting one there is not something a scope should allow by
    // omission.
    [SkippableFact]
    public async Task ANoteCannotBeWrittenOnSomebodyOutOfReach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid managerId = await HireAsync(provider, "Mide");
        Guid theirsId = await HireAsync(provider, "Tunde", managerId);

        Viewer manager = Managing(managerId);

        Assert.Equal(
            NoteOutcome.NotFound,
            (await Notes(provider).AddAsync(_boluId, Writing(), manager)).Outcome);

        // And nothing was filed.
        Assert.Empty(await Notes(provider).ForAsync(_boluId, true, Viewer.Everything));

        // Their own report is unaffected, so this narrows rather than breaking writes.
        Assert.True(
            (await Notes(provider).AddAsync(theirsId, Writing(), manager)).Succeeded);
    }

    // Editing, pinning and deleting all take the employee as well, so each is the same
    // check. Asserted together because one guard covers them and a gap in any of them
    // would be the same gap.
    [SkippableFact]
    public async Task EditingPinningAndRemovingAreAllOutOfReachToo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid managerId = await HireAsync(provider, "Mide");

        Guid noteId = (await Notes(provider)
            .AddAsync(_boluId, Writing(), Viewer.Everything)).Note!.Id;

        Viewer manager = Managing(managerId);

        Assert.Equal(
            NoteOutcome.NotFound,
            (await Notes(provider).UpdateAsync(_boluId, noteId, Writing(), manager)).Outcome);

        Assert.Equal(
            NoteOutcome.NotFound,
            (await Notes(provider).PinAsync(_boluId, noteId, true, manager)).Outcome);

        Assert.Equal(
            NoteOutcome.NotFound,
            await Notes(provider).RemoveAsync(_boluId, noteId, manager));

        // Still there, and still unpinned.
        EmployeeNoteDto survived = Assert.Single(
            await Notes(provider).ForAsync(_boluId, true, Viewer.Everything));

        Assert.False(survived.Pinned);
    }
}
