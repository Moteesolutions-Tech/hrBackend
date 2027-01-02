using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Approvals;
using Motee.Domain.Files;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class ApprovalTemplateConfiguration : IEntityTypeConfiguration<ApprovalTemplate>
{
    public void Configure(EntityTypeBuilder<ApprovalTemplate> builder)
    {
        builder.ToTable("approval_templates");
        builder.HasKey(template => template.Id);

        RowVersions.Track(builder);

        // Owned rather than a table of its own: three columns describing this template,
        // with no meaning apart from it and never queried on their own.
        //
        // None of these booleans declares HasDefaultValue(false), and that is deliberate
        // — it is the bug reported as "signing cannot be turned off once it is on".
        //
        // HasDefaultValue makes a property value-generated. These are owned types sharing
        // the template's table, so assigning a new instance of the record replaces the
        // owned entry, and on a replaced entry a value-generated property whose value
        // equals the CLR default is left out of the statement for the store default to
        // supply. On a table-sharing UPDATE there is no insert for a store default to
        // apply to, so the column simply keeps what it had.
        //
        // The arithmetic of that: setting one to true wrote (true is not the default), and
        // setting it back to false wrote nothing at all. A company that switched
        // "submitter must sign" on could never switch it off, and the same held for
        // "attachments required" — one bug, two rule sets, and only one of them noticed.
        //
        // The columns are NOT NULL DEFAULT false in the schema, which is what existing
        // rows need. EF does not have to know that, and telling it makes false unwritable.
        builder.OwnsOne(template => template.Attachments, attachments =>
        {
            attachments.Property(rules => rules.Allowed)
                .HasColumnName("attachments_allowed");

            attachments.Property(rules => rules.Required)
                .HasColumnName("attachments_required");

            attachments.Property(rules => rules.Note)
                .HasColumnName("attachment_note")
                .HasMaxLength(500);
        });

        builder.Navigation(template => template.Attachments).IsRequired();

        // Likewise: three columns about who puts their name to a run of this chain.
        builder.OwnsOne(template => template.Signatures, signatures =>
        {
            signatures.Property(rules => rules.SubmitterSigns)
                .HasColumnName("submitter_signs");

            signatures.Property(rules => rules.ReviewerSigns)
                .HasColumnName("reviewer_signs");

            signatures.Property(rules => rules.PlaceOnDocument)
                .HasColumnName("place_signature_on_document");
        });

        builder.Navigation(template => template.Signatures).IsRequired();

        builder.Property(template => template.DocumentType).HasMaxLength(60).IsRequired();
        builder.Property(template => template.Name).HasMaxLength(150).IsRequired();
        builder.Property(template => template.Description).HasMaxLength(500);

        builder.HasIndex(template => new { template.TenantId, template.DocumentType, template.Name })
            .IsUnique()
            .HasDatabaseName("ix_approval_templates_tenant_type_name");

        // One default per document type. A second would make "start the default chain"
        // ambiguous, and the module starting it has no way to choose.
        builder.HasIndex(template => new { template.TenantId, template.DocumentType })
            .IsUnique()
            .HasFilter("is_default")
            .HasDatabaseName("ix_approval_templates_one_default");
    }
}

// The step's answer to "what if the approver is away", mapped the same way on the
// template step and on the snapshot of it, so the two can never drift.
//
// The escalation order is a short list of enum members — at most one of each rung — so
// it is stored as their names joined by commas rather than as jsonb. Nothing queries
// inside it; the only reader walks it in order.
internal static class StepFallbacks
{
    public static void Map<T>(OwnedNavigationBuilder<T, StepFallback> fallback)
        where T : class
    {
        fallback.Property(rules => rules.Action)
            .HasColumnName("on_unavailable")
            .HasConversion<string>()
            .HasMaxLength(30)
            .HasDefaultValue(UnavailableAction.Wait);

        fallback.Property(rules => rules.RoleId).HasColumnName("fallback_role_id");

        fallback.Property(rules => rules.Escalation)
            .HasColumnName("escalation")
            .HasMaxLength(120)
            .HasConversion(
                rungs => string.Join(',', rungs),
                text => Parse(text),
                new ValueComparer<IReadOnlyList<EscalationRung>>(
                    (left, right) => left!.SequenceEqual(right!),
                    rungs => rungs.Aggregate(0, (hash, rung) => HashCode.Combine(hash, rung)),
                    rungs => Parse(string.Join(',', rungs))))
            .HasDefaultValue(Array.Empty<EscalationRung>());
    }

