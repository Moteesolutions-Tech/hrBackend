using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Files;
using Motee.Application.Recruitment;
using Motee.Domain.Authorization;
using Motee.Domain.Recruitment;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Recruitment;

// HR's side of the offer-letter signature: issuing the link, withdrawing it, and reading
// back what came in.
//
// The candidate's side is PublicOfferSignatureService, which runs with no account at all.
// They are deliberately separate classes rather than one with two entry points: everything
// here is behind the recruitment permission and may read whatever it likes, and nothing
// there may read anything the token did not reach.
internal sealed class OfferSignatureService(
    MoteeDbContext dbContext,
    IRequestContext requestContext,
    IFileUploadService files,
    TimeProvider timeProvider) : IOfferSignatureService
{
    // 32 bytes, URL-safe. The same length the careers link and an employee invitation
    // use, and for the same reason: long enough that nobody finds a live one by walking
    // the space, short enough to sit in a link somebody pastes into an email.
    private const int TokenBytes = 32;

    public async Task<OfferSignatureLinkResult> IssueAsync(
        Guid candidateId,
        Guid offerId,
        CancellationToken cancellationToken = default)
    {
        if (await FindOfferAsync(candidateId, offerId, cancellationToken)
            is not CandidateOffer offer)
        {
            return OfferSignatureLinkResult.Failed(
                await CandidateExistsAsync(candidateId, cancellationToken)
                    ? OfferSignatureResultCode.OfferNotFound
                    : OfferSignatureResultCode.CandidateNotFound);
        }

        // Nothing to sign. Refused before a link is made rather than after it is clicked:
        // a candidate who opens a signing page with no letter on it has no way to tell
        // whether the company forgot the attachment or their browser failed.
        if (offer.AttachmentFileId is null)
        {
            return OfferSignatureLinkResult.Failed(OfferSignatureResultCode.NoLetterAttached);
        }

        if (!Offers.CanRespond(offer.Status))
        {
            return OfferSignatureLinkResult.Failed(OfferSignatureResultCode.OfferClosed);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        // Any outstanding link dies here. Two live links against one offer would mean a
        // corrected letter and the one it replaced could both be signed, and whichever
        // arrived first would be the agreement.
        await RevokeLiveAsync(offer.Id, now, cancellationToken);

        string token = NewToken();

        OfferSignature signature = new()
        {
            Id = Guid.NewGuid(),
            TenantId = offer.TenantId,
            CandidateOfferId = offer.Id,
            TokenHash = Hash(token),
            CreatedAt = now,
            ExpiresAt = OfferSignatures.ExpiresAt(now),
            IssuedByUserId = CurrentUser(),
        };

        dbContext.OfferSignatures.Add(signature);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The candidate signed the outstanding link while this one was being issued.
            // Their signature stands, so the revocation it lost to is dropped and the new
            // link is written on its own — which is what HR asked for, and leaves the
            // signed letter on file beside it.
            //
            // One retry and no loop: the second pass finds nothing live to revoke, so
            // there is nothing left to lose a race with.
            dbContext.ChangeTracker.Clear();

            dbContext.OfferSignatures.Add(signature);

            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return OfferSignatureLinkResult.Ok(
            token, await DescribeAsync(signature, offer, cancellationToken));
    }

    public async Task<IReadOnlyList<OfferSignatureDto>> ForOfferAsync(
        Guid candidateId,
        Guid offerId,
        CancellationToken cancellationToken = default)
    {
        if (await FindOfferAsync(candidateId, offerId, cancellationToken)
            is not CandidateOffer offer)
        {
            return [];
        }

        List<OfferSignature> signatures = await dbContext.OfferSignatures
            .AsNoTracking()
            .Where(signature => signature.CandidateOfferId == offer.Id)
            .OrderByDescending(signature => signature.CreatedAt)
            .ToListAsync(cancellationToken);

        List<OfferSignatureDto> described = [];

        foreach (OfferSignature signature in signatures)
        {
            described.Add(await DescribeAsync(signature, offer, cancellationToken));
        }

        return described;
    }

    public async Task<OfferSignatureResultCode> RevokeAsync(
        Guid candidateId,
        Guid offerId,
        CancellationToken cancellationToken = default)
    {
        if (await FindOfferAsync(candidateId, offerId, cancellationToken)
            is not CandidateOffer offer)
        {
            return await CandidateExistsAsync(candidateId, cancellationToken)
                ? OfferSignatureResultCode.OfferNotFound
                : OfferSignatureResultCode.CandidateNotFound;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        int killed = await RevokeLiveAsync(offer.Id, now, cancellationToken);

        if (killed == 0)
        {
            return OfferSignatureResultCode.NoLiveLink;
        }

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The candidate signed it while this was being withdrawn. Their signature
            // stands — a row that is both signed and revoked tells no screen which to
            // believe — and HR is told there was nothing live left to withdraw, which is
            // the truth: the link had been used.
            dbContext.ChangeTracker.Clear();

            return OfferSignatureResultCode.NoLiveLink;
        }

        return OfferSignatureResultCode.Succeeded;
    }

    // Stamps every outstanding link for this offer as revoked. Does not save — the
    // callers either save straight after or have their own reason to.
    private async Task<int> RevokeLiveAsync(
        Guid offerId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        List<OfferSignature> live = await dbContext.OfferSignatures
            .Where(signature => signature.CandidateOfferId == offerId
                && signature.SignedAt == null
                && signature.RevokedAt == null
                && signature.ExpiresAt > now)
            .ToListAsync(cancellationToken);

        foreach (OfferSignature signature in live)
        {
            signature.RevokedAt = now;
            signature.RevokedByUserId = CurrentUser();
        }

        return live.Count;
    }

    private async Task<OfferSignatureDto> DescribeAsync(
        OfferSignature signature,
        CandidateOffer offer,
        CancellationToken cancellationToken)
    {
        return new OfferSignatureDto
        {
            Id = signature.Id,
            CreatedAt = signature.CreatedAt,
            ExpiresAt = signature.ExpiresAt,
            RevokedAt = signature.RevokedAt,
            Status = OfferSignatures.Evaluate(signature, offer.Status, timeProvider.GetUtcNow()),
            SignedAt = signature.SignedAt,
            SignedAs = signature.SignedAs,
            SignatureFileId = signature.SignatureFileId,
            SignedIpAddress = signature.SignedIpAddress,
            SignedUserAgent = signature.SignedUserAgent,
            SignedFileId = signature.SignedFileId,
            SignedFileHash = signature.SignedFileHash,
            SignedFileStillMatches = await StillMatchesAsync(signature, offer, cancellationToken),
        };
    }

    // Whether the letter on the record is still the one that was signed.
    //
    // This is the question the hash was stored to answer, so it is answered on read
    // rather than left to whoever remembers to compare two hex strings. False means
    // somebody replaced the attachment after signing and the signature no longer covers
    // what anybody looking at the offer would see.
    //
    // Null where there is nothing to compare: an unsigned link, or a signature taken
    // before this was recorded.
    private async Task<bool?> StillMatchesAsync(
        OfferSignature signature,
        CandidateOffer offer,
        CancellationToken cancellationToken)
    {
        if (signature.SignedFileHash is not string signed || signature.SignedFileId is not Guid)
        {
            return null;
        }

        // A different file on the offer is already an answer, and a cheaper one than
        // hashing it.
        if (offer.AttachmentFileId != signature.SignedFileId)
        {
            return false;
        }

        return await HashOfAsync(signature.SignedFileId.Value, cancellationToken) is string current
            && string.Equals(current, signed, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string?> HashOfAsync(Guid fileId, CancellationToken cancellationToken)
    {
        // Viewer.Everything because the permission was already checked at the endpoint,
        // and because the file belongs to a candidate rather than to an employee — there
        // is no reach that covers it.
        FileContent? content = await files.OpenAsync(
            fileId, Viewer.Everything, cancellationToken);

        if (content is null)
        {
            return null;
        }

        await using Stream stream = content.Content;

        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken))
            .ToLowerInvariant();
    }

    private Task<CandidateOffer?> FindOfferAsync(
        Guid candidateId,
        Guid offerId,
        CancellationToken cancellationToken) =>
        dbContext.CandidateOffers
            .AsNoTracking()
            .FirstOrDefaultAsync(
                offer => offer.Id == offerId && offer.CandidateId == candidateId,
                cancellationToken);

    // Only asked when the offer was not found, to tell "no such candidate" from "no such
    // offer on that candidate" — two answers that send HR to different places.
    private Task<bool> CandidateExistsAsync(Guid candidateId, CancellationToken cancellationToken) =>
        dbContext.Candidates.AnyAsync(
            candidate => candidate.Id == candidateId, cancellationToken);

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    internal static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(TokenBytes))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

    internal static string Hash(string raw) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
}
