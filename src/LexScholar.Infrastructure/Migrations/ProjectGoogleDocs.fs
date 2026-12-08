namespace LexScholar.Infrastructure.Migrations

open Microsoft.EntityFrameworkCore.Infrastructure
open Microsoft.EntityFrameworkCore.Migrations
open LexScholar.Infrastructure

[<DbContext(typeof<WorkspaceDb>); Migration("20261208000000_ProjectGoogleDocs")>]
type ProjectGoogleDocs() =
    inherit Migration()
    override _.Up(migration: MigrationBuilder) =
        migration.Sql("""
CREATE TABLE ProjectGoogleDocs (
    ProjectId TEXT NOT NULL PRIMARY KEY,
    DocumentId TEXT NOT NULL,
    LinkedUtc TEXT NOT NULL,
    FOREIGN KEY (ProjectId) REFERENCES ResearchProjects (Id) ON DELETE CASCADE
);
        """) |> ignore
    override _.Down(migration: MigrationBuilder) =
        migration.Sql("DROP TABLE ProjectGoogleDocs;") |> ignore
