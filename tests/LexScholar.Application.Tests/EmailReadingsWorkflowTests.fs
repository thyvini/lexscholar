module LexScholar.Application.Tests.EmailReadingsWorkflowTests

open System
open System.Text
open System.Threading
open System.Threading.Tasks
open LexScholar.Application
open LexScholar.Domain
open Xunit

module ER = LexScholar.Application.EmailReadings
module EAccess = LexScholar.Application.EmailReadingAccess
module SAccess = LexScholar.Application.SummaryProviderAccess

// --- Fixtures ---------------------------------------------------------------

let private t0 = DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero)
let private projectA = Guid("11111111-1111-1111-1111-111111111111")
let private projectB = Guid("22222222-2222-2222-2222-222222222222")
let private unknownProject = Guid("99999999-9999-9999-9999-999999999999")
let private docA = Guid("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")
let private docB = Guid("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")
let private docCross = Guid("cccccccc-cccc-cccc-cccc-cccccccccccc")
let private docPending = Guid("dddddddd-dddd-dddd-dddd-dddddddddddd")
let private deliveryId = Guid("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee")
let private newDeliveryId = Guid("ffffffff-ffff-ffff-ffff-ffffffffffff")

let private source documentId fileName text : ReadingSource =
    { DocumentId = documentId
      FileName = fileName
      Text = text
      Provenance = ReadingSourceProvenance.SavedSummary }

let private defaultSources : ReadingSource list =
    [ source docA "lei-a.pdf" "Texto substantivo da fonte A sobre o tema."
      source docB "lei-b.pdf" "Texto substantivo da fonte B sobre o tema." ]

let private cloudConfig : SummaryProviderConfig =
    { Provider = ProviderId.Gemini
      Endpoint = Uri("https://generativelanguage.googleapis.com/v1beta/openai")
      Model = "gemini-test"
      ApiKey = Some "ai-key"
      Confirmed = false }

let private localConfig : SummaryProviderConfig =
    { Provider = ProviderId.Ollama
      Endpoint = Uri("http://127.0.0.1:11434/v1")
      Model = "qwen-test"
      ApiKey = None
      Confirmed = false }

// --- Fake store -------------------------------------------------------------

type private FakeStore =
    { Projects: Set<Guid>
      ProjectDocs: Map<Guid, Set<Guid>>
      Sources: Map<Guid, ReadingSource list>
      Pending: Set<Guid>
      mutable Schedules: Map<Guid, EmailReadingSchedule>
      mutable Deliveries: EmailReadingDelivery list
      mutable LoadCalls: int }

let private makeStore fake : ER.SendStore =
    { ProjectExists = fun id -> fake.Projects.Contains id
      ProjectName = fun id -> if id = projectA then Some "Projeto A" elif id = projectB then Some "Projeto B" else None
      ProjectDocuments = fun id -> fake.ProjectDocs |> Map.tryFind id |> Option.defaultValue Set.empty
      IsPendingDeletion = fun id -> fake.Pending.Contains id
      LoadReadingSources =
        fun id ->
            fake.LoadCalls <- fake.LoadCalls + 1
            fake.Sources |> Map.tryFind id |> Option.defaultValue []
      FindSchedule = fun id -> fake.Schedules |> Map.tryFind id
      UpsertSchedule = fun s -> fake.Schedules <- fake.Schedules |> Map.add s.ProjectId s
      DeleteSchedule = fun id -> fake.Schedules <- fake.Schedules |> Map.remove id
      TryClaimScheduleDate =
        fun projectId localDate updatedUtc ->
            match fake.Schedules |> Map.tryFind projectId with
            | Some s when s.LastFiredLocalDate <> Some localDate ->
                fake.Schedules <- fake.Schedules |> Map.add projectId { s with LastFiredLocalDate = Some localDate; UpdatedUtc = updatedUtc }
                true
            | _ -> false
      SetLastSkipReason =
        fun projectId reason updatedUtc ->
            match fake.Schedules |> Map.tryFind projectId with
            | Some s ->
                fake.Schedules <- fake.Schedules |> Map.add projectId { s with LastSkipReason = reason; UpdatedUtc = updatedUtc }
                true
            | None -> false
      ListEnabledSchedules =
        fun () -> fake.Schedules |> Map.toList |> List.map snd |> List.filter _.Enabled
      DisableAllSchedules =
        fun updatedUtc ->
            let enabled = fake.Schedules |> Map.toList |> List.filter (fun (_, s) -> s.Enabled)
            for (id, s) in enabled do
                fake.Schedules <-
                    fake.Schedules
                    |> Map.add id { s with Enabled = false; RecurringAiConsentUtc = None; RecurringAiProviderLabel = None; RecurringAiServiceHost = None; RecurringAiModel = None; UpdatedUtc = updatedUtc }
            enabled.Length
      SaveDelivery = fun d -> fake.Deliveries <- fake.Deliveries @ [ d ]
      ListDeliveries = fun id -> fake.Deliveries |> List.filter (fun d -> d.ProjectId = id)
      DeleteDelivery =
        fun projectId id ->
            let before = fake.Deliveries.Length
            fake.Deliveries <- fake.Deliveries |> List.filter (fun d -> not (d.ProjectId = projectId && d.Id = id))
            fake.Deliveries.Length < before }

let private baseFake sources overrides : FakeStore =
    { Projects = Set.ofList [ projectA; projectB ]
      ProjectDocs = Map.ofList [ projectA, Set.ofList [ docA; docB; docPending ]; projectB, Set.ofList [ docCross ] ]
      Sources = Map.ofList [ projectA, sources ]
      Pending = Set.empty
      Schedules = Map.empty
      Deliveries = []
      LoadCalls = 0 }

// --- Vaults / context -------------------------------------------------------

