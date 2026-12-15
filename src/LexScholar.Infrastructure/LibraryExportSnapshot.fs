/// A consistent read of export metadata on one SQLite connection.
module LexScholar.Infrastructure.LibraryExportSnapshot

open System.Linq
open Microsoft.Data.Sqlite
open Microsoft.EntityFrameworkCore
open LexScholar.Application
open LexScholar.Domain

type Snapshot =
    { Documents: LibraryDocumentRow list
      Projects: ResearchProjectRow list
      Associations: ProjectDocumentRow list
      Summaries: (SummaryKey * StoredSummary) list
      Notes: Notebook.StoredProjectNote list }

/// The callback runs inside a deferred read transaction whose first read has
/// already established the SQLite snapshot. The context must not escape it.
let withSnapshot directory (read: WorkspaceDb -> 'a) =
    use db = WorkspaceDb.create directory
    db.Database.OpenConnection()
    let connection = db.Database.GetDbConnection() :?> SqliteConnection
    use transaction = connection.BeginTransaction(deferred = true)
    db.Database.UseTransaction(transaction) |> ignore
    db.Set<LibraryDocumentRow>().AsNoTracking().Count() |> ignore
    read db

let read (db: WorkspaceDb) =
    let associations = db.Set<ProjectDocumentRow>().AsNoTracking().ToList() |> Seq.toList

    // Notes are read on this same connection/transaction, and their stored
    // citations go through the fail-closed codec: an unknown or malformed
    // version aborts the whole capture instead of silently dropping citations.
    let notes =
        db.Set<ProjectNoteRow>().AsNoTracking().ToList()
        |> Seq.map (fun row ->
            { Id = row.Id
              ProjectId = row.ProjectId
              Title = row.Title
              Body = row.Body
              Citations = ProjectNoteRepository.deserializeCitations row.Citations
              CreatedUtc = row.CreatedUtc
              UpdatedUtc = row.UpdatedUtc } : Notebook.StoredProjectNote)
        |> Seq.toList

    let projectIds =
        associations
        |> List.map (fun item -> item.ProjectId)
        |> List.append (notes |> List.map (fun note -> note.ProjectId))
        |> Set.ofList

    { Documents = db.Set<LibraryDocumentRow>().AsNoTracking().ToList() |> Seq.toList
      Projects = db.Set<ResearchProjectRow>().AsNoTracking().ToList() |> Seq.filter (fun project -> projectIds.Contains project.Id) |> Seq.toList
      Associations = associations
      Summaries =
        db.Set<DocumentSummaryRow>().AsNoTracking().ToList()
        |> Seq.map (fun row ->
            let key = { Project = row.ProjectId; Document = row.DocumentId }
            key, SummaryRepository.deserialize key row.GeneratedAt row.Content)
        |> Seq.toList
      Notes = notes }

let capture directory = withSnapshot directory read
