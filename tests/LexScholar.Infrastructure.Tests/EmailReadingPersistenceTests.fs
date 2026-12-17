module LexScholar.Infrastructure.Tests.EmailReadingPersistenceTests

open System
open System.IO
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure
open LexScholar.Infrastructure.Tests.SchemaTestSupport
open Xunit

let private ownerOnly = UnixFileMode.UserRead ||| UnixFileMode.UserWrite

let private now = DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero)

let private schedule (projectId: Guid) : EmailReadingSchedule =
    { ProjectId = projectId
      Enabled = true
      TimeOfDay = "07:30"
      TimeZoneId = "America/Sao_Paulo"
      RecurringAiConsentUtc = Some now
      RecurringAiProviderLabel = Some "OpenAI"
      RecurringAiServiceHost = Some "api.openai.com"
      RecurringAiModel = Some "gpt-test"
      LastFiredLocalDate = None
      LastSkipReason = None
      CreatedUtc = now
      UpdatedUtc = now }

let private delivery (projectId: Guid) (id: Guid) (attempted: DateTimeOffset) : EmailReadingDelivery =
    { Id = id
      ProjectId = projectId
      Status = DeliveryStatus.Accepted
      Trigger = DeliveryTrigger.Manual
      AttemptedUtc = attempted
      RecipientMasked = "p***@exemplo.org"
      SourceDocumentCount = 3
      ProviderLabel = Some "OpenAI"
      ServiceHost = Some "api.openai.com"
      Model = Some "gpt-test"
      GmailMessageId = Some "msg-1"
      ErrorCode = None }

let private addProject (dir: TemporaryDirectory) =
    WorkspaceDb.initialize dir.Path
    let wsId, projectId = Guid.NewGuid(), Guid.NewGuid()
    do
        use db = WorkspaceDb.create dir.Path
        db.Add(WorkspaceRow(Id = wsId, CreatedUtc = now)) |> ignore
        db.SaveChanges() |> ignore
        db.Add(ResearchProjectRow(Id = projectId, WorkspaceId = wsId, Name = "Tese", NormalizedName = "TESE", CreatedUtc = now)) |> ignore
        db.SaveChanges() |> ignore
    wsId, projectId

let private columnsOf (conn: Microsoft.Data.Sqlite.SqliteConnection) table =
    use cmd = conn.CreateCommand()
    cmd.CommandText <- $"PRAGMA table_info({table})"
    use reader = cmd.ExecuteReader()
    [ while reader.Read() do yield reader.GetString(1), reader.GetInt32(3) ]

[<Fact; Trait("Task", "T003")>]
let ``migration creates schedule and delivery tables with LastSkipReason NULL and cascade FKs`` () =
    use dir = new TemporaryDirectory()
    let _, projectId = addProject dir
    use conn = openConnection dir.Path
    Assert.True(tableExists conn "EmailReadingSchedules")
    Assert.True(tableExists conn "EmailReadingDeliveries")

    let scheduleCols = columnsOf conn "EmailReadingSchedules"
    Assert.Equal<string list>(
        [ "ProjectId"; "Enabled"; "TimeOfDay"; "TimeZoneId"; "RecurringAiConsentUtc"
          "RecurringAiProviderLabel"; "RecurringAiServiceHost"; "RecurringAiModel"
          "LastFiredLocalDate"; "LastSkipReason"; "CreatedUtc"; "UpdatedUtc" ],
        scheduleCols |> List.map fst)
    // LastSkipReason is nullable (notnull flag = 0)
    Assert.Equal(0, scheduleCols |> List.find (fun (n, _) -> n = "LastSkipReason") |> snd)

    let deliveryCols = columnsOf conn "EmailReadingDeliveries"
    Assert.Equal<string list>(
        [ "Id"; "ProjectId"; "Status"; "Trigger"; "AttemptedUtc"; "RecipientMasked"
          "SourceDocumentCount"; "ProviderLabel"; "ServiceHost"; "Model"; "GmailMessageId"; "ErrorCode" ],
        deliveryCols |> List.map fst)
    // Zero body storage: no body/html/text column anywhere in deliveries.
    for name, _ in deliveryCols do
        Assert.False(name.ToLowerInvariant().Contains("body") || name.ToLowerInvariant().Contains("html") || name = "Text")

    // FK cascades to ResearchProjects
    let fkTables =
        [ for table in [ "EmailReadingSchedules"; "EmailReadingDeliveries" ] ->
            use cmd = conn.CreateCommand()
            cmd.CommandText <- $"PRAGMA foreign_key_list({table})"
            use reader = cmd.ExecuteReader()
            [ while reader.Read() do yield reader.GetString(2), reader.GetString(6) ] ]
    for fks in fkTables do
        Assert.Contains(("ResearchProjects", "CASCADE"), fks)

    // Delivery history index exists
    let indexCount = scalar conn "SELECT count(*) FROM sqlite_master WHERE type='index' AND name='IX_EmailReadingDeliveries_ProjectId_AttemptedUtc_Id'" :?> int64
    Assert.Equal(1L, indexCount)
    Assert.True(EmailReadingRepository.projectExists dir.Path projectId)