let private emailStore (connected: bool) =
    let mutable current : EAccess.EmailAuthRecord option =
        Some
            { Client = { ClientId = "cid-1"; ClientSecret = "sec-1" }
              Recipient = { Value = "pesquisador@exemplo.org" }
              Tokens =
                if connected then
                    Some { AccessToken = "at-1"; RefreshToken = "rt-1"; ExpiresAtUtc = t0.AddHours(2.0); Scope = GmailSendScope.value }
                else
                    None }
    let store : EAccess.EmailAuthStore =
        { Read = fun () -> current
          Save = fun r -> current <- Some r
          Delete = fun () -> current <- None }
    store, (fun () -> current), (fun r -> current <- Some r)

let private summaryStore (config: SummaryProviderConfig option) =
    let mutable current = config
    let store : SAccess.ProviderStore =
        { Read = fun () -> current
          Save = fun c -> current <- Some c
          Delete = fun () -> current <- None }
    store, (fun () -> current), (fun c -> current <- Some c)

type private Harness =
    { Fake: FakeStore
      Store: ER.SendStore
      EmailVault: EAccess.Vault
      EmailStoreRead: unit -> EAccess.EmailAuthRecord option
      SummaryVault: SAccess.Vault
      SummaryRead: unit -> SummaryProviderConfig option
      mutable AiCalls: int
      mutable AiMessages: Summarize.ChatMessage list
      mutable AiResult: Result<string, Summarize.ServiceError>
      mutable OnAi: unit -> unit
      mutable GmailCalls: int
      mutable GmailRaw: string
      mutable GmailToken: string
      mutable GmailOutcome: ER.GmailSubmitOutcome
      mutable OnGmail: unit -> unit }

let private makeHarness (fake: FakeStore) (connected: bool) (config: SummaryProviderConfig option) : Harness =
    let eStore, eRead, _ = emailStore connected
    let sStore, sRead, _ = summaryStore config
    let emailVault = EAccess.Vault(eStore, fun () -> t0)
    let summaryVault = SAccess.Vault sStore

    { Fake = fake
      Store = makeStore fake
      EmailVault = emailVault
      EmailStoreRead = eRead
      SummaryVault = summaryVault
      SummaryRead = sRead
      AiCalls = 0
      AiMessages = []
      AiResult = Ok "Leitura completa em português brasileiro sobre as fontes do projeto, com análise contínua e fundamentada."
      OnAi = ignore
      GmailCalls = 0
      GmailRaw = ""
      GmailToken = ""
      GmailOutcome = ER.GmailSubmitOutcome.Accepted (Some "msg-1")
      OnGmail = ignore }

let private ctxOf (h: Harness) (oauth: EAccess.EmailOAuthClient) : ER.SendContext =
    { EmailVault = h.EmailVault
      EmailOAuth = oauth
      SummaryVault = h.SummaryVault
      Complete =
        fun _config messages _ct ->
            h.AiCalls <- h.AiCalls + 1
            h.AiMessages <- messages
            task {
                h.OnAi()
                return h.AiResult }
      SendGmail =
        fun accessToken raw _ct ->
            h.GmailCalls <- h.GmailCalls + 1
            h.GmailToken <- accessToken
            h.GmailRaw <- raw
            task {
                h.OnGmail()
                return h.GmailOutcome }
      NewId = fun () -> newDeliveryId
      Now = fun () -> t0
      NewBoundary = fun () -> "boundary123"
      ReadManuscript = fun _ _ -> Task.FromResult None
      RenderPdf = fun _ _ _ -> None }

let private noopOAuth : EAccess.EmailOAuthClient =
    { Exchange = fun _ _ _ _ _ -> Task.FromResult (Error EAccess.EmailOAuthError.Unreachable)
      Refresh = fun _ _ _ -> Task.FromResult (Error EAccess.EmailOAuthError.Unreachable)
      Revoke = fun _ _ -> Task.FromResult true }

let private unwrap result =
    match result with
    | Ok value -> value
    | Error err -> failwith $"Expected Ok, got Error {err}"

let private decodeRaw (raw: string) : string =
    let b64 = raw.Replace('-', '+').Replace('_', '/')
    let padded = b64 + String('=', (4 - b64.Length % 4) % 4)
    Encoding.UTF8.GetString(Convert.FromBase64String(padded))

let private schedule projectId enabled timeOfDay zone : EmailReadingSchedule =
    { ProjectId = projectId
      Enabled = enabled
      TimeOfDay = timeOfDay
      TimeZoneId = zone
      RecurringAiConsentUtc = None
      RecurringAiProviderLabel = None
      RecurringAiServiceHost = None
      RecurringAiModel = None
      LastFiredLocalDate = None
      LastSkipReason = None
      CreatedUtc = t0
      UpdatedUtc = t0 }

let private cloudSchedule projectId : EmailReadingSchedule =
    { schedule projectId true "07:00" "UTC" with
        RecurringAiConsentUtc = Some t0
        RecurringAiProviderLabel = Some "Google Gemini"
        RecurringAiServiceHost = Some "generativelanguage.googleapis.com"
        RecurringAiModel = Some "gemini-test" }

// --- sendNow: happy paths ---------------------------------------------------

