namespace Motee.Domain.Recruitment;

// A role's own pipeline configuration: what each stage checks before somebody enters it.
//
// The stages themselves are not here. Which of the five a role runs lives on
// Vacancy.Stages and is read through RecruitmentPipeline.StagesFor, and it stays the one
// place that answers "does this role interview". A flow carrying its own enabled flag
// would be a second answer to the same question, and the first disagreement between them
// would be a candidate sitting in a stage the board does not draw.
//
// What is here is the configuration hanging off each stage — the gate, and the two
// automatic behaviours — keyed by the stage it belongs to.
//
// Gates do not refuse a move. That is deliberate and it matches the client's own board:
// canMoveTo checks the evidence gates (a score, an accepted offer, an opening) and never
// looks at the flow. A criteria gate is a judgement about an applicant's answers, and a
// recruiter who has read the application and disagrees must be able to move them anyway.
// What a gate does is decide who advances *without* a recruiter — and record, in the
// candidate's own progress, why.

// What happens to an applicant who fails a stage's entry gate.
public enum GateFailAction
{
    // Left where they are for somebody to look at. The safe default: a gate that is
    // wrong leaves a queue to work through rather than a pile of rejections to undo.
    Stay,

    Reject,
}

// A gate over the answers somebody gave on the application form.
//
// The conditions are the same shape as a named filter constraint, and evaluated by the
// same code, because they are the same question asked for a different purpose — the
// client has one `meets` for both too. A filter sorts a list; this one moves people.
public sealed record CriteriaGate
{
    public FilterMatch Match { get; init; } = FilterMatch.All;

    public IReadOnlyList<FilterCondition> Conditions { get; init; } = [];

    public GateFailAction OnFail { get; init; } = GateFailAction.Stay;
}

// One question on a stage's quiz, carrying the question itself rather than a reference
// to one.
//
// Built with the same form-field model as the application form, so the client builds both
// with one builder. Held inline because a quiz question is not asked of anybody else: a
// gate's questions are that gate's, and a reference into the application form would let
// editing the form change what a quiz asked after it had been answered.
public sealed record QuizQuestion
{
    public required string Id { get; init; }

    public required ApplicationFormField Field { get; init; }

    // For a choice question, the correct option or options. Compared case-insensitively
    // and trimmed, because an answer typed "Yes " is the same answer.
    public IReadOnlyList<string> CorrectAnswers { get; init; } = [];

    public int Points { get; init; } = 1;
}

public sealed record QuizGate
{
    public IReadOnlyList<QuizQuestion> Questions { get; init; } = [];

    // Points, not a percentage. A quiz where one question is worth five and four are
    // worth one has no meaningful percentage, and the client's own threshold is points.
    public int PassThreshold { get; init; }

    public GateFailAction OnFail { get; init; } = GateFailAction.Stay;
}

// The entry gate on one stage. The two kinds combine: a role may screen on the answers
// and then test, and both have to pass.
public sealed record StageGate
{
    // Somebody has to move them by hand. Not the absence of a gate — a manual stage with
    // a criteria gate still evaluates it, so the panel can show who would have passed.
    public bool Manual { get; init; } = true;

    public CriteriaGate? Criteria { get; init; }

    public QuizGate? Quiz { get; init; }
}

// The configuration for one stage of one role.
public sealed record FlowStage
{
    public CandidateStage Type { get; init; }

    // Omitted for Applicants, which is the entry: there is nothing to gate getting in.
    public StageGate? Gate { get; init; }

    // Interview only — arrange an interview as soon as somebody enters the stage.
    public bool AutoSchedule { get; init; }

    // Hired only — seat them when the final gate passes, rather than waiting for a
    // confirmation. Still subject to every evidence gate in RecruitmentPipeline: an
    // accepted offer and an unfilled opening are not things a flow can waive.
    public bool AutoConfirm { get; init; }
}

