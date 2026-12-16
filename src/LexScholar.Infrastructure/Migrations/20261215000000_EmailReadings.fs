namespace LexScholar.Infrastructure.Migrations

open Microsoft.EntityFrameworkCore.Infrastructure
open Microsoft.EntityFrameworkCore.Migrations
open LexScholar.Infrastructure

[<DbContext(typeof<WorkspaceDb>); Migration("20261215000000_EmailReadings")>]
type EmailReadings() =
    inherit Migration()
    override _.Up(migration: MigrationBuilder) =
        migration.Sql("""
CREATE TABLE EmailReadingSchedules (
    ProjectId TEXT NOT NULL PRIMARY KEY,
    Enabled INTEGER NOT NULL,
    TimeOfDay TEXT NOT NULL,
    TimeZoneId TEXT NOT NULL,
    RecurringAiConsentUtc TEXT NULL,
    RecurringAiProviderLabel TEXT NULL,
    RecurringAiServiceHost TEXT NULL,
    RecurringAiModel TEXT NULL,
    LastFiredLocalDate TEXT NULL,
    LastSkipReason TEXT NULL,
    CreatedUtc TEXT NOT NULL,
    UpdatedUtc TEXT NOT NULL,
    CONSTRAINT CK_EmailReadingSchedules_LastSkipReason CHECK (LastSkipReason IS NULL OR LastSkipReason IN ('email_not_connected', 'ai_not_configured', 'consent_changed', 'no_sources')),
    FOREIGN KEY (ProjectId) REFERENCES ResearchProjects (Id) ON DELETE CASCADE
);

CREATE TABLE EmailReadingDeliveries (
    Id TEXT NOT NULL PRIMARY KEY,
    ProjectId TEXT NOT NULL,
    Status TEXT NOT NULL,
    Trigger TEXT NOT NULL,
    AttemptedUtc TEXT NOT NULL,
    RecipientMasked TEXT NOT NULL,
    SourceDocumentCount INTEGER NOT NULL,
    ProviderLabel TEXT NULL,
    ServiceHost TEXT NULL,
    Model TEXT NULL,
    GmailMessageId TEXT NULL,
    ErrorCode TEXT NULL,
    CONSTRAINT CK_EmailReadingDeliveries_Status CHECK (Status IN ('accepted', 'uncertain', 'failed')),
    CONSTRAINT CK_EmailReadingDeliveries_Trigger CHECK (Trigger IN ('manual', 'scheduled')),
    CONSTRAINT CK_EmailReadingDeliveries_SourceDocumentCount CHECK (SourceDocumentCount >= 0),
    FOREIGN KEY (ProjectId) REFERENCES ResearchProjects (Id) ON DELETE CASCADE
);

CREATE INDEX IX_EmailReadingDeliveries_ProjectId_AttemptedUtc_Id ON EmailReadingDeliveries (ProjectId, AttemptedUtc, Id);
        """) |> ignore
    override _.Down(migration: MigrationBuilder) =
        migration.Sql("DROP TABLE EmailReadingDeliveries; DROP TABLE EmailReadingSchedules;") |> ignore
