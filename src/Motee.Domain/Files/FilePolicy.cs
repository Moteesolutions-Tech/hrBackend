namespace Motee.Domain.Files;

// What the file is for. Decides what may be uploaded and how large — a company logo
// and a signed contract are not the same risk.
public enum FilePurpose
{
    CompanyLogo,
    EmployeeAvatar,
    EmployeeDocument,

    // The company's own filing — a handbook, a policy, a form everybody fills in.
    // Distinct from EmployeeDocument, which belongs to one person: this is the
    // staff handbook, not Bola's contract, and the two are read by different
    // people under different rules.
    CompanyDocument,

    // Evidence attached to an approval: a fit note, a signed contract, a receipt. Owned
    // by the approval rather than by a person — the same file can be the reason a
    // request was granted, and it belongs with that decision.
    ApprovalAttachment,

    // A rollout document hung off a project: a charter, a data-migration
    // mapping, a UAT plan. Owned by the project rather than by a person, and
    // read by whoever is on the project rather than under the document
    // library's sharing rules.
    ProjectDocument,

    // Evidence on an employee-relations case: a statement, a photograph of a
    // rota, an email thread. Owned by the case, and read only by the people the
    // case's confidentiality level allows.
    CaseEvidence,

    // A certificate of incorporation or a tax registration letter, attached to
    // the company's verification.
    //
    // Its own purpose rather than a company document, because of who reads it:
    // Motee staff have to be able to open it to verify anything, and nothing
    // else in the filing is readable from outside the tenant. Keeping it
    // separate means that exception is one purpose wide.
    CompanyVerificationDocument,

    // A reviewer's signature on an approval decision, where the chain requires one.
    //
    // Its own purpose rather than an approval attachment, because of what it may be.
    // An attachment is evidence somebody downloads and keeps, so it admits documents
    // and spreadsheets; a signature is an image rendered beside the decision, and
    // letting a spreadsheet pass as one is how a chain ends up "signed" with a
    // workbook nobody can look at.
    ApprovalSignature,

    // Evidence on a profile change request: a deed poll for a name, a bill for an
    // address, a marriage certificate.
    //
    // Its own purpose rather than an employee document, because of what happens to it.
    // An employee document is filed and kept; this is attached to one decision, read by
    // whoever reviews it, and belongs with the request rather than on the record — the
    // name on a deed poll is not a document the company needs on file for ever because
    // somebody asked for a spelling to be fixed.
    ProfileChangeEvidence,

    // A CV, a cover letter, or a file answering a question on the application form.
    //
    // Its own purpose because of who uploads it: an applicant, with no account and no
    // session, from the public careers link. That is the only door into this product that
    // anybody on the internet may knock on, so what it admits is defined in one place and
    // is narrower than the filing — documents only, no images, because a CV photographed
    // is not something a hiring team can read and the form already refuses one.
    CandidateDocument,

    // A candidate's drawn signature on their offer letter, from the token-only signing
    // link.
    //
    // Not ApprovalSignature, though it is the same shape, because of who sends it: a
    // candidate with no account, on the second door an anonymous caller can reach. The
    // narrower rule belongs with the narrower trust, and keeping it separate means
    // loosening what staff may sign with cannot loosen this.
    OfferSignature,

    Export,
}

public enum FileRejection
{
    None,
    UnknownPurpose,
    Empty,
    TooLarge,
    DisallowedType,

    // The declared type and the actual bytes disagree — a renamed executable, or a
    // client that guessed at the content type.
    ContentDoesNotMatchType,

    // Nothing resolved a tenant, so there is no company to store the file against.
    // A misconfiguration or an unauthenticated call, not anything the caller sent.
    NoTenant,
}

public sealed record FileRule
{
    public required long MaxBytes { get; init; }

    public required IReadOnlyList<string> ContentTypes { get; init; }
}

public static class FilePolicy
{
    private const long Kb = 1024;
    private const long Mb = 1024 * Kb;

    private static readonly string[] Images = ["image/png", "image/jpeg", "image/webp"];

