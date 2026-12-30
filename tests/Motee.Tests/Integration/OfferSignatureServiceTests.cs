using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Files;
using Motee.Application.Organisation;
using Motee.Application.Recruitment;
using Motee.Domain.Authorization;
using Motee.Domain.Files;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;
using Motee.Infrastructure.Persistence;
using Motee.Infrastructure.Recruitment;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// C2 — signing an offer letter through a token-only link, with no account.
//
// The second anonymous door into the product after the careers link, so most of this file
// is about what the token does and does not reach: a link from one company must reach
// nothing at another, the offer's internal note must never come back through it, and the
// link has to stop working the moment it is used.
//
// The rest is about the evidence. A member of staff signing something has a session behind
// them that says who they were and that they were signed in; a candidate has none of that,
// so the row has to carry its own — the typed name, the address, the browser, and the hash
// of the letter as it stood. A signature nobody can check is a tick in a box.
[Collection(PostgresCollection.Name)]
public class OfferSignatureServiceTests(PostgresFixture fixture)
{
    private readonly MovableClock _clock = new(
        new DateTimeOffset(new DateTime(2026, 6, 30, 9, 0, 0, DateTimeKind.Utc)));

    private Guid _tenantId;
    private Guid _vacancyId;
    private Guid _candidateId;
    private Guid _offerId;
    private Guid _letterFileId;

    private const string LetterText = "Dear Bola, we are pleased to offer you the role.";

    // A real PDF header in front of the text. FilePolicy checks the first bytes against
    // the declared type, so a letter that is only text is refused before it is stored —
    // which is the policy working, and the reason the fixture has to produce something
    // that looks like what it claims to be.
    private static byte[] Letter(string body) =>
        Encoding.UTF8.GetBytes("%PDF-1.4\n" + body);

    private async Task<ServiceProvider> ArrangeAsync(bool withLetter = true)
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

        Guid departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _vacancyId = Guid.NewGuid();
        _candidateId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Vacancies.Add(new Vacancy
            {
                Id = _vacancyId,
                TenantId = _tenantId,
                Reference = "REQ-2026-00001",
                PositionTitle = "Staff Engineer",
                DepartmentId = departmentId,
                EmploymentType = EmploymentType.FullTime,
                Status = VacancyStatus.Open,
                Openings = 1,
                Location = "Lagos",

                // Set so the tests below can prove it never reaches the candidate.
                InternalNote = "Backfilling Chidi before he leaves.",
                BudgetEstimate = 15_000_000m,
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow(),
            });

            seed.Candidates.Add(new Candidate
            {
                Id = _candidateId,
                TenantId = _tenantId,
                VacancyId = _vacancyId,
                FirstName = "Bola",
                LastName = "Adeyemi",
                Email = "bola@example.com",
                Stage = CandidateStage.Offer,
                AppliedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow(),
            });

