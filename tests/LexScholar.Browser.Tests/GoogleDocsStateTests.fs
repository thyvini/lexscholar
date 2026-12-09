/// Fast Elmish state tests for F007 Read-Only Google Docs client state and Portuguese texts (T006).
module LexScholar.Browser.Tests.GoogleDocsStateTests

open System
open Xunit
open LexScholar.Domain
open LexScholar.Client
open LexScholar.Client.GoogleDocs

let private sampleContent (title: string) : GoogleDocContent =
    { DocumentId = "1DocSample_01"
      Title = title
      Url = "https://docs.google.com/document/d/1DocSample_01/edit"
      ReadAtUtc = DateTimeOffset(2026, 12, 8, 17, 30, 0, TimeSpan.Zero)
      Tabs =
        [ { TabId = "t.0"
            Title = "Introdução"
            Blocks = [ GoogleDocBlock.Heading (1, "Introdução"); GoogleDocBlock.Paragraph "Corpo inicial." ]
            ChildTabs =
              [ { TabId = "t.0.1"
                  Title = "Notas"
                  Blocks = [ GoogleDocBlock.Paragraph "Subaba de notas." ]
                  ChildTabs = [] } ] }
          { TabId = "t.1"
            Title = "Conclusão"
            Blocks = []
            ChildTabs = [] } ] }

let private sampleLink : LinkedDoc =
    { DocumentId = "1DocSample_01"
      Url = "https://docs.google.com/document/d/1DocSample_01/edit"
      LinkedUtc = DateTimeOffset(2026, 12, 8, 17, 0, 0, TimeSpan.Zero) }

let private loadConnection (status: ConnectionStatus) =
    let m1, e1 = update LoadConnection initial
    let req = match e1 with Some (FetchConnection r) -> r | other -> failwith $"expected FetchConnection, got {other}"
    fst (update (ConnectionLoaded (req, Ok status)) m1)

[<Fact; Trait("Task", "T006")>]
let ``connection load drops stale responses, maps return outcomes, and wipes unsaved clientSecret on panel close`` () =
    let m1, e1 = update LoadConnection initial
    let r1 = match e1 with Some (FetchConnection r) -> r | _ -> failwith "expected FetchConnection"
    let m2, e2 = update LoadConnection m1
    let r2 = match e2 with Some (FetchConnection r) -> r | _ -> failwith "expected FetchConnection"

    let stale, _ = update (ConnectionLoaded (r1, Ok { ClientConfigured = true; ClientId = Some "stale"; Connected = true })) m2
    Assert.Equal(Unknown, stale.Connection)

    let fresh, _ = update (ConnectionLoaded (r2, Ok { ClientConfigured = false; ClientId = None; Connected = false })) stale
    Assert.False(isClientConfigured fresh)
    Assert.False(isConnected fresh)

    let denied, _ = update (ApplyReturnOutcome "denied") fresh
    Assert.Equal(Some ConnectionNotice.ReturnDenied, denied.ConnectionNotice)
    let connected, _ = update (ApplyReturnOutcome "connected") fresh
    Assert.Equal(Some ConnectionNotice.ReturnConnected, connected.ConnectionNotice)
    let failed, _ = update (ApplyReturnOutcome "failed") fresh
    Assert.Equal(Some ConnectionNotice.ReturnFailed, failed.ConnectionNotice)

    // Opening panel, typing secret, and closing immediately wipes unsaved secret
    let opened, _ = update OpenPanel fresh
    let edited, _ = opened |> update (EditClientId "my-client") |> fst |> update (EditClientSecret "GOCSPX-temp")
    let closed, _ = update ClosePanel edited
    Assert.False(closed.PanelOpen)
    Assert.Equal("", closed.ClientDraft.ClientSecret)

