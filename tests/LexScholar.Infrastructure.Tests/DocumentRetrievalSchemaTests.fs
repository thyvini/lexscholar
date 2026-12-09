module LexScholar.Infrastructure.Tests.DocumentRetrievalSchemaTests

open System
open Microsoft.Data.Sqlite
open Microsoft.EntityFrameworkCore
open LexScholar.Infrastructure
open LexScholar.Infrastructure.Tests.SchemaTestSupport
open Xunit

let private sha = "0fcd00dc1ad92711575dfde326cda6c56b8fd83b0a01462cab6bfd012dcbe93b"

let private addDocument (connection: SqliteConnection) (id: Guid) (storageKey: string) =
    execute
        connection
        $"INSERT INTO LibraryDocuments (Id, Sha256, StorageKey, OriginalFileName, ByteLength, PageCount, ImportedUtc) VALUES ('{id:D}', '{sha}', '{storageKey}', 'constituicao.pdf', 1024, 3, '2026-12-09T12:00:00.0000000Z')"

let private count (connection: SqliteConnection) (sql: string) =
    scalar connection sql :?> int64

[<Fact; Trait("Task", "T003")>]
let ``migration creates DocumentIndexStates, DocumentPages, FTS5 virtual table, triggers, and matches model snapshot`` () =
    use directory = new TemporaryDirectory()
    WorkspaceDb.initialize directory.Path
    use connection = openConnection directory.Path

    Assert.True(tableExists connection "DocumentIndexStates", "Expected DocumentIndexStates table")
    Assert.True(tableExists connection "DocumentPages", "Expected DocumentPages table")
    Assert.True(tableExists connection "DocumentPagesFts", "Expected DocumentPagesFts virtual table")

    let triggerCount =
        count
            connection
            "SELECT count(*) FROM sqlite_master WHERE type = 'trigger' AND name IN ('TR_DocumentPages_AI', 'TR_DocumentPages_AD', 'TR_DocumentPages_AU')"
    Assert.Equal(3L, triggerCount)

    use db = WorkspaceDb.create directory.Path
    Assert.Contains("20261209000000_DocumentRetrievalIndex", db.Database.GetAppliedMigrations())
    Assert.Empty(db.Database.GetPendingMigrations())
    Assert.False(db.Database.HasPendingModelChanges())

[<Fact; Trait("Task", "T003")>]
let ``DocumentIndexStates and DocumentPages enforce CHECK and uniqueness constraints`` () =
    use directory = new TemporaryDirectory()
    WorkspaceDb.initialize directory.Path
    use connection = openConnection directory.Path
    let docId = Guid.NewGuid()
    addDocument connection docId "key-constraints-1"

    // Invalid status rejected
    Assert.Throws<SqliteException>(fun () ->
        execute
            connection
            $"INSERT INTO DocumentIndexStates (DocumentId, Status, IndexedPageCount, ReadablePageCount, UnreadablePageCount, IndexVersion, UpdatedUtc, ErrorCode) VALUES ('{docId:D}', 'indexing', 0, 0, 0, 1, '2026-12-09T12:00:00.0000000Z', NULL)")
    |> ignore

    // Failed without errorCode rejected
    Assert.Throws<SqliteException>(fun () ->
        execute
            connection
            $"INSERT INTO DocumentIndexStates (DocumentId, Status, IndexedPageCount, ReadablePageCount, UnreadablePageCount, IndexVersion, UpdatedUtc, ErrorCode) VALUES ('{docId:D}', 'failed', 0, 0, 0, 1, '2026-12-09T12:00:00.0000000Z', NULL)")
    |> ignore

    // Indexed with errorCode rejected
    Assert.Throws<SqliteException>(fun () ->
        execute
            connection
            $"INSERT INTO DocumentIndexStates (DocumentId, Status, IndexedPageCount, ReadablePageCount, UnreadablePageCount, IndexVersion, UpdatedUtc, ErrorCode) VALUES ('{docId:D}', 'indexed', 3, 2, 1, 1, '2026-12-09T12:00:00.0000000Z', 'extraction_failed')")
    |> ignore

    // Mismatched page counts rejected
    Assert.Throws<SqliteException>(fun () ->
        execute
            connection
            $"INSERT INTO DocumentIndexStates (DocumentId, Status, IndexedPageCount, ReadablePageCount, UnreadablePageCount, IndexVersion, UpdatedUtc, ErrorCode) VALUES ('{docId:D}', 'indexed', 3, 2, 0, 1, '2026-12-09T12:00:00.0000000Z', NULL)")
    |> ignore

    // PageNumber < 1 rejected
    Assert.Throws<SqliteException>(fun () ->
        execute
            connection
            $"INSERT INTO DocumentPages (DocumentId, PageNumber, IsReadable, CharCount, Text) VALUES ('{docId:D}', 0, 1, 5, 'texto')")
    |> ignore

    // Duplicate (DocumentId, PageNumber) rejected
    execute
        connection
        $"INSERT INTO DocumentPages (DocumentId, PageNumber, IsReadable, CharCount, Text) VALUES ('{docId:D}', 1, 1, 5, 'texto')"
    Assert.Throws<SqliteException>(fun () ->
        execute
            connection
            $"INSERT INTO DocumentPages (DocumentId, PageNumber, IsReadable, CharCount, Text) VALUES ('{docId:D}', 1, 1, 5, 'outro')")
    |> ignore

