using Motee.Domain.Recruitment;

namespace Motee.Tests.Recruitment;

// A role's own pipeline configuration, and the two questions it exists to answer: does
// this applicant meet the criteria, and did they pass the test.
//
// No database here. Every rule in RecruitmentFlows is a pure function of a gate and an
// answer sheet, which is the whole reason it is in the domain — the client has the same
// rules in its own board, and a rule enforced in only one of the two is a rule the other
// ignores. These run in milliseconds and fail on a disagreement rather than on a screen.
//
// The sharpest rule here, and the one worth reading twice: a blank answer meets nothing,
// *including* "not equal to". A gate written to exclude third-class degrees must not pass
// somebody who never told us their degree, which is what the naive reading of neq does.
public class RecruitmentFlowTests
{
    private static ApplicationFormField Field(
        string id,
        FormFieldType type = FormFieldType.ShortText,
        params string[] options) =>
        new()
        {
            Id = id,
            Label = id,
            Type = type,
            Options = options.Length == 0 ? null : options,
        };

    private static ApplicationAnswer Answer(string fieldId, string value) =>
        new() { FieldId = fieldId, Label = fieldId, Value = value };

    private static ApplicationAnswer Ticked(string fieldId, params string[] values) =>
        new()
        {
            FieldId = fieldId,
            Label = fieldId,
            Type = FormFieldType.Checkboxes,
            Values = values,
        };

    private static FilterCondition Where(
        string fieldId,
        FilterOperator op,
        string value) =>
        new() { FieldId = fieldId, Operator = op, Value = value };

    private static QuizQuestion Question(
        string id,
        int points,
        FormFieldType type,
        string[] correct,
        params string[] options) =>
        new()
        {
            Id = id,
            Field = Field(id, type, options),
            CorrectAnswers = correct,
            Points = points,
        };

    private static SubmittedAnswer Gave(string fieldId, params string[] values) =>
        new() { FieldId = fieldId, Values = values };

    // ── reading a stored flow ───────────────────────────────────────────────

    // Missing is the ordinary case. A role configured before a stage existed has no entry
    // for it, and reading that as "no gate" is what lets old roles gain new stages rather
    // than quietly losing them.
    [Fact]
    public void AStageWithNoEntryHasNoConfiguration()
    {
        List<FlowStage> flow = [new FlowStage { Type = CandidateStage.Interview }];

        Assert.Null(RecruitmentFlows.For(flow, CandidateStage.Offer));
        Assert.NotNull(RecruitmentFlows.For(flow, CandidateStage.Interview));
    }

    // The safe reading, and it matters: adding a stage to the product must not start
    // advancing applicants by itself on every role already in flight.
    [Fact]
    public void AStageWithNoEntryIsManual()
    {
        Assert.False(RecruitmentFlows.IsAutomatic([], CandidateStage.Interview));

        Assert.False(RecruitmentFlows.IsAutomatic(
            [new FlowStage { Type = CandidateStage.Interview }],
            CandidateStage.Interview));
    }

    [Fact]
    public void AStageIsAutomaticOnlyWhenItsGateSaysSo()
    {
        List<FlowStage> flow =
        [
            new FlowStage
            {
                Type = CandidateStage.Interview,
                Gate = new StageGate { Manual = false },
            },
            new FlowStage
            {
                Type = CandidateStage.Offer,
                Gate = new StageGate { Manual = true },
            },
        ];

        Assert.True(RecruitmentFlows.IsAutomatic(flow, CandidateStage.Interview));
        Assert.False(RecruitmentFlows.IsAutomatic(flow, CandidateStage.Offer));
    }

    // ── what may be saved ───────────────────────────────────────────────────

    [Fact]
    public void AnEmptyFlowIsFine()
    {
        Assert.Equal(
            RecruitmentFlowRefusal.None,
            RecruitmentFlows.Check([], [], out CandidateStage? offending));

        Assert.Null(offending);
    }

    [Fact]
    public void AStageNamedTwiceIsRefused()
    {
        RecruitmentFlowRefusal refusal = RecruitmentFlows.Check(
            [
                new FlowStage { Type = CandidateStage.Interview },
                new FlowStage { Type = CandidateStage.Interview },
            ],
            [],
            out CandidateStage? offending);

        Assert.Equal(RecruitmentFlowRefusal.DuplicateStage, refusal);
        Assert.Equal(CandidateStage.Interview, offending);
    }

