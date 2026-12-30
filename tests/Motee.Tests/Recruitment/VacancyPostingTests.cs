using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;

namespace Motee.Tests.Recruitment;

// Posting sites, saved filters, and the two scheduling dates.
//
// The rule worth pinning hardest is that a filter over a question the form does not ask
// is refused rather than stored. A saved filter is a saved *question*, and HR edits the
// form while applications are arriving — so a filter left pointing at a deleted question
// produces a shortlist of nobody and looks right doing it. That is the same call
// ReportCatalogue makes about a filter over a column that is not there, and for the same
// reason.
public class VacancyPostingTests
{
    private static readonly DateOnly Today = new(2026, 6, 16);

    private static ApplicationFormField Field(string id, string label = "A question") =>
        new() { Id = id, Label = label };

    private static VacancyFilterConstraint Filter(
        string name = "First class",
        string fieldId = "degree",
        FilterOperator op = FilterOperator.Eq,
        string value = "First") =>
        new()
        {
            Id = "F1",
            Name = name,
            Conditions = [new FilterCondition { FieldId = fieldId, Operator = op, Value = value }],
        };

    private static Vacancy Role(
        VacancyStatus status = VacancyStatus.Draft,
        DateOnly? scheduledPublishAt = null,
        DateOnly? expiryDate = null,
        bool autoClose = false) =>
        new()
        {
            Id = Guid.NewGuid(),
            PositionTitle = "Engineer",
            EmploymentType = EmploymentType.FullTime,
            Status = status,
            ScheduledPublishAt = scheduledPublishAt,
            ExpiryDate = expiryDate,
            AutoCloseOnExpiry = autoClose,
        };

    // ── posting sites ───────────────────────────────────────────────────────

    // Not a fixed vocabulary, on purpose. The boards live in the client's own list and
    // every company's set differs; refusing an id we have not heard of would break a
    // screen that was right.
    [Theory]
    [InlineData("linkedin")]
    [InlineData("jobberman")]
    [InlineData("nysc_portal")]
    [InlineData("some_board_nobody_has_told_us_about")]
    public void AnySiteIdIsAccepted(string siteId) =>
        Assert.Equal(VacancyPostingRefusal.None, VacancyPostings.CheckSites([siteId]));

    [Fact]
    public void NoSitesIsFine() =>
        Assert.Equal(VacancyPostingRefusal.None, VacancyPostings.CheckSites([]));

    [Fact]
    public void TooManySitesIsRefused() =>
        Assert.Equal(
            VacancyPostingRefusal.TooManyPostingSites,
            VacancyPostings.CheckSites(
                [.. Enumerable.Range(0, VacancyPostings.MostPostingSites + 1)
                    .Select(index => $"board-{index}")]));

    [Fact]
    public void ExactlyTheCapIsAllowed() =>
        Assert.Equal(
            VacancyPostingRefusal.None,
            VacancyPostings.CheckSites(
                [.. Enumerable.Range(0, VacancyPostings.MostPostingSites)
                    .Select(index => $"board-{index}")]));

    // ── saved filters ───────────────────────────────────────────────────────

    [Fact]
    public void AFilterOverAQuestionTheFormAsksIsAccepted()
    {
        VacancyPostingRefusal refusal = VacancyPostings.CheckFilters(
            [Filter(fieldId: "degree")], [Field("degree")], out string? offending);

        Assert.Equal(VacancyPostingRefusal.None, refusal);
        Assert.Null(offending);
    }

    // The case the whole rule exists for: HR deletes a question and the filter built on
    // it is still in the payload.
    [Fact]
    public void AFilterOverAQuestionTheFormNoLongerAsksIsRefusedAndNamed()
    {
        VacancyPostingRefusal refusal = VacancyPostings.CheckFilters(
            [Filter(name: "First class", fieldId: "degree")],
            [Field("years-experience")],
            out string? offending);

        Assert.Equal(VacancyPostingRefusal.UnknownField, refusal);
        Assert.Equal("First class", offending);
    }

    // Checked against the form in the same request, not the one on the row. The builder
    // sends both together, so a question added and filtered on in one save has to work.
    [Fact]
    public void AQuestionAddedInTheSameSaveCountsAsAsked()
    {
        VacancyPostingRefusal refusal = VacancyPostings.CheckFilters(
            [Filter(fieldId: "brand-new")], [Field("brand-new")], out _);

        Assert.Equal(VacancyPostingRefusal.None, refusal);
    }

