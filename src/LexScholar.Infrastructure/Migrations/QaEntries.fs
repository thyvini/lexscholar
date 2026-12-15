namespace LexScholar.Infrastructure.Migrations

open Microsoft.EntityFrameworkCore.Infrastructure
open Microsoft.EntityFrameworkCore.Migrations
open LexScholar.Infrastructure

[<DbContext(typeof<WorkspaceDb>); Migration("20261214000000_QaEntries")>]
type QaEntries() =
    inherit Migration()
    override _.Up(migration: MigrationBuilder) =
        migration.Sql("""
CREATE TABLE QaEntries (
    Id TEXT NOT NULL PRIMARY KEY,
    ScopeKind TEXT NOT NULL,
    ProjectId TEXT NULL,
    DocumentId TEXT NULL,
    ScopeDocumentFileName TEXT NULL,
    Question TEXT NOT NULL,
    PayloadJson TEXT NOT NULL,
    CreatedUtc TEXT NOT NULL,
    FOREIGN KEY (ProjectId) REFERENCES ResearchProjects (Id) ON DELETE CASCADE
);

CREATE INDEX IX_QaEntries_CreatedUtc_Id ON QaEntries (CreatedUtc, Id);
CREATE INDEX IX_QaEntries_ProjectId_CreatedUtc_Id ON QaEntries (ProjectId, CreatedUtc, Id);
CREATE INDEX IX_QaEntries_DocumentId_CreatedUtc_Id ON QaEntries (DocumentId, CreatedUtc, Id);
        """) |> ignore
    override _.Down(migration: MigrationBuilder) =
        migration.Sql("DROP TABLE QaEntries;") |> ignore