    // Everybody who applies is an applicant. There is nothing to let them past, and a
    // gate there would render on the screen as a filter that does nothing.
    [Fact]
    public void AGateOnTheEntryStageIsRefused()
    {
        RecruitmentFlowRefusal refusal = RecruitmentFlows.Check(
            [
                new FlowStage
                {
                    Type = CandidateStage.Applicants,
                    Gate = new StageGate(),
                },
            ],
            [],
            out CandidateStage? offending);

        Assert.Equal(RecruitmentFlowRefusal.GateOnTheEntryStage, refusal);
        Assert.Equal(CandidateStage.Applicants, offending);
    }

    // The same call VacancyPostings.CheckFilters makes, for the same reason: a gate that
    // quietly matches nobody still looks like a working gate, and would park or reject
    // every applicant every morning while the screen showed nothing wrong.
    [Fact]
    public void ACriteriaGateOverAQuestionTheFormDoesNotAskIsRefused()
    {
        RecruitmentFlowRefusal refusal = RecruitmentFlows.Check(
            [
                new FlowStage
                {
                    Type = CandidateStage.Interview,
                    Gate = new StageGate
                    {
                        Criteria = new CriteriaGate
                        {
                            Conditions = [Where("degree", FilterOperator.Eq, "First")],
                        },
                    },
                },
            ],
            [Field("years")],
            out CandidateStage? offending);

        Assert.Equal(RecruitmentFlowRefusal.UnknownField, refusal);
        Assert.Equal(CandidateStage.Interview, offending);
    }

    [Fact]
    public void ACriteriaGateWithNoConditionsIsRefused()
    {
        Assert.Equal(
            RecruitmentFlowRefusal.CriteriaGateHasNoConditions,
            RecruitmentFlows.Check(
                [
                    new FlowStage
                    {
                        Type = CandidateStage.Interview,
                        Gate = new StageGate { Criteria = new CriteriaGate() },
                    },
                ],
                [],
                out CandidateStage? _));
    }

    [Fact]
    public void AQuizWithNoQuestionsIsRefused()
    {
        Assert.Equal(
            RecruitmentFlowRefusal.QuizGateHasNoQuestions,
            RecruitmentFlows.Check(
                [
                    new FlowStage
                    {
                        Type = CandidateStage.Interview,
                        Gate = new StageGate { Quiz = new QuizGate() },
                    },
                ],
                [],
                out CandidateStage? _));
    }

    [Fact]
    public void AQuestionWithNoCorrectAnswerIsRefused()
    {
        Assert.Equal(
            RecruitmentFlowRefusal.QuestionHasNoCorrectAnswer,
            RecruitmentFlows.Check(
                [Quizzed(new QuizGate
                {
                    Questions = [Question("q1", 1, FormFieldType.YesNo, [])],
                })],
                [],
                out CandidateStage? _));
    }

    // A quiz nobody can pass rejects or parks every applicant depending on OnFail, and
    // it is indistinguishable on screen from a demanding one.
    [Fact]
    public void AThresholdAboveTheTotalIsRefused()
    {
        Assert.Equal(
            RecruitmentFlowRefusal.ThresholdAboveTheQuizTotal,
            RecruitmentFlows.Check(
                [Quizzed(new QuizGate
                {
                    Questions = [Question("q1", 2, FormFieldType.YesNo, ["Yes"])],
                    PassThreshold = 3,
                })],
                [],
                out CandidateStage? _));
    }

    // At the total exactly is a quiz you must get right, which is a choice somebody is
    // allowed to make.
    [Fact]
    public void AThresholdAtTheTotalIsAllowed()
    {
        Assert.Equal(
            RecruitmentFlowRefusal.None,
            RecruitmentFlows.Check(
                [Quizzed(new QuizGate
                {
                    Questions = [Question("q1", 2, FormFieldType.YesNo, ["Yes"])],
                    PassThreshold = 2,
                })],
                [],
                out CandidateStage? _));
    }