[<Fact; Trait("Task", "T005")>]
let ``sendNow cloud happy path with confirmation composes PT-BR reading, submits once, records accepted delivery`` () = task {
    let h = makeHarness (baseFake defaultSources id) true (Some cloudConfig)
    let! result = ER.sendNow h.Store (ctxOf h noopOAuth) projectA true CancellationToken.None
    let delivery =
        match unwrap result with
        | ER.SendNowResult.Accepted d -> d
        | other -> failwith $"Expected Accepted, got {other}"
    Assert.Equal(1, h.AiCalls)
    Assert.Equal(1, h.GmailCalls)
    Assert.Equal("at-1", h.GmailToken)
    // PT-BR grounding prompt with ~1500-2250 word guidance and source names.
    Assert.Contains("português brasileiro", h.AiMessages[0].Content)
    Assert.Contains("1.500", h.AiMessages[0].Content)
    Assert.Contains("lei-a.pdf", h.AiMessages[1].Content)
    // MIME raw carries the prepared recipient in To:, plus subject, reading and source list (base64 parts).
    let rawDecoded = decodeRaw h.GmailRaw
    Assert.Contains("To: pesquisador@exemplo.org", rawDecoded)
    Assert.Contains("Subject: Leitura LexScholar: Projeto A", rawDecoded)
    let plainPart =
        rawDecoded.Split([| "--boundary123" |], StringSplitOptions.None)
        |> Array.find (fun part -> part.Contains("text/plain"))
    let plainBodyStart = plainPart.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4
    let plainBody =
        plainPart.Substring(plainBodyStart).Replace("\r\n", "").Trim()
        |> fun b64 -> Encoding.UTF8.GetString(Convert.FromBase64String(b64))
    Assert.Contains("Leitura completa", plainBody)
    Assert.Contains("lei-a.pdf", plainBody)
    // Metadata-only delivery persisted exactly once.
    Assert.Equal(1, h.Fake.Deliveries.Length)
    Assert.Equal(newDeliveryId, delivery.Id)
    Assert.Equal(projectA, delivery.ProjectId)
    Assert.Equal(DeliveryStatus.Accepted, delivery.Status)
    Assert.Equal(DeliveryTrigger.Manual, delivery.Trigger)
    Assert.Equal("p***@exemplo.org", delivery.RecipientMasked)
    Assert.Equal(2, delivery.SourceDocumentCount)
    Assert.Equal(Some "Google Gemini", delivery.ProviderLabel)
    Assert.Equal(Some "generativelanguage.googleapis.com", delivery.ServiceHost)
    Assert.Equal(Some "gemini-test", delivery.Model)
    Assert.Equal(Some "msg-1", delivery.GmailMessageId)
    Assert.Equal(None, delivery.ErrorCode)
    Assert.Equal(t0, delivery.AttemptedUtc)
}

[<Fact; Trait("Task", "T005")>]
let ``sendNow local loopback AI proceeds without confirmation`` () = task {
    let h = makeHarness (baseFake defaultSources id) true (Some localConfig)
    let! result = ER.sendNow h.Store (ctxOf h noopOAuth) projectA false CancellationToken.None
    match unwrap result with
    | ER.SendNowResult.Accepted d ->
        Assert.Equal(DeliveryStatus.Accepted, d.Status)
        Assert.Equal(Some "Ollama (local)", d.ProviderLabel)
        Assert.Equal(Some "127.0.0.1", d.ServiceHost)
    | other -> failwith $"Expected Accepted, got {other}"
    Assert.Equal(1, h.AiCalls)
    Assert.Equal(1, h.GmailCalls)
}

// --- sendNow: guards --------------------------------------------------------

[<Fact; Trait("Task", "T005")>]
let ``sendNow cloud without confirmation returns preview with provider host model masked recipient and sources, zero AI Gmail calls`` () = task {
    let h = makeHarness (baseFake defaultSources id) true (Some cloudConfig)
    let! result = ER.sendNow h.Store (ctxOf h noopOAuth) projectA false CancellationToken.None
    match result with
    | Error (ER.EmailReadingError.ConfirmationRequired preview) ->
        Assert.Equal("Google Gemini", preview.ProviderLabel)
        Assert.Equal(Some "generativelanguage.googleapis.com", preview.ServiceHost)
        Assert.Equal("gemini-test", preview.Model)
        Assert.Equal(Some "p***@exemplo.org", preview.RecipientMasked)
        Assert.Equal<string list>([ "lei-a.pdf"; "lei-b.pdf" ], preview.Sources |> List.map _.FileName)
    | other -> failwith $"Expected ConfirmationRequired, got {other}"
    Assert.Equal(0, h.AiCalls)
    Assert.Equal(0, h.GmailCalls)
    Assert.Empty(h.Fake.Deliveries)
}

[<Fact; Trait("Task", "T005")>]
let ``sendNow rejects unknown project, disconnected email, and unconfigured AI with zero outbound calls`` () = task {
    let h1 = makeHarness (baseFake defaultSources id) true (Some cloudConfig)
    let! r1 = ER.sendNow h1.Store (ctxOf h1 noopOAuth) unknownProject true CancellationToken.None
    Assert.Equal(Error ER.EmailReadingError.ProjectNotFound, r1)
    Assert.Equal(0, h1.AiCalls); Assert.Equal(0, h1.GmailCalls)

    let h2 = makeHarness (baseFake defaultSources id) false (Some cloudConfig)
    let! r2 = ER.sendNow h2.Store (ctxOf h2 noopOAuth) projectA true CancellationToken.None
    Assert.Equal(Error ER.EmailReadingError.EmailNotConnected, r2)
    Assert.Equal(0, h2.AiCalls); Assert.Equal(0, h2.GmailCalls); Assert.Empty(h2.Fake.Deliveries)

    let h3 = makeHarness (baseFake defaultSources id) true None
    let! r3 = ER.sendNow h3.Store (ctxOf h3 noopOAuth) projectA true CancellationToken.None
    Assert.Equal(Error ER.EmailReadingError.AiNotConfigured, r3)
    Assert.Equal(0, h3.AiCalls); Assert.Equal(0, h3.GmailCalls); Assert.Empty(h3.Fake.Deliveries)
}

[<Fact; Trait("Task", "T005")>]
let ``sendNow no-sources short-circuit for empty, cross-project, pending and unreadable sources with zero AI and Gmail calls`` () = task {
    let cases: ReadingSource list list =
        [ []
          [ source docCross "outro.pdf" "Texto de outro projeto." ]
          [ source docPending "pendente.pdf" "Texto pendente de exclusão." ]
          [ source docA "vazia.pdf" "   ---   " ] ]
    for sources in cases do
        let fake = { baseFake sources id with Pending = Set.singleton docPending }
        let h = makeHarness fake true (Some cloudConfig)
        let! r = ER.sendNow h.Store (ctxOf h noopOAuth) projectA true CancellationToken.None
        Assert.Equal(Error ER.EmailReadingError.NoSources, r)
        Assert.Equal(0, h.AiCalls)
        Assert.Equal(0, h.GmailCalls)
        Assert.Empty(h.Fake.Deliveries)
}

