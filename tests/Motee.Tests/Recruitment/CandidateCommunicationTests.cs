using Motee.Domain.Recruitment;

namespace Motee.Tests.Recruitment;

// The candidate message log.
//
// A log, not a sender. What is pinned here is mostly about what a log is allowed to hold:
// nothing blank, nothing dated in the future, and a bulk write bounded because "sent the
// rejection to everybody still at screening" is one action.
public class CandidateCommunicationTests
{
    private static readonly DateOnly Today = new(2026, 6, 16);

    private static CommunicationRefusal Check(
        string? body = "We are holding the role until July.",
        string? subject = "An update",
        DateOnly? saidOn = null,
        int candidates = 1) =>
        CandidateCommunications.Check(
            body, subject, saidOn ?? Today, Today, candidates);

    [Fact]
    public void AnOrdinaryEntryIsAccepted() =>
        Assert.Equal(CommunicationRefusal.None, Check());

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\t ")]
    public void NothingToLogIsRefused(string? body) =>
        Assert.Equal(CommunicationRefusal.BodyRequired, Check(body));

    [Fact]
    public void NoSubjectIsFine() =>
        Assert.Equal(CommunicationRefusal.None, Check(subject: null));

    // A phone call has no subject, and the client's own form marks it optional.
    [Fact]
    public void ABlankSubjectIsFine() =>
        Assert.Equal(CommunicationRefusal.None, Check(subject: "  "));

    [Fact]
    public void ABodyAtTheLimitIsAccepted() =>
        Assert.Equal(
            CommunicationRefusal.None,
            Check(new string('x', CandidateCommunications.LongestBody)));

    [Fact]
    public void ABodyOverTheLimitIsRefused() =>
        Assert.Equal(
            CommunicationRefusal.BodyTooLong,
            Check(new string('x', CandidateCommunications.LongestBody + 1)));

    // Measured after trimming, so trailing whitespace cannot push a message that fits
    // over the edge.
    [Fact]
    public void WhitespaceDoesNotCountTowardsTheLimit() =>
        Assert.Equal(
            CommunicationRefusal.None,
            Check("   " + new string('x', CandidateCommunications.LongestBody) + "   "));

    [Fact]
    public void ASubjectOverTheLimitIsRefused() =>
        Assert.Equal(
            CommunicationRefusal.SubjectTooLong,
            Check(subject: new string('x', CandidateCommunications.LongestSubject + 1)));

    // Writing up Friday's calls on Monday is the normal case, so the date is the
    // recruiter's to set.
    [Fact]
    public void BackdatingIsAllowed() =>
        Assert.Equal(CommunicationRefusal.None, Check(saidOn: Today.AddDays(-30)));

    [Fact]
    public void TodayIsAllowed() =>
        Assert.Equal(CommunicationRefusal.None, Check(saidOn: Today));

    // A conversation that has not happened yet is not a log entry — it is a reminder,
    // which is a different feature.
    [Fact]
    public void AFutureDateIsRefused() =>
        Assert.Equal(
            CommunicationRefusal.SaidOnInTheFuture, Check(saidOn: Today.AddDays(1)));

    [Fact]
    public void LoggingAgainstNobodyIsRefused() =>
        Assert.Equal(CommunicationRefusal.TooManyCandidates, Check(candidates: 0));

    [Fact]
    public void TheBulkCapIsAllowedExactly() =>
        Assert.Equal(
            CommunicationRefusal.None,
            Check(candidates: CandidateCommunications.MostCandidates));

    [Fact]
    public void OverTheBulkCapIsRefused() =>
        Assert.Equal(
            CommunicationRefusal.TooManyCandidates,
            Check(candidates: CandidateCommunications.MostCandidates + 1));

    // Checked before the content, because a request naming no candidates has nowhere to
    // put a message however good the message is.
    [Fact]
    public void TheCandidateCountIsCheckedBeforeTheBody() =>
        Assert.Equal(
            CommunicationRefusal.TooManyCandidates, Check(body: null, candidates: 0));

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("An update", "An update")]
    [InlineData("  An update  ", "An update")]
    public void TidyDropsBlanksAndTrimsTheRest(string? given, string? expected) =>
        Assert.Equal(expected, CandidateCommunications.Tidy(given));

    [Theory]
    [InlineData(CommunicationChannel.Email)]
    [InlineData(CommunicationChannel.Phone)]
    [InlineData(CommunicationChannel.Note)]
    public void EveryChannelTheClientOffersIsAccepted(CommunicationChannel channel) =>
        Assert.Equal(
            CommunicationRefusal.None,
            CandidateCommunications.Check(
                $"Logged as {channel}.", null, Today, Today, 1));
}