    [Fact]
    public void TooManyQuestionsIsRefused()
    {
        Assert.Equal(
            RecruitmentFlowRefusal.TooManyQuestions,
            RecruitmentFlows.Check(
                [Quizzed(new QuizGate
                {
                    Questions =
                    [
                        .. Enumerable.Range(0, RecruitmentFlows.MostQuestions + 1)
                            .Select(index => Question(
                                $"q{index}", 1, FormFieldType.YesNo, ["Yes"])),
                    ],
                    PassThreshold = 1,
                })],
                [],
                out CandidateStage? _));
    }

    // Accepted silently, these read on the screen as a behaviour the role has and does
    // not: a recruiter who ticked "auto-schedule" on the offer stage would be waiting for
    // interviews that are never arranged.
    [Theory]
    [InlineData(CandidateStage.Offer, true, false)]
    [InlineData(CandidateStage.Applicants, true, false)]
    [InlineData(CandidateStage.Interview, false, true)]
    [InlineData(CandidateStage.Offer, false, true)]
    public void AnAutomaticBehaviourOnTheWrongStageIsRefused(
        CandidateStage stage,
        bool autoSchedule,
        bool autoConfirm)
    {
        RecruitmentFlowRefusal refusal = RecruitmentFlows.Check(
            [
                new FlowStage
                {
                    Type = stage,
                    AutoSchedule = autoSchedule,
                    AutoConfirm = autoConfirm,
                },
            ],
            [],
            out CandidateStage? offending);

        Assert.Equal(RecruitmentFlowRefusal.BehaviourNotAvailableOnThatStage, refusal);
        Assert.Equal(stage, offending);
    }

    [Theory]
    [InlineData(CandidateStage.Interview, true, false)]
    [InlineData(CandidateStage.Hired, false, true)]
    public void AnAutomaticBehaviourOnItsOwnStageIsAllowed(
        CandidateStage stage,
        bool autoSchedule,
        bool autoConfirm) =>
        Assert.Equal(
            RecruitmentFlowRefusal.None,
            RecruitmentFlows.Check(
                [
                    new FlowStage
                    {
                        Type = stage,
                        AutoSchedule = autoSchedule,
                        AutoConfirm = autoConfirm,
                    },
                ],
                [],
                out CandidateStage? _));

    // ── criteria ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(FilterOperator.Eq, "First", "First", true)]
    [InlineData(FilterOperator.Eq, "first ", "First", true)]
    [InlineData(FilterOperator.Eq, "Second", "First", false)]
    [InlineData(FilterOperator.Neq, "Second", "First", true)]
    [InlineData(FilterOperator.Neq, "First", "First", false)]
    [InlineData(FilterOperator.Includes, "First class honours", "class", true)]
    [InlineData(FilterOperator.Includes, "Second class", "first", false)]
    [InlineData(FilterOperator.Gte, "5", "3", true)]
    [InlineData(FilterOperator.Gte, "2", "3", false)]
    [InlineData(FilterOperator.Lte, "2", "3", true)]
    [InlineData(FilterOperator.Lte, "5", "3", false)]
    public void OneConditionAgainstOneAnswer(
        FilterOperator op,
        string given,
        string wanted,
        bool expected) =>
        Assert.Equal(
            expected,
            RecruitmentFlows.Satisfies(
                new CriteriaGate { Conditions = [Where("degree", op, wanted)] },
                [Answer("degree", given)],
                [Field("degree")]));

    // Not a crash and not a pass. A condition comparing a text answer to a number is a
    // gate somebody built wrong, and the right behaviour is that nobody meets it rather
    // than that the morning sweep dies on a parse.
    [Theory]
    [InlineData(FilterOperator.Gte)]
    [InlineData(FilterOperator.Lte)]
    public void ANumericConditionAgainstTextMeetsNothing(FilterOperator op) =>
        Assert.False(RecruitmentFlows.Satisfies(
            new CriteriaGate { Conditions = [Where("years", op, "3")] },
            [Answer("years", "about four")],
            [Field("years", FormFieldType.Number)]));