[<Fact; Trait("Task", "T005")>]
let ``sendNow filters cross-project sources but keeps project sources and bounds to twelve`` () = task {
    let many =
        [ source docCross "cross.pdf" "Texto cruzado que deve ser filtrado."
          source docA "a.pdf" "Texto A." ]
        @ [ for i in 1..14 ->
                source (Guid(sprintf "%08d-0000-0000-0000-000000000000" i)) $"doc{i}.pdf" $"Texto {i}." ]
    // Make the generated docs project documents too.
    let projectDocs = Set.ofList ([ docA; docB; docPending ] @ [ for i in 1..14 -> Guid(sprintf "%08d-0000-0000-0000-000000000000" i) ])
    let fake =
        { baseFake many id with
            ProjectDocs = Map.ofList [ projectA, projectDocs; projectB, Set.ofList [ docCross ] ] }
    let h = makeHarness fake true (Some localConfig)
    let! result = ER.sendNow h.Store (ctxOf h noopOAuth) projectA false CancellationToken.None
    match unwrap result with
    | ER.SendNowResult.Accepted d -> Assert.Equal(12, d.SourceDocumentCount)
    | other -> failwith $"Expected Accepted, got {other}"
    Assert.DoesNotContain("cross.pdf", h.AiMessages[1].Content)
}

[<Fact; Trait("Task", "T005")>]
let ``sendNow AI failure and unusable AI output send no email and record no delivery`` () = task {
    let h1 = makeHarness (baseFake defaultSources id) true (Some localConfig)
    h1.AiResult <- Error(Summarize.ServiceError.RateLimited None)
    let! r1 = ER.sendNow h1.Store (ctxOf h1 noopOAuth) projectA false CancellationToken.None
    Assert.Equal(Error(ER.EmailReadingError.AiServiceFailure(Summarize.ServiceError.RateLimited None)), r1)
    Assert.Equal(0, h1.GmailCalls); Assert.Empty(h1.Fake.Deliveries)

    let h2 = makeHarness (baseFake defaultSources id) true (Some localConfig)
    h2.AiResult <- Ok "   "
    let! r2 = ER.sendNow h2.Store (ctxOf h2 noopOAuth) projectA false CancellationToken.None
    Assert.Equal(Error ER.EmailReadingError.AiUnusableResponse, r2)
    Assert.Equal(0, h2.GmailCalls); Assert.Empty(h2.Fake.Deliveries)

    let h3 = makeHarness (baseFake defaultSources id) true (Some localConfig)
    h3.AiResult <- Ok(String('a', ER.maximumReadingCharacters + 1))
    let! r3 = ER.sendNow h3.Store (ctxOf h3 noopOAuth) projectA false CancellationToken.None
    Assert.Equal(Error ER.EmailReadingError.AiUnusableResponse, r3)
    Assert.Equal(0, h3.GmailCalls); Assert.Empty(h3.Fake.Deliveries)
}

[<Fact; Trait("Task", "T005")>]
let ``sendNow certain Gmail rejection records Failed delivery and uncertain records Uncertain, each with exactly one submission`` () = task {
    let h1 = makeHarness (baseFake defaultSources id) true (Some localConfig)
    h1.GmailOutcome <- ER.GmailSubmitOutcome.CertainRejection 403
    let! r1 = ER.sendNow h1.Store (ctxOf h1 noopOAuth) projectA false CancellationToken.None
    match unwrap r1 with
    | ER.SendNowResult.Failed d ->
        Assert.Equal(DeliveryStatus.Failed, d.Status)
        Assert.Equal(Some "gmail_rejected", d.ErrorCode)
        Assert.Equal(None, d.GmailMessageId)
    | other -> failwith $"Expected Failed, got {other}"
    Assert.Equal(1, h1.GmailCalls)
    Assert.Equal(1, h1.Fake.Deliveries.Length)

    let h2 = makeHarness (baseFake defaultSources id) true (Some localConfig)
    h2.GmailOutcome <- ER.GmailSubmitOutcome.Ambiguous
    let! r2 = ER.sendNow h2.Store (ctxOf h2 noopOAuth) projectA false CancellationToken.None
    match unwrap r2 with
    | ER.SendNowResult.Uncertain d ->
        Assert.Equal(DeliveryStatus.Uncertain, d.Status)
        Assert.Equal(Some "gmail_ambiguous", d.ErrorCode)
    | other -> failwith $"Expected Uncertain, got {other}"
    Assert.Equal(1, h2.GmailCalls)
    Assert.Equal(1, h2.Fake.Deliveries.Length)
}