    private static readonly Dictionary<FilePurpose, FileRule> Rules = new()
    {
        [FilePurpose.CompanyLogo] = new() { MaxBytes = 2 * Mb, ContentTypes = Images },
        [FilePurpose.EmployeeAvatar] = new() { MaxBytes = 2 * Mb, ContentTypes = Images },

        [FilePurpose.EmployeeDocument] = new()
        {
            MaxBytes = 20 * Mb,
            ContentTypes =
            [
                "application/pdf",
                "application/msword",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                "application/vnd.ms-excel",
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                .. Images,
            ],
        },

        // Larger than a personal document, because this is where a handbook or a
        // benefits pack lands — the documents a company writes once and everybody
        // reads, which run to hundreds of pages. Presentations included for the
        // same reason: an induction deck is a company document.
        [FilePurpose.CompanyDocument] = new()
        {
            MaxBytes = 50 * Mb,
            ContentTypes =
            [
                "application/pdf",
                "application/msword",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                "application/vnd.ms-excel",
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                "application/vnd.ms-powerpoint",
                "application/vnd.openxmlformats-officedocument.presentationml.presentation",
                .. Images,
            ],
        },

        // A certificate scanned or photographed. Small, because it is one or
        // two pages — and a tighter ceiling than the rest of the filing is
        // right for the one purpose readable from outside the company.
        [FilePurpose.CompanyVerificationDocument] = new()
        {
            MaxBytes = 10 * Mb,
            ContentTypes = ["application/pdf", .. Images],
        },

        // An image and nothing else. A signature is drawn on a trackpad or photographed
        // off paper, and small — anything larger is a scan of a whole document, which
        // is an attachment rather than a signature.
        [FilePurpose.ApprovalSignature] = new()
        {
            MaxBytes = 2 * Mb,
            ContentTypes = [.. Images],
        },

        // One or two pages, scanned or photographed: a deed poll, a bill, a certificate.
        // The same ceiling as a verification document, for the same reason — it is a
        // page of evidence, not a filing cabinet.
        [FilePurpose.ProfileChangeEvidence] = new()
        {
            MaxBytes = 10 * Mb,
            ContentTypes = ["application/pdf", .. Images],
        },

        // The same shapes as an employee document, because it is the same kind of thing:
        // a fit note photographed on a phone, a signed contract scanned to PDF. Kept as
        // its own entry rather than sharing the rule, so tightening one does not silently
        // tighten the other.
        [FilePurpose.ApprovalAttachment] = new()
        {
            MaxBytes = 20 * Mb,
            ContentTypes =
            [
                "application/pdf",
                "application/msword",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                "application/vnd.ms-excel",
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                .. Images,
            ],
        },

        // A rollout document. The same ceiling as a company document, because
        // it is the same kind of artefact: a data-migration mapping workbook
        // or a process-map pack runs to hundreds of pages. Its own entry so
        // tightening the library does not silently tighten projects.
        [FilePurpose.ProjectDocument] = new()
        {
            MaxBytes = 50 * Mb,
            ContentTypes =
            [
                "application/pdf",
                "application/msword",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                "application/vnd.ms-excel",
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                "application/vnd.ms-powerpoint",
                "application/vnd.openxmlformats-officedocument.presentationml.presentation",
                "text/csv",
                .. Images,
            ],
        },

        // Case evidence. The same shapes as a personal document, because it is
        // the same kind of thing: a statement typed up, a rota photographed, a
        // thread exported to PDF.
        [FilePurpose.CaseEvidence] = new()
        {
            MaxBytes = 20 * Mb,
            ContentTypes =
            [
                "application/pdf",
                "application/msword",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                "application/vnd.ms-excel",
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                "text/csv",
                .. Images,
            ],
        },

        // A CV, a cover letter, or a file answering one of HR's own questions. Twenty
        // megabytes, matching what the careers form tells the applicant, and documents
        // only: no images and no spreadsheets. This is the one purpose an anonymous
        // caller can reach, so the list is the shortest that still does the job.
        [FilePurpose.CandidateDocument] = new()
        {
            MaxBytes = 20 * Mb,
            ContentTypes =
            [
                "application/pdf",
                "application/msword",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ],
        },

        // A candidate's drawn signature, from the token-only offer link. PNG only and a
        // megabyte, where a staff signature gets every image format and two: the signing
        // page draws on a canvas and hands over a PNG, so anything else arriving here is
        // not the page we published, and the second door an anonymous caller can reach is
        // not the place to be generous about what we will store.
        [FilePurpose.OfferSignature] = new()
        {
            MaxBytes = 1 * Mb,
            ContentTypes = ["image/png"],
        },

        // Written by the export job, never uploaded by a caller.
        [FilePurpose.Export] = new() { MaxBytes = 200 * Mb, ContentTypes = ["text/csv"] },
    };

    public static FileRule? RuleFor(FilePurpose purpose) => Rules.GetValueOrDefault(purpose);

    public static FileRejection Check(FilePurpose purpose, string? contentType, long sizeBytes)
    {
        if (!Rules.TryGetValue(purpose, out FileRule? rule))
        {
            return FileRejection.UnknownPurpose;
        }

        if (sizeBytes <= 0)
        {
            return FileRejection.Empty;
        }

        if (sizeBytes > rule.MaxBytes)
        {
            return FileRejection.TooLarge;
        }

        string declared = Normalise(contentType);

        return rule.ContentTypes.Contains(declared, StringComparer.OrdinalIgnoreCase)
            ? FileRejection.None
            : FileRejection.DisallowedType;
    }

    // A client can claim any content type. For the formats with a stable signature
    // the first bytes are checked too, so a renamed executable is refused rather
    // than stored and served back later as an image.
    public static bool MatchesSignature(string? contentType, ReadOnlySpan<byte> head)
    {
        return Normalise(contentType) switch
        {
            "image/png" => Starts(head, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
            "image/jpeg" => Starts(head, [0xFF, 0xD8, 0xFF]),
            "image/webp" => head.Length >= 12
                && Starts(head, [0x52, 0x49, 0x46, 0x46])
                && head[8] == 0x57 && head[9] == 0x45 && head[10] == 0x42 && head[11] == 0x50,
            "application/pdf" => Starts(head, [0x25, 0x50, 0x44, 0x46]),

            // Office formats are zip containers, and the older ones are OLE2.
            // Presentations are listed too: a company document or a project
            // document may be a deck, and without an entry they were checked
            // against nothing at all.
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document"
                or "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
                or "application/vnd.openxmlformats-officedocument.presentationml.presentation" =>
                Starts(head, [0x50, 0x4B, 0x03, 0x04]),
            "application/msword" or "application/vnd.ms-excel"
                or "application/vnd.ms-powerpoint" =>
                Starts(head, [0xD0, 0xCF, 0x11, 0xE0]),

            // Text has no signature; size and type limits are the only guard.
            _ => true,
        };
    }

    private static bool Starts(ReadOnlySpan<byte> head, ReadOnlySpan<byte> signature) =>
        head.Length >= signature.Length && head[..signature.Length].SequenceEqual(signature);

    private static string Normalise(string? contentType) =>
        contentType?.Split(';')[0].Trim().ToLowerInvariant() ?? string.Empty;
}
