module LexScholar.Infrastructure.Tests.ProjectGoogleDocRepositoryTests

open System
open LexScholar.Domain
open LexScholar.Infrastructure
open LexScholar.Infrastructure.Tests.SchemaTestSupport
open Xunit

[<Fact; Trait("Task", "T003")>]
let ``ProjectGoogleDocs table stores only metadata columns and cascades when project is deleted`` () =
    use dir = new TemporaryDirectory()
    WorkspaceDb.initialize dir.Path

    use conn = openConnection dir.Path
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "PRAGMA table_info(ProjectGoogleDocs)"
    use reader = cmd.ExecuteReader()
    let columns = [ while reader.Read() do yield reader.GetString(1) ]
    Assert.Equal<string list>([ "ProjectId"; "DocumentId"; "LinkedUtc" ], columns)

    let now = DateTimeOffset(2026, 12, 8, 15, 0, 0, TimeSpan.Zero)
    let wsId, projectId = Guid.NewGuid(), Guid.NewGuid()
    do
        use db = WorkspaceDb.create dir.Path
        db.Add(WorkspaceRow(Id = wsId, CreatedUtc = now)) |> ignore
        db.SaveChanges() |> ignore
        db.Add(ResearchProjectRow(Id = projectId, WorkspaceId = wsId, Name = "Tese", NormalizedName = "TESE", CreatedUtc = now)) |> ignore
        db.SaveChanges() |> ignore

    Assert.True(ProjectGoogleDocRepository.projectExists dir.Path projectId)
    Assert.False(ProjectGoogleDocRepository.projectExists dir.Path (Guid.NewGuid()))
    Assert.Equal(None, ProjectGoogleDocRepository.find dir.Path projectId)

    let first : ProjectGoogleDocLink = { ProjectId = projectId; DocumentId = "doc_first"; LinkedUtc = now }
    ProjectGoogleDocRepository.save dir.Path first
    Assert.Equal(Some first, ProjectGoogleDocRepository.find dir.Path projectId)

    // Upsert replaces existing project link
    let second : ProjectGoogleDocLink = { ProjectId = projectId; DocumentId = "doc_second"; LinkedUtc = now.AddMinutes(5.0) }
    ProjectGoogleDocRepository.save dir.Path second
    Assert.Equal(Some second, ProjectGoogleDocRepository.find dir.Path projectId)

    // Deleting the project cascades to ProjectGoogleDocs
    execute conn $"DELETE FROM ResearchProjects WHERE Id = '{projectId:D}'"
    Assert.Equal(None, ProjectGoogleDocRepository.find dir.Path projectId)

[<Fact; Trait("Task", "T003")>]
let ``ProjectGoogleDocRepository.delete removes link idempotently`` () =
    use dir = new TemporaryDirectory()
    WorkspaceDb.initialize dir.Path
    let now = DateTimeOffset(2026, 12, 8, 15, 0, 0, TimeSpan.Zero)
    let wsId, projectId = Guid.NewGuid(), Guid.NewGuid()
    do
        use db = WorkspaceDb.create dir.Path
        db.Add(WorkspaceRow(Id = wsId, CreatedUtc = now)) |> ignore
        db.SaveChanges() |> ignore
        db.Add(ResearchProjectRow(Id = projectId, WorkspaceId = wsId, Name = "Artigo", NormalizedName = "ARTIGO", CreatedUtc = now)) |> ignore
        db.SaveChanges() |> ignore

    let store = ProjectGoogleDocRepository.storeFor dir.Path
    let link : ProjectGoogleDocLink = { ProjectId = projectId; DocumentId = "doc_del"; LinkedUtc = now }
    store.SaveLink link
    Assert.Equal(Some link, store.FindLink projectId)
    store.DeleteLink projectId
    Assert.Equal(None, store.FindLink projectId)
    // Idempotent second delete does not throw
    store.DeleteLink projectId