[<Fact; Trait("Task", "T006")>]
let ``client draft validates locally, enforces case-sensitive ClientId retention, and guards ConnectionBusy`` () =
    let unconfigured = loadConnection { ClientConfigured = false; ClientId = None; Connected = false }
    let opened, _ = update OpenPanel unconfigured

    // Missing ClientId fails locally without emitting SaveClient
    let err1, eff1 = update SubmitClient opened
    Assert.Equal(None, eff1)
    Assert.Equal(Some (ConnectionNotice.ClientValidationFailed ClientProblem.MissingClientId), err1.ConnectionNotice)

    // First save requires ClientSecret
    let withId, _ = update (EditClientId "client-a.apps.googleusercontent.com") err1
    let err2, eff2 = update SubmitClient withId
    Assert.Equal(None, eff2)
    Assert.Equal(Some (ConnectionNotice.ClientValidationFailed ClientProblem.MissingClientSecret), err2.ConnectionNotice)

    // Valid submit sets ConnectionBusy and ignores duplicate SubmitClient / StartConnect
    let withSecret, _ = update (EditClientSecret "GOCSPX-valid") err2
    let saving, eff3 = update SubmitClient withSecret
    Assert.True(saving.ConnectionBusy)
    match eff3 with
    | Some (SaveClient req) ->
        Assert.Equal("client-a.apps.googleusercontent.com", req.ClientId)
        Assert.Equal(Some "GOCSPX-valid", req.ClientSecret)
    | other -> failwith $"expected SaveClient, got {other}"
    Assert.Equal(None, snd (update SubmitClient saving))
    Assert.Equal(None, snd (update StartConnect saving))

    let saved, _ =
        update (ClientSavedResult (Ok { ClientConfigured = true; ClientId = Some "client-a.apps.googleusercontent.com"; Connected = false })) saving
    Assert.False(saved.ConnectionBusy)
    Assert.Equal("", saved.ClientDraft.ClientSecret)
    Assert.Equal(Some ConnectionNotice.ClientSaved, saved.ConnectionNotice)
    Assert.True(retainsExistingClientSecret saved)
    Assert.False(requiresClientSecret saved)

    // Case-different ClientId requires new ClientSecret
    let diffCase, _ = update (EditClientId "Client-A.apps.googleusercontent.com") saved
    Assert.False(retainsExistingClientSecret diffCase)
    Assert.True(requiresClientSecret diffCase)
    let err3, eff4 = update SubmitClient diffCase
    Assert.Equal(None, eff4)
    Assert.Equal(Some (ConnectionNotice.ClientValidationFailed ClientProblem.MissingClientSecret), err3.ConnectionNotice)

