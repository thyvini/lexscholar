module LexScholar.Infrastructure.Tests.RetrievalRepositoryTests

open System
open System.Threading
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure
open LexScholar.Infrastructure.Tests.SchemaTestSupport
open Xunit

let private addProject directory name =
    let workspaceId = ProjectRepository.resolveWorkspace directory
    match ProjectRepository.create directory workspaceId (Guid.NewGuid()) name DateTimeOffset.UtcNow with
    | Ok project -> project.Id
    | Error err -> failwithf "Could not create project: %A" err

let private addDocument directory (fileName: string) (pageCount: int) =
    let id = Guid.NewGuid()
    let doc : LibraryDocument =
        { Id = id
          Sha256 = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")
          StorageKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")
          OriginalFileName = fileName
          ByteLength = 2048L
          PageCount = pageCount
          ImportedUtc = DateTimeOffset.UtcNow }
    (LibraryRepository.insert directory doc CancellationToken.None).GetAwaiter().GetResult()
    id

let private associate directory projectId documentId =
    let item : ProjectDocument =
        { ProjectId = projectId
          DocumentId = documentId
          Role = FocusedSource
          AddedUtc = DateTimeOffset.UtcNow }
    match LibraryRepository.associate directory item with
    | Ok _ -> ()
    | Error err -> failwithf "Could not associate document: %A" err

let private parseQuery q =
    match RetrievalQuery.parse q with
    | Ok parsed -> parsed
    | Error err -> failwithf "Expected valid query: %A" err

[<Fact; Trait("Task", "T004")>]
let ``RetrievalRepository indexes pages, ranks Portuguese FTS5 hits with snippets, scopes queries, and reports coverage`` () =
    use directory = new TemporaryDirectory()
    WorkspaceDb.initialize directory.Path
    let coordination = LibraryCoordination()

    let projectA = addProject directory.Path "Projeto A"
    let projectB = addProject directory.Path "Projeto B"

    let docA = addDocument directory.Path "recurso-stf.pdf" 3
    let docImageOnly = addDocument directory.Path "escaneado.pdf" 2
    let docB = addDocument directory.Path "contrato.pdf" 1
    let docPending = addDocument directory.Path "pendente.pdf" 4

    associate directory.Path projectA docA
    associate directory.Path projectA docImageOnly
    associate directory.Path projectB docB

    // Before indexing, all 4 docs are pending/missing
    let initialPending = RetrievalRepository.listPendingOrMissing directory.Path
    Assert.Equal(4, initialPending.Length)

    // Index docA (page 2 unreadable, pages 1 & 3 readable)
    RetrievalRepository.saveIndexedPages coordination directory.Path docA
        [ { Number = 1; Text = "Nos termos da Constituição Federal, cabe reparação por danos morais." }
          { Number = 2; Text = "   " }
          { Number = 3; Text = "Responsabilidade civil e danos morais segundo o STF." } ]

    // Index image-only docImageOnly
    RetrievalRepository.saveIndexedPages coordination directory.Path docImageOnly
        [ { Number = 1; Text = "" }
          { Number = 2; Text = "---" } ]

    // Index docB in projectB
    RetrievalRepository.saveIndexedPages coordination directory.Path docB
        [ { Number = 1; Text = "Constituição e contrato administrativo." } ]

    // Only docPending remains pending/missing
    Assert.Equal<Guid list>([ docPending ], RetrievalRepository.listPendingOrMissing directory.Path)

    let store = RetrievalRepository.storeFor directory.Path

    // Project A diacritic-insensitive + phrase search matches docA page 1 only (not docB in projectB)
    let pageA = RetrievalRepository.search directory.Path (RetrievalScope.Project projectA) (parseQuery """constituicao "danos morais" """) 20 0
    Assert.Equal(1, pageA.TotalHits)
    Assert.Single(pageA.Hits) |> ignore
    let hit = pageA.Hits.Head
    Assert.Equal(docA, hit.DocumentId)
    Assert.Equal("recurso-stf.pdf", hit.OriginalFileName)
    Assert.Equal(3, hit.PageCount)
    Assert.Equal(1, hit.PageNumber)
    Assert.True(hit.Snippet |> List.exists (fun seg -> seg.IsMatch), "Expected at least one matched snippet segment")
    let snippetText = hit.Snippet |> List.map _.Text |> String.concat ""
    Assert.Contains("Constituição", snippetText)
    Assert.Contains("danos morais", snippetText)
    Assert.True(
        hit.Snippet |> List.exists (fun seg -> seg.IsMatch && seg.Text.StartsWith "Constitui"),
        "Expected the matched term to be its own matched segment")
    Assert.All(
        hit.Snippet,
        fun seg ->
            Assert.False(
                seg.Text.Contains '\u001E' || seg.Text.Contains '\u001F',
                "Snippet markers must never leak into segment text"))
    Assert.Equal(2, pageA.Coverage.TotalDocuments)
    Assert.Equal(2, pageA.Coverage.IndexedDocuments)
    Assert.Equal(0, pageA.Coverage.PendingDocuments)
    Assert.Equal(3, pageA.Coverage.UnreadablePages)
    Assert.Equal(2, pageA.Coverage.DocumentsWithUnreadablePages)
    Assert.Equal(1, pageA.Coverage.FullyUnreadableDocuments)

    // Document scope restricts the same search to a single document
    let pageDoc = RetrievalRepository.search directory.Path (RetrievalScope.Document docA) (parseQuery "constituicao") 20 0
    Assert.Equal(1, pageDoc.TotalHits)
    Assert.Equal(docA, pageDoc.Hits.Head.DocumentId)
    Assert.Equal(1, pageDoc.Hits.Head.PageNumber)

    // Library scope finds both docA page 1 and docB page 1 for "constituicao"
    let pageLib = RetrievalRepository.search directory.Path RetrievalScope.Library (parseQuery "constituicao") 20 0
    Assert.Equal(2, pageLib.TotalHits)
    Assert.Equal(4, pageLib.Coverage.TotalDocuments)
    Assert.Equal(3, pageLib.Coverage.IndexedDocuments)
    Assert.Equal(1, pageLib.Coverage.PendingDocuments)

    // Document index details expose exact unreadable page numbers
    match Retrieval.documentIndex store docA with
    | Error err -> Assert.Fail $"Expected Ok, got Error {err}"
    | Ok info ->
        Assert.Equal(IndexStatus.Indexed, info.Status)
        Assert.Equal(3, info.TotalPages)
        Assert.Equal(3, info.IndexedPages)
        Assert.Equal(2, info.ReadablePages)
        Assert.Equal(1, info.UnreadablePages)
        Assert.Equal<int list>([ 2 ], info.UnreadablePageNumbers)
        Assert.True(info.UpdatedUtc.IsSome)

    // Pending document returns Pending with empty unreadable list
    match Retrieval.documentIndex store docPending with
    | Error err -> Assert.Fail $"Expected Ok, got Error {err}"
    | Ok info ->
        Assert.Equal(IndexStatus.Pending, info.Status)
        Assert.Equal(4, info.TotalPages)
        Assert.Equal(0, info.IndexedPages)
        Assert.Empty(info.UnreadablePageNumbers)
        Assert.True(info.UpdatedUtc.IsNone)

    // F011 grounding loader loads exact readable pages in requested order
    let grounded = Retrieval.loadPassages store [ (docB, 1); (docA, 3); (docA, 2) ]
    Assert.Equal(2, grounded.Length)
    Assert.Equal((docB, 1), (grounded[0].DocumentId, grounded[0].PageNumber))
    Assert.Equal((docA, 3), (grounded[1].DocumentId, grounded[1].PageNumber))

