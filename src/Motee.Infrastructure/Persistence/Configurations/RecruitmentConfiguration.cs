using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Recruitment;

namespace Motee.Infrastructure.Persistence.Configurations;

// jsonb in all four of these tables is a short list read with its row and never
// queried across — panels, skills, stage sets, scorecard lines. None of them is
// filterable in SQL, which has caught this codebase out before, so everything
// that reads them does so in memory.
internal static class RecruitmentJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    // The same, but writing enums as their names.
    //
    // For anything whose stored shape contains a stage or a field type. Vacancy.Stages
    // spells its own members out by hand for this reason: inserting a member into an enum
    // later silently repoints every stored ordinal, and a flow configured for the
    // interview stage would come back configured for whatever took its number.
    //
    // Only for new columns. Switching an existing one over would need the rows migrating,
    // and every column already holding an ordinal is left alone.
    public static readonly JsonSerializerOptions Named = Build();

    private static JsonSerializerOptions Build()
    {
        JsonSerializerOptions options = new(JsonSerializerDefaults.Web);

        options.Converters.Add(new JsonStringEnumConverter());

        return options;
    }

    // A list whose items contain an enum. Same as AsJsonb, on the Named options.
    public static void AsNamedJsonb<TEntity, TItem>(PropertyBuilder<List<TItem>> property)
        where TEntity : class =>
        property
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, Named),
                json => JsonSerializer.Deserialize<List<TItem>>(json, Named)!,
                new ValueComparer<List<TItem>>(
                    (left, right) => JsonSerializer.Serialize(left, Named)
                        == JsonSerializer.Serialize(right, Named),
                    value => JsonSerializer.Serialize(value, Named).GetHashCode(),
                    value => JsonSerializer.Deserialize<List<TItem>>(
                        JsonSerializer.Serialize(value, Named), Named)!))
            .IsRequired();

    // A map keyed by an enum. The key is written as its name too, so the stored object
    // reads as {"interview": {...}} rather than {"1": {...}}.
    public static void AsNamedJsonb<TKey, TValue>(
        PropertyBuilder<Dictionary<TKey, TValue>> property)
        where TKey : notnull =>
        property
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, Named),
                json => JsonSerializer.Deserialize<Dictionary<TKey, TValue>>(json, Named)!,
                new ValueComparer<Dictionary<TKey, TValue>>(
                    (left, right) => JsonSerializer.Serialize(left, Named)
                        == JsonSerializer.Serialize(right, Named),
                    value => JsonSerializer.Serialize(value, Named).GetHashCode(),
                    value => JsonSerializer.Deserialize<Dictionary<TKey, TValue>>(
                        JsonSerializer.Serialize(value, Named), Named)!))
            .IsRequired();

    public static void AsJsonb<TEntity, TItem>(
        PropertyBuilder<List<TItem>> property)
        where TEntity : class =>
        property
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, Options),
                json => JsonSerializer.Deserialize<List<TItem>>(json, Options)!,
                new ValueComparer<List<TItem>>(
                    (left, right) => JsonSerializer.Serialize(left, Options)
                        == JsonSerializer.Serialize(right, Options),
                    value => JsonSerializer.Serialize(value, Options).GetHashCode(),
                    value => JsonSerializer.Deserialize<List<TItem>>(
                        JsonSerializer.Serialize(value, Options), Options)!))
            .IsRequired();

    // The same, for one nullable object rather than a list. Null round-trips as SQL NULL
    // rather than the string "null", so "no advert written yet" reads as absent in the
    // database as well as in the model.
    public static void AsNullableJsonb<TItem>(PropertyBuilder<TItem?> property)
        where TItem : class =>
        property
            .HasColumnType("jsonb")
            .HasConversion(
                value => value == null ? null : JsonSerializer.Serialize(value, Options),
                json => json == null ? null : JsonSerializer.Deserialize<TItem>(json, Options),
                new ValueComparer<TItem?>(
                    (left, right) => JsonSerializer.Serialize(left, Options)
                        == JsonSerializer.Serialize(right, Options),
                    value => value == null
                        ? 0
                        : JsonSerializer.Serialize(value, Options).GetHashCode(),
                    value => value == null
                        ? null
                        : JsonSerializer.Deserialize<TItem>(
                            JsonSerializer.Serialize(value, Options), Options)));
}