            await seed.SaveChangesAsync();
        }

        _letterFileId = withLetter ? await StoreLetterAsync(provider, LetterText) : Guid.Empty;

        _offerId = (await Resolve<ICandidateService>(provider).SendOfferAsync(
            _candidateId,
            new OfferRequest
            {
                Salary = 11_000_000m,
                Currency = "NGN",
                StartDate = new DateOnly(2026, 9, 1),

                // HR's own note. Proved below never to reach the candidate.
                Notes = "Stretching the band by 8% to land this one.",
                AttachmentFileId = withLetter ? _letterFileId : null,
            }))
            .Candidate!.Offers[0].Id;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IOfferSignatureService Hr(ServiceProvider provider) =>
        Resolve<IOfferSignatureService>(provider);

    private static IPublicOfferSignatureService Candidates(ServiceProvider provider) =>
        Resolve<IPublicOfferSignatureService>(provider);

    private async Task<Guid> StoreLetterAsync(ServiceProvider provider, string text)
    {
        using MemoryStream content = new(Letter(text));

        FileUploadResult stored = await Resolve<IFileUploadService>(provider).UploadAsync(
            new FileUpload
            {
                Purpose = FilePurpose.CandidateDocument,
                OwnerId = _vacancyId,
                FileName = "offer-letter.pdf",
                ContentType = "application/pdf",
                Content = content,
                SizeBytes = content.Length,
            });

        Assert.True(stored.Succeeded, stored.Rejection.ToString());

        return stored.File!.Id;
    }

    private async Task<string> LinkAsync(ServiceProvider provider)
    {
        OfferSignatureLinkResult issued = await Hr(provider).IssueAsync(_candidateId, _offerId);

        Assert.True(issued.Succeeded, issued.Outcome.ToString());

        return issued.Token!;
    }

    private async Task AnswerAsync(ServiceProvider provider, OfferStatus status) =>
        await Resolve<ICandidateService>(provider).RespondToOfferAsync(
            _candidateId, _offerId, new OfferResponseRequest { Status = status });

    // The hash of exactly what was stored, header and all, because that is what the
    // service hashes and what the evidence has to be checkable against.
    private static string Sha256Of(string text) =>
        Convert.ToHexString(SHA256.HashData(Letter(text))).ToLowerInvariant();

    private static PublicOfferSignRequest Signing(
        string name = "Bola Adeyemi",
        string? image = null) => new() { SignedAs = name, SignatureImage = image };

    // A one-pixel PNG, base64, as the signing canvas would hand it over.
    private const string PngDataUrl =
        "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4"
        + "2mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    // ── issuing ──────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task IssuingALinkGivesTheRawTokenExactlyOnce()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        OfferSignatureLinkResult issued = await Hr(provider).IssueAsync(_candidateId, _offerId);

        Assert.True(issued.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(issued.Token));
        Assert.Equal(OfferSignatureOutcome.Valid, issued.Link!.Status);
        Assert.Null(issued.Link.SignedAt);

        // And never again. The list is what HR reads afterwards, and it carries no token:
        // anybody who can read the recruitment module could otherwise sign on a
        // candidate's behalf.
        IReadOnlyList<OfferSignatureDto> listed =
            await Hr(provider).ForOfferAsync(_candidateId, _offerId);

        Assert.Single(listed);
        Assert.Equal(issued.Link.Id, listed[0].Id);
    }

    // Only the hash is kept, so a dump of this table cannot be used to sign anybody's
    // offer. The check is on the stored value, not on the DTO, because the DTO simply
    // does not have the field.
    [SkippableFact]
    public async Task OnlyTheHashOfTheTokenIsStored()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        OfferSignature stored = await context.OfferSignatures.FirstAsync();

        Assert.NotEqual(token, stored.TokenHash);
        Assert.Equal(OfferSignatures.HashLength, stored.TokenHash.Length);
        Assert.DoesNotContain(token, stored.TokenHash, StringComparison.Ordinal);
    }

    // Two live links against one offer would mean a corrected letter and the one it
    // replaced could both be signed, and whichever arrived first would be the agreement.
    [SkippableFact]
    public async Task IssuingASecondLinkKillsTheFirst()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string first = await LinkAsync(provider);
        string second = await LinkAsync(provider);

        Assert.Equal(
            PublicOfferOutcome.Revoked,
            (await Candidates(provider).ReadAsync(first)).Outcome);

        Assert.True((await Candidates(provider).ReadAsync(second)).Succeeded);
    }

    // Refused before a link exists rather than after it is clicked: a candidate who opens
    // a signing page with no letter on it cannot tell a forgotten attachment from a broken
    // browser.
    [SkippableFact]
    public async Task AnOfferWithNoLetterCannotBeSentForSignature()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync(withLetter: false);

        Assert.Equal(
            OfferSignatureResultCode.NoLetterAttached,
            (await Hr(provider).IssueAsync(_candidateId, _offerId)).Outcome);
    }

    [SkippableFact]
    public async Task AnOfferThatHasBeenAnsweredCannotBeSentForSignature()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AnswerAsync(provider, OfferStatus.Withdrawn);

        Assert.Equal(
            OfferSignatureResultCode.OfferClosed,
            (await Hr(provider).IssueAsync(_candidateId, _offerId)).Outcome);
    }

    // Told apart because they send HR to different places: one is a bad link on a card,
    // the other is an offer that was deleted.
    [SkippableFact]
    public async Task AnUnknownCandidateAndAnUnknownOfferAreDifferentAnswers()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            OfferSignatureResultCode.CandidateNotFound,
            (await Hr(provider).IssueAsync(Guid.NewGuid(), _offerId)).Outcome);

        Assert.Equal(
            OfferSignatureResultCode.OfferNotFound,
            (await Hr(provider).IssueAsync(_candidateId, Guid.NewGuid())).Outcome);
    }

    // ── withdrawing ──────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task WithdrawingALinkStopsItOpening()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        Assert.Equal(
            OfferSignatureResultCode.Succeeded,
            await Hr(provider).RevokeAsync(_candidateId, _offerId));

        Assert.Equal(
            PublicOfferOutcome.Revoked,
            (await Candidates(provider).ReadAsync(token)).Outcome);
    }

    // Not a refusal. The caller asked for there to be no live link and there is none, so
    // the request succeeded — but the screen must not claim an email was invalidated.
    [SkippableFact]
    public async Task WithdrawingWhenThereIsNoLinkSaysSo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            OfferSignatureResultCode.NoLiveLink,
            await Hr(provider).RevokeAsync(_candidateId, _offerId));
    }

    // ── what the candidate reads ─────────────────────────────────────────────

    [SkippableFact]
    public async Task TheCandidateReadsTheirOwnLetterAndNothingElse()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        PublicOfferDto offer = (await Candidates(provider).ReadAsync(token)).Offer!;

        Assert.Equal("Acme Corporation", offer.CompanyName);
        Assert.Equal("Bola Adeyemi", offer.CandidateName);
        Assert.Equal("Staff Engineer", offer.PositionTitle);
        Assert.Equal(11_000_000m, offer.Salary);
        Assert.Equal("NGN", offer.Currency);
        Assert.Equal(new DateOnly(2026, 9, 1), offer.StartDate);
        Assert.Equal("offer-letter.pdf", offer.LetterFileName);
        Assert.False(string.IsNullOrWhiteSpace(offer.LetterUrl));
    }

    // The reason PublicOfferDto exists at all. HR's note on the offer and the requisition's
    // internal note and budget are the company's own business, and one careless projection
    // on this path puts them on the open internet.
    [SkippableFact]
    public async Task NothingInternalComesBackThroughTheLink()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        string body = System.Text.Json.JsonSerializer.Serialize(
            (await Candidates(provider).ReadAsync(token)).Offer);

        Assert.DoesNotContain("Stretching the band", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Backfilling Chidi", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("15000000", body, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task AnUnknownTokenReadsAsADeadLink()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            PublicOfferOutcome.LinkNotFound,
            (await Candidates(provider).ReadAsync("not-a-token")).Outcome);

        Assert.Equal(
            PublicOfferOutcome.LinkNotFound,
            (await Candidates(provider).ReadAsync("")).Outcome);
    }

    // ── signing ──────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task SigningRecordsTheNameTheTimeAndTheLetterItCovered()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        PublicOfferSignResult signed = await Candidates(provider).SignAsync(token, Signing());

        Assert.True(signed.Succeeded, signed.Outcome.ToString());
        Assert.Equal(_clock.GetUtcNow(), signed.SignedAt);

        OfferSignatureDto record =
            (await Hr(provider).ForOfferAsync(_candidateId, _offerId))[0];

        Assert.Equal("Bola Adeyemi", record.SignedAs);
        Assert.Equal(_clock.GetUtcNow(), record.SignedAt);
        Assert.Equal(_letterFileId, record.SignedFileId);
        Assert.Equal(Sha256Of(LetterText), record.SignedFileHash);
        Assert.Equal(OfferSignatureOutcome.Consumed, record.Status);
        Assert.True(record.SignedFileStillMatches);
    }

    // The name is stored as typed, not corrected to the spelling on the candidate record.
    // Correcting it would be the company signing on the candidate's behalf.
    [SkippableFact]
    public async Task TheNameIsStoredAsTypedAndTrimmed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await Candidates(provider).SignAsync(token, Signing("  bola a. adeyemi  "));

        Assert.Equal(
            "bola a. adeyemi",
            (await Hr(provider).ForOfferAsync(_candidateId, _offerId))[0].SignedAs);
    }

    // A squiggle with no name beside it is not attributable to anybody, and a signature
    // nobody can attribute is worse than none — it looks like one.
    [SkippableFact]
    public async Task ADrawingWithNoTypedNameIsNotASignature()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        Assert.Equal(
            PublicOfferOutcome.NameRequired,
            (await Candidates(provider).SignAsync(
                token, Signing("   ", PngDataUrl))).Outcome);

        // And nothing was stored, so the link still works.
        Assert.True((await Candidates(provider).ReadAsync(token)).Succeeded);
    }

    [SkippableFact]
    public async Task ADrawnSignatureIsStoredAsAFile()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await Candidates(provider).SignAsync(token, Signing(image: PngDataUrl));

        Guid fileId = (await Hr(provider).ForOfferAsync(_candidateId, _offerId))[0]
            .SignatureFileId!.Value;

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        StoredFile file = await context.StoredFiles.FirstAsync(row => row.Id == fileId);

        Assert.Equal(FilePurpose.OfferSignature, file.Purpose);
        Assert.Equal(_offerId, file.OwnerId);
        Assert.Equal("image/png", file.ContentType);
    }

    // A typed name is a signature. Losing a candidate's acceptance because no trackpad was
    // to hand is the wrong trade.
    [SkippableFact]
    public async Task ATypedNameAloneIsEnough()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        Assert.True((await Candidates(provider).SignAsync(token, Signing())).Succeeded);

        Assert.Null((await Hr(provider).ForOfferAsync(_candidateId, _offerId))[0]
            .SignatureFileId);
    }

    // ── works once ───────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ALinkCannotBeSignedTwice()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await Candidates(provider).SignAsync(token, Signing());

        Assert.Equal(
            PublicOfferOutcome.AlreadySigned,
            (await Candidates(provider).SignAsync(token, Signing("Someone Else"))).Outcome);

        // And the first signature stands. A second attempt must not overwrite the name on
        // the one that counted.
        Assert.Equal(
            "Bola Adeyemi",
            (await Hr(provider).ForOfferAsync(_candidateId, _offerId))[0].SignedAs);
    }

    // Reopening the email afterwards must say "you have signed", not "this expired" — the
    // second sends somebody back to HR asking for a link nobody should issue.
    [SkippableFact]
    public async Task ReadingAfterSigningSaysItIsSigned()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await Candidates(provider).SignAsync(token, Signing());

        Assert.Equal(
            PublicOfferOutcome.AlreadySigned,
            (await Candidates(provider).ReadAsync(token)).Outcome);
    }

    // ── expiry ───────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ALinkStopsWorkingAfterAFortnight()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        _clock.Advance(TimeSpan.FromDays(13));

        Assert.True((await Candidates(provider).ReadAsync(token)).Succeeded);

        _clock.Advance(TimeSpan.FromDays(2));

        Assert.Equal(
            PublicOfferOutcome.Expired,
            (await Candidates(provider).ReadAsync(token)).Outcome);

        Assert.Equal(
            PublicOfferOutcome.Expired,
            (await Candidates(provider).SignAsync(token, Signing())).Outcome);
    }

    // ── the offer behind the link ────────────────────────────────────────────

    // The fault this exists to prevent. A withdrawn letter that can still be signed
    // produces a signature that looks like an agreement neither side has.
    [SkippableFact]
    public async Task AWithdrawnOfferCannotBeSigned()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await AnswerAsync(provider, OfferStatus.Withdrawn);

        Assert.Equal(
            PublicOfferOutcome.OfferClosed,
            (await Candidates(provider).ReadAsync(token)).Outcome);

        Assert.Equal(
            PublicOfferOutcome.OfferClosed,
            (await Candidates(provider).SignAsync(token, Signing())).Outcome);
    }

    // Signing is not accepting. The frontend keeps "Record their answer" as a separate
    // step, and a signature that silently moved the candidate to accepted would make that
    // step a lie about who decided.
    [SkippableFact]
    public async Task SigningDoesNotAnswerTheOfferOnTheCandidatesBehalf()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await Candidates(provider).SignAsync(token, Signing());

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        CandidateOffer offer = await context.CandidateOffers.FirstAsync();

        Assert.Equal(OfferStatus.Sent, offer.Status);
        Assert.Null(offer.RespondedAt);
    }

    // ── the hash is the point ────────────────────────────────────────────────

    // Why the hash is stored rather than only the file id. HR can replace the attachment
    // on an offer, and without this the record would claim the candidate signed a letter
    // they never saw.
    [SkippableFact]
    public async Task ReplacingTheLetterAfterSigningIsVisible()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await Candidates(provider).SignAsync(token, Signing());

        Guid replacement = await StoreLetterAsync(
            provider, "Dear Bola, the salary is actually rather lower.");

        await using (MoteeDbContext edit = fixture.CreateContext(_tenantId))
        {
            CandidateOffer offer = await edit.CandidateOffers.FirstAsync();
            offer.AttachmentFileId = replacement;
            await edit.SaveChangesAsync();
        }

        OfferSignatureDto record =
            (await Hr(provider).ForOfferAsync(_candidateId, _offerId))[0];

        Assert.False(record.SignedFileStillMatches);

        // And the record still says which bytes were signed, which is what makes the
        // disagreement checkable rather than merely suspicious.
        Assert.Equal(_letterFileId, record.SignedFileId);
        Assert.Equal(Sha256Of(LetterText), record.SignedFileHash);
    }

    [SkippableFact]
    public async Task AnUnsignedLinkHasNothingToCompare()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await LinkAsync(provider);

        Assert.Null((await Hr(provider).ForOfferAsync(_candidateId, _offerId))[0]
            .SignedFileStillMatches);
    }

    // ── the token resolves the company, and nothing else does ────────────────

    // The rule that holds this door shut, and the one a candidate's whole experience
    // rests on: there is no session, no tenant claim and nothing in the request but the
    // token. Reading with no current company at all is what production looks like — the
    // controller is AllowAnonymous — so if the service stopped making the tenant ambient,
    // every real candidate would see a dead link while every test with a tenant set
    // carried on passing.
    [SkippableFact]
    public async Task TheTokenResolvesTheCompanyWithNoSessionAtAll()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        // A second company exists, so "it found the only one" is not the explanation.
        await RivalAsync();

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = null;

        PublicOfferDto offer = (await Candidates(provider).ReadAsync(token)).Offer!;

        Assert.Equal("Acme Corporation", offer.CompanyName);
        Assert.Equal("Bola Adeyemi", offer.CandidateName);
        Assert.Equal("Staff Engineer", offer.PositionTitle);

        // And signing works from the same nowhere, which is where it actually happens.
        Assert.True((await Candidates(provider).SignAsync(token, Signing())).Succeeded);
    }

    // HR at another company cannot reach any of it through the authenticated side,
    // because neither the candidate nor the offer is theirs.
    [SkippableFact]
    public async Task AnotherCompanysHrSeesNoneOfThis()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await LinkAsync(provider);

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId =
            await RivalAsync();

        Assert.Empty(await Hr(provider).ForOfferAsync(_candidateId, _offerId));

        Assert.Equal(
            OfferSignatureResultCode.CandidateNotFound,
            (await Hr(provider).IssueAsync(_candidateId, _offerId)).Outcome);

        Assert.Equal(
            OfferSignatureResultCode.CandidateNotFound,
            await Hr(provider).RevokeAsync(_candidateId, _offerId));
    }

    // The signing rows are tenant-scoped like everything else, so a second company reading
    // the table directly sees none of them either.
    [SkippableFact]
    public async Task AnotherCompanyCannotSeeTheSignatureRows()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Candidates(provider).SignAsync(await LinkAsync(provider), Signing());

        await using MoteeDbContext context = fixture.CreateContext(await RivalAsync());

        Assert.False(await context.OfferSignatures.AnyAsync());
    }

    private async Task<Guid> RivalAsync() =>
        (await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Chidi",
            LastName = "Nwosu",
            Email = "chidi@rival.com",
            CompanyName = "Rival Limited",
            Password = "correct-horse",
            CountryCode = "NG",
        })).TenantId;

    // ── B27: two signatures on one link ──────────────────────────────────────
    //
    // ALinkCannotBeSignedTwice above covers the sequential case, which always worked:
    // the second call reads SignedAt and refuses. What it does not cover is the window
    // inside one call. SignAsync reads the row, then hashes the letter and stores the
    // drawn image — both slow — and only then writes. Two requests arriving together
    // both passed the check against their own stale snapshot, and the second write
    // replaced the first signature: its name, its address, its browser, and the hash of
    // the document that person actually agreed to.
    //
    // That is the one row in the product that exists to be evidence, so the write has to
    // be the thing that decides, not a check taken some moments earlier.

    // The guard has to be in the model, not merely in the configuration.
    //
    // This is here because it already happened: declared as a shadow property named xmin
    // and then marked a concurrency token, it was dropped from the model without a word.
    // Everything still built, the configuration still read as though the check was there,
    // and the only symptom was two signatures on one link — which is the bug it was added
    // to stop. A guard that is absent looks exactly like one that is present until the
    // moment it is needed.
    [SkippableFact]
    public async Task TheSignatureRowCarriesAConcurrencyGuard()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        Assert.Contains(
            context.Model.FindEntityType(typeof(OfferSignature))!.GetProperties(),
            property => property.IsConcurrencyToken);
    }

    // Deterministic rather than hopeful. The hook fires while SignAsync is hashing the
    // letter — after it has read the row, before it writes — and commits a competing
    // signature from another connection, which is exactly the interleaving a second
    // candidate on the same link produces.
    [SkippableFact]
    public async Task ASignatureCommittedMidWriteIsNotOverwritten()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        bool raced = false;

        IPublicOfferSignatureService racing = Racing(provider, async () =>
        {
            if (raced)
            {
                return;
            }

            raced = true;

            await StampAsync("Ada First");
        });

        PublicOfferSignResult second = await racing.SignAsync(token, Signing("Bola Second"));

        // The hook has to have fired, or this test proves nothing.
        Assert.True(raced, "The competing signature was never committed.");

        Assert.Equal(PublicOfferOutcome.AlreadySigned, second.Outcome);

        // And the signature that got there first is the one on file, untouched.
        Assert.Equal(
            "Ada First",
            (await Hr(provider).ForOfferAsync(_candidateId, _offerId))[0].SignedAs);
    }

    // The same thing without the hook, under real concurrency. Weaker evidence than the
    // test above — it could pass by luck — but it is the only one that exercises two
    // genuine connections racing, and it would have caught this as a flake.
    [SkippableFact]
    public async Task SigningInParallelLeavesExactlyOneSignature()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        // Each on its own scope, so each has its own context and change tracker.
        PublicOfferSignResult[] results = await Task.WhenAll(
            Enumerable.Range(0, 4).Select(index => Task.Run(() =>
                Candidates(provider).SignAsync(token, Signing($"Signer {index}")))));

        Assert.Single(results, result => result.Succeeded);

        Assert.All(
            results.Where(result => !result.Succeeded),
            result => Assert.Equal(PublicOfferOutcome.AlreadySigned, result.Outcome));

        // One row, one name, and the name belongs to whoever won.
        OfferSignatureDto stored =
            Assert.Single(await Hr(provider).ForOfferAsync(_candidateId, _offerId));

        Assert.StartsWith("Signer ", stored.SignedAs, StringComparison.Ordinal);
    }

    // The sibling race, which nobody reported: HR withdrawing the link in the moment the
    // candidate signs it. Withdrawing a signed letter would leave a row that is both
    // signed and revoked, and no screen knows which of those to believe.
    [SkippableFact]
    public async Task WithdrawingALinkThatHasJustBeenSignedIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        // Loaded by the revoke path, which reads every live link for the offer, and then
        // signed from another connection before it saves.
        IOfferSignatureService hr = Hr(provider);

        await using MoteeDbContext held = fixture.CreateContext(_tenantId);

        OfferSignature tracked = await held.OfferSignatures.FirstAsync();

        PublicOfferSignResult signed =
            await Candidates(provider).SignAsync(token, Signing("Bola Adeyemi"));

        Assert.True(signed.Succeeded, signed.Outcome.ToString());

        tracked.RevokedAt = _clock.GetUtcNow();

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(
            () => held.SaveChangesAsync());

        // Through the service, the same race reads as "there was nothing live to
        // withdraw", which is the truth: the link had been used.
        Assert.Equal(
            OfferSignatureResultCode.NoLiveLink,
            await hr.RevokeAsync(_candidateId, _offerId));

        // Signed, not revoked.
        OfferSignatureDto stored =
            Assert.Single(await hr.ForOfferAsync(_candidateId, _offerId));

        Assert.Equal(OfferSignatureOutcome.Consumed, stored.Status);
    }

    // Stamps the row from another connection, as a competing request would. Direct
    // rather than through the service, because the point is to land a committed write
    // inside somebody else's window, and the service is what is being tested.
    private async Task StampAsync(string name)
    {
        await using MoteeDbContext competitor = fixture.CreateContext(_tenantId);

        OfferSignature row = await competitor.OfferSignatures.FirstAsync();

        row.SignedAt = _clock.GetUtcNow();
        row.SignedAs = name;

        await competitor.SaveChangesAsync();
    }

    // The service with one dependency swapped: the file reader it uses to hash the
    // letter. Built by hand rather than through the container because the fixture runs
    // its configure hook before AddInfrastructure, so a registration here would be
    // replaced by the real one.
    private static IPublicOfferSignatureService Racing(
        ServiceProvider provider,
        Func<Task> onRead)
    {
        IServiceProvider scope = provider.CreateScope().ServiceProvider;

        return ActivatorUtilities.CreateInstance<PublicOfferSignatureService>(
            scope,
            new RaceHook(scope.GetRequiredService<IFileUploadService>(), onRead));
    }

    // Runs a callback the first time the letter is read, then delegates. Everything else
    // passes straight through: this is a seam, not a stub.
    private sealed class RaceHook(IFileUploadService inner, Func<Task> onRead)
        : IFileUploadService
    {
        public Task<FileUploadResult> UploadAsync(
            FileUpload upload,
            CancellationToken cancellationToken = default) =>
            inner.UploadAsync(upload, cancellationToken);

        public Task<StoredFileDto?> GetAsync(
            Guid id,
            Viewer viewer,
            CancellationToken cancellationToken = default) =>
            inner.GetAsync(id, viewer, cancellationToken);

        public Task<IReadOnlyList<StoredFileDto>> ListAsync(
            FilePurpose purpose,
            Guid? ownerId,
            Viewer viewer,
            CancellationToken cancellationToken = default) =>
            inner.ListAsync(purpose, ownerId, viewer, cancellationToken);

        public async Task<FileContent?> OpenAsync(
            Guid id,
            Viewer viewer,
            CancellationToken cancellationToken = default)
        {
            await onRead();

            return await inner.OpenAsync(id, viewer, cancellationToken);
        }

        public Task<bool> DeleteAsync(
            Guid id,
            Viewer viewer,
            CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(id, viewer, cancellationToken);
    }
}