    private static IReadOnlyList<EscalationRung> Parse(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : [.. text
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(part => Enum.TryParse(part, ignoreCase: true, out EscalationRung rung)
                    ? (EscalationRung?)rung
                    : null)

                // A rung nobody recognises is dropped rather than thrown on. This column
                // is read on the resolution path of every approval, and a chain that
                // cannot be read at all is worse than one that escalates one rung short.
                .Where(rung => rung is not null)
                .Select(rung => rung!.Value)];
}

internal sealed class ApprovalTemplateStepConfiguration
    : IEntityTypeConfiguration<ApprovalTemplateStep>
{
    public void Configure(EntityTypeBuilder<ApprovalTemplateStep> builder)
    {
        builder.ToTable("approval_template_steps");
        builder.HasKey(step => step.Id);

        builder.Property(step => step.Label).HasMaxLength(200).IsRequired();

        builder.OwnsOne(step => step.Fallback, StepFallbacks.Map);
        builder.Navigation(step => step.Fallback).IsRequired();

        builder.Property(step => step.Approver)
            .HasConversion<string>().HasMaxLength(30).IsRequired();

        builder.HasOne<ApprovalTemplate>()
            .WithMany()
            .HasForeignKey(step => step.TemplateId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(step => new { step.TemplateId, step.Sequence })
            .IsUnique()
            .HasDatabaseName("ix_approval_template_steps_sequence");
    }
}

internal sealed class ApprovalInstanceConfiguration : IEntityTypeConfiguration<ApprovalInstance>
{
    private static readonly JsonSerializerOptions IntakeJson = new(JsonSerializerDefaults.Web);

    public void Configure(EntityTypeBuilder<ApprovalInstance> builder)
    {
        builder.ToTable("approval_instances");
        builder.HasKey(instance => instance.Id);

        builder.Property(instance => instance.DocumentType).HasMaxLength(60).IsRequired();
        builder.Property(instance => instance.SubjectType).HasMaxLength(60).IsRequired();

        // The starting module's own words for what the request is. Optional, because a
        // module that does not supply them leaves the client to humanise the document
        // type — which is what it already does.
        builder.Property(instance => instance.Title).HasMaxLength(200);
        builder.Property(instance => instance.Summary).HasMaxLength(400);

        // jsonb, read whole and written whole, never queried by its parts — the register
        // filters on status, type, requester and date, and nothing searches inside a
        // field map. The comparer serialises, so the dictionary has to be replaced rather
        // than mutated for a change to be seen.
        builder.Property(instance => instance.IntakeValues)
            .HasColumnName("intake_values")
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, IntakeJson),
                json => JsonSerializer.Deserialize<IReadOnlyDictionary<string, string?>>(
                    json, IntakeJson)!,
                new ValueComparer<IReadOnlyDictionary<string, string?>>(
                    (left, right) => JsonSerializer.Serialize(left, IntakeJson)
                        == JsonSerializer.Serialize(right, IntakeJson),
                    value => JsonSerializer.Serialize(value, IntakeJson).GetHashCode(
                        StringComparison.Ordinal),
                    value => JsonSerializer.Deserialize<IReadOnlyDictionary<string, string?>>(
                        JsonSerializer.Serialize(value, IntakeJson), IntakeJson)!));

        builder.Property(instance => instance.Status)
            .HasConversion<string>().HasMaxLength(20).IsRequired();

        // Set null, like a step's signature: deleting the image must not delete the
        // record that the request was made. The declaration outlives the picture.
        builder.HasOne<StoredFile>()
            .WithMany()
            .HasForeignKey(instance => instance.SubmitterSignatureFileId)
            .OnDelete(DeleteBehavior.SetNull);

        // RESTRICT, deliberately. A template with approvals against it cannot be deleted
        // — those runs are the record of decisions people actually made, and cascading
        // them away with a tidy-up would erase it.
        builder.HasOne<ApprovalTemplate>()
            .WithMany()
            .HasForeignKey(instance => instance.TemplateId)
            .OnDelete(DeleteBehavior.Restrict);

        // "Everything running against this onboarding record" — the query every
        // consuming module makes.
        builder.HasIndex(instance => new { instance.TenantId, instance.SubjectType, instance.SubjectId })
            .HasDatabaseName("ix_approval_instances_subject");

        builder.HasIndex(instance => new { instance.TenantId, instance.Status })
            .HasDatabaseName("ix_approval_instances_status");
    }
}