    [Fact]
    public void OneBadConditionAmongGoodOnesIsStillRefused()
    {
        VacancyFilterConstraint mixed = new()
        {
            Id = "F1",
            Name = "Shortlist",
            Conditions =
            [
                new FilterCondition { FieldId = "degree", Value = "First" },
                new FilterCondition { FieldId = "gone", Value = "Yes" },
            ],
        };

        VacancyPostingRefusal refusal = VacancyPostings.CheckFilters(
            [mixed], [Field("degree")], out string? offending);

        Assert.Equal(VacancyPostingRefusal.UnknownField, refusal);
        Assert.Equal("Shortlist", offending);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void AFilterWithNoNameIsRefused(string name)
    {
        VacancyPostingRefusal refusal = VacancyPostings.CheckFilters(
            [Filter(name: name)], [Field("degree")], out _);

        Assert.Equal(VacancyPostingRefusal.FilterNameRequired, refusal);
    }

    // Matches everybody, which is the same as no filter at all while looking like a
    // shortlist.
    [Fact]
    public void AFilterWithNoConditionsIsRefusedAndNamed()
    {
        VacancyFilterConstraint empty = new()
        {
            Id = "F1",
            Name = "Everyone",
            Conditions = [],
        };

        VacancyPostingRefusal refusal = VacancyPostings.CheckFilters(
            [empty], [Field("degree")], out string? offending);

        Assert.Equal(VacancyPostingRefusal.FilterHasNoConditions, refusal);
        Assert.Equal("Everyone", offending);
    }

    [Fact]
    public void NoFiltersIsFine() =>
        Assert.Equal(
            VacancyPostingRefusal.None,
            VacancyPostings.CheckFilters([], [Field("degree")], out _));

    [Fact]
    public void TooManyFiltersIsRefused()
    {
        VacancyPostingRefusal refusal = VacancyPostings.CheckFilters(
            [.. Enumerable.Range(0, VacancyPostings.MostFilters + 1)
                .Select(index => Filter(name: $"Filter {index}"))],
            [Field("degree")],
            out _);

        Assert.Equal(VacancyPostingRefusal.TooManyFilters, refusal);
    }

    // Every operator the client offers round-trips. A filter is stored, not evaluated
    // here, so the only thing to hold is that none of them is refused.
    [Theory]
    [InlineData(FilterOperator.Eq)]
    [InlineData(FilterOperator.Neq)]
    [InlineData(FilterOperator.Gte)]
    [InlineData(FilterOperator.Lte)]
    [InlineData(FilterOperator.Includes)]
    public void EveryOperatorIsAccepted(FilterOperator op) =>
        Assert.Equal(
            VacancyPostingRefusal.None,
            VacancyPostings.CheckFilters([Filter(op: op)], [Field("degree")], out _));

    // ── when it publishes ───────────────────────────────────────────────────

    [Fact]
    public void ARoleDueTodayIsDue() =>
        Assert.True(VacancyPostings.IsDueToPublish(Role(scheduledPublishAt: Today), Today));

    // A company whose instance was down over the weekend gets its Monday vacancy
    // published late rather than never.
    [Fact]
    public void ARoleOverdueByAWeekIsStillDue() =>
        Assert.True(
            VacancyPostings.IsDueToPublish(
                Role(scheduledPublishAt: Today.AddDays(-7)), Today));

    [Fact]
    public void ARoleDueTomorrowIsNotDue() =>
        Assert.False(
            VacancyPostings.IsDueToPublish(Role(scheduledPublishAt: Today.AddDays(1)), Today));

    [Fact]
    public void ARoleWithNoDateIsNeverDue() =>
        Assert.False(VacancyPostings.IsDueToPublish(Role(), Today));

    // Only a draft or an approved role publishes. Anything further on has already been
    // published, or has been deliberately stopped, and a stale date must not resurrect it.
    [Theory]
    [InlineData(VacancyStatus.Draft, true)]
    [InlineData(VacancyStatus.Approved, true)]
    [InlineData(VacancyStatus.PendingApproval, false)]
    [InlineData(VacancyStatus.Open, false)]
    [InlineData(VacancyStatus.Interviewing, false)]
    [InlineData(VacancyStatus.OfferStage, false)]
    [InlineData(VacancyStatus.Filled, false)]
    [InlineData(VacancyStatus.Closed, false)]
    [InlineData(VacancyStatus.Cancelled, false)]
    [InlineData(VacancyStatus.OnHold, false)]
    public void OnlyADraftOrApprovedRolePublishesOnItsDate(VacancyStatus status, bool due) =>
        Assert.Equal(
            due,
            VacancyPostings.IsDueToPublish(
                Role(status, scheduledPublishAt: Today), Today));

    // ── when it closes ──────────────────────────────────────────────────────

    [Fact]
    public void AnExpiredRoleWithAutoCloseOnIsDueToClose() =>
        Assert.True(
            VacancyPostings.IsDueToClose(
                Role(VacancyStatus.Open, expiryDate: Today.AddDays(-1), autoClose: true),
                Today));

    // The setting is the whole difference. Without it an expired vacancy stays Open and
    // simply stops accepting applications, which is what HasExpired already says.
    [Fact]
    public void AnExpiredRoleWithAutoCloseOffIsLeftAlone() =>
        Assert.False(
            VacancyPostings.IsDueToClose(
                Role(VacancyStatus.Open, expiryDate: Today.AddDays(-1), autoClose: false),
                Today));

    // The closing date itself still counts as open, matching Vacancies.HasExpired and the
    // client's own validateBeforePublish.
    [Fact]
    public void TheClosingDateItselfIsNotYetClosed() =>
        Assert.False(
            VacancyPostings.IsDueToClose(
                Role(VacancyStatus.Open, expiryDate: Today, autoClose: true),
                Today));

    [Fact]
    public void ARoleWithNoClosingDateNeverCloses() =>
        Assert.False(
            VacancyPostings.IsDueToClose(Role(VacancyStatus.Open, autoClose: true), Today));

    // Nothing that has stopped recruiting is closed again.
    [Theory]
    [InlineData(VacancyStatus.Open, true)]
    [InlineData(VacancyStatus.Interviewing, true)]
    [InlineData(VacancyStatus.OfferStage, true)]
    [InlineData(VacancyStatus.Draft, false)]
    [InlineData(VacancyStatus.Filled, false)]
    [InlineData(VacancyStatus.Closed, false)]
    [InlineData(VacancyStatus.Cancelled, false)]
    public void OnlyARecruitingRoleIsAutoClosed(VacancyStatus status, bool due) =>
        Assert.Equal(
            due,
            VacancyPostings.IsDueToClose(
                Role(status, expiryDate: Today.AddDays(-1), autoClose: true),
                Today));

    // ── the dates themselves ────────────────────────────────────────────────

    [Fact]
    public void NoPublishDateIsFine() =>
        Assert.Equal(
            VacancyPostingRefusal.None,
            VacancyPostings.CheckSchedule(null, null, Today));

    // "Publish today" is a thing somebody means, and the sweep picks it up within the
    // hour.
    [Fact]
    public void PublishingTodayIsAllowed() =>
        Assert.Equal(
            VacancyPostingRefusal.None,
            VacancyPostings.CheckSchedule(Today, null, Today));

    // Refused rather than published on the next sweep, which is almost never what
    // somebody picking a date meant and is indistinguishable from a typo.
    [Fact]
    public void ABackdatedPublishDateIsRefused() =>
        Assert.Equal(
            VacancyPostingRefusal.PublishDateInThePast,
            VacancyPostings.CheckSchedule(Today.AddDays(-1), null, Today));

    // A vacancy that would go live already closed.
    [Fact]
    public void PublishingAfterTheClosingDateIsRefused() =>
        Assert.Equal(
            VacancyPostingRefusal.PublishDateAfterExpiry,
            VacancyPostings.CheckSchedule(Today.AddDays(30), Today.AddDays(10), Today));

    // The same day is allowed: open in the morning, closed at the end of it, is a real
    // one-day advert.
    [Fact]
    public void PublishingOnTheClosingDateIsAllowed() =>
        Assert.Equal(
            VacancyPostingRefusal.None,
            VacancyPostings.CheckSchedule(Today.AddDays(10), Today.AddDays(10), Today));

    [Fact]
    public void AClosingDateWithNoPublishDateIsNotThisChecksBusiness() =>
        Assert.Equal(
            VacancyPostingRefusal.None,
            VacancyPostings.CheckSchedule(null, Today.AddDays(-30), Today));
}