[<Fact; Trait("Task", "T003")>]
let ``schedule CRUD roundtrips LastSkipReason, claim is idempotent, disable-all and cascade work`` () =
    use dir = new TemporaryDirectory()
    let wsId, projectId = addProject dir
    let coordination = LibraryCoordination()
    let otherProjectId = Guid.NewGuid()
    do
        use db = WorkspaceDb.create dir.Path
        db.Add(ResearchProjectRow(Id = otherProjectId, WorkspaceId = wsId, Name = "Outro", NormalizedName = "OUTRO", CreatedUtc = now)) |> ignore
        db.SaveChanges() |> ignore

    Assert.Equal(None, EmailReadingRepository.findSchedule dir.Path projectId)
    let s = schedule projectId
    EmailReadingRepository.upsertSchedule coordination dir.Path s
    Assert.Equal(Some s, EmailReadingRepository.findSchedule dir.Path projectId)

    // Upsert edit: change time, keep CreatedUtc of existing row, set skip reason
    let edited = { s with TimeOfDay = "08:15"; TimeZoneId = "  America/Sao_Paulo  "; CreatedUtc = now.AddHours(1.0); UpdatedUtc = now.AddMinutes(10.0); LastSkipReason = Some ScheduleSkipReason.NoSources }
    EmailReadingRepository.upsertSchedule coordination dir.Path edited
    let persisted = EmailReadingRepository.findSchedule dir.Path projectId |> Option.get
    Assert.Equal("America/Sao_Paulo", persisted.TimeZoneId)
    Assert.Equal(s.CreatedUtc, persisted.CreatedUtc)
    Assert.Equal(edited.TimeOfDay, persisted.TimeOfDay)
    Assert.Equal(edited.LastSkipReason, persisted.LastSkipReason)

    // Claim date: first claim wins, second same-date claim does not
    Assert.True(EmailReadingRepository.tryClaimScheduleDate coordination dir.Path projectId "2026-12-15" (now.AddMinutes(20.0)))
    Assert.False(EmailReadingRepository.tryClaimScheduleDate coordination dir.Path projectId "2026-12-15" (now.AddMinutes(21.0)))
    Assert.False(EmailReadingRepository.tryClaimScheduleDate coordination dir.Path projectId "not-a-date" (now.AddMinutes(21.0)))
    Assert.False(EmailReadingRepository.tryClaimScheduleDate coordination dir.Path projectId "" (now.AddMinutes(21.0)))
    let claimed = EmailReadingRepository.findSchedule dir.Path projectId |> Option.get
    Assert.Equal(Some "2026-12-15", claimed.LastFiredLocalDate)

    // Successful fire clears skip reason via setLastSkipReason None
    Assert.True(EmailReadingRepository.setLastSkipReason coordination dir.Path projectId None (now.AddMinutes(22.0)))
    Assert.Equal(None, (EmailReadingRepository.findSchedule dir.Path projectId).Value.LastSkipReason)
    Assert.True(EmailReadingRepository.setLastSkipReason coordination dir.Path projectId (Some ScheduleSkipReason.EmailNotConnected) (now.AddMinutes(23.0)))
    Assert.Equal(Some ScheduleSkipReason.EmailNotConnected, (EmailReadingRepository.findSchedule dir.Path projectId).Value.LastSkipReason)

    // Enabled scan includes it
    Assert.Equal<Guid list>([ projectId ], (EmailReadingRepository.listEnabledSchedules dir.Path |> List.map _.ProjectId))

    // Second project's enabled schedule, then disable-all
    EmailReadingRepository.upsertSchedule coordination dir.Path { schedule otherProjectId with LastFiredLocalDate = Some "2026-12-10" }
    let disabled = EmailReadingRepository.disableAllSchedules coordination dir.Path (now.AddMinutes(30.0))
    Assert.Equal(2, disabled)
    for pid in [ projectId; otherProjectId ] do
        let row = EmailReadingRepository.findSchedule dir.Path pid |> Option.get
        Assert.False(row.Enabled)
        Assert.Equal(None, row.RecurringAiConsentUtc)
        Assert.Equal(None, row.RecurringAiProviderLabel)
        Assert.Equal(None, row.RecurringAiServiceHost)
        Assert.Equal(None, row.RecurringAiModel)
    // LastFiredLocalDate retained on disconnect-disable
    Assert.Equal(Some "2026-12-15", (EmailReadingRepository.findSchedule dir.Path projectId).Value.LastFiredLocalDate)
    Assert.Equal(Some "2026-12-10", (EmailReadingRepository.findSchedule dir.Path otherProjectId).Value.LastFiredLocalDate)
    Assert.Equal<EmailReadingSchedule list>([], EmailReadingRepository.listEnabledSchedules dir.Path)

    // Delete schedule is idempotent; cascade on project delete removes the rest
    EmailReadingRepository.deleteSchedule coordination dir.Path otherProjectId
    Assert.Equal(None, EmailReadingRepository.findSchedule dir.Path otherProjectId)
    EmailReadingRepository.deleteSchedule coordination dir.Path otherProjectId

    use conn = openConnection dir.Path
    execute conn $"DELETE FROM ResearchProjects WHERE Id = '{projectId:D}'"
    Assert.Equal(None, EmailReadingRepository.findSchedule dir.Path projectId)

