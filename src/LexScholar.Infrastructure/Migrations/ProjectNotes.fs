namespace LexScholar.Infrastructure.Migrations

open Microsoft.EntityFrameworkCore.Infrastructure
open Microsoft.EntityFrameworkCore.Migrations
open LexScholar.Infrastructure

[<DbContext(typeof<WorkspaceDb>); Migration("20261210000000_ProjectNotes")>]
type ProjectNotes() =
    inherit Migration()
    override _.Up(migration: MigrationBuilder) =
        migration.Sql("""
CREATE TABLE ProjectNotes (
    Id TEXT NOT NULL PRIMARY KEY,
    ProjectId TEXT NOT NULL,
    Title TEXT NOT NULL,
    Body TEXT NOT NULL,
    Citations TEXT NOT NULL,
    CreatedUtc TEXT NOT NULL,
    UpdatedUtc TEXT NOT NULL,
    CONSTRAINT CK_ProjectNotes_Title CHECK (length(trim(Title)) > 0),
    FOREIGN KEY (ProjectId) REFERENCES ResearchProjects (Id) ON DELETE CASCADE
);

CREATE INDEX IX_ProjectNotes_ProjectId_UpdatedUtc ON ProjectNotes (ProjectId, UpdatedUtc, Id);
        """) |> ignore
    override _.Down(migration: MigrationBuilder) =
        migration.Sql("DROP TABLE ProjectNotes;") |> ignore
