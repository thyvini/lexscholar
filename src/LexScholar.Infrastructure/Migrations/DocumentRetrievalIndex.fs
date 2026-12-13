namespace LexScholar.Infrastructure.Migrations

open Microsoft.EntityFrameworkCore.Infrastructure
open Microsoft.EntityFrameworkCore.Migrations
open LexScholar.Infrastructure

[<DbContext(typeof<WorkspaceDb>); Migration("20261209000000_DocumentRetrievalIndex")>]
type DocumentRetrievalIndex() =
    inherit Migration()
    override _.Up(migration: MigrationBuilder) =
        migration.Sql("""
CREATE TABLE DocumentIndexStates (
    DocumentId TEXT NOT NULL PRIMARY KEY,
    Status TEXT NOT NULL,
    IndexedPageCount INTEGER NOT NULL DEFAULT 0,
    ReadablePageCount INTEGER NOT NULL DEFAULT 0,
    UnreadablePageCount INTEGER NOT NULL DEFAULT 0,
    IndexVersion INTEGER NOT NULL DEFAULT 1,
    UpdatedUtc TEXT NOT NULL,
    ErrorCode TEXT NULL,
    CONSTRAINT CK_DocumentIndexStates_Status CHECK (Status IN ('pending', 'indexed', 'failed')),
    CONSTRAINT CK_DocumentIndexStates_Counts CHECK (IndexedPageCount >= 0 AND ReadablePageCount >= 0 AND UnreadablePageCount >= 0 AND IndexedPageCount = ReadablePageCount + UnreadablePageCount),
    CONSTRAINT CK_DocumentIndexStates_IndexVersion CHECK (IndexVersion >= 1),
    CONSTRAINT CK_DocumentIndexStates_ErrorCode CHECK ((ErrorCode IS NULL OR ErrorCode IN ('document_unavailable', 'extraction_failed')) AND ((Status = 'failed' AND ErrorCode IS NOT NULL) OR (Status <> 'failed' AND ErrorCode IS NULL))),
    FOREIGN KEY (DocumentId) REFERENCES LibraryDocuments (Id) ON DELETE CASCADE
);

CREATE TABLE DocumentPages (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    DocumentId TEXT NOT NULL,
    PageNumber INTEGER NOT NULL,
    IsReadable INTEGER NOT NULL,
    CharCount INTEGER NOT NULL,
    Text TEXT NOT NULL,
    CONSTRAINT CK_DocumentPages_PageNumber CHECK (PageNumber >= 1),
    CONSTRAINT CK_DocumentPages_IsReadable CHECK (IsReadable IN (0, 1)),
    CONSTRAINT CK_DocumentPages_CharCount CHECK (CharCount >= 0),
    FOREIGN KEY (DocumentId) REFERENCES LibraryDocuments (Id) ON DELETE CASCADE
);

CREATE UNIQUE INDEX IX_DocumentPages_DocumentId_PageNumber ON DocumentPages (DocumentId, PageNumber);
CREATE INDEX IX_DocumentPages_Unreadable ON DocumentPages (DocumentId, PageNumber) WHERE IsReadable = 0;

CREATE VIRTUAL TABLE DocumentPagesFts USING fts5(
    Text,
    content='DocumentPages',
    content_rowid='Id',
    tokenize='unicode61 remove_diacritics 2'
);

CREATE TRIGGER TR_DocumentPages_AI AFTER INSERT ON DocumentPages BEGIN
    INSERT INTO DocumentPagesFts(rowid, Text) VALUES (new.Id, new.Text);
END;

CREATE TRIGGER TR_DocumentPages_AD AFTER DELETE ON DocumentPages BEGIN
    INSERT INTO DocumentPagesFts(DocumentPagesFts, rowid, Text) VALUES('delete', old.Id, old.Text);
END;

CREATE TRIGGER TR_DocumentPages_AU AFTER UPDATE ON DocumentPages BEGIN
    INSERT INTO DocumentPagesFts(DocumentPagesFts, rowid, Text) VALUES('delete', old.Id, old.Text);
    INSERT INTO DocumentPagesFts(rowid, Text) VALUES (new.Id, new.Text);
END;
        """) |> ignore
    override _.Down(migration: MigrationBuilder) =
        migration.Sql("""
DROP TRIGGER IF EXISTS TR_DocumentPages_AU;
DROP TRIGGER IF EXISTS TR_DocumentPages_AD;
DROP TRIGGER IF EXISTS TR_DocumentPages_AI;
DROP TABLE IF EXISTS DocumentPagesFts;
DROP TABLE IF EXISTS DocumentPages;
DROP TABLE IF EXISTS DocumentIndexStates;
        """) |> ignore
