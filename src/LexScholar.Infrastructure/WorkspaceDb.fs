namespace LexScholar.Infrastructure

open System
open System.Globalization
open System.IO
open Microsoft.Data.Sqlite
open Microsoft.EntityFrameworkCore
open Microsoft.EntityFrameworkCore.Metadata.Builders
open Microsoft.EntityFrameworkCore.Storage.ValueConversion
open Microsoft.FSharp.Linq.RuntimeHelpers

module private UtcTimestamp =
    let write (value: DateTime) =
        let utc =
            match value.Kind with
            | DateTimeKind.Utc -> value
            | DateTimeKind.Local -> value.ToUniversalTime()
            | _ -> invalidArg "value" "A timestamp must have an explicit UTC or local kind."
        utc.ToString("O", CultureInfo.InvariantCulture)

    let read (value: string) =
        let parsed = DateTime.ParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
        if parsed.Kind <> DateTimeKind.Utc then
            raise (InvalidDataException("A stored timestamp must be UTC."))
        parsed

type CanonicalGuidConverter() =
    inherit ValueConverter<Guid, string>(
        LeafExpressionConverter.QuotationToLambdaExpression <@ Func<Guid, string>(fun value -> value.ToString("D")) @>,
        LeafExpressionConverter.QuotationToLambdaExpression <@ Func<string, Guid>(fun value -> Guid.Parse(value)) @>)

type UtcDateTimeConverter() =
    inherit ValueConverter<DateTime, string>(
        LeafExpressionConverter.QuotationToLambdaExpression <@ Func<DateTime, string>(fun value -> UtcTimestamp.write value) @>,
        LeafExpressionConverter.QuotationToLambdaExpression <@ Func<string, DateTime>(fun value -> UtcTimestamp.read value) @>)

type UtcDateTimeOffsetConverter() =
    inherit ValueConverter<DateTimeOffset, string>(
        LeafExpressionConverter.QuotationToLambdaExpression <@ Func<DateTimeOffset, string>(fun value -> UtcTimestamp.write value.UtcDateTime) @>,
        LeafExpressionConverter.QuotationToLambdaExpression <@ Func<string, DateTimeOffset>(fun value -> DateTimeOffset(UtcTimestamp.read value)) @>)

// EF persistence shapes only; the immutable domain records remain independent.
type WorkspaceRow() =
    member val Id = Guid.Empty with get, set
    member val ActiveProjectId = Nullable<Guid>() with get, set
    member val CreatedUtc = DateTimeOffset.MinValue with get, set

type ResearchProjectRow() =
    member val Id = Guid.Empty with get, set
    member val WorkspaceId = Guid.Empty with get, set
    member val Name = "" with get, set
    member val NormalizedName = "" with get, set
    member val CreatedUtc = DateTimeOffset.MinValue with get, set

type LibraryDocumentRow() =
    member val Id = Guid.Empty with get, set
    member val Sha256 = "" with get, set
    member val StorageKey = "" with get, set
    member val OriginalFileName = "" with get, set
    member val ByteLength = 0L with get, set
    member val PageCount = 0 with get, set
    member val ImportedUtc = DateTimeOffset.MinValue with get, set

type ProjectDocumentRow() =
    member val ProjectId = Guid.Empty with get, set
    member val DocumentId = Guid.Empty with get, set
    /// `FocusedSource` or `ReferenceSource`, enforced by a CHECK constraint.
    member val Role = "" with get, set
    member val AddedUtc = DateTimeOffset.MinValue with get, set

type DocumentSummaryRow() =
    member val ProjectId = Guid.Empty with get, set
    member val DocumentId = Guid.Empty with get, set
    /// JSON of the summary, `version: 1`.
    member val Content = "" with get, set
    member val GeneratedAt = DateTimeOffset.MinValue with get, set

type DeletionOperationRow() =
    member val Id = Guid.Empty with get, set
    member val CreatedUtc = DateTimeOffset.MinValue with get, set

type DeletionItemRow() =
    member val OperationId = Guid.Empty with get, set
    member val DocumentId = Guid.Empty with get, set
    member val OriginalFileName = "" with get, set
    member val StorageKey = "" with get, set
    member val Status = "" with get, set
    member val Phase = "" with get, set
    member val Reason: string = null with get, set