internal sealed class VacancyConfiguration : IEntityTypeConfiguration<Vacancy>
{
    public void Configure(EntityTypeBuilder<Vacancy> builder)
    {
        builder.ToTable("vacancies");

        builder.HasKey(vacancy => vacancy.Id);

        builder.Property(vacancy => vacancy.Reference).HasMaxLength(20);
        builder.Property(vacancy => vacancy.PositionTitle).HasMaxLength(200).IsRequired();
        builder.Property(vacancy => vacancy.Location).HasMaxLength(200);
        builder.Property(vacancy => vacancy.Currency).HasMaxLength(3);

        builder.Property(vacancy => vacancy.EmploymentType)
            .HasConversion<string>().HasMaxLength(20).IsRequired();

        builder.Property(vacancy => vacancy.Status)
            .HasConversion<string>().HasMaxLength(20).IsRequired();

        builder.Property(vacancy => vacancy.HiringPriority)
            .HasConversion<string>().HasMaxLength(20).IsRequired();

        builder.Property(vacancy => vacancy.JobDescriptionSource)
            .HasConversion<string>().HasMaxLength(20).IsRequired();

        // A slug from the client's catalogue, not an id here. Long enough for a
        // readable one, short enough that it cannot become a payload.
        builder.Property(vacancy => vacancy.JobDescriptionTemplateId).HasMaxLength(100);

        builder.Property(vacancy => vacancy.SalaryBandName).HasMaxLength(100);

        // The uploaded description keeps the vacancy when the file goes, like
        // every other file reference on a record: deleting the document must
        // not delete the advert it was written for. The source is left saying
        // Upload with nothing to point at, which the next save has to resolve.
        builder.HasOne<Domain.Files.StoredFile>()
            .WithMany()
            .HasForeignKey(vacancy => vacancy.JobDescriptionFileId)
            .OnDelete(DeleteBehavior.SetNull);

        // Money, so numeric. A double cannot hold a salary band exactly and the
        // error compounds the moment anything is summed.
        builder.Property(vacancy => vacancy.SalaryMin).HasPrecision(18, 4);
        builder.Property(vacancy => vacancy.SalaryMax).HasPrecision(18, 4);

        // Carried from the workforce request that authorised the role, and
        // shaped to match its columns exactly: the values are copied straight
        // across, so a narrower type here would round an approved budget or
        // truncate a cost centre on the way in.
        builder.Property(vacancy => vacancy.BudgetEstimate).HasPrecision(18, 4);
        builder.Property(vacancy => vacancy.Grade).HasMaxLength(60);
        builder.Property(vacancy => vacancy.CostCentreCode).HasMaxLength(40);

        // As text, like the request's own copy. EF stores an enum as an integer
        // unless told otherwise, and the column is varchar — so without this the
        // two disagree and every read of a vacancy fails, not only the ones
        // that were converted.
        builder
            .Property(vacancy => vacancy.HiringReason)
            .HasConversion<string>()
            .HasMaxLength(20);

        RecruitmentJson.AsJsonb<Vacancy, Guid>(
            builder.Property(vacancy => vacancy.InterviewPanel));

        RecruitmentJson.AsJsonb<Vacancy, string>(
            builder.Property(vacancy => vacancy.RequiredSkills));

        // Stored as their names, not their ordinals: inserting a stage into the
        // enum later would silently repoint every stored list.
        builder.Property(vacancy => vacancy.Stages)
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(
                    value.Select(stage => stage.ToString()), RecruitmentJson.Options),
                json => JsonSerializer.Deserialize<List<string>>(json, RecruitmentJson.Options)!
                    .Select(Enum.Parse<CandidateStage>)
                    .ToList(),
                new ValueComparer<List<CandidateStage>>(
                    (left, right) => left!.SequenceEqual(right!),
                    value => value.Aggregate(0, (hash, stage) => HashCode.Combine(hash, stage)),
                    value => value.ToList()))
            .IsRequired();