[<Fact; Trait("Task", "T005")>]
let ``sendNow pre-send cancellation via outer token, email disconnect during AI, and provider change during AI record no delivery`` () = task {
    // Already-cancelled outer token: zero AI/Gmail.
    let h1 = makeHarness (baseFake defaultSources id) true (Some localConfig)
    use cts1 = new CancellationTokenSource()
    cts1.Cancel()
    let! r1 = ER.sendNow h1.Store (ctxOf h1 noopOAuth) projectA false cts1.Token
    Assert.Equal(Error ER.EmailReadingError.Cancelled, r1)
    Assert.Equal(0, h1.AiCalls); Assert.Equal(0, h1.GmailCalls); Assert.Empty(h1.Fake.Deliveries)

    // Email disconnect (EndRuns on the email vault) during AI: the early email
    // run registration must cancel the send cleanly before any Gmail call.
    let h2 = makeHarness (baseFake defaultSources id) true (Some localConfig)
    h2.OnAi <- fun () -> h2.EmailVault.EndRuns()
    let! r2 = ER.sendNow h2.Store (ctxOf h2 noopOAuth) projectA false CancellationToken.None
    match r2 with
    | Error (ER.EmailReadingError.EmailDisconnected | ER.EmailReadingError.EmailNotConnected) -> ()
    | other -> failwith $"Expected email-disconnected error, got {other}"
    Assert.Equal(0, h2.GmailCalls); Assert.Empty(h2.Fake.Deliveries)

    // Provider change during AI: summary vault ends runs, send aborts.
    let h3 = makeHarness (baseFake defaultSources id) true (Some cloudConfig)
    h3.OnAi <- fun () ->
        (h3.SummaryVault.Locked(fun _ -> task { h3.SummaryVault.EndRuns(); return () })).GetAwaiter().GetResult()
    let! r3 = ER.sendNow h3.Store (ctxOf h3 noopOAuth) projectA true CancellationToken.None
    Assert.Equal(Error ER.EmailReadingError.ProviderChanged, r3)
    Assert.Equal(0, h3.GmailCalls); Assert.Empty(h3.Fake.Deliveries)

    // Outer cancellation during AI (fake cancels source, still answers).
    let h4 = makeHarness (baseFake defaultSources id) true (Some localConfig)
    use cts4 = new CancellationTokenSource()
    h4.OnAi <- fun () -> cts4.Cancel()
    let! r4 = ER.sendNow h4.Store (ctxOf h4 noopOAuth) projectA false cts4.Token
    Assert.Equal(Error ER.EmailReadingError.Cancelled, r4)
    Assert.Equal(0, h4.GmailCalls); Assert.Empty(h4.Fake.Deliveries)
}

[<Fact; Trait("Task", "T005")>]
let ``sendNow auth-expired refresh before submission sends no email and records no delivery`` () = task {
    let h = makeHarness (baseFake defaultSources id) true (Some localConfig)
    // Expire tokens within the 5-minute refresh window by rewriting the store record.
    let current = h.EmailStoreRead().Value
    let expiring = { current with Tokens = Some { current.Tokens.Value with ExpiresAtUtc = t0.AddMinutes(2.0) } }
    h.EmailVault.Locked(fun s -> task { s.Save expiring; return () }).GetAwaiter().GetResult()
    let oauth = { noopOAuth with Refresh = fun _ _ _ -> Task.FromResult(Error EAccess.EmailOAuthError.InvalidGrant) }
    let! r = ER.sendNow h.Store (ctxOf h oauth) projectA false CancellationToken.None
    Assert.Equal(Error ER.EmailReadingError.EmailAuthExpired, r)
    Assert.Equal(0, h.GmailCalls)
    Assert.Empty(h.Fake.Deliveries)
}

// --- Schedule CRUD ----------------------------------------------------------

let private upsertInput enabled timeOfDay zone confirm : ER.ScheduleUpsertInput =
    { Enabled = enabled; TimeOfDay = timeOfDay; TimeZoneId = zone; ConfirmRecurringAi = confirm }

[<Fact; Trait("Task", "T005")>]
let ``upsertSchedule enabling cloud requires recurring consent and snapshots provider, matching edits need no reconfirmation`` () = task {
    let h = makeHarness (baseFake defaultSources id) true (Some cloudConfig)

    let! noConfirm = ER.upsertSchedule h.Store h.EmailVault h.SummaryVault projectA (upsertInput true "07:00" "UTC" false) t0
    match noConfirm with
    | Error (ER.EmailReadingError.ConfirmationRequired preview) ->
        Assert.Equal("Google Gemini", preview.ProviderLabel)
        Assert.Equal(Some "generativelanguage.googleapis.com", preview.ServiceHost)
        Assert.Equal("gemini-test", preview.Model)
    | other -> failwith $"Expected ConfirmationRequired, got {other}"
    Assert.Equal(None, h.Fake.Schedules |> Map.tryFind projectA)

    let! enabled = ER.upsertSchedule h.Store h.EmailVault h.SummaryVault projectA (upsertInput true "07:00" "UTC" true) t0
    let saved = unwrap enabled
    Assert.True(saved.Enabled)
    Assert.Equal(Some t0, saved.RecurringAiConsentUtc)
    Assert.Equal(Some "Google Gemini", saved.RecurringAiProviderLabel)
    Assert.Equal(Some "generativelanguage.googleapis.com", saved.RecurringAiServiceHost)
    Assert.Equal(Some "gemini-test", saved.RecurringAiModel)
    Assert.Equal(None, saved.LastSkipReason)

    // Time-only edit with still-matching snapshot: no re-confirmation, consent time retained.
    let later = t0.AddHours(1.0)
    let! edited = ER.upsertSchedule h.Store h.EmailVault h.SummaryVault projectA (upsertInput true "08:30" "UTC" false) later
    let editedSaved = unwrap edited
    Assert.Equal("08:30", editedSaved.TimeOfDay)
    Assert.Equal(Some t0, editedSaved.RecurringAiConsentUtc)
    Assert.Equal(t0, editedSaved.CreatedUtc)
}