// How far one candidate has got through one stage's gate.
//
// Per stage rather than one record per candidate, because a role may test at two stages
// and "they passed" is not a fact about the candidate, it is a fact about them and a
// stage. Null everywhere means the gate has not been run, which is different from having
// been run and failed — the first is a queue, the second is a decision.
public sealed record CandidateGateProgress
{
    public DateTimeOffset? QuizSentAt { get; init; }

    public int? QuizScore { get; init; }

    public bool? Passed { get; init; }
}

public enum RecruitmentFlowRefusal
{
    None,

    // A stage named twice, which makes which configuration applies a matter of
    // insertion order.
    DuplicateStage,

    // A gate on the entry stage. Everybody who applies is an applicant; there is nothing
    // to let them past.
    GateOnTheEntryStage,

    // A condition naming a question the application form does not ask.
    //
    // Refused rather than ignored, which is the same call VacancyPostings.CheckFilters
    // makes for the same reason: a gate that quietly matches nobody still looks like a
    // working gate, and HR deleting a question has to mean revisiting the gates built on
    // it rather than leaving them to fail silently every morning.
    UnknownField,

    // A criteria gate with no conditions passes everybody, which is the same as no gate
    // while looking like one.
    CriteriaGateHasNoConditions,

    QuizGateHasNoQuestions,

    // A quiz nobody can pass, which rejects or parks every applicant depending on OnFail.
    ThresholdAboveTheQuizTotal,

    // A choice question with no correct answer, which is unmarkable: every answer is
    // wrong and the points are unreachable.
    QuestionHasNoCorrectAnswer,

    TooManyQuestions,

    // AutoSchedule outside Interview, or AutoConfirm outside Hired. Accepted silently it
    // would read on the screen as a behaviour the role has and does not.
    BehaviourNotAvailableOnThatStage,

    VacancyNotFound,

    CandidateNotFound,

    // A gate asked about on a stage this role does not run.
    StageNotEnabled,

    // No quiz on that stage to send or to answer.
    NoQuizOnThatStage,

    // Answers arriving for a quiz that was never sent. Refused rather than accepted,
    // because the only way to answer a quiz is to be sent one, and a score with no
    // send behind it is a score somebody typed.
    QuizNotSent,

    // No criteria gate on that stage to evaluate.
    NoCriteriaOnThatStage,
}

public static class RecruitmentFlows
{
    // Beyond this somebody wants an assessment platform, not a screening question set.
    public const int MostQuestions = 50;

    // The configuration for a stage, or null. Missing is the ordinary case: a role saved
    // before a stage existed has no entry for it, and reading that as "no gate, no
    // automatic behaviour" is what lets old roles gain new stages rather than quietly
    // losing them.
    public static FlowStage? For(IEnumerable<FlowStage> flow, CandidateStage stage) =>
        flow.FirstOrDefault(entry => entry.Type == stage);

    // Whether a stage moves people without a recruiter.
    //
    // A stage with no entry at all is manual, which is the safe reading: a role whose
    // flow has never been configured does not start advancing applicants by itself
    // because somebody added a stage to the product.
    public static bool IsAutomatic(IEnumerable<FlowStage> flow, CandidateStage stage) =>
        For(flow, stage) is { Gate: { Manual: false } };

    public static RecruitmentFlowRefusal Check(
        IReadOnlyList<FlowStage> flow,
        IReadOnlyCollection<ApplicationFormField> form,
        out CandidateStage? offending)
    {
        offending = null;

        HashSet<CandidateStage> seen = [];

        foreach (FlowStage stage in flow)
        {
            offending = stage.Type;

            if (!seen.Add(stage.Type))
            {
                return RecruitmentFlowRefusal.DuplicateStage;
            }

            if (stage.AutoSchedule && stage.Type != CandidateStage.Interview)
            {
                return RecruitmentFlowRefusal.BehaviourNotAvailableOnThatStage;
            }

            if (stage.AutoConfirm && stage.Type != CandidateStage.Hired)
            {
                return RecruitmentFlowRefusal.BehaviourNotAvailableOnThatStage;
            }

            if (stage.Gate is not StageGate gate)
            {
                continue;
            }

            if (stage.Type == CandidateStage.Applicants)
            {
                return RecruitmentFlowRefusal.GateOnTheEntryStage;
            }

            if (CheckCriteria(gate.Criteria, form) is RecruitmentFlowRefusal criteria
                and not RecruitmentFlowRefusal.None)
            {
                return criteria;
            }

            if (CheckQuiz(gate.Quiz) is RecruitmentFlowRefusal quiz
                and not RecruitmentFlowRefusal.None)
            {
                return quiz;
            }
        }

        offending = null;

        return RecruitmentFlowRefusal.None;
    }

