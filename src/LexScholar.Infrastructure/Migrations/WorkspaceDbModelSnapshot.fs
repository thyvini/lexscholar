namespace LexScholar.Infrastructure.Migrations

open Microsoft.EntityFrameworkCore
open Microsoft.EntityFrameworkCore.Infrastructure
open Microsoft.EntityFrameworkCore.Metadata.Builders
open LexScholar.Infrastructure

[<DbContext(typeof<WorkspaceDb>)>]
type WorkspaceDbModelSnapshot() =
    inherit ModelSnapshot()
    override _.BuildModel(model: ModelBuilder) =
        model.HasAnnotation("ProductVersion", "10.0.14") |> ignore
        let workspace = model.Entity("LexScholar.Infrastructure.WorkspaceRow")
        workspace.ToTable("Workspaces") |> ignore
        workspace.Property<System.Guid>("Id").ValueGeneratedNever().HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        workspace.Property<System.Nullable<System.Guid>>("ActiveProjectId").HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        workspace.Property<System.DateTimeOffset>("CreatedUtc").HasConversion<UtcDateTimeOffsetConverter>().HasColumnType("TEXT") |> ignore
        workspace.HasKey("Id") |> ignore
        workspace.HasIndex([| "Id"; "ActiveProjectId" |]) |> ignore
        let project = model.Entity("LexScholar.Infrastructure.ResearchProjectRow")
        project.ToTable("ResearchProjects") |> ignore
        project.Property<System.Guid>("Id").ValueGeneratedNever().HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        project.Property<System.Guid>("WorkspaceId").HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        project.Property<string>("Name").IsRequired().HasColumnType("TEXT") |> ignore
        project.Property<string>("NormalizedName").IsRequired().HasColumnType("TEXT") |> ignore
        project.Property<System.DateTimeOffset>("CreatedUtc").HasConversion<UtcDateTimeOffsetConverter>().HasColumnType("TEXT") |> ignore
        project.HasKey("Id") |> ignore
        project.HasAlternateKey("WorkspaceId", "Id") |> ignore
        project.HasIndex([| "WorkspaceId"; "NormalizedName" |]).IsUnique() |> ignore
        project.HasOne("LexScholar.Infrastructure.WorkspaceRow", null).WithMany().HasForeignKey("WorkspaceId").OnDelete(DeleteBehavior.Restrict) |> ignore
        workspace.HasOne("LexScholar.Infrastructure.ResearchProjectRow", null).WithMany().HasForeignKey("Id", "ActiveProjectId").HasPrincipalKey("WorkspaceId", "Id").OnDelete(DeleteBehavior.Restrict) |> ignore
        let document = model.Entity("LexScholar.Infrastructure.LibraryDocumentRow")
        document.ToTable("LibraryDocuments", fun (table: TableBuilder) ->
            table.HasCheckConstraint("CK_LibraryDocuments_ByteLength", "ByteLength > 0") |> ignore
            table.HasCheckConstraint("CK_LibraryDocuments_PageCount", "PageCount > 0") |> ignore) |> ignore
        document.Property<System.Guid>("Id").ValueGeneratedNever().HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        document.Property<string>("Sha256").IsRequired().HasColumnType("TEXT") |> ignore
        document.Property<string>("StorageKey").IsRequired().HasColumnType("TEXT") |> ignore
        document.Property<string>("OriginalFileName").IsRequired().HasColumnType("TEXT") |> ignore
        document.Property<int64>("ByteLength").HasColumnType("INTEGER") |> ignore
        document.Property<int>("PageCount").HasColumnType("INTEGER") |> ignore
        document.Property<System.DateTimeOffset>("ImportedUtc").HasConversion<UtcDateTimeOffsetConverter>().HasColumnType("TEXT") |> ignore
        document.HasKey("Id") |> ignore
        document.HasIndex([| "Sha256" |]) |> ignore
        document.HasIndex([| "StorageKey" |]).IsUnique() |> ignore
        let association = model.Entity("LexScholar.Infrastructure.ProjectDocumentRow")
        association.ToTable("ProjectDocuments", fun (table: TableBuilder) ->
            table.HasCheckConstraint("CK_ProjectDocuments_Role", "Role IN ('FocusedSource', 'ReferenceSource')") |> ignore) |> ignore
        association.Property<System.Guid>("ProjectId").HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        association.Property<System.Guid>("DocumentId").HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        association.Property<string>("Role").IsRequired().HasColumnType("TEXT") |> ignore
        association.Property<System.DateTimeOffset>("AddedUtc").HasConversion<UtcDateTimeOffsetConverter>().HasColumnType("TEXT") |> ignore
        association.HasKey("ProjectId", "DocumentId") |> ignore
        association.HasIndex([| "DocumentId" |]) |> ignore
        association.HasOne("LexScholar.Infrastructure.ResearchProjectRow", null).WithMany().HasForeignKey("ProjectId").OnDelete(DeleteBehavior.Restrict) |> ignore
        association.HasOne("LexScholar.Infrastructure.LibraryDocumentRow", null).WithMany().HasForeignKey("DocumentId").OnDelete(DeleteBehavior.Restrict) |> ignore
        let summary = model.Entity("LexScholar.Infrastructure.DocumentSummaryRow")
        summary.ToTable("DocumentSummaries") |> ignore
        summary.Property<System.Guid>("ProjectId").HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        summary.Property<System.Guid>("DocumentId").HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        summary.Property<string>("Content").IsRequired().HasColumnType("TEXT") |> ignore
        summary.Property<System.DateTimeOffset>("GeneratedAt").HasConversion<UtcDateTimeOffsetConverter>().HasColumnType("TEXT") |> ignore
        summary.HasKey("ProjectId", "DocumentId") |> ignore
        summary.HasOne("LexScholar.Infrastructure.ProjectDocumentRow", null).WithMany().HasForeignKey("ProjectId", "DocumentId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let deletion = model.Entity("LexScholar.Infrastructure.DeletionOperationRow")
        deletion.ToTable("DeletionOperations") |> ignore
        deletion.Property<System.Guid>("Id").ValueGeneratedNever().HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        deletion.Property<System.DateTimeOffset>("CreatedUtc").HasConversion<UtcDateTimeOffsetConverter>().HasColumnType("TEXT") |> ignore
        deletion.HasKey("Id") |> ignore
        let item = model.Entity("LexScholar.Infrastructure.DeletionItemRow")
        item.ToTable("DeletionItems", fun (table: TableBuilder) ->
            table.HasCheckConstraint("CK_DeletionItems_Status", "Status IN ('pending', 'metadata_removed', 'deleted', 'incomplete')") |> ignore
            table.HasCheckConstraint("CK_DeletionItems_Phase", "Phase IN ('pending', 'metadata_removed')") |> ignore
            table.HasCheckConstraint("CK_DeletionItems_StatusPhase", "(Status = 'pending' AND Phase = 'pending') OR (Status IN ('metadata_removed', 'deleted') AND Phase = 'metadata_removed') OR Status = 'incomplete'") |> ignore) |> ignore
        item.Property<System.Guid>("OperationId").HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        item.Property<System.Guid>("DocumentId").HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        item.Property<string>("OriginalFileName").IsRequired().HasColumnType("TEXT") |> ignore
        item.Property<string>("StorageKey").IsRequired().HasColumnType("TEXT") |> ignore
        item.Property<string>("Status").IsRequired().HasColumnType("TEXT") |> ignore
        item.Property<string>("Phase").IsRequired().HasColumnType("TEXT") |> ignore
        item.Property<string>("Reason").HasColumnType("TEXT") |> ignore
        item.HasKey("OperationId", "DocumentId") |> ignore
        item.HasIndex([| "DocumentId" |]).IsUnique().HasFilter("Status <> 'deleted'") |> ignore
        item.HasOne("LexScholar.Infrastructure.DeletionOperationRow", null).WithMany().HasForeignKey("OperationId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let googleDoc = model.Entity("LexScholar.Infrastructure.ProjectGoogleDocRow")
        googleDoc.ToTable("ProjectGoogleDocs") |> ignore
        googleDoc.Property<System.Guid>("ProjectId").ValueGeneratedNever().HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        googleDoc.Property<string>("DocumentId").IsRequired().HasColumnType("TEXT") |> ignore
        googleDoc.Property<System.DateTimeOffset>("LinkedUtc").HasConversion<UtcDateTimeOffsetConverter>().HasColumnType("TEXT") |> ignore
        googleDoc.HasKey("ProjectId") |> ignore
        googleDoc.HasOne("LexScholar.Infrastructure.ResearchProjectRow", null).WithMany().HasForeignKey("ProjectId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let indexState = model.Entity("LexScholar.Infrastructure.DocumentIndexStateRow")
        indexState.ToTable("DocumentIndexStates", fun (table: TableBuilder) ->
            table.HasCheckConstraint("CK_DocumentIndexStates_Status", "Status IN ('pending', 'indexed', 'failed')") |> ignore
            table.HasCheckConstraint("CK_DocumentIndexStates_Counts", "IndexedPageCount >= 0 AND ReadablePageCount >= 0 AND UnreadablePageCount >= 0 AND IndexedPageCount = ReadablePageCount + UnreadablePageCount") |> ignore
            table.HasCheckConstraint("CK_DocumentIndexStates_IndexVersion", "IndexVersion >= 1") |> ignore
            table.HasCheckConstraint("CK_DocumentIndexStates_ErrorCode", "(ErrorCode IS NULL OR ErrorCode IN ('document_unavailable', 'extraction_failed')) AND ((Status = 'failed' AND ErrorCode IS NOT NULL) OR (Status <> 'failed' AND ErrorCode IS NULL))") |> ignore) |> ignore
        indexState.Property<System.Guid>("DocumentId").ValueGeneratedNever().HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        indexState.Property<string>("Status").IsRequired().HasColumnType("TEXT") |> ignore
        indexState.Property<int>("IndexedPageCount").HasColumnType("INTEGER") |> ignore
        indexState.Property<int>("ReadablePageCount").HasColumnType("INTEGER") |> ignore
        indexState.Property<int>("UnreadablePageCount").HasColumnType("INTEGER") |> ignore
        indexState.Property<int>("IndexVersion").HasColumnType("INTEGER") |> ignore
        indexState.Property<System.DateTimeOffset>("UpdatedUtc").HasConversion<UtcDateTimeOffsetConverter>().HasColumnType("TEXT") |> ignore
        indexState.Property<string>("ErrorCode").HasColumnType("TEXT") |> ignore
        indexState.HasKey("DocumentId") |> ignore
        indexState.HasOne("LexScholar.Infrastructure.LibraryDocumentRow", null).WithMany().HasForeignKey("DocumentId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let docPage = model.Entity("LexScholar.Infrastructure.DocumentPageRow")
        docPage.ToTable("DocumentPages", fun (table: TableBuilder) ->
            table.HasCheckConstraint("CK_DocumentPages_PageNumber", "PageNumber >= 1") |> ignore
            table.HasCheckConstraint("CK_DocumentPages_IsReadable", "IsReadable IN (0, 1)") |> ignore
            table.HasCheckConstraint("CK_DocumentPages_CharCount", "CharCount >= 0") |> ignore) |> ignore
        docPage.Property<int64>("Id").ValueGeneratedOnAdd().HasColumnType("INTEGER") |> ignore
        docPage.Property<System.Guid>("DocumentId").HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        docPage.Property<int>("PageNumber").HasColumnType("INTEGER") |> ignore
        docPage.Property<int>("IsReadable").HasColumnType("INTEGER") |> ignore
        docPage.Property<int>("CharCount").HasColumnType("INTEGER") |> ignore
        docPage.Property<string>("Text").IsRequired().HasColumnType("TEXT") |> ignore
        docPage.HasKey("Id") |> ignore
        docPage.HasIndex([| "DocumentId"; "PageNumber" |]).IsUnique() |> ignore
        docPage.HasIndex([| "DocumentId"; "PageNumber" |]).HasDatabaseName("IX_DocumentPages_Unreadable").HasFilter("IsReadable = 0") |> ignore
        docPage.HasOne("LexScholar.Infrastructure.LibraryDocumentRow", null).WithMany().HasForeignKey("DocumentId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let note = model.Entity("LexScholar.Infrastructure.ProjectNoteRow")
        note.ToTable("ProjectNotes", fun (table: TableBuilder) ->
            table.HasCheckConstraint("CK_ProjectNotes_Title", "length(trim(Title)) > 0") |> ignore) |> ignore
        note.Property<System.Guid>("Id").ValueGeneratedNever().HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        note.Property<System.Guid>("ProjectId").HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        note.Property<string>("Title").IsRequired().HasColumnType("TEXT") |> ignore
        note.Property<string>("Body").IsRequired().HasColumnType("TEXT") |> ignore
        note.Property<string>("Citations").IsRequired().HasColumnType("TEXT") |> ignore
        note.Property<System.DateTimeOffset>("CreatedUtc").HasConversion<UtcDateTimeOffsetConverter>().HasColumnType("TEXT") |> ignore
        note.Property<System.DateTimeOffset>("UpdatedUtc").HasConversion<UtcDateTimeOffsetConverter>().HasColumnType("TEXT") |> ignore
        note.HasKey("Id") |> ignore
        note.HasIndex([| "ProjectId"; "UpdatedUtc"; "Id" |]).HasDatabaseName("IX_ProjectNotes_ProjectId_UpdatedUtc") |> ignore
        note.HasOne("LexScholar.Infrastructure.ResearchProjectRow", null).WithMany().HasForeignKey("ProjectId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let qa = model.Entity("LexScholar.Infrastructure.QaEntryRow")
        qa.ToTable("QaEntries") |> ignore
        qa.Property<System.Guid>("Id").ValueGeneratedNever().HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        qa.Property<string>("ScopeKind").IsRequired().HasColumnType("TEXT") |> ignore
        qa.Property<System.Nullable<System.Guid>>("ProjectId").HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        qa.Property<System.Nullable<System.Guid>>("DocumentId").HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        qa.Property<string>("ScopeDocumentFileName").HasColumnType("TEXT") |> ignore
        qa.Property<string>("Question").IsRequired().HasColumnType("TEXT") |> ignore
        qa.Property<string>("PayloadJson").IsRequired().HasColumnType("TEXT") |> ignore
        qa.Property<System.DateTimeOffset>("CreatedUtc").HasConversion<UtcDateTimeOffsetConverter>().HasColumnType("TEXT") |> ignore
        qa.HasKey("Id") |> ignore
        qa.HasIndex([| "CreatedUtc"; "Id" |]).HasDatabaseName("IX_QaEntries_CreatedUtc_Id") |> ignore
        qa.HasIndex([| "ProjectId"; "CreatedUtc"; "Id" |]).HasDatabaseName("IX_QaEntries_ProjectId_CreatedUtc_Id") |> ignore
        qa.HasIndex([| "DocumentId"; "CreatedUtc"; "Id" |]).HasDatabaseName("IX_QaEntries_DocumentId_CreatedUtc_Id") |> ignore
        qa.HasOne("LexScholar.Infrastructure.ResearchProjectRow", null).WithMany().HasForeignKey("ProjectId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let emailSchedule = model.Entity("LexScholar.Infrastructure.EmailReadingScheduleRow")
        emailSchedule.ToTable("EmailReadingSchedules", fun (table: TableBuilder) ->
            table.HasCheckConstraint("CK_EmailReadingSchedules_LastSkipReason", "LastSkipReason IS NULL OR LastSkipReason IN ('email_not_connected', 'ai_not_configured', 'consent_changed', 'no_sources')") |> ignore) |> ignore
        emailSchedule.Property<System.Guid>("ProjectId").ValueGeneratedNever().HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        emailSchedule.Property<bool>("Enabled").HasColumnType("INTEGER") |> ignore
        emailSchedule.Property<string>("TimeOfDay").IsRequired().HasColumnType("TEXT") |> ignore
        emailSchedule.Property<string>("TimeZoneId").IsRequired().HasColumnType("TEXT") |> ignore
        emailSchedule.Property<string>("RecurringAiConsentUtc").HasColumnType("TEXT") |> ignore
        emailSchedule.Property<string>("RecurringAiProviderLabel").HasColumnType("TEXT") |> ignore
        emailSchedule.Property<string>("RecurringAiServiceHost").HasColumnType("TEXT") |> ignore
        emailSchedule.Property<string>("RecurringAiModel").HasColumnType("TEXT") |> ignore
        emailSchedule.Property<string>("LastFiredLocalDate").HasColumnType("TEXT") |> ignore
        emailSchedule.Property<string>("LastSkipReason").HasColumnType("TEXT") |> ignore
        emailSchedule.Property<System.DateTimeOffset>("CreatedUtc").HasConversion<UtcDateTimeOffsetConverter>().HasColumnType("TEXT") |> ignore
        emailSchedule.Property<System.DateTimeOffset>("UpdatedUtc").HasConversion<UtcDateTimeOffsetConverter>().HasColumnType("TEXT") |> ignore
        emailSchedule.HasKey("ProjectId") |> ignore
        emailSchedule.HasOne("LexScholar.Infrastructure.ResearchProjectRow", null).WithMany().HasForeignKey("ProjectId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let emailDelivery = model.Entity("LexScholar.Infrastructure.EmailReadingDeliveryRow")
        emailDelivery.ToTable("EmailReadingDeliveries", fun (table: TableBuilder) ->
            table.HasCheckConstraint("CK_EmailReadingDeliveries_Status", "Status IN ('accepted', 'uncertain', 'failed')") |> ignore
            table.HasCheckConstraint("CK_EmailReadingDeliveries_Trigger", "Trigger IN ('manual', 'scheduled')") |> ignore
            table.HasCheckConstraint("CK_EmailReadingDeliveries_SourceDocumentCount", "SourceDocumentCount >= 0") |> ignore) |> ignore
        emailDelivery.Property<System.Guid>("Id").ValueGeneratedNever().HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        emailDelivery.Property<System.Guid>("ProjectId").HasConversion<CanonicalGuidConverter>().HasColumnType("TEXT") |> ignore
        emailDelivery.Property<string>("Status").IsRequired().HasColumnType("TEXT") |> ignore
        emailDelivery.Property<string>("Trigger").IsRequired().HasColumnType("TEXT") |> ignore
        emailDelivery.Property<System.DateTimeOffset>("AttemptedUtc").HasConversion<UtcDateTimeOffsetConverter>().HasColumnType("TEXT") |> ignore
        emailDelivery.Property<string>("RecipientMasked").IsRequired().HasColumnType("TEXT") |> ignore
        emailDelivery.Property<int>("SourceDocumentCount").HasColumnType("INTEGER") |> ignore
        emailDelivery.Property<string>("ProviderLabel").HasColumnType("TEXT") |> ignore
        emailDelivery.Property<string>("ServiceHost").HasColumnType("TEXT") |> ignore
        emailDelivery.Property<string>("Model").HasColumnType("TEXT") |> ignore
        emailDelivery.Property<string>("GmailMessageId").HasColumnType("TEXT") |> ignore
        emailDelivery.Property<string>("ErrorCode").HasColumnType("TEXT") |> ignore
        emailDelivery.HasKey("Id") |> ignore
        emailDelivery.HasIndex([| "ProjectId"; "AttemptedUtc"; "Id" |]).HasDatabaseName("IX_EmailReadingDeliveries_ProjectId_AttemptedUtc_Id") |> ignore
        emailDelivery.HasOne("LexScholar.Infrastructure.ResearchProjectRow", null).WithMany().HasForeignKey("ProjectId").OnDelete(DeleteBehavior.Cascade) |> ignore