[<Fact; Trait("Task", "T003")>]
let ``delivery CRUD stores metadata only, in AttemptedUtc DESC Id ASC order, delete removes one`` () =
    use dir = new TemporaryDirectory()
    let _, projectId = addProject dir
    let coordination = LibraryCoordination()
    let idA, idB, idC = Guid.Parse("11111111-1111-1111-1111-111111111111"), Guid.Parse("22222222-2222-2222-2222-222222222222"), Guid.Parse("33333333-3333-3333-3333-333333333333")
    let dA = delivery projectId idA now
    let dB = { delivery projectId idB now with Status = DeliveryStatus.Uncertain; Trigger = DeliveryTrigger.Scheduled; GmailMessageId = None; ErrorCode = Some "gmail_ambiguous" }
    let dC = { delivery projectId idC (now.AddHours(1.0)) with Status = DeliveryStatus.Failed; ErrorCode = Some "gmail_rejected"; GmailMessageId = None }
    for d in [ dA; dB; dC ] do EmailReadingRepository.insertDelivery coordination dir.Path d

    // Newest first; same-timestamp tie broken by Id ascending (idA before idB)
    Assert.Equal<EmailReadingDelivery list>([ dC; dA; dB ], EmailReadingRepository.listDeliveries dir.Path projectId)
    Assert.Equal(Some dA, EmailReadingRepository.findDelivery dir.Path projectId idA)
    Assert.Equal(None, EmailReadingRepository.findDelivery dir.Path projectId (Guid.NewGuid()))

    Assert.True(EmailReadingRepository.deleteDelivery coordination dir.Path projectId idA)
    Assert.False(EmailReadingRepository.deleteDelivery coordination dir.Path projectId idA)
    Assert.Equal<EmailReadingDelivery list>([ dC; dB ], EmailReadingRepository.listDeliveries dir.Path projectId)
    // Project-scoped: deleting via another project id does not remove it
    Assert.False(EmailReadingRepository.deleteDelivery coordination dir.Path (Guid.NewGuid()) idB)

    // Cascade removes remaining deliveries with the project
    use conn = openConnection dir.Path
    execute conn $"DELETE FROM ResearchProjects WHERE Id = '{projectId:D}'"
    Assert.Equal<EmailReadingDelivery list>([], EmailReadingRepository.listDeliveries dir.Path projectId)

