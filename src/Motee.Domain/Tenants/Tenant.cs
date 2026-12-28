using Motee.Domain.Common;

namespace Motee.Domain.Tenants;

public class Tenant
{
    public Guid Id { get; set; }

    public required string Name { get; set; }

    public required string Slug { get; set; }

    public string Plan { get; set; } = "starter";

    public string Status { get; set; } = "trial";

    public string? Industry { get; set; }

    // Null until setup. Stored as the member name, not the label.
    public CompanySize? CompanySize { get; set; }

    // The domain a tenant's staff addresses share, e.g. "acme.com".
    public string? CompanyEmailDomain { get; set; }

    public string? CompanyPolicies { get; set; }

    // Wizard choices that nothing queries by field. Read and written whole.
    public TenantSettings Settings { get; set; } = new();

    // Jurisdiction. Drives currency, tax and statutory rules for this tenant's
    // employees unless an individual employee is engaged in another country.
    public required CountryCode CountryCode { get; set; }

    // The logo, as the id of the stored file holding it — not a URL.
    //
    // The bucket is private, so the only links that work are signed ones and S3 caps a
    // signature at seven days. A URL in a column is a broken image with a delay on it, so
    // every reader mints its own from this id. The same choice as Employee.AvatarFileId,
    // and the name ends in FileId so the orphan sweep's catalogue query can see it.
    public Guid? LogoFileId { get; set; }

    public string? PrimaryColor { get; set; }

    public string? BillingEmail { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? TrialEndsAt { get; set; }

    // Null until the setup wizard is submitted. Drives whether a returning admin is
    // routed into onboarding or straight to the app.
    public DateTimeOffset? OnboardingCompletedAt { get; set; }
}