[<Fact; Trait("Task", "T006")>]
let ``linking validates URL locally, opens on-demand read when connected, and clears in-memory content on close, project switch, unlink, or disconnect`` () =
    let projectA = Guid.NewGuid()
    let projectB = Guid.NewGuid()
    let connected = loadConnection { ClientConfigured = true; ClientId = Some "c"; Connected = true }
    let withProjectA, linkEff = update (ActiveProjectChanged (Some projectA)) connected
    let linkReq = match linkEff with Some (FetchProjectLink (pid, r)) when pid = projectA -> r | other -> failwith $"expected FetchProjectLink, got {other}"
    let loadedEmpty, _ = update (ProjectLinkLoaded (projectA, linkReq, Ok None)) withProjectA

    // Invalid URL rejected locally without emitting SaveProjectLink
    let badUrl, badEff = loadedEmpty |> update (EditLinkUrl "https://docs.google.com/spreadsheets/d/abc/edit") |> fst |> update SubmitLink
    Assert.Equal(None, badEff)
    Assert.Equal(Some LinkProblem.UnsupportedUrl, badUrl.Project.LinkError)

    // Valid URL emits SaveProjectLink; on success triggers immediate on-demand ReadDocument
    let savingLink, saveEff = badUrl |> update (EditLinkUrl "https://docs.google.com/document/d/1DocSample_01/edit") |> fst |> update SubmitLink
    Assert.Equal(Some (SaveProjectLink (projectA, "https://docs.google.com/document/d/1DocSample_01/edit")), saveEff)
    let reading, readEff = update (LinkSavedResult (projectA, Ok sampleLink)) savingLink
    Assert.True(reading.Project.ViewerOpen)
    Assert.Equal(Loading, reading.Project.Read)
    let readReq1 = match readEff with Some (ReadDocument (pid, r)) when pid = projectA -> r | other -> failwith $"expected ReadDocument, got {other}"

    // Delivering content loads tabs and selects first tab; nested tab selection works
    let shown, _ = update (DocumentReadResult (projectA, readReq1, Ok (sampleContent "Tese v1"))) reading
    match shown.Project.Read with
    | Loaded (c, tabId) ->
        Assert.Equal("Tese v1", c.Title)
        Assert.Equal("t.0", tabId)
        let flat = flattenTabs c.Tabs
        Assert.Equal<(int * string) list>([ 0, "t.0"; 1, "t.0.1"; 0, "t.1" ], flat |> List.map (fun (d, t) -> d, t.TabId))
    | other -> failwith $"expected Loaded, got {other}"

    let childSelected, _ = update (SelectTab "t.0.1") shown
    match childSelected.Project.Read with
    | Loaded (_, tabId) -> Assert.Equal("t.0.1", tabId)
    | other -> failwith $"expected Loaded with child tab, got {other}"

    // Refresh keeps current content & guards double-click, preserving selected child tab
    let refreshing, refreshEff = update RefreshManuscript childSelected
    Assert.True(refreshing.Project.Refreshing)
    let readReq2 = match refreshEff with Some (ReadDocument (pid, r)) when pid = projectA -> r | other -> failwith $"expected ReadDocument on refresh, got {other}"
    Assert.Equal(None, snd (update RefreshManuscript refreshing))
    let refreshed, _ = update (DocumentReadResult (projectA, readReq2, Ok (sampleContent "Tese v2"))) refreshing
    Assert.False(refreshed.Project.Refreshing)
    match refreshed.Project.Read with
    | Loaded (c, tabId) ->
        Assert.Equal("Tese v2", c.Title)
        Assert.Equal("t.0.1", tabId)
    | other -> failwith $"expected refreshed Loaded, got {other}"

    // Closing viewer immediately clears in-memory content
    let closed, _ = update CloseManuscript refreshed
    Assert.False(closed.Project.ViewerOpen)
    Assert.Equal(Closed, closed.Project.Read)

    // Reopening triggers fresh on-demand read; switching project immediately clears content and drops late response
    let reopened, reopenEff = update OpenManuscript closed
    let readReq3 = match reopenEff with Some (ReadDocument (pid, r)) when pid = projectA -> r | _ -> failwith "expected ReadDocument"
    let switched, _ = update (ActiveProjectChanged (Some projectB)) reopened
    Assert.False(switched.Project.ViewerOpen)
    Assert.Equal(Closed, switched.Project.Read)
    let afterLate, _ = update (DocumentReadResult (projectA, readReq3, Ok (sampleContent "Stale"))) switched
    Assert.Equal(Closed, afterLate.Project.Read)

    // AuthorizationExpired flips Connected = false while keeping ClientConfigured and Link
    let expiredState, _ = update (DocumentReadResult (projectA, readReq3, Error ReadProblem.AuthorizationExpired)) reopened
    Assert.True(isClientConfigured expiredState)
    Assert.False(isConnected expiredState)
    Assert.Equal(Some sampleLink, expiredState.Project.Link)
    Assert.Equal(Failed ReadProblem.AuthorizationExpired, expiredState.Project.Read)