type ProjectGoogleDocRow() =
    member val ProjectId = Guid.Empty with get, set
    member val DocumentId = "" with get, set
    member val LinkedUtc = DateTimeOffset.MinValue with get, set

type DocumentIndexStateRow() =
    member val DocumentId = Guid.Empty with get, set
    member val Status = "" with get, set
    member val IndexedPageCount = 0 with get, set
    member val ReadablePageCount = 0 with get, set
    member val UnreadablePageCount = 0 with get, set
    member val IndexVersion = 1 with get, set
    member val UpdatedUtc = DateTimeOffset.MinValue with get, set
    member val ErrorCode: string = null with get, set

type DocumentPageRow() =
    member val Id = 0L with get, set
    member val DocumentId = Guid.Empty with get, set
    member val PageNumber = 0 with get, set
    member val IsReadable = 0 with get, set
    member val CharCount = 0 with get, set
    member val Text = "" with get, set

type ProjectNoteRow() =
    member val Id = Guid.Empty with get, set
    member val ProjectId = Guid.Empty with get, set
    member val Title = "" with get, set
    member val Body = "" with get, set
    /// JSON envelope of the stored citations, `version: 1`.
    member val Citations = "" with get, set
    member val CreatedUtc = DateTimeOffset.MinValue with get, set
    member val UpdatedUtc = DateTimeOffset.MinValue with get, set

type QaEntryRow() =
    member val Id = Guid.Empty with get, set
    /// `"library"`, `"project"`, or `"document"`; cross-checked against the id columns on read.
    member val ScopeKind = "" with get, set
    member val ProjectId = Nullable<Guid>() with get, set
    /// Deliberately has no foreign key to `LibraryDocuments`, so library
    /// deletion never cascades into (or fails because of) saved Q&A entries.
    member val DocumentId = Nullable<Guid>() with get, set
    member val ScopeDocumentFileName: string = null with get, set
    member val Question = "" with get, set
    /// JSON envelope of the stored answer payload, `version: 1`.
    member val PayloadJson = "" with get, set
    member val CreatedUtc = DateTimeOffset.MinValue with get, set

type EmailReadingScheduleRow() =
    member val ProjectId = Guid.Empty with get, set
    member val Enabled = false with get, set
    member val TimeOfDay = "" with get, set
    member val TimeZoneId = "" with get, set
    member val RecurringAiConsentUtc: string = null with get, set
    member val RecurringAiProviderLabel: string = null with get, set
    member val RecurringAiServiceHost: string = null with get, set
    member val RecurringAiModel: string = null with get, set
    member val LastFiredLocalDate: string = null with get, set
    /// Sanitized skip reason wire string, or NULL when the last fire succeeded.
    member val LastSkipReason: string = null with get, set
    member val CreatedUtc = DateTimeOffset.MinValue with get, set
    member val UpdatedUtc = DateTimeOffset.MinValue with get, set

type EmailReadingDeliveryRow() =
    member val Id = Guid.Empty with get, set
    member val ProjectId = Guid.Empty with get, set
    member val Status = "" with get, set
    member val Trigger = "" with get, set
    member val AttemptedUtc = DateTimeOffset.MinValue with get, set
    member val RecipientMasked = "" with get, set
    member val SourceDocumentCount = 0 with get, set
    member val ProviderLabel: string = null with get, set
    member val ServiceHost: string = null with get, set
    member val Model: string = null with get, set
    member val GmailMessageId: string = null with get, set
    member val ErrorCode: string = null with get, set