[<Fact; Trait("Task", "T003")>]
let ``FTS5 indexes Portuguese diacritics, updates via triggers, cascades on LibraryDocuments delete, and passes integrity-check`` () =
    use directory = new TemporaryDirectory()
    WorkspaceDb.initialize directory.Path
    use connection = openConnection directory.Path
    let docId = Guid.NewGuid()
    addDocument connection docId "key-fts-cascade-1"

    execute
        connection
        $"INSERT INTO DocumentIndexStates (DocumentId, Status, IndexedPageCount, ReadablePageCount, UnreadablePageCount, IndexVersion, UpdatedUtc, ErrorCode) VALUES ('{docId:D}', 'indexed', 2, 1, 1, 1, '2026-12-09T12:00:00.0000000Z', NULL)"
    execute
        connection
        $"INSERT INTO DocumentPages (DocumentId, PageNumber, IsReadable, CharCount, Text) VALUES ('{docId:D}', 1, 1, 54, 'A Constituição Federal garante reparação por danos morais.')"
    execute
        connection
        $"INSERT INTO DocumentPages (DocumentId, PageNumber, IsReadable, CharCount, Text) VALUES ('{docId:D}', 2, 0, 0, '')"

    // Diacritic-insensitive + quoted phrase + prefix MATCH works via unicode61 remove_diacritics 2
    Assert.Equal(
        1L,
        count connection """SELECT count(*) FROM DocumentPagesFts WHERE DocumentPagesFts MATCH '"constituicao" "danos morais" "repar"*'""")

    // Update trigger keeps FTS synchronized
    execute
        connection
        $"UPDATE DocumentPages SET Text = 'Jurisprudência consolidada do Supremo Tribunal Federal.' WHERE DocumentId = '{docId:D}' AND PageNumber = 1"
    Assert.Equal(
        0L,
        count connection """SELECT count(*) FROM DocumentPagesFts WHERE DocumentPagesFts MATCH '"danos morais"'""")
    Assert.Equal(
        1L,
        count connection """SELECT count(*) FROM DocumentPagesFts WHERE DocumentPagesFts MATCH '"jurisprudencia"'""")

    // Deleting the parent LibraryDocuments row cascades to DocumentIndexStates, DocumentPages, and DocumentPagesFts via TR_DocumentPages_AD
    execute connection $"DELETE FROM LibraryDocuments WHERE Id = '{docId:D}'"

    Assert.Equal(0L, count connection $"SELECT count(*) FROM DocumentIndexStates WHERE DocumentId = '{docId:D}'")
    Assert.Equal(0L, count connection $"SELECT count(*) FROM DocumentPages WHERE DocumentId = '{docId:D}'")
    Assert.Equal(
        0L,
        count connection """SELECT count(*) FROM DocumentPagesFts WHERE DocumentPagesFts MATCH '"jurisprudencia"'""")

    // FTS5 integrity-check succeeds with zero corruption after insert/update/cascade-delete
    execute connection "INSERT INTO DocumentPagesFts(DocumentPagesFts) VALUES('integrity-check')"