[<Fact; Trait("Task", "T004")>]
let ``RetrievalRepository excludes pending deletions from search, coverage, index lookup, backfill, and F011 grounding`` () =
    use directory = new TemporaryDirectory()
    WorkspaceDb.initialize directory.Path
    let coordination = LibraryCoordination()

    let docKeep = addDocument directory.Path "manter.pdf" 1
    let docDelete = addDocument directory.Path "excluir.pdf" 1
    let docFail = addDocument directory.Path "falhou.pdf" 1

    RetrievalRepository.saveIndexedPages coordination directory.Path docKeep
        [ { Number = 1; Text = "Jurisprudência consolidada." } ]
    RetrievalRepository.saveIndexedPages coordination directory.Path docDelete
        [ { Number = 1; Text = "Jurisprudência em exclusão." } ]
    RetrievalRepository.markFailed coordination directory.Path docFail "unexpected_raw_exception"

    // Sanitized error code recorded on failure, and reindexable lists failed docs
    match RetrievalRepository.getDocumentIndex directory.Path docFail with
    | Some info -> Assert.Equal(IndexStatus.Failed IndexErrorCode.extractionFailed, info.Status)
    | None -> Assert.Fail "Expected failed doc info"
    Assert.Contains(docFail, RetrievalRepository.listReindexable directory.Path None)

    // Admit deletion for docDelete
    let revision =
        match LibraryDeletion.preview (LibraryDeletionRepository.capture directory.Path) [ docDelete ] with
        | Ok preview -> preview.Revision
        | Error err -> failwithf "Could not compute preview: %A" err
    match LibraryDeletionRepository.admit coordination directory.Path (Guid.NewGuid()) [ docDelete ] revision with
    | Ok _ -> ()
    | Error err -> failwithf "Could not admit deletion: %A" err

    // Excluded from search, index lookup, coverage, reindexable, and getPageTexts
    let page = RetrievalRepository.search directory.Path RetrievalScope.Library (parseQuery "jurisprudencia") 20 0
    Assert.Equal(1, page.TotalHits)
    Assert.Equal(docKeep, page.Hits.Head.DocumentId)
    Assert.Equal(2, page.Coverage.TotalDocuments)
    Assert.True((RetrievalRepository.getDocumentIndex directory.Path docDelete).IsNone)
    Assert.DoesNotContain(docDelete, RetrievalRepository.listPendingOrMissing directory.Path)
    Assert.DoesNotContain(docDelete, RetrievalRepository.listReindexable directory.Path None)
    Assert.Empty(RetrievalRepository.getPageTexts directory.Path [ (docDelete, 1) ])

    // Attempting to save pages for a pending-deletion doc is silently ignored
    RetrievalRepository.saveIndexedPages coordination directory.Path docDelete
        [ { Number = 1; Text = "Não deve reaparecer." } ]
    Assert.Equal(1, (RetrievalRepository.search directory.Path RetrievalScope.Library (parseQuery "jurisprudencia") 20 0).TotalHits)