    // The asymmetry worth reading twice. "Degree is not a third" must not pass somebody
    // who never told us their degree — a gate written to exclude would be including
    // everybody it knows nothing about, which is the opposite of what it says.
    [Theory]
    [InlineData(FilterOperator.Eq)]
    [InlineData(FilterOperator.Neq)]
    [InlineData(FilterOperator.Gte)]
    [InlineData(FilterOperator.Lte)]
    [InlineData(FilterOperator.Includes)]
    public void ABlankAnswerMeetsNothingIncludingNotEqualTo(FilterOperator op) =>
        Assert.False(RecruitmentFlows.Satisfies(
            new CriteriaGate { Conditions = [Where("degree", op, "Third")] },
            [],
            [Field("degree")]));

    // Same, for an answer that exists and is empty — somebody who opened the question
    // and typed nothing has told us no more than somebody who skipped it.
    [Fact]
    public void AnEmptyAnswerMeetsNothingEither() =>
        Assert.False(RecruitmentFlows.Satisfies(
            new CriteriaGate
            {
                Conditions = [Where("degree", FilterOperator.Neq, "Third")],
            },
            [Answer("degree", "   ")],
            [Field("degree")]));

    // Any ticked box satisfying it is enough for everything but neq, where every one
    // must — "none of my certifications is X" is only true if none of them is.
    [Fact]
    public void AnyOfSeveralTickedAnswersCanSatisfyACondition()
    {
        List<ApplicationFormField> form = [Field("certs", FormFieldType.Checkboxes)];
        List<ApplicationAnswer> answers = [Ticked("certs", "ACCA", "CIPD")];

        Assert.True(RecruitmentFlows.Satisfies(
            new CriteriaGate { Conditions = [Where("certs", FilterOperator.Eq, "CIPD")] },
            answers,
            form));

        Assert.False(RecruitmentFlows.Satisfies(
            new CriteriaGate { Conditions = [Where("certs", FilterOperator.Neq, "CIPD")] },
            answers,
            form));

        Assert.True(RecruitmentFlows.Satisfies(
            new CriteriaGate { Conditions = [Where("certs", FilterOperator.Neq, "CIMA")] },
            answers,
            form));
    }

    [Fact]
    public void MatchAllNeedsEveryConditionAndMatchAnyNeedsOne()
    {
        List<ApplicationFormField> form = [Field("degree"), Field("years")];
        List<ApplicationAnswer> answers = [Answer("degree", "First"), Answer("years", "2")];

        List<FilterCondition> conditions =
        [
            Where("degree", FilterOperator.Eq, "First"),
            Where("years", FilterOperator.Gte, "5"),
        ];

        Assert.False(RecruitmentFlows.Satisfies(
            new CriteriaGate { Match = FilterMatch.All, Conditions = conditions },
            answers,
            form));

        Assert.True(RecruitmentFlows.Satisfies(
            new CriteriaGate { Match = FilterMatch.Any, Conditions = conditions },
            answers,
            form));
    }

    // A condition over a question the form no longer asks fails rather than being
    // skipped. Skipping it would shrink a match-all gate to the conditions that happen
    // to survive, which is a different, laxer gate than the one HR configured.
    [Fact]
    public void AConditionOverADeletedQuestionIsNotMet()
    {
        Assert.False(RecruitmentFlows.Satisfies(
            new CriteriaGate
            {
                Conditions = [Where("degree", FilterOperator.Eq, "First")],
            },
            [Answer("degree", "First")],
            [Field("years")]));
    }

    // A stored gate with no conditions passes everybody. Check refuses to save one, but
    // a gate written before that rule existed still has to behave, and passing is the
    // reading that does not silently reject a queue.
    [Fact]
    public void AStoredGateWithNoConditionsPassesEverybody() =>
        Assert.True(RecruitmentFlows.Satisfies(new CriteriaGate(), [], []));

    // One evaluator, two callers. The client has one `meets` for both, and two
    // implementations would eventually disagree about a number typed with a space in it.
    [Fact]
    public void ANamedFilterIsEvaluatedByTheSameRules()
    {
        List<ApplicationFormField> form = [Field("degree")];
        List<ApplicationAnswer> answers = [Answer("degree", "First")];

        VacancyFilterConstraint constraint = new()
        {
            Id = "f1",
            Name = "First class",
            Conditions = [Where("degree", FilterOperator.Eq, "First")],
        };

        Assert.True(RecruitmentFlows.Satisfies(constraint, answers, form));
        Assert.False(RecruitmentFlows.Satisfies(constraint, [], form));
    }

