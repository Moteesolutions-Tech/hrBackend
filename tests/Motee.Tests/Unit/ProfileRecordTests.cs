using Motee.Domain.Employees;

namespace Motee.Tests.Unit;

// The dated rules on an employee's profile records.
//
// Small arithmetic with one consequence that matters: a background check's status is
// derived from its expiry rather than stored, because nothing in the product goes back
// and rewrites a row when a date passes. Stored, a right-to-work check that was Cleared
// in March and expired in June still reads green today — which is a compliance screen
// telling somebody they are covered when they are not.
//
// Written before the service.
public class ProfileRecordTests
{
    private static readonly DateOnly Today = new(2026, 6, 30);

    // ── expiry ──────────────────────────────────────────────────────────────

    // No expiry means it does not lapse. Read as "expired long ago", every degree on
    // file would be flagged out of date.
    [Fact]
    public void ARecordWithNoExpiryNeverLapses()
    {
        Assert.False(ProfileRecords.HasExpired(null, Today));
        Assert.False(ProfileRecords.ExpiresSoon(null, Today, withinDays: 90));
    }

    [Fact]
    public void ARecordPastItsExpiryHasLapsed()
    {
        Assert.True(ProfileRecords.HasExpired(new DateOnly(2026, 6, 29), Today));
    }

    // The expiry day itself is still valid. A visa that expires today is valid today,
    // and treating it as lapsed would stop somebody working a day early.
    [Fact]
    public void TheExpiryDayItselfIsStillValid()
    {
        Assert.False(ProfileRecords.HasExpired(Today, Today));
    }

    [Fact]
    public void ARecordInsideTheWindowExpiresSoon()
    {
        Assert.True(ProfileRecords.ExpiresSoon(
            new DateOnly(2026, 8, 1), Today, withinDays: 90));
    }

    // Already gone is not "soon". A chase list mixing the two makes the overdue ones
    // disappear among the merely upcoming.
    [Fact]
    public void ARecordAlreadyExpiredIsNotExpiringSoon()
    {
        Assert.False(ProfileRecords.ExpiresSoon(
            new DateOnly(2026, 1, 1), Today, withinDays: 90));
    }

    [Fact]
    public void ARecordBeyondTheWindowIsNotExpiringSoon()
    {
        Assert.False(ProfileRecords.ExpiresSoon(
            new DateOnly(2027, 6, 1), Today, withinDays: 90));
    }

    // ── derived check status ────────────────────────────────────────────────

    // The case the whole thing exists for.
    [Fact]
    public void AClearedCheckPastItsExpiryReadsAsExpired()
    {
        Assert.Equal(
            BackgroundCheckStatus.Expired,
            ProfileRecords.StatusOn(
                BackgroundCheckStatus.Cleared, new DateOnly(2026, 3, 1), Today));
    }

    [Fact]
    public void AClearedCheckInsideItsExpiryStillReadsAsCleared()
    {
        Assert.Equal(
            BackgroundCheckStatus.Cleared,
            ProfileRecords.StatusOn(
                BackgroundCheckStatus.Cleared, new DateOnly(2027, 3, 1), Today));
    }

    // A flagged check expires too: the finding was about a point in time, and an
    // out-of-date flag is not current evidence of anything either.
    [Fact]
    public void AFlaggedCheckAlsoExpires()
    {
        Assert.Equal(
            BackgroundCheckStatus.Expired,
            ProfileRecords.StatusOn(
                BackgroundCheckStatus.Flagged, new DateOnly(2026, 3, 1), Today));
    }

    // A check still in progress has not expired, it is late — a different problem with
    // a different owner, and calling it Expired would hide that nobody has chased it.
    [Theory]
    [InlineData(BackgroundCheckStatus.Requested)]
    [InlineData(BackgroundCheckStatus.InProgress)]
    [InlineData(BackgroundCheckStatus.Withdrawn)]
    public void AnUnconcludedCheckDoesNotExpire(BackgroundCheckStatus stored)
    {
        Assert.Equal(
            stored,
            ProfileRecords.StatusOn(stored, new DateOnly(2026, 3, 1), Today));
    }

    // A check with no expiry keeps whatever it was. A reference does not lapse.
    [Fact]
    public void ACheckWithNoExpiryKeepsItsStatus()
    {
        Assert.Equal(
            BackgroundCheckStatus.Cleared,
            ProfileRecords.StatusOn(BackgroundCheckStatus.Cleared, null, Today));
    }

    // ── qualifications ──────────────────────────────────────────────────────

    // A self-declared qualification is a claim, not evidence. Treating the two alike is
    // how an unqualified hire passes an audit.
    [Fact]
    public void OnlyAVerifiedQualificationCountsAsEvidence()
    {
        Assert.True(ProfileRecords.CountsAsEvidence(QualificationVerification.Verified));
        Assert.False(ProfileRecords.CountsAsEvidence(QualificationVerification.SelfDeclared));
        Assert.False(ProfileRecords.CountsAsEvidence(QualificationVerification.Rejected));
    }
}
