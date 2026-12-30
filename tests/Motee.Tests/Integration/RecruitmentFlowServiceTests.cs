using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Application.Recruitment;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// A role's stage gates, end to end, and one applicant's progress through them.
//
// Three things are pinned here that the domain tests cannot reach.
//
// The flow holds no enabled flag: which stages a role runs is the vacancy's own list, and
// saving a flow writes that list rather than a second copy of it. A stage missing from a
// stored flow still comes back, configured or not, because a role saved before a stage
// existed has to gain that stage rather than quietly lose it.
//
// A score is never taken from the request. The service grades the submission against the
// gate it holds, which is the difference between a mark and a number somebody typed — and
// answers to a quiz that was never sent are refused for the same reason.
//
// And a gate is not a blocker. /move still refuses only on the evidence gates, so a
// recruiter who disagrees with a failed gate can move the applicant anyway. That is the
// client's own behaviour, and a backend that quietly enforced more would be a backend the
// board disagrees with.
[Collection(PostgresCollection.Name)]
public class RecruitmentFlowServiceTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 16);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _departmentId;
    private Guid _managerId;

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
        _ownerUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _ownerUserId.ToString();

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _managerId = (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = "Cara",
            LastName = "Okafor",
            Email = "cara@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineering Manager",
            DepartmentId = _departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
        })).Employee!.Id;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IRecruitmentFlowService Flows(ServiceProvider provider) =>
        Resolve<IRecruitmentFlowService>(provider);

    private static ApplicationFormField Question(
        string id,
        FormFieldType type = FormFieldType.ShortText) =>
        new() { Id = id, Label = id, Type = type };

    // Published, because an unpublished vacancy takes no applications at all and almost
    // every test here needs an applicant to run a gate against.
    private async Task<Guid> RoleAsync(
        ServiceProvider provider,
        IReadOnlyList<ApplicationFormField>? form = null,
        IReadOnlyList<CandidateStage>? stages = null)
    {
        IVacancyService vacancies = Resolve<IVacancyService>(provider);

        VacancyResult created = await vacancies.CreateAsync(new VacancyRequest
        {
            PositionTitle = "Senior Engineer",
            DepartmentId = _departmentId,
            HiringManagerId = _managerId,
            EmploymentType = EmploymentType.FullTime,
            Location = "Lagos",
            Openings = 1,
            JobDescription = "Build and run the platform.",
            RequiredSkills = ["C#"],
            ApplicationForm = form,
            Stages = stages,
        });

        Assert.True(created.Succeeded, $"{created.Outcome} / {created.PostingRefusal}");

        VacancyResult published = await vacancies.PublishAsync(created.Vacancy!.Id);

        Assert.True(published.Succeeded, published.Outcome.ToString());

        return published.Vacancy!.Id;
    }

    private static async Task<Guid> ApplyAsync(ServiceProvider provider, Guid vacancyId)
    {
        CandidateResult applied = await Resolve<ICandidateService>(provider)
            .CreateAsync(new CandidateRequest
            {
                VacancyId = vacancyId,
                FirstName = "Chidi",
                LastName = "Eze",
                Email = "chidi@example.com",
                Phone = "08098765432",
                Source = "linkedin",
                Skills = ["C#"],
            });

        Assert.True(applied.Succeeded, applied.Outcome.ToString());

        return applied.Candidate!.Id;
    }

    // Answers only arrive through the public application path, so they go on the row
    // directly. What is under test is how a gate reads an answer sheet, not how one gets
    // filled in.
    private async Task AnswerAsync(Guid candidateId, string fieldId, string value)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Candidate row = await seed.Candidates.FirstAsync(
            candidate => candidate.Id == candidateId);

        row.Answers = [.. row.Answers, new ApplicationAnswer
        {
            FieldId = fieldId,
            Label = fieldId,
            Value = value,
        }];

        await seed.SaveChangesAsync();
    }

    private static FlowStageRequest Stage(
        CandidateStage type,
        StageGate? gate = null,
        bool enabled = true,
        bool autoSchedule = false,
        bool autoConfirm = false) =>
        new()
        {
            Type = type,
            Enabled = enabled,
            Gate = gate,
            AutoSchedule = autoSchedule,
            AutoConfirm = autoConfirm,
        };

    private static RecruitmentFlowRequest FlowOf(params FlowStageRequest[] stages) =>
        new() { Stages = stages };

    private static QuizGate Quiz(
        int threshold = 1,
        GateFailAction onFail = GateFailAction.Stay) =>
        new()
        {
            PassThreshold = threshold,
            OnFail = onFail,
            Questions =
            [
                new QuizQuestion
                {
                    Id = "q1",
                    Field = Question("q1", FormFieldType.YesNo),
                    CorrectAnswers = ["Yes"],
                    Points = 1,
                },
                new QuizQuestion
                {
                    Id = "q2",
                    Field = Question("q2", FormFieldType.YesNo),
                    CorrectAnswers = ["No"],
                    Points = 2,
                },
            ],
        };

    // ── reading the flow ────────────────────────────────────────────────────

    // Not an empty answer, and not null. A role that has never opened the builder gets
    // the all-manual default so the screen has something to render, and the form comes
    // back with it so the builder knows which questions a condition may name.
    [SkippableFact]
    public async Task AnUnconfiguredRoleStillHasAFlow()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider, [Question("degree")]);

        RecruitmentFlowDto flow = (await Flows(provider).FlowAsync(vacancyId))!;

        Assert.Equal(vacancyId, flow.VacancyId);
        Assert.Equal(5, flow.Stages.Count);
        Assert.All(flow.Stages, stage => Assert.Null(stage.Gate));
        Assert.All(flow.Stages, stage => Assert.True(stage.Enabled));
        Assert.Equal("degree", Assert.Single(flow.ApplicationForm).Id);

        Assert.Equal<CandidateStage>(
            [.. RecruitmentPipeline.Order],
            [.. flow.Stages.Select(stage => stage.Type)]);
    }

    [SkippableFact]
    public async Task AFlowForARoleThatDoesNotExistIsNull()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Null(await Flows(provider).FlowAsync(Guid.NewGuid()));
    }

    // ── saving the flow ─────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AGateIsStoredAndReadBack()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider, [Question("degree")]);

        RecruitmentFlowResult saved = await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(
                Stage(CandidateStage.Applicants),
                Stage(
                    CandidateStage.Interview,
                    new StageGate
                    {
                        Manual = false,
                        Criteria = new CriteriaGate
                        {
                            Conditions =
                            [
                                new FilterCondition { FieldId = "degree", Value = "First" },
                            ],
                            OnFail = GateFailAction.Reject,
                        },
                    },
                    autoSchedule: true),
                Stage(CandidateStage.Interviewed),
                Stage(CandidateStage.Offer),
                Stage(CandidateStage.Hired, autoConfirm: true)));

        Assert.True(saved.Succeeded, saved.Refusal.ToString());

        // Read back through a fresh scope, so this is the stored document rather than the
        // object the save happened to be holding.
        RecruitmentFlowDto flow = (await Flows(provider).FlowAsync(vacancyId))!;

        FlowStageDto interview = flow.Stages.Single(
            stage => stage.Type == CandidateStage.Interview);

        Assert.False(interview.Gate!.Manual);
        Assert.True(interview.AutoSchedule);
        Assert.Equal(GateFailAction.Reject, interview.Gate.Criteria!.OnFail);
        Assert.Equal("degree", Assert.Single(interview.Gate.Criteria.Conditions).FieldId);

        Assert.True(flow.Stages.Single(stage => stage.Type == CandidateStage.Hired).AutoConfirm);
    }

    // The stage enum is stored by name, not by ordinal. Worth asserting on the column
    // rather than through the model: a round trip would pass either way, and the fault
    // this guards against only appears the day somebody inserts a stage into the enum.
    [SkippableFact]
    public async Task StagesAreStoredByNameNotByOrdinal()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider);

        await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(Stage(CandidateStage.Interview, new StageGate { Manual = false })));

        await using MoteeDbContext check = fixture.CreateContext(_tenantId);

        string stored = await check.Database
            .SqlQuery<string>($"SELECT flow::text AS \"Value\" FROM vacancies WHERE id = {vacancyId}")
            .SingleAsync();

        Assert.Contains("Interview", stored, StringComparison.Ordinal);
    }

    // Enablement is the vacancy's list, not a second copy inside the flow. The whole
    // reason FlowStage carries no enabled flag.
    [SkippableFact]
    public async Task SavingTheFlowSetsWhichStagesTheRoleRuns()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider);

        await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(
                Stage(CandidateStage.Applicants),
                Stage(CandidateStage.Interview, enabled: false),
                Stage(CandidateStage.Interviewed, enabled: false),
                Stage(CandidateStage.Offer),
                Stage(CandidateStage.Hired)));

        VacancyDto vacancy = (await Resolve<IVacancyService>(provider).GetAsync(vacancyId))!;

        Assert.Equal<CandidateStage>(
            [CandidateStage.Applicants, CandidateStage.Offer, CandidateStage.Hired],
            [.. vacancy.Stages]);

        RecruitmentFlowDto flow = (await Flows(provider).FlowAsync(vacancyId))!;

        Assert.False(flow.Stages.Single(s => s.Type == CandidateStage.Interview).Enabled);
        Assert.True(flow.Stages.Single(s => s.Type == CandidateStage.Offer).Enabled);
    }

    // A pipeline with no way in or no end is not a pipeline, so these two go back on
    // whatever the request says.
    [SkippableFact]
    public async Task TheEntryAndTheEndCannotBeSwitchedOff()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider);

        RecruitmentFlowResult saved = await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(
                Stage(CandidateStage.Applicants, enabled: false),
                Stage(CandidateStage.Hired, enabled: false)));

        Assert.True(saved.Succeeded, saved.Refusal.ToString());

        RecruitmentFlowDto flow = saved.Flow!;

        Assert.True(flow.Stages.Single(s => s.Type == CandidateStage.Applicants).Enabled);
        Assert.True(flow.Stages.Single(s => s.Type == CandidateStage.Hired).Enabled);
    }

    // Checked against the form as it stands, which is why the builder sends both from one
    // screen. A condition naming a question deleted five minutes ago has to be refused
    // now rather than fail silently every morning from here on.
    [SkippableFact]
    public async Task AConditionOverAQuestionTheFormDoesNotAskIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider, [Question("years")]);

        RecruitmentFlowResult saved = await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(Stage(
                CandidateStage.Interview,
                new StageGate
                {
                    Criteria = new CriteriaGate
                    {
                        Conditions = [new FilterCondition { FieldId = "degree", Value = "First" }],
                    },
                })));

        Assert.False(saved.Succeeded);
        Assert.Equal(RecruitmentFlowRefusal.UnknownField, saved.Refusal);
        Assert.Equal(CandidateStage.Interview, saved.Offending);
    }

    [SkippableFact]
    public async Task AFlowForARoleThatDoesNotExistIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RecruitmentFlowResult saved = await Flows(provider)
            .SaveFlowAsync(Guid.NewGuid(), FlowOf(Stage(CandidateStage.Interview)));

        Assert.False(saved.Succeeded);
        Assert.Equal(RecruitmentFlowRefusal.VacancyNotFound, saved.Refusal);
    }

    // Nothing is written when the flow is refused. A save that applied the stage list and
    // then refused the gate would leave the role running a different pipeline from the one
    // on the screen.
    [SkippableFact]
    public async Task NothingIsWrittenWhenTheFlowIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider);

        await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(
                Stage(CandidateStage.Applicants),
                Stage(CandidateStage.Interview, enabled: false),
                Stage(CandidateStage.Hired),
                Stage(CandidateStage.Hired)));

        VacancyDto vacancy = (await Resolve<IVacancyService>(provider).GetAsync(vacancyId))!;

        Assert.Equal(5, vacancy.Stages.Count);

        Assert.DoesNotContain(
            (await Flows(provider).FlowAsync(vacancyId))!.Stages,
            stage => stage.Gate is not null);
    }

    // ── quizzes ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task SendingAQuizRecordsThatItWentOut()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider);
        Guid candidateId = await ApplyAsync(provider, vacancyId);

        await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(Stage(CandidateStage.Interview, new StageGate { Quiz = Quiz() })));

        GateProgressResult sent = await Flows(provider)
            .SendQuizAsync(candidateId, CandidateStage.Interview);

        Assert.True(sent.Succeeded, sent.Refusal.ToString());
        Assert.Equal(_clock.GetUtcNow(), sent.Progress!.QuizSentAt);
        Assert.Null(sent.Progress.QuizScore);
        Assert.Null(sent.Progress.Passed);
        Assert.Equal(3, sent.Progress.QuizTotal);
        Assert.False(sent.CallsForRejection);
    }

    // The only way to sit a quiz is to be sent one. A score with no send behind it is a
    // number somebody typed, not a result.
    [SkippableFact]
    public async Task AnswersToAQuizNobodySentAreRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider);
        Guid candidateId = await ApplyAsync(provider, vacancyId);

        await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(Stage(CandidateStage.Interview, new StageGate { Quiz = Quiz() })));

        GateProgressResult marked = await Flows(provider).RecordQuizAsync(
            candidateId,
            CandidateStage.Interview,
            new QuizSubmissionRequest
            {
                Answers = [new SubmittedAnswer { FieldId = "q1", Values = ["Yes"] }],
            });

        Assert.False(marked.Succeeded);
        Assert.Equal(RecruitmentFlowRefusal.QuizNotSent, marked.Refusal);
    }

    // The score is computed from the gate, never read off the request. There is no field
    // on the request to supply one, and this is the test that would fail if somebody added
    // one.
    [SkippableFact]
    public async Task AQuizIsGradedAgainstTheGateTheRoleHolds()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider);
        Guid candidateId = await ApplyAsync(provider, vacancyId);

        await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(Stage(CandidateStage.Interview, new StageGate { Quiz = Quiz(threshold: 3) })));

        await Flows(provider).SendQuizAsync(candidateId, CandidateStage.Interview);

        GateProgressResult marked = await Flows(provider).RecordQuizAsync(
            candidateId,
            CandidateStage.Interview,
            new QuizSubmissionRequest
            {
                Answers =
                [
                    new SubmittedAnswer { FieldId = "q1", Values = ["Yes"] },
                    new SubmittedAnswer { FieldId = "q2", Values = ["Yes"] },
                ],
            });

        Assert.True(marked.Succeeded, marked.Refusal.ToString());

        // q1 right for one point, q2 wrong for two. One out of three, below the three
        // this gate asks for.
        Assert.Equal(1, marked.Progress!.QuizScore);
        Assert.Equal(3, marked.Progress.QuizTotal);
        Assert.False(marked.Progress.Passed);
        Assert.Equal(GateFailAction.Stay, marked.Progress.OnFail);
        Assert.False(marked.CallsForRejection);
    }

    // The role's own answer to a failure. Reported rather than acted on: rejecting
    // carries a reason and a timestamp, and there is one place that writes those.
    [SkippableFact]
    public async Task AFailedQuizOnARejectingGateCallsForRejection()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider);
        Guid candidateId = await ApplyAsync(provider, vacancyId);

        await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(Stage(
                CandidateStage.Interview,
                new StageGate { Quiz = Quiz(threshold: 3, onFail: GateFailAction.Reject) })));

        await Flows(provider).SendQuizAsync(candidateId, CandidateStage.Interview);

        GateProgressResult marked = await Flows(provider).RecordQuizAsync(
            candidateId,
            CandidateStage.Interview,
            new QuizSubmissionRequest { Answers = [] });

        Assert.True(marked.Succeeded, marked.Refusal.ToString());
        Assert.Equal(0, marked.Progress!.QuizScore);
        Assert.True(marked.CallsForRejection);
        Assert.Equal(GateFailAction.Reject, marked.Progress.OnFail);

        // Reported, not done. The applicant is still in the running until somebody
        // rejects them through the endpoint that records why.
        CandidateDto candidate = (await Resolve<ICandidateService>(provider)
            .GetAsync(candidateId))!;

        Assert.Equal(CandidateStatus.Active, candidate.Status);
    }

    [SkippableFact]
    public async Task APassingScoreIsRecordedAsPassed()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider);
        Guid candidateId = await ApplyAsync(provider, vacancyId);

        await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(Stage(CandidateStage.Interview, new StageGate { Quiz = Quiz(threshold: 3) })));

        await Flows(provider).SendQuizAsync(candidateId, CandidateStage.Interview);

        GateProgressResult marked = await Flows(provider).RecordQuizAsync(
            candidateId,
            CandidateStage.Interview,
            new QuizSubmissionRequest
            {
                Answers =
                [
                    new SubmittedAnswer { FieldId = "q1", Values = ["Yes"] },
                    new SubmittedAnswer { FieldId = "q2", Values = ["No"] },
                ],
            });

        Assert.True(marked.Succeeded, marked.Refusal.ToString());
        Assert.Equal(3, marked.Progress!.QuizScore);
        Assert.True(marked.Progress.Passed);
        Assert.Null(marked.Progress.OnFail);
        Assert.False(marked.CallsForRejection);
    }

    // A second sitting, not a second opinion on the first. Leaving the old score behind
    // would have the panel showing a result for a sitting that has not happened.
    [SkippableFact]
    public async Task SendingAQuizAgainClearsTheOldScore()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider);
        Guid candidateId = await ApplyAsync(provider, vacancyId);

        await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(Stage(CandidateStage.Interview, new StageGate { Quiz = Quiz() })));

        await Flows(provider).SendQuizAsync(candidateId, CandidateStage.Interview);

        await Flows(provider).RecordQuizAsync(
            candidateId,
            CandidateStage.Interview,
            new QuizSubmissionRequest
            {
                Answers = [new SubmittedAnswer { FieldId = "q1", Values = ["Yes"] }],
            });

        _clock.Advance(TimeSpan.FromDays(1));

        GateProgressResult resent = await Flows(provider)
            .SendQuizAsync(candidateId, CandidateStage.Interview);

        Assert.True(resent.Succeeded, resent.Refusal.ToString());
        Assert.Equal(_clock.GetUtcNow(), resent.Progress!.QuizSentAt);
        Assert.Null(resent.Progress.QuizScore);
        Assert.Null(resent.Progress.Passed);
    }

    [SkippableFact]
    public async Task AQuizOnAStageThatHasNoneIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider);
        Guid candidateId = await ApplyAsync(provider, vacancyId);

        GateProgressResult sent = await Flows(provider)
            .SendQuizAsync(candidateId, CandidateStage.Interview);

        Assert.False(sent.Succeeded);
        Assert.Equal(RecruitmentFlowRefusal.NoQuizOnThatStage, sent.Refusal);
    }

    // Not a 404. The stage exists and the role does not run it, which is a different
    // thing from an applicant who is not there — and recording a verdict for a stage the
    // board does not draw leaves a result nobody can see or clear.
    [SkippableFact]
    public async Task AGateOnAStageTheRoleDoesNotRunIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(
            provider,
            stages: [CandidateStage.Applicants, CandidateStage.Offer, CandidateStage.Hired]);

        Guid candidateId = await ApplyAsync(provider, vacancyId);

        GateProgressResult sent = await Flows(provider)
            .SendQuizAsync(candidateId, CandidateStage.Interview);

        Assert.False(sent.Succeeded);
        Assert.Equal(RecruitmentFlowRefusal.StageNotEnabled, sent.Refusal);
    }

    [SkippableFact]
    public async Task AGateForAnApplicantWhoIsNotThereIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        GateProgressResult sent = await Flows(provider)
            .SendQuizAsync(Guid.NewGuid(), CandidateStage.Interview);

        Assert.False(sent.Succeeded);
        Assert.Equal(RecruitmentFlowRefusal.CandidateNotFound, sent.Refusal);
    }

    // ── criteria ────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task CriteriaAreCheckedAgainstTheAnswersOnFile()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider, [Question("degree")]);
        Guid candidateId = await ApplyAsync(provider, vacancyId);

        await AnswerAsync(candidateId, "degree", "First");

        await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(Stage(
                CandidateStage.Interview,
                new StageGate
                {
                    Criteria = new CriteriaGate
                    {
                        Conditions = [new FilterCondition { FieldId = "degree", Value = "First" }],
                    },
                })));

        GateProgressResult checkedGate = await Flows(provider)
            .CheckCriteriaAsync(candidateId, CandidateStage.Interview);

        Assert.True(checkedGate.Succeeded, checkedGate.Refusal.ToString());
        Assert.True(checkedGate.Progress!.Passed);
        Assert.Null(checkedGate.Progress.QuizTotal);
        Assert.False(checkedGate.CallsForRejection);
    }

    // The asymmetry worth having end to end as well as in the domain: a gate written to
    // exclude must not pass somebody who answered nothing.
    [SkippableFact]
    public async Task AnApplicantWhoAnsweredNothingFailsTheGate()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider, [Question("degree")]);
        Guid candidateId = await ApplyAsync(provider, vacancyId);

        await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(Stage(
                CandidateStage.Interview,
                new StageGate
                {
                    Criteria = new CriteriaGate
                    {
                        Conditions =
                        [
                            new FilterCondition
                            {
                                FieldId = "degree",
                                Operator = FilterOperator.Neq,
                                Value = "Third",
                            },
                        ],
                        OnFail = GateFailAction.Reject,
                    },
                })));

        GateProgressResult checkedGate = await Flows(provider)
            .CheckCriteriaAsync(candidateId, CandidateStage.Interview);

        Assert.True(checkedGate.Succeeded, checkedGate.Refusal.ToString());
        Assert.False(checkedGate.Progress!.Passed);
        Assert.True(checkedGate.CallsForRejection);
    }

    [SkippableFact]
    public async Task CheckingAStageWithNoCriteriaIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider);
        Guid candidateId = await ApplyAsync(provider, vacancyId);

        await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(Stage(CandidateStage.Interview, new StageGate { Quiz = Quiz() })));

        GateProgressResult checkedGate = await Flows(provider)
            .CheckCriteriaAsync(candidateId, CandidateStage.Interview);

        Assert.False(checkedGate.Succeeded);
        Assert.Equal(RecruitmentFlowRefusal.NoCriteriaOnThatStage, checkedGate.Refusal);
    }

    // A quiz result and a criteria verdict at the same stage share one record, so
    // checking the criteria must not throw the score away.
    [SkippableFact]
    public async Task CheckingCriteriaKeepsAScoreAlreadyRecorded()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider, [Question("degree")]);
        Guid candidateId = await ApplyAsync(provider, vacancyId);

        await AnswerAsync(candidateId, "degree", "First");

        await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(Stage(
                CandidateStage.Interview,
                new StageGate
                {
                    Quiz = Quiz(threshold: 1),
                    Criteria = new CriteriaGate
                    {
                        Conditions = [new FilterCondition { FieldId = "degree", Value = "First" }],
                    },
                })));

        await Flows(provider).SendQuizAsync(candidateId, CandidateStage.Interview);

        await Flows(provider).RecordQuizAsync(
            candidateId,
            CandidateStage.Interview,
            new QuizSubmissionRequest
            {
                Answers = [new SubmittedAnswer { FieldId = "q1", Values = ["Yes"] }],
            });

        GateProgressResult checkedGate = await Flows(provider)
            .CheckCriteriaAsync(candidateId, CandidateStage.Interview);

        Assert.True(checkedGate.Succeeded, checkedGate.Refusal.ToString());
        Assert.Equal(1, checkedGate.Progress!.QuizScore);
        Assert.NotNull(checkedGate.Progress.QuizSentAt);
        Assert.True(checkedGate.Progress.Passed);
    }

    // ── what a gate does not do ─────────────────────────────────────────────

    // The whole reason gates are not blockers. The board's own canMoveTo checks the
    // evidence gates and never looks at the flow; a backend that refused here would be a
    // backend the client disagrees with, and a recruiter who has read the application and
    // disagrees with a gate would have no way to act on it.
    [SkippableFact]
    public async Task AFailedGateDoesNotStopARecruiterMovingThem()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider, [Question("degree")]);
        Guid candidateId = await ApplyAsync(provider, vacancyId);

        await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(Stage(
                CandidateStage.Interview,
                new StageGate
                {
                    Criteria = new CriteriaGate
                    {
                        Conditions = [new FilterCondition { FieldId = "degree", Value = "First" }],
                        OnFail = GateFailAction.Reject,
                    },
                })));

        GateProgressResult checkedGate = await Flows(provider)
            .CheckCriteriaAsync(candidateId, CandidateStage.Interview);

        Assert.False(checkedGate.Progress!.Passed);

        CandidateResult moved = await Resolve<ICandidateService>(provider)
            .MoveAsync(candidateId, CandidateStage.Interview);

        Assert.True(moved.Succeeded, $"{moved.Outcome} / {moved.Refusal}");
        Assert.Equal(CandidateStage.Interview, moved.Candidate!.Stage);
    }

    // Read with the applicant, because the board renders it on the card and a second
    // request per card would be one per applicant.
    [SkippableFact]
    public async Task ProgressIsReadWithTheCandidate()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await RoleAsync(provider);
        Guid candidateId = await ApplyAsync(provider, vacancyId);

        await Flows(provider).SaveFlowAsync(
            vacancyId,
            FlowOf(Stage(CandidateStage.Interview, new StageGate { Quiz = Quiz() })));

        await Flows(provider).SendQuizAsync(candidateId, CandidateStage.Interview);

        CandidateDto candidate = (await Resolve<ICandidateService>(provider)
            .GetAsync(candidateId))!;

        CandidateGateProgress progress = Assert.Contains(
            CandidateStage.Interview, candidate.GateProgress);

        Assert.Equal(_clock.GetUtcNow(), progress.QuizSentAt);
    }
}