    // ── quizzes ─────────────────────────────────────────────────────────────

    [Fact]
    public void AQuizIsScoredInPointsNotQuestions()
    {
        QuizGate gate = new()
        {
            Questions =
            [
                Question("q1", 5, FormFieldType.YesNo, ["Yes"]),
                Question("q2", 1, FormFieldType.YesNo, ["No"]),
            ],
            PassThreshold = 5,
        };

        (int score, int total, bool passed) = RecruitmentFlows.Grade(
            gate, [Gave("q1", "Yes"), Gave("q2", "Yes")]);

        Assert.Equal(5, score);
        Assert.Equal(6, total);
        Assert.True(passed);
    }

    // The total does not shrink to what they answered, or a candidate passes a
    // five-question quiz by answering the one they knew.
    [Fact]
    public void AnUnansweredQuestionIsWrongRatherThanSkipped()
    {
        QuizGate gate = new()
        {
            Questions =
            [
                Question("q1", 1, FormFieldType.YesNo, ["Yes"]),
                Question("q2", 1, FormFieldType.YesNo, ["Yes"]),
                Question("q3", 1, FormFieldType.YesNo, ["Yes"]),
            ],
            PassThreshold = 2,
        };

        (int score, int total, bool passed) = RecruitmentFlows.Grade(gate, [Gave("q1", "Yes")]);

        Assert.Equal(1, score);
        Assert.Equal(3, total);
        Assert.False(passed);
    }

    [Fact]
    public void AnAnswerIsMarkedWithoutRegardToCaseOrSpacing()
    {
        QuizGate gate = new()
        {
            Questions = [Question("q1", 1, FormFieldType.ShortText, ["Lagos"])],
            PassThreshold = 1,
        };

        Assert.True(RecruitmentFlows.Grade(gate, [Gave("q1", " lagos ")]).Passed);
    }

    // A candidate who ticked the two correct boxes and one wrong one has not answered the
    // question correctly. Part marks on a points threshold would be a different feature,
    // and a generous reading here is how somebody passes a compliance quiz by ticking
    // every box.
    [Fact]
    public void AMultipleChoiceAnswerHasToMatchExactly()
    {
        QuizGate gate = new()
        {
            Questions =
            [
                Question(
                    "q1",
                    1,
                    FormFieldType.Checkboxes,
                    ["ACCA", "CIPD"],
                    "ACCA",
                    "CIPD",
                    "CIMA"),
            ],
            PassThreshold = 1,
        };

        Assert.True(RecruitmentFlows.Grade(gate, [Gave("q1", "CIPD", "ACCA")]).Passed);
        Assert.False(RecruitmentFlows.Grade(gate, [Gave("q1", "ACCA")]).Passed);
        Assert.False(RecruitmentFlows.Grade(gate, [Gave("q1", "ACCA", "CIPD", "CIMA")]).Passed);
    }

    // Two answers to a question that takes one is not a right answer with noise attached;
    // it is a submission the form should never have produced.
    [Fact]
    public void TwoAnswersToASingleChoiceQuestionAreWrong()
    {
        QuizGate gate = new()
        {
            Questions = [Question("q1", 1, FormFieldType.Dropdown, ["Lagos"], "Lagos", "Abuja")],
            PassThreshold = 1,
        };

        Assert.False(RecruitmentFlows.Grade(gate, [Gave("q1", "Lagos", "Abuja")]).Passed);
    }

    [Fact]
    public void AQuizWithNoQuestionsScoresNothingOutOfNothingAndPasses()
    {
        (int score, int total, bool passed) = RecruitmentFlows.Grade(new QuizGate(), []);

        Assert.Equal(0, score);
        Assert.Equal(0, total);
        Assert.True(passed);
    }

    private static FlowStage Quizzed(QuizGate quiz) =>
        new()
        {
            Type = CandidateStage.Interview,
            Gate = new StageGate { Quiz = quiz },
        };
}