[<Fact; Trait("Task", "T006")>]
let ``inline unlink confirmation preserves Google connection and disconnect reports confirmed vs unconfirmed revocation`` () =
    let projectId = Guid.NewGuid()
    let connected = loadConnection { ClientConfigured = true; ClientId = Some "c"; Connected = true }
    let m0, eff0 = update (ActiveProjectChanged (Some projectId)) connected
    let req0 = match eff0 with Some (FetchProjectLink (_, r)) -> r | _ -> failwith "expected FetchProjectLink"
    let m1, _ = update (ProjectLinkLoaded (projectId, req0, Ok (Some sampleLink))) m0
    let m2, effRead = update OpenManuscript m1
    let readReq = match effRead with Some (ReadDocument (_, r)) -> r | _ -> failwith "expected ReadDocument"
    let m3, _ = update (DocumentReadResult (projectId, readReq, Ok (sampleContent "Tese"))) m2

    // Request -> Cancel keeps link & viewer
    let askUnlink, _ = update RequestUnlink m3
    Assert.True(askUnlink.Project.ConfirmingUnlink)
    let cancelled, _ = update CancelUnlink askUnlink
    Assert.False(cancelled.Project.ConfirmingUnlink)
    Assert.Equal(Some sampleLink, cancelled.Project.Link)

    // Request -> Confirm -> UnlinkedResult clears link & in-memory viewer while keeping Google connected
    let confirming, unlinkEff = cancelled |> update RequestUnlink |> fst |> update ConfirmUnlink
    Assert.Equal(Some (DeleteProjectLink projectId), unlinkEff)
    let unlinked, _ = update (UnlinkedResult (projectId, Ok ())) confirming
    Assert.Equal(None, unlinked.Project.Link)
    Assert.False(unlinked.Project.ViewerOpen)
    Assert.Equal(Closed, unlinked.Project.Read)
    Assert.True(isConnected unlinked)

    // Disconnect immediately clears in-memory doc and distinguishes revoked true vs false
    let disconnecting, discEff = update Disconnect m3
    Assert.Equal(Some DisconnectGoogle, discEff)
    Assert.False(disconnecting.Project.ViewerOpen)
    Assert.Equal(Closed, disconnecting.Project.Read)

    let revokedTrue, _ = update (DisconnectedResult (Ok true)) disconnecting
    Assert.False(isClientConfigured revokedTrue)
    Assert.False(isConnected revokedTrue)
    Assert.Equal(Some (ConnectionNotice.Disconnected true), revokedTrue.ConnectionNotice)

    let revokedFalse, _ = update (DisconnectedResult (Ok false)) disconnecting
    Assert.Equal(Some (ConnectionNotice.Disconnected false), revokedFalse.ConnectionNotice)

[<Fact; Trait("Task", "T006")>]
let ``Portuguese scope disclosure covers all four FR-001 points and error texts map every failure distinctly`` () =
    Assert.Contains("todos os Google Docs", Texts.googleDocsScopeDisclosureBroad)
    Assert.Contains("links", Texts.googleDocsScopeDisclosureExplicit)
    Assert.Contains("nunca edita", Texts.googleDocsScopeDisclosureNoWriteOrDrive)
    Assert.Contains("Google Drive", Texts.googleDocsScopeDisclosureNoWriteOrDrive)
    Assert.Contains("resumo com IA", Texts.googleDocsScopeDisclosureNoAi)

    Assert.Contains("revogação", FailureTexts.googleConnectionNotice (ConnectionNotice.Disconnected true))
    Assert.Contains("manualmente", FailureTexts.googleConnectionNotice (ConnectionNotice.Disconnected false))
    Assert.Contains("expir", FailureTexts.googleReadProblem ReadProblem.AuthorizationExpired)
    Assert.Contains("permissão", FailureTexts.googleReadProblem ReadProblem.AccessDenied)
    Assert.Contains("não foi encontrado", FailureTexts.googleReadProblem ReadProblem.DocumentNotFound)
    Assert.Contains("nativo", FailureTexts.googleReadProblem ReadProblem.UnsupportedDocument)
    Assert.Contains("limitou", FailureTexts.googleReadProblem ReadProblem.RateLimited)
    Assert.Contains("desconectado", FailureTexts.googleReadProblem ReadProblem.Disconnected)
    Assert.Contains("alcançar", FailureTexts.googleReadProblem ReadProblem.Unreachable)