    // Whether a candidate's answers satisfy a criteria gate.
    //
    // No conditions passes, which the Check above refuses to save — but a gate stored
    // before that rule existed still has to behave, and passing everybody is the reading
    // that does not silently reject a queue of applicants.
    public static bool Satisfies(
        CriteriaGate gate,
        IReadOnlyCollection<ApplicationAnswer> answers,
        IReadOnlyCollection<ApplicationFormField> form) =>
        Satisfies(gate.Match, gate.Conditions, answers, form);

    // The same question a named filter constraint asks, evaluated by the same code. The
    // client has one `meets` for both, and two implementations of "does this applicant
    // match" would eventually disagree about a number typed with a space in it.
    public static bool Satisfies(
        VacancyFilterConstraint constraint,
        IReadOnlyCollection<ApplicationAnswer> answers,
        IReadOnlyCollection<ApplicationFormField> form) =>
        Satisfies(constraint.Match, constraint.Conditions, answers, form);

    // What a candidate scored, out of what was available.
    //
    // Graded from the answers they actually gave. A question they left blank is wrong
    // rather than skipped: the threshold is points out of a total that does not shrink,
    // or a candidate could pass a five-question quiz by answering one.
    public static (int Score, int Total, bool Passed) Grade(
        QuizGate gate,
        IReadOnlyCollection<SubmittedAnswer> submitted)
    {
        int score = 0;
        int total = 0;

        foreach (QuizQuestion question in gate.Questions)
        {
            total += question.Points;

            IReadOnlyList<string> given = submitted
                .FirstOrDefault(answer => string.Equals(
                    answer.FieldId, question.Id, StringComparison.Ordinal))
                ?.Values ?? [];

            if (IsCorrect(question, given))
            {
                score += question.Points;
            }
        }

        return (score, total, score >= gate.PassThreshold);
    }

    // Marked right only on an exact set match for a question that takes several answers.
    // A candidate who ticked the two correct boxes and one wrong one has not answered the
    // question correctly, and part marks on a pass threshold would be a different feature.
    private static bool IsCorrect(QuizQuestion question, IReadOnlyList<string> given)
    {
        if (given.Count == 0 || question.CorrectAnswers.Count == 0)
        {
            return false;
        }

        if (!ApplicationForms.IsMultiple(question.Field.Type))
        {
            return given.Count == 1
                && question.CorrectAnswers.Any(
                    correct => Same(correct, given[0]));
        }

        return given.Count == question.CorrectAnswers.Count
            && question.CorrectAnswers.All(
                correct => given.Any(answer => Same(correct, answer)));
    }

    private static bool Satisfies(
        FilterMatch match,
        IReadOnlyList<FilterCondition> conditions,
        IReadOnlyCollection<ApplicationAnswer> answers,
        IReadOnlyCollection<ApplicationFormField> form)
    {
        if (conditions.Count == 0)
        {
            return true;
        }

        bool Met(FilterCondition condition) =>
            form.Any(field => string.Equals(
                field.Id, condition.FieldId, StringComparison.Ordinal))
            && Meets(condition, Given(answers, condition.FieldId));

        return match == FilterMatch.All
            ? conditions.All(Met)
            : conditions.Any(Met);
    }