type WorkspaceDb(options: DbContextOptions) =
    inherit DbContext(options)
    override _.ConfigureConventions(builder: ModelConfigurationBuilder) =
        builder.Properties<Guid>().HaveConversion<CanonicalGuidConverter>().HaveColumnType("TEXT") |> ignore
        builder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>().HaveColumnType("TEXT") |> ignore
        builder.Properties<DateTimeOffset>().HaveConversion<UtcDateTimeOffsetConverter>().HaveColumnType("TEXT") |> ignore
    override _.OnModelCreating(model: ModelBuilder) =
        let workspace = model.Entity<WorkspaceRow>()
        workspace.ToTable("Workspaces") |> ignore
        workspace.HasKey("Id") |> ignore
        workspace.Property<Guid>("Id").ValueGeneratedNever() |> ignore
        let project = model.Entity<ResearchProjectRow>()
        project.ToTable("ResearchProjects") |> ignore
        project.HasKey("Id") |> ignore
        project.Property<Guid>("Id").ValueGeneratedNever() |> ignore
        project.Property<string>("Name").IsRequired() |> ignore
        project.Property<string>("NormalizedName").IsRequired() |> ignore
        project.HasAlternateKey("WorkspaceId", "Id") |> ignore
        project.HasIndex([| "WorkspaceId"; "NormalizedName" |]).IsUnique() |> ignore
        project.HasOne<WorkspaceRow>().WithMany().HasForeignKey("WorkspaceId").OnDelete(DeleteBehavior.Restrict) |> ignore
        workspace.HasOne<ResearchProjectRow>().WithMany().HasForeignKey("Id", "ActiveProjectId").HasPrincipalKey("WorkspaceId", "Id").OnDelete(DeleteBehavior.Restrict) |> ignore
        let document = model.Entity<LibraryDocumentRow>()
        document.ToTable("LibraryDocuments", fun (table: TableBuilder<LibraryDocumentRow>) ->
            table.HasCheckConstraint("CK_LibraryDocuments_ByteLength", "ByteLength > 0") |> ignore
            table.HasCheckConstraint("CK_LibraryDocuments_PageCount", "PageCount > 0") |> ignore) |> ignore
        document.HasKey("Id") |> ignore
        document.Property<Guid>("Id").ValueGeneratedNever() |> ignore
        document.Property<string>("Sha256").IsRequired() |> ignore
        document.Property<string>("StorageKey").IsRequired() |> ignore
        document.Property<string>("OriginalFileName").IsRequired() |> ignore
        document.HasIndex([| "Sha256" |]) |> ignore
        document.HasIndex([| "StorageKey" |]).IsUnique() |> ignore
        let association = model.Entity<ProjectDocumentRow>()
        association.ToTable("ProjectDocuments", fun (table: TableBuilder<ProjectDocumentRow>) ->
            table.HasCheckConstraint("CK_ProjectDocuments_Role", "Role IN ('FocusedSource', 'ReferenceSource')") |> ignore) |> ignore
        association.HasKey("ProjectId", "DocumentId") |> ignore
        association.Property<string>("Role").IsRequired() |> ignore
        association.HasOne<ResearchProjectRow>().WithMany().HasForeignKey("ProjectId").OnDelete(DeleteBehavior.Restrict) |> ignore
        association.HasOne<LibraryDocumentRow>().WithMany().HasForeignKey("DocumentId").OnDelete(DeleteBehavior.Restrict) |> ignore
        let summary = model.Entity<DocumentSummaryRow>()
        summary.ToTable("DocumentSummaries") |> ignore
        summary.HasKey("ProjectId", "DocumentId") |> ignore
        summary.Property<string>("Content").IsRequired() |> ignore
        summary.HasOne<ProjectDocumentRow>().WithMany().HasForeignKey("ProjectId", "DocumentId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let deletion = model.Entity<DeletionOperationRow>()
        deletion.ToTable("DeletionOperations") |> ignore
        deletion.HasKey("Id") |> ignore
        deletion.Property<Guid>("Id").ValueGeneratedNever() |> ignore
        let item = model.Entity<DeletionItemRow>()
        item.ToTable("DeletionItems", fun (table: TableBuilder<DeletionItemRow>) ->
            table.HasCheckConstraint("CK_DeletionItems_Status", "Status IN ('pending', 'metadata_removed', 'deleted', 'incomplete')") |> ignore
            table.HasCheckConstraint("CK_DeletionItems_Phase", "Phase IN ('pending', 'metadata_removed')") |> ignore
            table.HasCheckConstraint("CK_DeletionItems_StatusPhase", "(Status = 'pending' AND Phase = 'pending') OR (Status IN ('metadata_removed', 'deleted') AND Phase = 'metadata_removed') OR Status = 'incomplete'") |> ignore) |> ignore
        item.HasKey("OperationId", "DocumentId") |> ignore
        item.Property<string>("OriginalFileName").IsRequired() |> ignore
        item.Property<string>("StorageKey").IsRequired() |> ignore
        item.Property<string>("Status").IsRequired() |> ignore
        item.Property<string>("Phase").IsRequired() |> ignore
        item.HasIndex([| "DocumentId" |]).IsUnique().HasFilter("Status <> 'deleted'") |> ignore
        item.HasOne<DeletionOperationRow>().WithMany().HasForeignKey("OperationId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let googleDoc = model.Entity<ProjectGoogleDocRow>()
        googleDoc.ToTable("ProjectGoogleDocs") |> ignore
        googleDoc.HasKey("ProjectId") |> ignore
        googleDoc.Property<Guid>("ProjectId").ValueGeneratedNever() |> ignore
        googleDoc.Property<string>("DocumentId").IsRequired() |> ignore
        googleDoc.HasOne<ResearchProjectRow>().WithMany().HasForeignKey("ProjectId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let indexState = model.Entity<DocumentIndexStateRow>()
        indexState.ToTable("DocumentIndexStates", fun (table: TableBuilder<DocumentIndexStateRow>) ->
            table.HasCheckConstraint("CK_DocumentIndexStates_Status", "Status IN ('pending', 'indexed', 'failed')") |> ignore
            table.HasCheckConstraint("CK_DocumentIndexStates_Counts", "IndexedPageCount >= 0 AND ReadablePageCount >= 0 AND UnreadablePageCount >= 0 AND IndexedPageCount = ReadablePageCount + UnreadablePageCount") |> ignore
            table.HasCheckConstraint("CK_DocumentIndexStates_IndexVersion", "IndexVersion >= 1") |> ignore
            table.HasCheckConstraint("CK_DocumentIndexStates_ErrorCode", "(ErrorCode IS NULL OR ErrorCode IN ('document_unavailable', 'extraction_failed')) AND ((Status = 'failed' AND ErrorCode IS NOT NULL) OR (Status <> 'failed' AND ErrorCode IS NULL))") |> ignore) |> ignore
        indexState.HasKey("DocumentId") |> ignore
        indexState.Property<Guid>("DocumentId").ValueGeneratedNever() |> ignore
        indexState.Property<string>("Status").IsRequired() |> ignore
        indexState.HasOne<LibraryDocumentRow>().WithMany().HasForeignKey("DocumentId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let docPage = model.Entity<DocumentPageRow>()
        docPage.ToTable("DocumentPages", fun (table: TableBuilder<DocumentPageRow>) ->
            table.HasCheckConstraint("CK_DocumentPages_PageNumber", "PageNumber >= 1") |> ignore
            table.HasCheckConstraint("CK_DocumentPages_IsReadable", "IsReadable IN (0, 1)") |> ignore
            table.HasCheckConstraint("CK_DocumentPages_CharCount", "CharCount >= 0") |> ignore) |> ignore
        docPage.HasKey("Id") |> ignore
        docPage.Property<int64>("Id").ValueGeneratedOnAdd() |> ignore
        docPage.Property<string>("Text").IsRequired() |> ignore
        docPage.HasIndex([| "DocumentId"; "PageNumber" |]).IsUnique() |> ignore
        docPage.HasIndex([| "DocumentId"; "PageNumber" |]).HasDatabaseName("IX_DocumentPages_Unreadable").HasFilter("IsReadable = 0") |> ignore
        docPage.HasOne<LibraryDocumentRow>().WithMany().HasForeignKey("DocumentId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let note = model.Entity<ProjectNoteRow>()
        note.ToTable("ProjectNotes", fun (table: TableBuilder<ProjectNoteRow>) ->
            table.HasCheckConstraint("CK_ProjectNotes_Title", "length(trim(Title)) > 0") |> ignore) |> ignore
        note.HasKey("Id") |> ignore
        note.Property<Guid>("Id").ValueGeneratedNever() |> ignore
        note.Property<string>("Title").IsRequired() |> ignore
        note.Property<string>("Body").IsRequired() |> ignore
        note.Property<string>("Citations").IsRequired() |> ignore
        note.HasIndex([| "ProjectId"; "UpdatedUtc"; "Id" |]).HasDatabaseName("IX_ProjectNotes_ProjectId_UpdatedUtc") |> ignore
        note.HasOne<ResearchProjectRow>().WithMany().HasForeignKey("ProjectId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let qa = model.Entity<QaEntryRow>()
        qa.ToTable("QaEntries") |> ignore
        qa.HasKey("Id") |> ignore
        qa.Property<Guid>("Id").ValueGeneratedNever() |> ignore
        qa.Property<string>("ScopeKind").IsRequired() |> ignore
        qa.Property<string>("Question").IsRequired() |> ignore
        qa.Property<string>("PayloadJson").IsRequired() |> ignore
        qa.HasIndex([| "CreatedUtc"; "Id" |]).HasDatabaseName("IX_QaEntries_CreatedUtc_Id") |> ignore
        qa.HasIndex([| "ProjectId"; "CreatedUtc"; "Id" |]).HasDatabaseName("IX_QaEntries_ProjectId_CreatedUtc_Id") |> ignore
        qa.HasIndex([| "DocumentId"; "CreatedUtc"; "Id" |]).HasDatabaseName("IX_QaEntries_DocumentId_CreatedUtc_Id") |> ignore
        qa.HasOne<ResearchProjectRow>().WithMany().HasForeignKey("ProjectId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let emailSchedule = model.Entity<EmailReadingScheduleRow>()
        emailSchedule.ToTable("EmailReadingSchedules", fun (table: TableBuilder<EmailReadingScheduleRow>) ->
            table.HasCheckConstraint("CK_EmailReadingSchedules_LastSkipReason", "LastSkipReason IS NULL OR LastSkipReason IN ('email_not_connected', 'ai_not_configured', 'consent_changed', 'no_sources')") |> ignore) |> ignore
        emailSchedule.HasKey("ProjectId") |> ignore
        emailSchedule.Property<Guid>("ProjectId").ValueGeneratedNever() |> ignore
        emailSchedule.Property<string>("TimeOfDay").IsRequired() |> ignore
        emailSchedule.Property<string>("TimeZoneId").IsRequired() |> ignore
        emailSchedule.HasOne<ResearchProjectRow>().WithMany().HasForeignKey("ProjectId").OnDelete(DeleteBehavior.Cascade) |> ignore
        let emailDelivery = model.Entity<EmailReadingDeliveryRow>()
        emailDelivery.ToTable("EmailReadingDeliveries", fun (table: TableBuilder<EmailReadingDeliveryRow>) ->
            table.HasCheckConstraint("CK_EmailReadingDeliveries_Status", "Status IN ('accepted', 'uncertain', 'failed')") |> ignore
            table.HasCheckConstraint("CK_EmailReadingDeliveries_Trigger", "Trigger IN ('manual', 'scheduled')") |> ignore
            table.HasCheckConstraint("CK_EmailReadingDeliveries_SourceDocumentCount", "SourceDocumentCount >= 0") |> ignore) |> ignore
        emailDelivery.HasKey("Id") |> ignore
        emailDelivery.Property<Guid>("Id").ValueGeneratedNever() |> ignore
        emailDelivery.Property<string>("Status").IsRequired() |> ignore
        emailDelivery.Property<string>("Trigger").IsRequired() |> ignore
        emailDelivery.Property<string>("RecipientMasked").IsRequired() |> ignore
        emailDelivery.HasIndex([| "ProjectId"; "AttemptedUtc"; "Id" |]).HasDatabaseName("IX_EmailReadingDeliveries_ProjectId_AttemptedUtc_Id") |> ignore
        emailDelivery.HasOne<ResearchProjectRow>().WithMany().HasForeignKey("ProjectId").OnDelete(DeleteBehavior.Cascade) |> ignore

module WorkspaceDb =
    let databasePath dataDirectory = Path.Combine(dataDirectory, "workspace.sqlite")

    let connectionString dataDirectory =
        // Disable pooling so startup and failures release SQLite handles promptly.
        SqliteConnectionStringBuilder(DataSource = databasePath dataDirectory, ForeignKeys = Nullable(true), Pooling = false).ToString()

    let create dataDirectory =
        let options = DbContextOptionsBuilder().UseSqlite(connectionString dataDirectory).Options
        new WorkspaceDb(options)

    /// The caller must hold the data-directory lock throughout initialization.
    let initialize dataDirectory =
        use db = create dataDirectory
        db.Database.Migrate()