[<Fact; Trait("Task", "T005")>]
let ``upsertSchedule mismatched snapshot requires fresh consent, loopback stores null snapshot, re-enable clears skip reason`` () = task {
    // Mismatched snapshot (old model) + no confirm -> ConfirmationRequired; with confirm -> new snapshot.
    let existing = { cloudSchedule projectA with RecurringAiModel = Some "old-model" }
    let fake = { baseFake defaultSources id with Schedules = Map.ofList [ projectA, existing ] }
    let h = makeHarness fake true (Some cloudConfig)
    let! denied = ER.upsertSchedule h.Store h.EmailVault h.SummaryVault projectA (upsertInput true "07:00" "UTC" false) t0
    match denied with
    | Error (ER.EmailReadingError.ConfirmationRequired _) -> ()
    | other -> failwith $"Expected ConfirmationRequired, got {other}"
    let! allowed = ER.upsertSchedule h.Store h.EmailVault h.SummaryVault projectA (upsertInput true "07:00" "UTC" true) t0
    Assert.Equal(Some "gemini-test", (unwrap allowed).RecurringAiModel)

    // Loopback: null snapshot, no confirmation needed; skip reason cleared on re-enable.
    let disabledWithSkip =
        { schedule projectA false "07:00" "UTC" with
            LastSkipReason = Some ScheduleSkipReason.ConsentChanged
            LastFiredLocalDate = Some "2026-12-14" }
    let fake2 = { baseFake defaultSources id with Schedules = Map.ofList [ projectA, disabledWithSkip ] }
    let h2 = makeHarness fake2 true (Some localConfig)
    let! enabled = ER.upsertSchedule h2.Store h2.EmailVault h2.SummaryVault projectA (upsertInput true "07:00" "UTC" false) t0
    let saved = unwrap enabled
    Assert.Equal(None, saved.RecurringAiConsentUtc)
    Assert.Equal(None, saved.RecurringAiProviderLabel)
    Assert.Equal(None, saved.LastSkipReason)
    Assert.Equal(Some "2026-12-14", saved.LastFiredLocalDate)
}

[<Fact; Trait("Task", "T005")>]
let ``upsertSchedule email_not_connected only when enabling, disable always allowed, validates time zone and project`` () = task {
    // Enabling while disconnected -> EmailNotConnected, nothing persisted.
    let h1 = makeHarness (baseFake defaultSources id) false (Some localConfig)
    let! r1 = ER.upsertSchedule h1.Store h1.EmailVault h1.SummaryVault projectA (upsertInput true "07:00" "UTC" false) t0
    Assert.Equal(Error ER.EmailReadingError.EmailNotConnected, r1)
    Assert.Equal(None, h1.Fake.Schedules |> Map.tryFind projectA)

    // Disabling while disconnected (and with no AI provider) is allowed and clears snapshot.
    let existing = cloudSchedule projectA
    let fake2 = { baseFake defaultSources id with Schedules = Map.ofList [ projectA, existing ] }
    let h2 = makeHarness fake2 false None
    let! r2 = ER.upsertSchedule h2.Store h2.EmailVault h2.SummaryVault projectA (upsertInput false "07:00" "UTC" false) t0
    let saved = unwrap r2
    Assert.False(saved.Enabled)
    Assert.Equal(None, saved.RecurringAiProviderLabel)
    Assert.Equal(None, saved.RecurringAiConsentUtc)

    // Enabling with no AI provider -> AiNotConfigured.
    let h3 = makeHarness (baseFake defaultSources id) true None
    let! r3 = ER.upsertSchedule h3.Store h3.EmailVault h3.SummaryVault projectA (upsertInput true "07:00" "UTC" false) t0
    Assert.Equal(Error ER.EmailReadingError.AiNotConfigured, r3)

    // Invalid time / zone / project.
    let h4 = makeHarness (baseFake defaultSources id) true (Some localConfig)
    let! badTime = ER.upsertSchedule h4.Store h4.EmailVault h4.SummaryVault projectA (upsertInput true "24:00" "UTC" false) t0
    Assert.Equal(Error ER.EmailReadingError.InvalidSchedule, badTime)
    let! badTime2 = ER.upsertSchedule h4.Store h4.EmailVault h4.SummaryVault projectA (upsertInput true "7:00" "UTC" false) t0
    Assert.Equal(Error ER.EmailReadingError.InvalidSchedule, badTime2)
    let! badZone = ER.upsertSchedule h4.Store h4.EmailVault h4.SummaryVault projectA (upsertInput true "07:00" "No/Such_Zone_XYZ" false) t0
    Assert.Equal(Error ER.EmailReadingError.InvalidSchedule, badZone)
    let! badProject = ER.upsertSchedule h4.Store h4.EmailVault h4.SummaryVault unknownProject (upsertInput true "07:00" "UTC" false) t0
    Assert.Equal(Error ER.EmailReadingError.ProjectNotFound, badProject)
}

[<Fact; Trait("Task", "T005")>]
let ``getSchedule and deleteSchedule are project-scoped and delete is idempotent`` () = task {
    let fake = { baseFake defaultSources id with Schedules = Map.ofList [ projectA, cloudSchedule projectA ] }
    let h = makeHarness fake true (Some cloudConfig)
    Assert.Equal(Ok(Some(cloudSchedule projectA)), ER.getSchedule h.Store projectA)
    Assert.Equal(Error ER.EmailReadingError.ProjectNotFound, ER.getSchedule h.Store unknownProject)
    Assert.Equal(Ok(), ER.deleteSchedule h.Store projectA)
    Assert.Equal(None, h.Fake.Schedules |> Map.tryFind projectA)
    Assert.Equal(Ok(), ER.deleteSchedule h.Store projectA)
    Assert.Equal(Error ER.EmailReadingError.ProjectNotFound, ER.deleteSchedule h.Store unknownProject)
}

// --- Deliveries -------------------------------------------------------------

let private delivery id projectId status attempted : EmailReadingDelivery =
    { Id = id
      ProjectId = projectId
      Status = status
      Trigger = DeliveryTrigger.Manual
      AttemptedUtc = attempted
      RecipientMasked = "p***@exemplo.org"
      SourceDocumentCount = 1
      ProviderLabel = None
      ServiceHost = None
      Model = None
      GmailMessageId = None
      ErrorCode = None }