    // What somebody answered, as a list: one entry for a text or choice question, several
    // for checkboxes, none where they left it blank.
    private static IReadOnlyList<string> Given(
        IReadOnlyCollection<ApplicationAnswer> answers,
        string fieldId)
    {
        ApplicationAnswer? answer = answers.FirstOrDefault(
            row => string.Equals(row.FieldId, fieldId, StringComparison.Ordinal));

        if (answer is null)
        {
            return [];
        }

        if (answer.Values is { Count: > 0 } many)
        {
            return many;
        }

        return string.IsNullOrWhiteSpace(answer.Value) ? [] : [answer.Value];
    }

    // A blank answer meets nothing, including "not equal to".
    //
    // The asymmetry is deliberate and matches the client. "Degree is not a third" must
    // not pass somebody who never told us their degree: a gate written to exclude is
    // being read as including everybody it knows nothing about, which is the opposite of
    // what whoever wrote it meant.
    private static bool Meets(FilterCondition condition, IReadOnlyList<string> given)
    {
        if (given.Count == 0)
        {
            return false;
        }

        return condition.Operator == FilterOperator.Neq
            ? given.All(answer => Compare(answer, condition.Operator, condition.Value))
            : given.Any(answer => Compare(answer, condition.Operator, condition.Value));
    }

    private static bool Compare(string given, FilterOperator op, string value) => op switch
    {
        FilterOperator.Eq => Same(given, value),
        FilterOperator.Neq => !Same(given, value),
        FilterOperator.Includes => given.Trim().Contains(
            value.Trim(), StringComparison.OrdinalIgnoreCase),

        // Numeric, and false when either side is not a number rather than throwing. A
        // condition comparing a text answer to 2:1 is a gate somebody built wrong, and
        // the right behaviour is that nobody passes it, not that the morning sweep dies.
        FilterOperator.Gte => Number(given) is decimal left
            && Number(value) is decimal right
            && left >= right,

        FilterOperator.Lte => Number(given) is decimal low
            && Number(value) is decimal high
            && low <= high,

        _ => false,
    };

    private static decimal? Number(string value) =>
        decimal.TryParse(
            value.Trim(),
            System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture,
            out decimal parsed)
            ? parsed
            : null;

    private static bool Same(string left, string right) =>
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static RecruitmentFlowRefusal CheckCriteria(
        CriteriaGate? gate,
        IReadOnlyCollection<ApplicationFormField> form)
    {
        if (gate is null)
        {
            return RecruitmentFlowRefusal.None;
        }

        if (gate.Conditions.Count == 0)
        {
            return RecruitmentFlowRefusal.CriteriaGateHasNoConditions;
        }

        foreach (FilterCondition condition in gate.Conditions)
        {
            if (!form.Any(field => string.Equals(
                field.Id, condition.FieldId, StringComparison.Ordinal)))
            {
                return RecruitmentFlowRefusal.UnknownField;
            }
        }

        return RecruitmentFlowRefusal.None;
    }

    private static RecruitmentFlowRefusal CheckQuiz(QuizGate? gate)
    {
        if (gate is null)
        {
            return RecruitmentFlowRefusal.None;
        }

        if (gate.Questions.Count == 0)
        {
            return RecruitmentFlowRefusal.QuizGateHasNoQuestions;
        }

        if (gate.Questions.Count > MostQuestions)
        {
            return RecruitmentFlowRefusal.TooManyQuestions;
        }

        foreach (QuizQuestion question in gate.Questions)
        {
            if (question.CorrectAnswers.Count == 0)
            {
                return RecruitmentFlowRefusal.QuestionHasNoCorrectAnswer;
            }
        }

        // Above the total nobody can pass, which parks or rejects every applicant
        // depending on OnFail. At the total exactly is a demanding quiz, not a broken
        // one, so the bound is strict.
        return gate.PassThreshold > gate.Questions.Sum(question => question.Points)
            ? RecruitmentFlowRefusal.ThresholdAboveTheQuizTotal
            : RecruitmentFlowRefusal.None;
    }
}
