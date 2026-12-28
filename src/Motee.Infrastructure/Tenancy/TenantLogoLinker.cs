using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Motee.Application.Exports;
using Motee.Application.Tenancy;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Tenancy;

internal sealed class TenantLogoLinker(
    MoteeDbContext dbContext,
    IFileStorage storage,
    ILogger<TenantLogoLinker> logger) : ITenantLogoLinker
{
    // The same hour an avatar gets. Long enough to read a careers advert or pick a
    // company to sign in to; short enough that a link copied out of devtools stops
    // working.
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    public async Task<string?> UrlForAsync(
        Guid? logoFileId,
        CancellationToken cancellationToken = default)
    {
        if (logoFileId is not Guid fileId)
        {
            return null;
        }

        IReadOnlyDictionary<Guid, string> urls = await UrlsForAsync([fileId], cancellationToken);

        return urls.TryGetValue(fileId, out string? url) ? url : null;
    }

    public async Task<IReadOnlyDictionary<Guid, string>> UrlsForAsync(
        IEnumerable<Guid?> logoFileIds,
        CancellationToken cancellationToken = default)
    {
        List<Guid> wanted = [.. logoFileIds.OfType<Guid>().Distinct()];

        if (wanted.Count == 0)
        {
            return new Dictionary<Guid, string>();
        }

        // Unfiltered on purpose. Two of the five readers resolve a tenant that is not the
        // ambient one — the company chooser runs before any company is current, and the
        // careers page has no caller at all — so the tenant filter would find nothing and
        // every logo would read as missing. Nothing is exposed by it: the caller already
        // holds the id from a tenant row it resolved, and the only thing read here is
        // where the bytes live.
        List<(Guid Id, string Key)> keys = await dbContext.StoredFiles
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(file => wanted.Contains(file.Id))
            .Select(file => new ValueTuple<Guid, string>(file.Id, file.StorageKey))
            .ToListAsync(cancellationToken);

        Dictionary<Guid, string> urls = new(keys.Count);

        foreach ((Guid id, string key) in keys)
        {
            try
            {
                // No download filename: a logo renders in place, and a Content-Disposition
                // of attachment would make the browser save it instead of drawing it.
                urls[id] = await storage.GetDownloadUrlAsync(
                    key, Lifetime, downloadFileName: null, cancellationToken);
            }
            catch (Exception exception)
            {
                // A logo that cannot be linked is a missing image, not a failed request,
                // and none of the five readers is about the logo. /auth/me is the one the
                // whole frontend boots from; the sign-in chooser and the careers advert
                // answer callers who are not signed in. Letting an unconfigured bucket —
                // which refuses by throwing — take any of those down would trade a blank
                // square for a dead page.
                logger.LogWarning(
                    exception, "Could not build a link for the company logo {Key}.", key);
            }
        }

        return urls;
    }
}