        RecruitmentJson.AsNullableJsonb(builder.Property(vacancy => vacancy.Advert));

        RecruitmentJson.AsJsonb<Vacancy, ApplicationFormField>(
            builder.Property(vacancy => vacancy.ApplicationForm));

        RecruitmentJson.AsJsonb<Vacancy, string>(
            builder.Property(vacancy => vacancy.PostingPlatforms));

        RecruitmentJson.AsJsonb<Vacancy, VacancyFilterConstraint>(
            builder.Property(vacancy => vacancy.FilterConstraints));

        // On the Named options: a FlowStage holds a stage type and the field types of any
        // quiz questions, and both have to survive a member being inserted into their
        // enum. Stages above spells its members out by hand for exactly this reason.
        RecruitmentJson.AsNamedJsonb<Vacancy, FlowStage>(
            builder.Property(vacancy => vacancy.Flow));

        builder.Property(vacancy => vacancy.ScheduledPublishFailure).HasMaxLength(300);

        // The scheduling sweep's own query: everything this company has a publish date
        // for. Indexed because it runs hourly for every tenant and most hours finds
        // nothing, and partial because almost no vacancy has a date.
        builder.HasIndex(vacancy => new { vacancy.TenantId, vacancy.ScheduledPublishAt })
            .HasFilter("scheduled_publish_at IS NOT NULL")
            .HasDatabaseName("ix_vacancies_scheduled_publish");

        builder.Property(vacancy => vacancy.PublicToken).HasMaxLength(64);

        // The careers link is looked up by token on an anonymous request, so this is the
        // index that read uses. Unique across the whole table rather than per tenant:
        // the caller has no tenant until the token resolves one, so a token shared by two
        // companies would be a lookup with two answers.
        builder.HasIndex(vacancy => vacancy.PublicToken)
            .IsUnique()
            .HasFilter("public_token IS NOT NULL")
            .HasDatabaseName("ux_vacancies_public_token");

        // A reference is quoted externally, so two vacancies sharing one is
        // worse than none. Partial, because drafts have none.
        builder.HasIndex(vacancy => new { vacancy.TenantId, vacancy.Reference })
            .IsUnique()
            .HasFilter("reference IS NOT NULL")
            .HasDatabaseName("ix_vacancies_reference");

        builder.HasIndex(vacancy => new { vacancy.TenantId, vacancy.Status });
    }
}

internal sealed class CandidateConfiguration : IEntityTypeConfiguration<Candidate>
{
    public void Configure(EntityTypeBuilder<Candidate> builder)
    {
        builder.ToTable("candidates");

        builder.HasKey(candidate => candidate.Id);

        builder.Property(candidate => candidate.FirstName).HasMaxLength(100).IsRequired();
        builder.Property(candidate => candidate.LastName).HasMaxLength(100).IsRequired();

        // 320, matching employees rather than users: an applicant's own
        // address, not a login.
        builder.Property(candidate => candidate.Email).HasMaxLength(320).IsRequired();

        builder.Property(candidate => candidate.Phone).HasMaxLength(40);
        builder.Property(candidate => candidate.Source).HasMaxLength(60);
        builder.Property(candidate => candidate.LinkedIn).HasMaxLength(300);

        builder.Property(candidate => candidate.Stage)
            .HasConversion<string>().HasMaxLength(20).IsRequired();

        builder.Property(candidate => candidate.Status)
            .HasConversion<string>().HasMaxLength(20).IsRequired();

        RecruitmentJson.AsJsonb<Candidate, string>(
            builder.Property(candidate => candidate.Skills));

        RecruitmentJson.AsJsonb<Candidate, ApplicationAnswer>(
            builder.Property(candidate => candidate.Answers));

        // Keyed by stage, and the key is stored as its name: {"interview": {...}}. A map
        // keyed by ordinal would repoint everybody's progress the day a stage is inserted
        // into the enum, and gate progress is the record of a decision about a person.
        RecruitmentJson.AsNamedJsonb(builder.Property(candidate => candidate.GateProgress));

        builder.Ignore(candidate => candidate.FullName);

        builder.HasOne<Vacancy>()
            .WithMany()
            .HasForeignKey(candidate => candidate.VacancyId)
            .OnDelete(DeleteBehavior.Cascade);

        // One application per person per vacancy. Lower-cased, because
        // somebody reapplying rarely types their address the same way twice.
        builder.HasIndex(candidate => new { candidate.VacancyId, candidate.Email })
            .IsUnique()
            .HasDatabaseName("ix_candidates_one_application");

        builder.HasIndex(candidate => new { candidate.VacancyId, candidate.Stage });
        builder.HasIndex(candidate => new { candidate.TenantId, candidate.OwnerEmployeeId });
    }
}