[<Fact; Trait("Task", "T008")>]
let ``unlink failure keeps confirmation recoverable and confirmed unlink drops in-flight reads while keeping Google connected`` () =
    let projectId = Guid.NewGuid()
    let connected = loadConnection { ClientConfigured = true; ClientId = Some "c-t008"; Connected = true }
    let m0, eff0 = update (ActiveProjectChanged (Some projectId)) connected
    let req0 = match eff0 with Some (FetchProjectLink (_, r)) -> r | _ -> failwith "expected FetchProjectLink"
    let m1, _ = update (ProjectLinkLoaded (projectId, req0, Ok (Some sampleLink))) m0
    let loading, readEff = update OpenManuscript m1
    let readReq = match readEff with Some (ReadDocument (_, r)) -> r | _ -> failwith "expected ReadDocument"

    // Request unlink -> confirm -> failure surfaces UnlinkError without dropping link
    let confirming, delEff = loading |> update RequestUnlink |> fst |> update ConfirmUnlink
    Assert.Equal(Some (DeleteProjectLink projectId), delEff)
    Assert.True(confirming.Project.Unlinking)
    let failed, _ = update (UnlinkedResult (projectId, Error ())) confirming
    Assert.False(failed.Project.Unlinking)
    Assert.True(failed.Project.UnlinkError)
    Assert.Equal(Some sampleLink, failed.Project.Link)
    Assert.True(isConnected failed)

    // Retry confirm -> Ok clears link, clears viewer, keeps Google connected, and ignores late DocumentReadResult
    let retrying, delEff2 = update ConfirmUnlink failed
    Assert.Equal(Some (DeleteProjectLink projectId), delEff2)
    let unlinked, _ = update (UnlinkedResult (projectId, Ok ())) retrying
    Assert.Equal(None, unlinked.Project.Link)
    Assert.False(unlinked.Project.ViewerOpen)
    Assert.Equal(Closed, unlinked.Project.Read)
    Assert.True(isConnected unlinked)
    let afterLate, _ = update (DocumentReadResult (projectId, readReq, Ok (sampleContent "Late"))) unlinked
    Assert.Equal(Closed, afterLate.Project.Read)

[<Fact; Trait("Task", "T008")>]
let ``disconnect cancels in-memory read immediately, wipes draft, and distinguishes confirmed vs unconfirmed revocation and failure`` () =
    let projectId = Guid.NewGuid()
    let connected = loadConnection { ClientConfigured = true; ClientId = Some "c-t008"; Connected = true }
    let m0, eff0 = update (ActiveProjectChanged (Some projectId)) connected
    let req0 = match eff0 with Some (FetchProjectLink (_, r)) -> r | _ -> failwith "expected FetchProjectLink"
    let m1, _ = update (ProjectLinkLoaded (projectId, req0, Ok (Some sampleLink))) m0
    let m2, readEff = update OpenManuscript m1
    let readReq = match readEff with Some (ReadDocument (_, r)) -> r | _ -> failwith "expected ReadDocument"
    let openedPanel, _ = m2 |> update OpenPanel |> fst |> update (EditClientSecret "GOCSPX-unsaved")

    // Clicking Disconnect immediately closes viewer & clears in-memory content while awaiting server
    let disconnecting, discEff = update Disconnect openedPanel
    Assert.Equal(Some DisconnectGoogle, discEff)
    Assert.True(disconnecting.ConnectionBusy)
    Assert.False(disconnecting.Project.ViewerOpen)
    Assert.Equal(Closed, disconnecting.Project.Read)
    let afterLateRead, _ = update (DocumentReadResult (projectId, readReq, Ok (sampleContent "Late"))) disconnecting
    Assert.Equal(Closed, afterLateRead.Project.Read)

    // Unconfirmed remote revocation closes panel, wipes draft, preserves project link, and advises manual check
    let unconfirmed, _ = update (DisconnectedResult (Ok false)) disconnecting
    Assert.False(unconfirmed.ConnectionBusy)
    Assert.False(unconfirmed.PanelOpen)
    Assert.Equal("", unconfirmed.ClientDraft.ClientId)
    Assert.Equal("", unconfirmed.ClientDraft.ClientSecret)
    Assert.False(isClientConfigured unconfirmed)
    Assert.False(isConnected unconfirmed)
    Assert.Equal(Some sampleLink, unconfirmed.Project.Link)
    Assert.Equal(Some (ConnectionNotice.Disconnected false), unconfirmed.ConnectionNotice)
    Assert.Contains("myaccount.google.com/permissions", Texts.googleDocsPermissionsUrl)

    // Disconnect failure leaves panel open with DisconnectFailed notice
    let discErr, _ = update (DisconnectedResult (Error ())) disconnecting
    Assert.False(discErr.ConnectionBusy)
    Assert.Equal(Some ConnectionNotice.DisconnectFailed, discErr.ConnectionNotice)