internal sealed class ApprovalStepInstanceConfiguration
    : IEntityTypeConfiguration<ApprovalStepInstance>
{
    public void Configure(EntityTypeBuilder<ApprovalStepInstance> builder)
    {
        builder.ToTable("approval_step_instances");
        builder.HasKey(step => step.Id);

        builder.Property(step => step.Label).HasMaxLength(200).IsRequired();
        builder.Property(step => step.Note).HasMaxLength(1000);
        builder.Property(step => step.SkippedReason).HasMaxLength(300);

        // Set null rather than cascade: deleting the signature image must not delete
        // the record that the step was approved. The decision outlives the picture.
        builder.HasOne<StoredFile>()
            .WithMany()
            .HasForeignKey(step => step.SignatureFileId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.OwnsOne(step => step.Fallback, StepFallbacks.Map);
        builder.Navigation(step => step.Fallback).IsRequired();

        builder.Property(step => step.Approver)
            .HasConversion<string>().HasMaxLength(30).IsRequired();

        builder.Property(step => step.Status)
            .HasConversion<string>().HasMaxLength(20).IsRequired();

        builder.HasOne<ApprovalInstance>()
            .WithMany()
            .HasForeignKey(step => step.InstanceId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(step => new { step.InstanceId, step.Sequence })
            .IsUnique()
            .HasDatabaseName("ix_approval_step_instances_sequence");

        // The approval queue asks "which pending steps name a role I hold". Filtered,
        // because only role steps set this and they are the minority — the positional
        // ones would otherwise pad the index with nulls.
        //
        // No foreign key to access_levels on purpose: a step recording that HR Admin
        // approved something in March is the record of a decision, and it has to survive
        // the level being reorganised. The resolver treats a level it cannot find as
        // nobody, so a dangling id fails closed.
        builder.HasIndex(step => step.ResolvedRoleId)
            .HasDatabaseName("ix_approval_steps_role")
            .HasFilter("resolved_role_id IS NOT NULL");

        // Owned: five columns describing this step's redirect, never queried on their own.
        builder.OwnsOne(step => step.Delegation, delegation =>
        {
            delegation.Property(value => value.FromEmployeeId)
                .HasColumnName("delegated_from_employee_id");
            delegation.Property(value => value.FromName)
                .HasColumnName("delegated_from_name").HasMaxLength(200);
            delegation.Property(value => value.Reason)
                .HasColumnName("delegation_reason").HasMaxLength(300);
            delegation.Property(value => value.PeriodStart)
                .HasColumnName("delegation_period_start");
            delegation.Property(value => value.PeriodEnd)
                .HasColumnName("delegation_period_end");
        });

        // The queue query: what is waiting on me.
        builder.HasIndex(step => new { step.TenantId, step.ResolvedUserId, step.Status })
            .HasDatabaseName("ix_approval_step_instances_queue");
    }
}

internal sealed class ApprovalDelegationConfiguration : IEntityTypeConfiguration<ApprovalDelegation>
{
    public void Configure(EntityTypeBuilder<ApprovalDelegation> builder)
    {
        builder.ToTable("approval_delegations");

        builder.HasKey(delegation => delegation.Id);

        builder.Property(delegation => delegation.Reason).HasMaxLength(300);

        // RESTRICT both ways. Deleting somebody who has delegated, or been delegated to,
        // is the deletion that should be stopped — silently dropping the arrangement
        // would route work back to a queue nobody is watching.
        builder.HasOne<Domain.Employees.Employee>()
            .WithMany()
            .HasForeignKey(delegation => delegation.DelegatorEmployeeId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Domain.Employees.Employee>()
            .WithMany()
            .HasForeignKey(delegation => delegation.DelegateEmployeeId)
            .OnDelete(DeleteBehavior.Restrict);

        // The query every resolution runs: has this person delegated today. On the
        // resolution path of every approval start, so it is worth the index.
        builder.HasIndex(delegation => new
        {
            delegation.DelegatorEmployeeId,
            delegation.StartDate,
            delegation.EndDate,
        }).HasDatabaseName("ix_approval_delegations_active");
    }
}

internal sealed class ApprovalAttachmentConfiguration : IEntityTypeConfiguration<ApprovalAttachment>
{
    public void Configure(EntityTypeBuilder<ApprovalAttachment> builder)
    {
        builder.ToTable("approval_attachments");

        builder.HasKey(attachment => attachment.Id);

        // CASCADE from the approval: evidence has no meaning apart from the run it was
        // attached to. The StoredFile row is left alone — the files module owns its own
        // lifecycle, and deleting the blob is its decision, not this table's.
        builder.HasOne<ApprovalInstance>()
            .WithMany()
            .HasForeignKey(attachment => attachment.InstanceId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<Domain.Files.StoredFile>()
            .WithMany()
            .HasForeignKey(attachment => attachment.FileId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(attachment => attachment.InstanceId)
            .HasDatabaseName("ix_approval_attachments_instance");

        // The same file must not be hung on one approval twice. A double-click on upload
        // is otherwise two identical rows an approver has to work out are the same thing.
        builder.HasIndex(attachment => new { attachment.InstanceId, attachment.FileId })
            .IsUnique()
            .HasDatabaseName("ix_approval_attachments_unique");
    }
}

internal sealed class ApprovalEventConfiguration : IEntityTypeConfiguration<ApprovalEvent>
{
    public void Configure(EntityTypeBuilder<ApprovalEvent> builder)
    {
        builder.ToTable("approval_events");
        builder.HasKey(entry => entry.Id);

        builder.Property(entry => entry.Type).HasMaxLength(20).IsRequired();
        builder.Property(entry => entry.ActorName).HasMaxLength(320);
        builder.Property(entry => entry.Note).HasMaxLength(1000);

        builder.HasOne<ApprovalInstance>()
            .WithMany()
            .HasForeignKey(entry => entry.InstanceId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(entry => new { entry.InstanceId, entry.At })
            .HasDatabaseName("ix_approval_events_instance");
    }
}