[<Fact; Trait("Task", "T003")>]
let ``EmailReadingAuthStore roundtrips at 0600, deletes, rejects corruption and wrong scope`` () =
    use dir = new TemporaryDirectory()
    Assert.Equal(None, EmailReadingAuthStore.read dir.Path)
    let recipient = match RecipientEmail.create "pesquisador@exemplo.org" with Ok r -> r | Error _ -> failwith "bad fixture"
    let clientOnly : EmailReadingAccess.EmailAuthRecord =
        { Client = { ClientId = "cid-1.apps.googleusercontent.com"; ClientSecret = "GOCSPX-secret-1" }
          Recipient = recipient
          Tokens = None }
    let store = EmailReadingAuthStore.storeFor dir.Path
    store.Save clientOnly
    let filePath = Path.Combine(dir.Path, "email-reading-auth.json")
    Assert.True(File.Exists filePath)
    Assert.Equal(ownerOnly, File.GetUnixFileMode filePath)
    Assert.Equal(Some clientOnly, store.Read())

    let full : EmailReadingAccess.EmailAuthRecord =
        { clientOnly with
            Tokens = Some { AccessToken = "ya29.access"; RefreshToken = "1//refresh"; ExpiresAtUtc = now.AddHours(1.0); Scope = GmailSendScope.value } }
    store.Save full
    Assert.Equal(ownerOnly, File.GetUnixFileMode filePath)
    Assert.Equal(Some full, store.Read())

    store.Delete()
    Assert.False(File.Exists filePath)
    Assert.Equal(None, store.Read())
    store.Delete() // idempotent

    // Malformed JSON deleted, stale tmp cleaned
    let staleTmp = Path.Combine(dir.Path, "email-reading-auth.json.leftover.tmp")
    File.WriteAllText(filePath, "{broken")
    File.WriteAllText(staleTmp, "leftover")
    Assert.Equal(None, store.Read())
    Assert.False(File.Exists filePath)
    Assert.False(File.Exists staleTmp)

    // Docs-only scope rejected and deleted
    File.WriteAllText(filePath, """{"version":1,"clientId":"cid","clientSecret":"sec","recipientEmail":"a@b.org","tokens":{"accessToken":"at","refreshToken":"rt","expiresAtUtc":"2026-12-15T18:00:00Z","scope":"https://www.googleapis.com/auth/documents.readonly"}}""")
    Assert.Equal(None, store.Read())
    Assert.False(File.Exists filePath)

    // Unsupported version rejected and deleted
    File.WriteAllText(filePath, """{"version":2,"clientId":"cid","clientSecret":"sec","recipientEmail":"a@b.org"}""")
    Assert.Equal(None, store.Read())
    Assert.False(File.Exists filePath)

[<Fact; Trait("Task", "T003")>]
let ``EmailReadingAuthStore is isolated from google-docs-auth.json`` () =
    use dir = new TemporaryDirectory()
    // Reading email store when only Google file exists must not delete/touch it.
    let googleRecord : GoogleDocsAuthRecord =
        { Client = { ClientId = "gcid.apps.googleusercontent.com"; ClientSecret = "GOCSPX-google" }; Tokens = None }
    GoogleDocsAuthStore.save dir.Path googleRecord
    let googlePath = Path.Combine(dir.Path, "google-docs-auth.json")
    let googleBytes = File.ReadAllBytes googlePath

    Assert.Equal(None, EmailReadingAuthStore.read dir.Path)
    Assert.True(File.Exists googlePath)
    Assert.Equal<string>(Convert.ToBase64String googleBytes, Convert.ToBase64String (File.ReadAllBytes googlePath))

    let recipient = match RecipientEmail.create "pesquisador@exemplo.org" with Ok r -> r | Error _ -> failwith "bad fixture"
    EmailReadingAuthStore.save dir.Path { Client = { ClientId = "ecid.apps.googleusercontent.com"; ClientSecret = "GOCSPX-email" }; Recipient = recipient; Tokens = None }
    Assert.Equal<string>(Convert.ToBase64String googleBytes, Convert.ToBase64String (File.ReadAllBytes googlePath))
    Assert.Equal(Some googleRecord, GoogleDocsAuthStore.read dir.Path)
    let emailRead = EmailReadingAuthStore.read dir.Path |> Option.get
    Assert.Equal("ecid.apps.googleusercontent.com", emailRead.Client.ClientId)

    // Deleting email file leaves Google file intact and readable.
    EmailReadingAuthStore.delete dir.Path
    Assert.False(File.Exists(Path.Combine(dir.Path, "email-reading-auth.json")))
    Assert.Equal(Some googleRecord, GoogleDocsAuthStore.read dir.Path)
    Assert.Equal<string>(Convert.ToBase64String googleBytes, Convert.ToBase64String (File.ReadAllBytes googlePath))
