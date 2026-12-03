using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Settings;
using Motee.Domain.Settings;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// The billing history on the account screen.
//
// Worth saying plainly: nothing in the product writes these rows, because no payment
// provider is wired in. The table and the endpoints exist so the screen stops being
// blurred and so the contract is fixed before billing lands — these tests write rows
// directly to prove the read behaves, which is exactly what a provider will do later.
//
// Two rules matter. A draft invoice is ours, not the customer's: one we have not issued
// is one they have never seen, and showing it invites a question about a charge that
// does not exist. And overdue is derived, because an invoice falls overdue with the
// calendar while a stored flag would be true for ever once set.
[Collection(PostgresCollection.Name)]
public class SubscriptionInvoiceTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 30);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Okafor",
            Email = "owner@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "GB",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        return provider;
    }

    private static ISettingsService Settings(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<ISettingsService>();

    private async Task<Guid> InvoiceAsync(
        string number = "INV-0001",
        InvoiceStatus status = InvoiceStatus.Open,
        string issuedOn = "2026-06-01",
        string? dueOn = "2026-06-15",
        long amountMinor = 120_000,
        long taxMinor = 24_000,
        Guid? documentFileId = null)
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.SubscriptionInvoices.Add(new SubscriptionInvoice
        {
            Id = id,
            TenantId = _tenantId,
            Number = number,
            PeriodStart = new DateOnly(2026, 6, 1),
            PeriodEnd = new DateOnly(2026, 6, 30),
            IssuedOn = DateOnly.Parse(issuedOn),
            DueOn = dueOn is null ? null : DateOnly.Parse(dueOn),
            AmountMinor = amountMinor,
            TaxMinor = taxMinor,
            Currency = "GBP",
            Status = status,
            DocumentFileId = documentFileId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return id;
    }

    // ── the honest empty state ──────────────────────────────────────────────

    // A company with no billing history gets an empty list and is told so, rather than
    // an empty table that reads as a fault.
    [SkippableFact]
    public async Task ACompanyWithNoInvoicesIsToldThereAreNone()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.Empty(await Settings(provider).InvoicesAsync());

        SubscriptionView view = await Settings(provider).SubscriptionAsync();

        Assert.False(view.InvoicesAvailable);
    }

    // And once there is one, the same flag says so without another change here. It was
    // a hard-coded false with a comment saying there was no invoice table.
    [SkippableFact]
    public async Task InvoicesBecomeAvailableOnceOneExists()
    {
        ServiceProvider provider = await ArrangeAsync();

        await InvoiceAsync();

        Assert.True((await Settings(provider).SubscriptionAsync()).InvoicesAvailable);
    }

    // ── reading them ────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnInvoiceIsReadBackWithItsTotal()
    {
        ServiceProvider provider = await ArrangeAsync();

        await InvoiceAsync(amountMinor: 120_000, taxMinor: 24_000);

        SubscriptionInvoiceDto invoice = Assert.Single(
            await Settings(provider).InvoicesAsync());

        Assert.Equal("INV-0001", invoice.Number);
        Assert.Equal(120_000, invoice.AmountMinor);
        Assert.Equal(24_000, invoice.TaxMinor);

        // Summed rather than stored, so a tax correction cannot leave a total that
        // disagrees with its parts.
        Assert.Equal(144_000, invoice.TotalMinor);
        Assert.Equal("GBP", invoice.Currency);
    }

    // A draft is ours, not the customer's.
    [SkippableFact]
    public async Task ADraftInvoiceIsNotShownToTheCustomer()
    {
        ServiceProvider provider = await ArrangeAsync();

        await InvoiceAsync(status: InvoiceStatus.Draft);

        Assert.Empty(await Settings(provider).InvoicesAsync());
    }

    // Void and uncollectible are shown: an invoice that existed and was cancelled is a
    // fact a customer may ask about, and hiding it looks like the charge vanished.
    [SkippableFact]
    public async Task AVoidedInvoiceIsStillShown()
    {
        ServiceProvider provider = await ArrangeAsync();

        await InvoiceAsync(status: InvoiceStatus.Void);

        SubscriptionInvoiceDto invoice = Assert.Single(
            await Settings(provider).InvoicesAsync());

        Assert.Equal(InvoiceStatus.Void, invoice.Status);
    }

    // Newest first, which is how anybody reads a billing history.
    [SkippableFact]
    public async Task InvoicesComeBackNewestFirst()
    {
        ServiceProvider provider = await ArrangeAsync();

        await InvoiceAsync(number: "INV-0001", issuedOn: "2026-04-01");
        await InvoiceAsync(number: "INV-0002", issuedOn: "2026-06-01");

        IReadOnlyList<SubscriptionInvoiceDto> invoices =
            await Settings(provider).InvoicesAsync();

        Assert.Equal("INV-0002", invoices[0].Number);
        Assert.Equal("INV-0001", invoices[1].Number);
    }

    // ── overdue ─────────────────────────────────────────────────────────────

    // Derived, because an invoice falls overdue with the calendar and a stored flag
    // would be true for ever once set.
    [SkippableFact]
    public async Task AnUnpaidInvoicePastItsDueDateIsOverdue()
    {
        ServiceProvider provider = await ArrangeAsync();

        await InvoiceAsync(dueOn: "2026-06-15");

        Assert.True(Assert.Single(await Settings(provider).InvoicesAsync()).IsOverdue);
    }

    [SkippableFact]
    public async Task AnInvoiceNotYetDueIsNotOverdue()
    {
        ServiceProvider provider = await ArrangeAsync();

        await InvoiceAsync(dueOn: "2026-07-15");

        Assert.False(Assert.Single(await Settings(provider).InvoicesAsync()).IsOverdue);
    }

    // A paid invoice is not overdue however long ago it was due. Chasing somebody for a
    // charge they have settled is the worst of these failures.
    [SkippableFact]
    public async Task APaidInvoiceIsNeverOverdue()
    {
        ServiceProvider provider = await ArrangeAsync();

        await InvoiceAsync(status: InvoiceStatus.Paid, dueOn: "2026-01-15");

        Assert.False(Assert.Single(await Settings(provider).InvoicesAsync()).IsOverdue);
    }

    // No due date means not overdue, which is not the same as not owed.
    [SkippableFact]
    public async Task AnInvoiceWithNoDueDateIsNotOverdue()
    {
        ServiceProvider provider = await ArrangeAsync();

        await InvoiceAsync(dueOn: null);

        SubscriptionInvoiceDto invoice = Assert.Single(
            await Settings(provider).InvoicesAsync());

        Assert.False(invoice.IsOverdue);
        Assert.Equal(InvoiceStatus.Open, invoice.Status);
    }

    // ── the document ────────────────────────────────────────────────────────

    // Nothing has rendered one yet, so the screen can grey the button rather than offer
    // one that answers not found.
    [SkippableFact]
    public async Task AnInvoiceWithNoRenderedDocumentSaysSo()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = await InvoiceAsync();

        Assert.False(Assert.Single(await Settings(provider).InvoicesAsync()).HasDocument);
        Assert.Null(await Settings(provider).InvoiceDocumentAsync(id));
    }

    [SkippableFact]
    public async Task AnInvoiceWithADocumentHandsBackItsFile()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid fileId = Guid.NewGuid();
        Guid id = await InvoiceAsync(documentFileId: fileId);

        Assert.True(Assert.Single(await Settings(provider).InvoicesAsync()).HasDocument);
        Assert.Equal(fileId, await Settings(provider).InvoiceDocumentAsync(id));
    }

    [SkippableFact]
    public async Task AnInvoiceThatDoesNotExistHasNoDocument()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.Null(await Settings(provider).InvoiceDocumentAsync(Guid.NewGuid()));
    }

    // A draft's document is not downloadable either: the invoice has not been issued.
    [SkippableFact]
    public async Task ADraftsDocumentIsNotDownloadable()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = await InvoiceAsync(
            status: InvoiceStatus.Draft, documentFileId: Guid.NewGuid());

        Assert.Null(await Settings(provider).InvoiceDocumentAsync(id));
    }
}