[<Fact; Trait("Task", "T005")>]
let ``listDeliveries sorts newest first then Id ascending and deleteDelivery removes exactly one project row`` () =
    let id1 = Guid("00000000-0000-0000-0000-000000000001")
    let id2 = Guid("00000000-0000-0000-0000-000000000002")
    let id3 = Guid("00000000-0000-0000-0000-000000000003")
    let otherDelivery = delivery newDeliveryId projectB DeliveryStatus.Accepted (t0.AddHours(5.0))
    let fake =
        { baseFake defaultSources id with
            Deliveries =
              [ delivery id2 projectA DeliveryStatus.Accepted t0
                otherDelivery
                delivery id3 projectA DeliveryStatus.Failed (t0.AddHours(2.0))
                delivery id1 projectA DeliveryStatus.Uncertain t0 ] }
    let h = makeHarness fake true (Some localConfig)
    let listed = unwrap (ER.listDeliveries h.Store projectA)
    Assert.Equal<Guid list>([ id3; id1; id2 ], listed |> List.map _.Id)
    Assert.Equal(Error ER.EmailReadingError.ProjectNotFound, ER.listDeliveries h.Store unknownProject)

    Assert.Equal(Ok(), ER.deleteDelivery h.Store projectA id3)
    Assert.Equal<Guid list>([ id1; id2 ], (unwrap (ER.listDeliveries h.Store projectA)) |> List.map _.Id)
    // Absent for this project: still Ok, and the other project's row is untouched.
    Assert.Equal(Ok(), ER.deleteDelivery h.Store projectA newDeliveryId)
    Assert.Contains(h.Fake.Deliveries, fun d -> d.Id = newDeliveryId)
    Assert.Equal(Error ER.EmailReadingError.ProjectNotFound, ER.deleteDelivery h.Store unknownProject deliveryId)

// --- Scheduler tick ---------------------------------------------------------

[<Fact; Trait("Task", "T005")>]
let ``dueSchedules includes only enabled, due-today, not-yet-fired schedules with known zones`` () =
    let now = DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero)
    let due = schedule projectA true "07:00" "UTC"
    let candidates =
        [ due
          { due with ProjectId = projectB; Enabled = false }
          { schedule projectB true "09:00" "UTC" with ProjectId = Guid("33333333-3333-3333-3333-333333333333") }
          { due with ProjectId = Guid("44444444-4444-4444-4444-444444444444"); LastFiredLocalDate = Some "2026-12-15" }
          { due with ProjectId = Guid("55555555-5555-5555-5555-555555555555"); TimeZoneId = "No/Such_Zone_XYZ" }
          { due with ProjectId = Guid("66666666-6666-6666-6666-666666666666"); LastFiredLocalDate = Some "2026-12-12" } ]
    let result = ER.dueSchedules now candidates
    Assert.Equal<Guid list>(
        [ projectA; Guid("66666666-6666-6666-6666-666666666666") ],
        result |> List.map _.ProjectId)

[<Fact; Trait("Task", "T005")>]
let ``tick fires once per local day, does not backlog missed days, and fires again next day`` () = task {
    let existing = { schedule projectA true "07:00" "UTC" with LastFiredLocalDate = Some "2026-12-12" }
    let fake = { baseFake defaultSources id with Schedules = Map.ofList [ projectA, existing ] }
    let h = makeHarness fake true (Some localConfig)
    let ctx = ctxOf h noopOAuth

    // Before the scheduled time: not due.
    let! early = ER.evaluateDueSchedules h.Store ctx (DateTimeOffset(2026, 12, 15, 6, 0, 0, TimeSpan.Zero)) CancellationToken.None
    Assert.Empty(early)
    Assert.Equal(0, h.GmailCalls)

    // Due today after missed days (12th -> 15th): exactly one fire, no backlog.
    let! first = ER.evaluateDueSchedules h.Store ctx t0 CancellationToken.None
    Assert.Equal(1, first.Length)
    match first.Head.Result with
    | ER.TickResult.Delivered (ER.SendNowResult.Accepted d) ->
        Assert.Equal(DeliveryStatus.Accepted, d.Status)
        Assert.Equal(DeliveryTrigger.Scheduled, d.Trigger)
    | other -> failwith $"Expected Delivered Accepted, got {other}"
    Assert.Equal(1, h.GmailCalls)
    Assert.Equal(Some "2026-12-15", h.Fake.Schedules[projectA].LastFiredLocalDate)
    Assert.Equal(None, h.Fake.Schedules[projectA].LastSkipReason)

    // Repeated tick the same local day: no duplicate fire.
    let! again = ER.evaluateDueSchedules h.Store ctx (t0.AddHours(3.0)) CancellationToken.None
    Assert.Empty(again)
    Assert.Equal(1, h.GmailCalls)

    // Next local day: fires again.
    let! nextDay = ER.evaluateDueSchedules h.Store ctx (t0.AddDays(1.0)) CancellationToken.None
    Assert.Equal(1, nextDay.Length)
    Assert.Equal(2, h.GmailCalls)
    Assert.Equal(2, h.Fake.Deliveries.Length)
}

