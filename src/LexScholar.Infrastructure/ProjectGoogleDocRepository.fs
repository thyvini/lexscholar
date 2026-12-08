/// SQLite persistence for a project's linked read-only Google Doc reference (F007 T003).
/// Stores metadata only (`ProjectId`, `DocumentId`, `LinkedUtc`); never persists document text.
module LexScholar.Infrastructure.ProjectGoogleDocRepository

open System
open System.Linq
open Microsoft.EntityFrameworkCore
open LexScholar.Application
open LexScholar.Domain

let private rowsOf (db: WorkspaceDb) (projectId: Guid) =
    query {
        for row in db.Set<ProjectGoogleDocRow>() do
        where (row.ProjectId = projectId)
        select row
    }

let projectExists (dataDirectory: string) (projectId: Guid) : bool =
    use db = WorkspaceDb.create dataDirectory
    query {
        for row in db.Set<ResearchProjectRow>().AsNoTracking() do
        where (row.Id = projectId)
        select row.Id
    }
    |> Seq.isEmpty
    |> not

let find (dataDirectory: string) (projectId: Guid) : ProjectGoogleDocLink option =
    use db = WorkspaceDb.create dataDirectory
    query {
        for row in db.Set<ProjectGoogleDocRow>().AsNoTracking() do
        where (row.ProjectId = projectId)
        select row
    }
    |> Seq.tryHead
    |> Option.map (fun row ->
        { ProjectId = row.ProjectId
          DocumentId = row.DocumentId
          LinkedUtc = row.LinkedUtc })

let save (dataDirectory: string) (link: ProjectGoogleDocLink) : unit =
    use db = WorkspaceDb.create dataDirectory
    match rowsOf db link.ProjectId |> Seq.tryHead with
    | Some row ->
        row.DocumentId <- link.DocumentId
        row.LinkedUtc <- link.LinkedUtc
    | None ->
        db.Add(ProjectGoogleDocRow(ProjectId = link.ProjectId, DocumentId = link.DocumentId, LinkedUtc = link.LinkedUtc)) |> ignore
    db.SaveChanges() |> ignore

let delete (dataDirectory: string) (projectId: Guid) : unit =
    use db = WorkspaceDb.create dataDirectory
    (rowsOf db projectId).ExecuteDelete() |> ignore

let storeFor (dataDirectory: string) : GoogleDocsAccess.ProjectGoogleDocStore =
    { ProjectExists = projectExists dataDirectory
      FindLink = find dataDirectory
      SaveLink = save dataDirectory
      DeleteLink = delete dataDirectory }
