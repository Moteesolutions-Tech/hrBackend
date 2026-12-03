using Motee.Domain.Common;

namespace Motee.Domain.Settings;

// Motee's own invoice to the tenant — the billing history on the account screen.
//
// Not to be confused with an EOR invoice, which is a provider's bill for workers the
// company engages through them. Those are money the tenant owes somebody else; these
// are money the tenant owes us.
//
// Worth being plain: nothing in the product writes these yet, because no payment
// provider is wired in. The shape exists so the screen works and the contract is fixed
// before billing lands.
public enum InvoiceStatus
{
    // Not yet issued to the customer.
    Draft,

    // Issued and unpaid.
    Open,

    Paid,

    // Cancelled before payment. Kept rather than deleted: an invoice that existed and
    // was voided is a fact a customer may ask about.
    Void,

    // Written off.
    Uncollectible,
}

public class SubscriptionInvoice : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // The invoice number as the customer sees it, which is what anybody quotes when
    // querying a charge.
    public required string Number { get; set; }

    // Both ends of the period billed for. "March" is ambiguous across a mid-month plan
    // change, and a billing dispute is always about the dates.
    public DateOnly PeriodStart { get; set; }

    public DateOnly PeriodEnd { get; set; }

    public DateOnly IssuedOn { get; set; }

    public DateOnly? DueOn { get; set; }

    // Minor units, like every other money figure here: 1250 pence, not 12.50. Decimal
    // arithmetic across a rounding boundary is how a total comes to differ from the sum
    // of its lines.
    public long AmountMinor { get; set; }

    public long TaxMinor { get; set; }

    public required string Currency { get; set; }

    public InvoiceStatus Status { get; set; } = InvoiceStatus.Draft;

    public DateOnly? PaidOn { get; set; }

    // The rendered invoice, once something has rendered one. Null until then, and the
    // download says so rather than serving an empty file.
    public Guid? DocumentFileId { get; set; }

    // The provider's own id for the charge, so a row can be reconciled against them
    // without matching on amounts.
    public string? ExternalReference { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public static class SubscriptionInvoices
{
    // What the customer owes on it, net plus tax. Summed rather than stored, so a tax
    // correction cannot leave a total that disagrees with its parts.
    public static long TotalMinor(SubscriptionInvoice invoice) =>
        Math.Max(0, invoice.AmountMinor) + Math.Max(0, invoice.TaxMinor);

    // Whether it is still owed. Draft is not: it has not been issued, so nobody owes it
    // yet — and counting drafts in an outstanding balance is how a customer is chased
    // for a charge they have never seen.
    public static bool IsOutstanding(SubscriptionInvoice invoice) =>
        invoice.Status == InvoiceStatus.Open;

    // Past its due date and still owed. No due date means it is not overdue, which is
    // not the same as not owed.
    public static bool IsOverdue(SubscriptionInvoice invoice, DateOnly asOf) =>
        IsOutstanding(invoice) && invoice.DueOn is DateOnly due && due < asOf;

    // Whether there is a document to hand over. An invoice with no rendered file is not
    // an error — nothing has rendered one yet — but it is not a download either.
    public static bool HasDocument(SubscriptionInvoice invoice) =>
        invoice.DocumentFileId is not null;
}
