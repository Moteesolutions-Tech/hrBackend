using Motee.Domain.Recruitment;

namespace Motee.Application.Recruitment;

// A role's pipeline configuration, and how far each applicant has got through it.
//
// Its own service rather than more of VacancyService and CandidateService, which are
// already the two largest in the module. Everything here is about gates, and the
// vacancy-side and candidate-side halves of that are the same subject read from two ends.
public interface IRecruitmentFlowService
{
    // The role's flow, with every stage present whether or not it has been configured.
    // Null only when the vacancy does not exist: a role that has never opened the builder
    // gets the all-manual default rather than nothing, which is what stops the screen
    // having to invent one.
    Task<RecruitmentFlowDto?> FlowAsync(Guid vacancyId, CancellationToken cancellationToken = default);

    Task<RecruitmentFlowResult> SaveFlowAsync(
        Guid vacancyId,
        RecruitmentFlowRequest request,
        CancellationToken cancellationToken = default);

    // Marks a stage's quiz as sent to one applicant. The quiz itself goes out over
    // email; what this records is that it went, which is what the panel reads as
    // "awaiting their answers" rather than "not started".
    Task<GateProgressResult> SendQuizAsync(
        Guid candidateId,
        CandidateStage stage,
        CancellationToken cancellationToken = default);

    // Grades what they sent back. The score and the pass are computed here, never taken
    // from the request: a score the client supplies is a score anybody can supply.
    Task<GateProgressResult> RecordQuizAsync(
        Guid candidateId,
        CandidateStage stage,
        QuizSubmissionRequest request,
        CancellationToken cancellationToken = default);

    // Runs a stage's criteria gate against the answers already on file and records the
    // verdict. Reading the gate without recording anything is what the Dto's Passed is
    // for; this is the act of deciding.
    Task<GateProgressResult> CheckCriteriaAsync(
        Guid candidateId,
        CandidateStage stage,
        CancellationToken cancellationToken = default);
}

public sealed record FlowStageDto
{
    public CandidateStage Type { get; init; }

    // Read from the vacancy's own stage list, not from the flow. The flow stores no
    // enabled flag — see the note at the top of RecruitmentFlow.cs.
    public bool Enabled { get; init; }

    public StageGate? Gate { get; init; }

    public bool AutoSchedule { get; init; }

    public bool AutoConfirm { get; init; }
}

public sealed record RecruitmentFlowDto
{
    public required Guid VacancyId { get; init; }

    // All five, in pipeline order, configured or not. A stage missing from the stored
    // flow comes back disabled-or-enabled per the vacancy with no gate, which is how a
    // role saved before a stage existed gains it rather than losing it.
    public required IReadOnlyList<FlowStageDto> Stages { get; init; }

    // The questions the gates are written against, so the builder can show which fields
    // a condition may name without a second request.
    public required IReadOnlyList<ApplicationFormField> ApplicationForm { get; init; }
}

public sealed record FlowStageRequest
{
    public CandidateStage Type { get; init; }

    // Applicants and Hired are forced on whatever this says: a pipeline with no entry
    // or no end is not a pipeline.
    public bool Enabled { get; init; } = true;

    public StageGate? Gate { get; init; }

    public bool AutoSchedule { get; init; }

    public bool AutoConfirm { get; init; }
}

public sealed record RecruitmentFlowRequest
{
    // The whole flow, as the builder holds it. A stage left out is a stage switched off,
    // which is why the builder posts all five.
    public IReadOnlyList<FlowStageRequest> Stages { get; init; } = [];
}

public sealed record QuizSubmissionRequest
{
    public IReadOnlyList<SubmittedAnswer> Answers { get; init; } = [];
}

public sealed record RecruitmentFlowResult
{
    public required RecruitmentFlowRefusal Refusal { get; init; }

    public RecruitmentFlowDto? Flow { get; init; }

    // The stage a refusal is about, so the builder can open the right panel rather than
    // saying the flow is wrong somewhere.
    public CandidateStage? Offending { get; init; }

    public bool Succeeded => Refusal == RecruitmentFlowRefusal.None;

    public static RecruitmentFlowResult Failed(
        RecruitmentFlowRefusal refusal,
        CandidateStage? offending = null) =>
        new() { Refusal = refusal, Offending = offending };

    public static RecruitmentFlowResult Ok(RecruitmentFlowDto flow) =>
        new() { Refusal = RecruitmentFlowRefusal.None, Flow = flow };
}

public sealed record GateProgressDto
{
    public CandidateStage Stage { get; init; }

    public DateTimeOffset? QuizSentAt { get; init; }

    public int? QuizScore { get; init; }

    // What the score was out of. Not stored — recomputed from the gate as it stands now,
    // because a score of 4 means nothing without it and the panel would otherwise have to
    // add the points up itself.
    public int? QuizTotal { get; init; }

    public bool? Passed { get; init; }

    // What happens to them now, which is the gate's own OnFail. Null where they passed
    // or the gate has not run.
    public GateFailAction? OnFail { get; init; }
}

public sealed record GateProgressResult
{
    public required RecruitmentFlowRefusal Refusal { get; init; }

    public GateProgressDto? Progress { get; init; }

    // Set where the gate failed and the role says to reject. The caller does the
    // rejecting through CandidateService, which is the one place that writes a rejection
    // reason and stamps the time — this only reports that the gate called for it.
    public bool CallsForRejection { get; init; }

    public bool Succeeded => Refusal == RecruitmentFlowRefusal.None;

    public static GateProgressResult Failed(RecruitmentFlowRefusal refusal) =>
        new() { Refusal = refusal };

    public static GateProgressResult Ok(GateProgressDto progress, bool callsForRejection) =>
        new()
        {
            Refusal = RecruitmentFlowRefusal.None,
            Progress = progress,
            CallsForRejection = callsForRejection,
        };
}