internal sealed class CandidateCommunicationConfiguration
    : IEntityTypeConfiguration<CandidateCommunication>
{
    public void Configure(EntityTypeBuilder<CandidateCommunication> builder)
    {
        builder.ToTable("candidate_communications");

        builder.HasKey(entry => entry.Id);

        builder.Property(entry => entry.Channel)
            .HasConversion<string>().HasMaxLength(10).IsRequired();

        builder.Property(entry => entry.Subject)
            .HasMaxLength(CandidateCommunications.LongestSubject);

        builder.Property(entry => entry.Body)
            .HasMaxLength(CandidateCommunications.LongestBody).IsRequired();

        // CASCADE. A log of what was said to somebody has no meaning without the
        // applicant it was said to, and candidates themselves cascade from the vacancy.
        builder.HasOne<Candidate>()
            .WithMany()
            .HasForeignKey(entry => entry.CandidateId)
            .OnDelete(DeleteBehavior.Cascade);

        // The thread, newest first, which is the only way this is ever read.
        builder.HasIndex(entry => new { entry.CandidateId, entry.SaidOn });
    }
}

internal sealed class ScorecardConfiguration : IEntityTypeConfiguration<Scorecard>
{
    public void Configure(EntityTypeBuilder<Scorecard> builder)
    {
        builder.ToTable("candidate_scorecards");

        builder.HasKey(scorecard => scorecard.Id);

        builder.Property(scorecard => scorecard.ByName).HasMaxLength(200);

        builder.Property(scorecard => scorecard.Recommendation)
            .HasConversion<string>().HasMaxLength(20);

        RecruitmentJson.AsJsonb<Scorecard, ScorecardCriterion>(
            builder.Property(scorecard => scorecard.Criteria));

        // Declared so EF inserts the candidate first. Without the relationship
        // the ordering is arbitrary, and a create that scores in the same unit
        // of work fails on the foreign key.
        builder.HasOne<Candidate>()
            .WithMany()
            .HasForeignKey(scorecard => scorecard.CandidateId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(scorecard => scorecard.CandidateId);
    }
}

internal sealed class CandidateOfferConfiguration : IEntityTypeConfiguration<CandidateOffer>
{
    public void Configure(EntityTypeBuilder<CandidateOffer> builder)
    {
        builder.ToTable("candidate_offers");

        builder.HasKey(offer => offer.Id);

        builder.Property(offer => offer.Status)
            .HasConversion<string>().HasMaxLength(20).IsRequired();

        builder.Property(offer => offer.Currency).HasMaxLength(3);
        builder.Property(offer => offer.Salary).HasPrecision(18, 4);

        builder.HasOne<Candidate>()
            .WithMany()
            .HasForeignKey(offer => offer.CandidateId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(offer => offer.CandidateId);
    }
}

internal sealed class OfferSignatureConfiguration : IEntityTypeConfiguration<OfferSignature>
{
    public void Configure(EntityTypeBuilder<OfferSignature> builder)
    {
        builder.ToTable("offer_signatures");

        builder.HasKey(signature => signature.Id);

        builder.Property(signature => signature.TokenHash)
            .HasMaxLength(OfferSignatures.HashLength).IsRequired();

        builder.Property(signature => signature.SignedAs)
            .HasMaxLength(OfferSignatures.LongestSignedAs);

        builder.Property(signature => signature.SignedIpAddress)
            .HasMaxLength(OfferSignatures.LongestIpAddress);

        builder.Property(signature => signature.SignedUserAgent)
            .HasMaxLength(OfferSignatures.LongestUserAgent);

        builder.Property(signature => signature.SignedFileHash)
            .HasMaxLength(OfferSignatures.HashLength);

        builder.HasOne<CandidateOffer>()
            .WithMany()
            .HasForeignKey(signature => signature.CandidateOfferId)
            .OnDelete(DeleteBehavior.Cascade);

        // Unique across every company, and not scoped to one. The lookup runs before any
        // tenant is resolved — the token is what resolves it — so a hash that occurred
        // twice would make which company a candidate reached depend on row order.
        builder.HasIndex(signature => signature.TokenHash)
            .HasDatabaseName("ix_offer_signatures_token")
            .IsUnique();

        builder.HasIndex(signature => signature.CandidateOfferId)
            .HasDatabaseName("ix_offer_signatures_offer");

        // Every write to this row is checked against the version it was read at. Signing
        // reads the row, then hashes the letter and stores the drawn image before it
        // writes, and two requests arriving together both cleared the "already signed"
        // check against their own stale copy — so the second overwrote the first
        // candidate's name, address, browser and letter hash. The database decides now,
        // not a check taken some moments earlier.
        RowVersions.Guard(builder);
    }
}

internal sealed class InterviewConfiguration : IEntityTypeConfiguration<Interview>
{
    public void Configure(EntityTypeBuilder<Interview> builder)
    {
        builder.ToTable("interviews");

        builder.HasKey(interview => interview.Id);

        builder.Property(interview => interview.Round).HasMaxLength(120).IsRequired();
        builder.Property(interview => interview.Location).HasMaxLength(500);

        builder.Property(interview => interview.Mode)
            .HasConversion<string>().HasMaxLength(20).IsRequired();

        builder.Property(interview => interview.Status)
            .HasConversion<string>().HasMaxLength(20).IsRequired();

        RecruitmentJson.AsJsonb<Interview, Guid>(builder.Property(interview => interview.Panel));

        builder.HasOne<Candidate>()
            .WithMany()
            .HasForeignKey(interview => interview.CandidateId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<Vacancy>()
            .WithMany()
            .HasForeignKey(interview => interview.VacancyId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(interview => interview.CandidateId);
        builder.HasIndex(interview => new { interview.TenantId, interview.ScheduledAt });
    }
}

internal sealed class InternalApplicationConfiguration
    : IEntityTypeConfiguration<InternalApplication>
{
    public void Configure(EntityTypeBuilder<InternalApplication> builder)
    {
        builder.ToTable("internal_applications");

        builder.HasKey(application => application.Id);

        builder.Property(application => application.Status)
            .HasConversion<string>()
            .HasMaxLength(20);

        // Cascaded: an application to a withdrawn vacancy is an application to
        // nothing.
        builder.HasOne<Vacancy>()
            .WithMany()
            .HasForeignKey(application => application.VacancyId)
            .OnDelete(DeleteBehavior.Cascade);

        // Set null rather than cascaded: recruitment may prune a candidate record, and
        // that must not take the fact that somebody applied with it.
        builder.HasOne<Candidate>()
            .WithMany()
            .HasForeignKey(application => application.CandidateId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(application => new
        {
            application.TenantId,
            application.EmployeeId,
            application.SubmittedAt,
        });

        builder.HasIndex(application => new
        {
            application.TenantId,
            application.VacancyId,
        });
    }
}
