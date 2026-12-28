namespace Motee.Application.Tenancy;

// Turns a tenant's stored logo file id into a link a browser can put in an <img>.
//
// An interface rather than a concrete class, which the avatar and approval-attachment
// linkers are not, because one of the five readers — the locale bundle — lives in this
// layer and cannot reach into Infrastructure for it.
public interface ITenantLogoLinker
{
    Task<string?> UrlForAsync(Guid? logoFileId, CancellationToken cancellationToken = default);

    // For the company chooser at sign-in, which renders a logo per company the caller
    // belongs to. One query rather than one per row.
    Task<IReadOnlyDictionary<Guid, string>> UrlsForAsync(
        IEnumerable<Guid?> logoFileIds,
        CancellationToken cancellationToken = default);
}