[<Fact; Trait("Task", "T005")>]
let ``tick records LastSkipReason and claims the date when Gmail disconnected, AI origin changed, AI missing, or no sources`` () = task {
    // Gmail disconnected.
    let fake1 = { baseFake defaultSources id with Schedules = Map.ofList [ projectA, schedule projectA true "07:00" "UTC" ] }
    let h1 = makeHarness fake1 false (Some localConfig)
    let! o1 = ER.evaluateDueSchedules h1.Store (ctxOf h1 noopOAuth) t0 CancellationToken.None
    Assert.Equal(ScheduleSkipReason.EmailNotConnected, (match o1.Head.Result with ER.TickResult.Skipped r -> r | other -> failwith $"{other}"))
    Assert.Equal(Some ScheduleSkipReason.EmailNotConnected, h1.Fake.Schedules[projectA].LastSkipReason)
    Assert.Equal(Some "2026-12-15", h1.Fake.Schedules[projectA].LastFiredLocalDate)
    Assert.Equal(0, h1.AiCalls); Assert.Equal(0, h1.GmailCalls); Assert.Empty(h1.Fake.Deliveries)
    // Claimed: a repeated tick the same day does not retry.
    let! o1again = ER.evaluateDueSchedules h1.Store (ctxOf h1 noopOAuth) t0 CancellationToken.None
    Assert.Empty(o1again)

    // AI provider origin changed (snapshot model no longer matches current provider).
    let fake2 = { baseFake defaultSources id with Schedules = Map.ofList [ projectA, cloudSchedule projectA ] }
    let h2 = makeHarness fake2 true (Some { cloudConfig with Model = "different-model" })
    let! o2 = ER.evaluateDueSchedules h2.Store (ctxOf h2 noopOAuth) t0 CancellationToken.None
    Assert.Equal(ScheduleSkipReason.ConsentChanged, (match o2.Head.Result with ER.TickResult.Skipped r -> r | other -> failwith $"{other}"))
    Assert.Equal(Some ScheduleSkipReason.ConsentChanged, h2.Fake.Schedules[projectA].LastSkipReason)
    Assert.Equal(0, h2.AiCalls); Assert.Equal(0, h2.GmailCalls)

    // Cloud snapshot but provider now missing entirely.
    let fake3 = { baseFake defaultSources id with Schedules = Map.ofList [ projectA, cloudSchedule projectA ] }
    let h3 = makeHarness fake3 true None
    let! o3 = ER.evaluateDueSchedules h3.Store (ctxOf h3 noopOAuth) t0 CancellationToken.None
    Assert.Equal(ScheduleSkipReason.AiNotConfigured, (match o3.Head.Result with ER.TickResult.Skipped r -> r | other -> failwith $"{other}"))
    Assert.Equal(0, h3.GmailCalls)

    // No readable sources remain.
    let fake4 = { baseFake [] id with Schedules = Map.ofList [ projectA, schedule projectA true "07:00" "UTC" ] }
    let h4 = makeHarness fake4 true (Some localConfig)
    let! o4 = ER.evaluateDueSchedules h4.Store (ctxOf h4 noopOAuth) t0 CancellationToken.None
    Assert.Equal(ScheduleSkipReason.NoSources, (match o4.Head.Result with ER.TickResult.Skipped r -> r | other -> failwith $"{other}"))
    Assert.Equal(Some ScheduleSkipReason.NoSources, h4.Fake.Schedules[projectA].LastSkipReason)
    Assert.Equal(0, h4.AiCalls); Assert.Equal(0, h4.GmailCalls)
}

[<Fact; Trait("Task", "T005")>]
let ``tick uncertain send is recorded once and never auto-retried the same day`` () = task {
    let fake = { baseFake defaultSources id with Schedules = Map.ofList [ projectA, schedule projectA true "07:00" "UTC" ] }
    let h = makeHarness fake true (Some localConfig)
    h.GmailOutcome <- ER.GmailSubmitOutcome.Ambiguous
    let! first = ER.evaluateDueSchedules h.Store (ctxOf h noopOAuth) t0 CancellationToken.None
    match first.Head.Result with
    | ER.TickResult.Delivered (ER.SendNowResult.Uncertain d) -> Assert.Equal(DeliveryStatus.Uncertain, d.Status)
    | other -> failwith $"Expected Uncertain delivery, got {other}"
    Assert.Equal(1, h.GmailCalls)
    Assert.Equal(1, h.Fake.Deliveries.Length)

    let! again = ER.evaluateDueSchedules h.Store (ctxOf h noopOAuth) (t0.AddHours(1.0)) CancellationToken.None
    Assert.Empty(again)
    Assert.Equal(1, h.GmailCalls)
}

// --- Disconnect -------------------------------------------------------------

[<Fact; Trait("Task", "T005")>]
let ``disconnectEmail revokes, deletes credentials, disables all active schedules and reports counts`` () = task {
    let schedA = { cloudSchedule projectA with LastFiredLocalDate = Some "2026-12-14" }
    let schedB = { schedule projectB true "06:00" "UTC" with RecurringAiProviderLabel = Some "X"; RecurringAiServiceHost = Some "h.example"; RecurringAiModel = Some "m"; RecurringAiConsentUtc = Some t0 }
    let schedDisabled = schedule projectB false "06:00" "UTC"
    let fake =
        { baseFake defaultSources id with
            Schedules = Map.ofList [ projectA, schedA; projectB, schedB ] }
    let h = makeHarness fake true (Some cloudConfig)
    let mutable revokedToken = None
    let oauth = { noopOAuth with Revoke = fun rt _ -> revokedToken <- Some rt; Task.FromResult true }
    let! result = ER.disconnectEmail h.Store h.EmailVault oauth t0 CancellationToken.None
    Assert.True(result.RevocationConfirmed)
    Assert.Equal(2, result.DisabledSchedules)
    Assert.Equal(Some "rt-1", revokedToken)
    Assert.Equal(None, h.EmailStoreRead())
    for pid in [ projectA; projectB ] do
        let s = h.Fake.Schedules[pid]
        Assert.False(s.Enabled)
        Assert.Equal(None, s.RecurringAiProviderLabel)
        Assert.Equal(None, s.RecurringAiServiceHost)
        Assert.Equal(None, s.RecurringAiModel)
        Assert.Equal(None, s.RecurringAiConsentUtc)
    Assert.Equal(Some "2026-12-14", h.Fake.Schedules[projectA].LastFiredLocalDate)
    ignore schedDisabled

    // Revocation unconfirmed: local credentials still deleted, schedules still disabled.
    let fake2 = { baseFake defaultSources id with Schedules = Map.ofList [ projectA, cloudSchedule projectA ] }
    let h2 = makeHarness fake2 true (Some cloudConfig)
    let oauth2 = { noopOAuth with Revoke = fun _ _ -> Task.FromResult false }
    let! result2 = ER.disconnectEmail h2.Store h2.EmailVault oauth2 t0 CancellationToken.None
    Assert.False(result2.RevocationConfirmed)
    Assert.Equal(1, result2.DisabledSchedules)
    Assert.Equal(None, h2.EmailStoreRead())
    Assert.False(h2.Fake.Schedules[projectA].Enabled)
}
