using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Exports;
using Motee.Application.Files;
using Motee.Application.Recruitment;
using Motee.Application.Tenancy;
using Motee.Domain.Files;
using Motee.Domain.Recruitment;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Recruitment;

// Reading and signing an offer letter with no account.
//
// The second door into this product that anybody on the internet may knock on, after the
// careers link, and it follows the same three rules — worth stating once rather than
// re-deriving at each method:
//
//   The token resolves everything. Nothing here takes an id the caller supplies as
//   evidence of which offer, candidate or company it belongs to.
//
//   The query filter is off for the lookup and on for everything after. Finding the link
//   has to cross tenants because there is no current tenant yet; once found, AmbientTenant
//   is set and every later read is scoped like any other.
//
//   The public DTO is built by hand from named fields. An offer carries HR's note and the
//   response note, and the one projection on this path is the place a careless `with`
//   would publish them.
//
// And one rule of its own: the IP address and the browser are read from the request, never
// from the body. Evidence a signer can fill in themselves is not evidence.
internal sealed class PublicOfferSignatureService(
    MoteeDbContext dbContext,
    IFileUploadService files,
    IFileStorage storage,
    IRequestContext requestContext,
    ITenantLogoLinker logos,
    TimeProvider timeProvider) : IPublicOfferSignatureService
{
    // Long enough to read a letter properly before the link in the page goes stale,
    // short enough that one copied out of devtools stops working. The same hour a logo
    // and an avatar get.
    private static readonly TimeSpan LetterLinkLifetime = TimeSpan.FromHours(1);

    public async Task<PublicOfferReadResult> ReadAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        if (await FindAsync(token, cancellationToken) is not OfferSignature signature)
        {
            return PublicOfferReadResult.Failed(PublicOfferOutcome.LinkNotFound);
        }

        using IDisposable scope = AmbientTenant.Use(signature.TenantId);

        if (await LoadAsync(signature, cancellationToken) is not (CandidateOffer offer, Candidate candidate))
        {
            // The offer or the candidate has been deleted behind the link. Reads as a
            // dead link rather than an error, because that is what it is.
            return PublicOfferReadResult.Failed(PublicOfferOutcome.LinkNotFound);
        }

        if (Refusal(signature, offer.Status) is PublicOfferOutcome refused)
        {
            return PublicOfferReadResult.Failed(refused);
        }

        if (await LetterAsync(offer, cancellationToken) is not (string url, string fileName))
        {
            return PublicOfferReadResult.Failed(PublicOfferOutcome.LetterUnavailable);
        }

        Tenant? tenant = await dbContext.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(row => row.Id == signature.TenantId, cancellationToken);

        string? title = await dbContext.Vacancies
            .AsNoTracking()
            .Where(vacancy => vacancy.Id == candidate.VacancyId)
            .Select(vacancy => vacancy.PositionTitle)
            .FirstOrDefaultAsync(cancellationToken);

        return PublicOfferReadResult.Ok(new PublicOfferDto
        {
            CompanyName = tenant?.Name ?? "The company",
            CompanyLogoUrl = await logos.UrlForAsync(tenant?.LogoFileId, cancellationToken),

            // Their own name as the company holds it, so they can see the letter is
            // addressed to the right person before they type theirs.
            CandidateName = $"{candidate.FirstName} {candidate.LastName}".Trim(),
            PositionTitle = title ?? "the role",
            Salary = offer.Salary,
            Currency = offer.Currency,
            StartDate = offer.StartDate,
            LetterUrl = url,
            LetterFileName = fileName,
            ExpiresAt = signature.ExpiresAt,
        });
    }

    public async Task<PublicOfferSignResult> SignAsync(
        string token,
        PublicOfferSignRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await FindAsync(token, cancellationToken) is not OfferSignature signature)
        {
            return PublicOfferSignResult.Failed(PublicOfferOutcome.LinkNotFound);
        }

        using IDisposable scope = AmbientTenant.Use(signature.TenantId);

        if (await LoadAsync(signature, cancellationToken) is not (CandidateOffer offer, Candidate _))
        {
            return PublicOfferSignResult.Failed(PublicOfferOutcome.LinkNotFound);
        }

        if (Refusal(signature, offer.Status) is PublicOfferOutcome refused)
        {
            return PublicOfferSignResult.Failed(refused);
        }

        // Checked before anything is stored. A drawn squiggle with no name beside it is
        // not attributable to anybody, and a signature nobody can attribute is worse than
        // no signature at all — it looks like one.
        if (OfferSignatures.NameAsSigned(request.SignedAs) is not string signedAs)
        {
            return PublicOfferSignResult.Failed(PublicOfferOutcome.NameRequired);
        }

        if (offer.AttachmentFileId is not Guid letterId)
        {
            return PublicOfferSignResult.Failed(PublicOfferOutcome.LetterUnavailable);
        }

        // Hashed before the row is stamped, and the signature refused if the letter has
        // gone. A row claiming somebody signed a document, with no record of which bytes,
        // is the one outcome worse than refusing.
        if (await HashOfAsync(letterId, cancellationToken) is not string letterHash)
        {
            return PublicOfferSignResult.Failed(PublicOfferOutcome.LetterUnavailable);
        }

        Guid? imageId = await StoreImageAsync(request.SignatureImage, offer, cancellationToken);

        DateTimeOffset now = timeProvider.GetUtcNow();

        // Tracked, unlike the lookup: this is the write.
        OfferSignature row = await dbContext.OfferSignatures
            .FirstAsync(candidate => candidate.Id == signature.Id, cancellationToken);

        // Asked again, of the row about to be written rather than of the copy read
        // before the letter was hashed and the drawing stored. Those two take long enough
        // for another request to sign in between, and the check at the top of this method
        // would still be reading its own snapshot from before it happened.
        //
        // The version token below catches the rest — the moment between this read and the
        // save — but it cannot catch this, because a signature committed before this read
        // is already in the version this row was loaded at.
        if (Refusal(row, offer.Status) is PublicOfferOutcome taken)
        {
            dbContext.ChangeTracker.Clear();

            await DiscardAsync(imageId, cancellationToken);

            return PublicOfferSignResult.Failed(taken);
        }

        row.SignedAt = now;
        row.SignedAs = OfferSignatures.Shorten(signedAs, OfferSignatures.LongestSignedAs);
        row.SignatureFileId = imageId;
        row.SignedIpAddress = OfferSignatures.Shorten(
            requestContext.IpAddress, OfferSignatures.LongestIpAddress);
        row.SignedUserAgent = OfferSignatures.Shorten(
            requestContext.UserAgent, OfferSignatures.LongestUserAgent);
        row.SignedFileId = letterId;
        row.SignedFileHash = letterHash;

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Somebody signed this link between the check above and this write. The row
            // carries a version token, so the database refused rather than letting the
            // second signature replace the first — and the first is the one that counts.
            //
            // Re-read for the refusal rather than assuming AlreadySigned: the write could
            // equally have lost to HR withdrawing the link, and sending a candidate to
            // "you have already signed" when the offer was pulled is the wrong screen.
            dbContext.ChangeTracker.Clear();

            await DiscardAsync(imageId, cancellationToken);

            return PublicOfferSignResult.Failed(
                await RefusalNowAsync(signature.Id, offer.Status, cancellationToken));
        }

        // The offer's own status is deliberately left alone. Signing a letter is not the
        // same act as accepting the job, and HR records the answer themselves — the
        // frontend keeps "Record their answer" as a separate step, and a signature that
        // silently moved a candidate to accepted would make that step a lie.
        return PublicOfferSignResult.Ok(now);
    }

    // Why the write lost, read fresh. Falls back to AlreadySigned rather than to a dead
    // link: something took this row, and the row is gone from under us only if the offer
    // was deleted outright, which the caller has already ruled out.
    private async Task<PublicOfferOutcome> RefusalNowAsync(
        Guid signatureId,
        OfferStatus offer,
        CancellationToken cancellationToken)
    {
        OfferSignature? current = await dbContext.OfferSignatures
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == signatureId, cancellationToken);

        return current is null
            ? PublicOfferOutcome.AlreadySigned
            : Refusal(current, offer) ?? PublicOfferOutcome.AlreadySigned;
    }

    // The signature image stored for a signature that did not happen. Left behind it is
    // a stranger's handwriting filed against somebody else's offer, so it goes with the
    // attempt that produced it.
    private async Task DiscardAsync(Guid? imageId, CancellationToken cancellationToken)
    {
        if (imageId is Guid id)
        {
            await files.DeleteAsync(id, Domain.Authorization.Viewer.Everything, cancellationToken);
        }
    }

    // Why the link does not work, or null when it does.
    //
    // One translation of the domain's outcome, used by both methods, so the read and the
    // write cannot disagree about whether a link is live.
    private PublicOfferOutcome? Refusal(OfferSignature signature, OfferStatus offer) =>
        OfferSignatures.Evaluate(signature, offer, timeProvider.GetUtcNow()) switch
        {
            OfferSignatureOutcome.Valid => null,
            OfferSignatureOutcome.Consumed => PublicOfferOutcome.AlreadySigned,
            OfferSignatureOutcome.Revoked => PublicOfferOutcome.Revoked,
            OfferSignatureOutcome.OfferClosed => PublicOfferOutcome.OfferClosed,
            _ => PublicOfferOutcome.Expired,
        };

    private async Task<(CandidateOffer Offer, Candidate Candidate)?> LoadAsync(
        OfferSignature signature,
        CancellationToken cancellationToken)
    {
        CandidateOffer? offer = await dbContext.CandidateOffers
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == signature.CandidateOfferId, cancellationToken);

        if (offer is null)
        {
            return null;
        }

        Candidate? candidate = await dbContext.Candidates
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == offer.CandidateId, cancellationToken);

        return candidate is null ? null : (offer, candidate);
    }

    private async Task<(string Url, string FileName)?> LetterAsync(
        CandidateOffer offer,
        CancellationToken cancellationToken)
    {
        if (offer.AttachmentFileId is not Guid fileId)
        {
            return null;
        }

        var file = await dbContext.StoredFiles
            .AsNoTracking()
            .Where(row => row.Id == fileId)
            .Select(row => new { row.StorageKey, row.FileName })
            .FirstOrDefaultAsync(cancellationToken);

        if (file is null)
        {
            return null;
        }

        return (
            await storage.GetDownloadUrlAsync(
                file.StorageKey, LetterLinkLifetime, file.FileName, cancellationToken),
            file.FileName);
    }

    private async Task<string?> HashOfAsync(Guid fileId, CancellationToken cancellationToken)
    {
        // Viewer.Everything because there is no viewer at all on this path. The token
        // already decided what is reachable, and the file id came off the offer the token
        // resolved rather than from the caller.
        FileContent? content = await files.OpenAsync(
            fileId, Domain.Authorization.Viewer.Everything, cancellationToken);

        if (content is null)
        {
            return null;
        }

        await using Stream stream = content.Content;

        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken))
            .ToLowerInvariant();
    }

    // The drawn signature, if there is one.
    //
    // A failed image never fails the signing. The typed name is the signature; the picture
    // is corroboration, and losing a candidate's acceptance because a canvas produced
    // something FilePolicy would not take is the wrong trade.
    private async Task<Guid?> StoreImageAsync(
        string? image,
        CandidateOffer offer,
        CancellationToken cancellationToken)
    {
        if (Decode(image) is not byte[] bytes || bytes.Length == 0)
        {
            return null;
        }

        using MemoryStream content = new(bytes);

        FileUploadResult stored = await files.UploadAsync(
            new FileUpload
            {
                // PNG only and a megabyte — see FilePolicy. The canvas hands over a PNG,
                // so anything else arriving here is not the page we published.
                Purpose = FilePurpose.OfferSignature,

                // Owned by the offer, which is what makes the id checkable later.
                OwnerId = offer.Id,
                FileName = "signature.png",
                ContentType = "image/png",
                Content = content,
                SizeBytes = bytes.Length,
            },
            cancellationToken);

        return stored.File?.Id;
    }

    // Accepts both what the canvas produces — "data:image/png;base64,…" — and the bare
    // base64 behind it, because a client that strips the prefix is not wrong.
    private static byte[]? Decode(string? image)
    {
        if (string.IsNullOrWhiteSpace(image))
        {
            return null;
        }

        int comma = image.IndexOf(',', StringComparison.Ordinal);

        string payload = image.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma > 0
            ? image[(comma + 1)..]
            : image;

        byte[] buffer = new byte[((payload.Length * 3) + 3) / 4];

        return Convert.TryFromBase64String(payload, buffer, out int written)
            ? buffer[..written]
            : null;
    }

    // IgnoreQueryFilters because there is no current tenant yet — resolving one is what
    // this call is for. Everything after it runs inside AmbientTenant.
    private Task<OfferSignature?> FindAsync(string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return Task.FromResult<OfferSignature?>(null);
        }

        string hash = OfferSignatureService.Hash(token);

        return dbContext.OfferSignatures
            .AsNoTracking()
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(signature => signature.TokenHash == hash, cancellationToken);
    }
}