[<Fact; Trait("Task", "T004")>]
let ``RetrievalRepository orders hits by BM25 rank across pages of one document`` () =
    use directory = new TemporaryDirectory()
    WorkspaceDb.initialize directory.Path
    let coordination = LibraryCoordination()

    let project = addProject directory.Path "Projeto Ranking"
    let doc = addDocument directory.Path "ranking.pdf" 3
    associate directory.Path project doc

    RetrievalRepository.saveIndexedPages coordination directory.Path doc
        [ { Number = 1; Text = "Licitação." }
          { Number = 2; Text = "Licitação licitação licitação. Licitação." }
          { Number = 3; Text = "Licitação licitação." } ]

    let page = RetrievalRepository.search directory.Path (RetrievalScope.Document doc) (parseQuery "licitacao") 20 0
    Assert.Equal(3, page.TotalHits)
    // Higher term frequency relative to page length ranks first; equal scores
    // fall back to DocumentId then PageNumber, so the order is deterministic.
    Assert.Equal<int list>([ 2; 3; 1 ], page.Hits |> List.map _.PageNumber)

[<Fact; Trait("Task", "T004")>]
let ``RetrievalRepository markPending clears searchable pages and a reindex replaces them`` () =
    use directory = new TemporaryDirectory()
    WorkspaceDb.initialize directory.Path
    let coordination = LibraryCoordination()

    let project = addProject directory.Path "Projeto Reindexar"
    let doc = addDocument directory.Path "reindexar.pdf" 2
    associate directory.Path project doc

    RetrievalRepository.saveIndexedPages coordination directory.Path doc
        [ { Number = 1; Text = "Contrato antigo." }
          { Number = 2; Text = "Cláusula antigo." } ]
    Assert.Equal(2, (RetrievalRepository.search directory.Path RetrievalScope.Library (parseQuery "antigo") 20 0).TotalHits)

    RetrievalRepository.markPending coordination directory.Path doc

    // Pending means no searchable pages, no grounding text, and backfill sees it.
    match RetrievalRepository.getDocumentIndex directory.Path doc with
    | Some info ->
        Assert.Equal(IndexStatus.Pending, info.Status)
        Assert.Equal(0, info.IndexedPages)
        Assert.True(info.UpdatedUtc.IsSome)
    | None -> Assert.Fail "Expected pending doc info"
    Assert.Equal(0, (RetrievalRepository.search directory.Path RetrievalScope.Library (parseQuery "antigo") 20 0).TotalHits)
    Assert.Empty(RetrievalRepository.getPageTexts directory.Path [ (doc, 1) ])
    Assert.Contains(doc, RetrievalRepository.listPendingOrMissing directory.Path)

    // Reindexing replaces the pages in place (ExecuteDelete plus FTS triggers).
    RetrievalRepository.saveIndexedPages coordination directory.Path doc
        [ { Number = 1; Text = "Contrato novo." }
          { Number = 2; Text = "Cláusula novo." } ]
    Assert.Equal(0, (RetrievalRepository.search directory.Path RetrievalScope.Library (parseQuery "antigo") 20 0).TotalHits)
    Assert.Equal(2, (RetrievalRepository.search directory.Path RetrievalScope.Library (parseQuery "novo") 20 0).TotalHits)
    match RetrievalRepository.getDocumentIndex directory.Path doc with
    | Some info ->
        Assert.Equal(IndexStatus.Indexed, info.Status)
        Assert.Equal(2, info.IndexedPages)
    | None -> Assert.Fail "Expected indexed doc info"
