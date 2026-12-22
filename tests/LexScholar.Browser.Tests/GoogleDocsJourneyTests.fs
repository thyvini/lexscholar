/// Real-browser Chromium and Firefox journeys for F007 Read-Only Google Docs US1 (T007).
module LexScholar.Browser.Tests.GoogleDocsJourneyTests

open System
open System.IO
open System.Text
open System.Text.Json
open System.Web
open System.Threading.Tasks
open Microsoft.Playwright
open Xunit
open LexScholar.Client
open LexScholar.Domain
open LexScholar.Server.Tests

let private button = Ui.button
let private click = Ui.click

let private createAndSelectProject (page: IPage) (name: string) = task {
    do! Ui.openProjectMenu page
    do! page.GetByLabel(Texts.projectName).FillAsync(name)
    do! click (button (page.Locator("body")) Texts.createProject)
    do! Ui.openProjectMenu page
    let row = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = name))
    do! click (button row Texts.select)
}

let private docPayload (title: string) (introParagraph: string) (childNote: string) =
    $"""{{
      "title": "{title}",
      "tabs": [
        {{
          "tabProperties": {{ "tabId": "t.0", "title": "Introdução" }},
          "documentTab": {{
            "body": {{
              "content": [
                {{ "paragraph": {{ "paragraphStyle": {{ "namedStyleType": "HEADING_1" }}, "elements": [ {{ "textRun": {{ "content": "Capítulo Inicial\n" }} }} ] }} }},
                {{ "paragraph": {{ "elements": [ {{ "textRun": {{ "content": "{introParagraph}\n" }} }} ] }} }},
                {{ "paragraph": {{ "bullet": {{ "nestingLevel": 1 }}, "elements": [ {{ "textRun": {{ "content": "Item estruturado\n" }} }} ] }} }},
                {{ "table": {{ "tableRows": [ {{ "tableCells": [ {{ "content": [ {{ "paragraph": {{ "elements": [ {{ "textRun": {{ "content": "Coluna A\n" }} }} ] }} }} ] }}, {{ "content": [ {{ "paragraph": {{ "elements": [ {{ "textRun": {{ "content": "Valor 1\n" }} }} ] }} }} ] }} ] }} ] }} }}
              ]
            }}
          }},
          "childTabs": [
            {{
              "tabProperties": {{ "tabId": "t.0.1", "title": "Notas da Subaba" }},
              "documentTab": {{
                "body": {{
                  "content": [
                    {{ "paragraph": {{ "elements": [ {{ "textRun": {{ "content": "{childNote}\n" }} }} ] }} }}
                  ]
                }}
              }},
              "childTabs": []
            }}
          ]
        }}
      ]
    }}"""

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T007"); Trait("Category", "Browser")>]
let ``US1 scope disclosure, OAuth connect denied and granted, multi-tab read, reload, refresh, and expiry recovery work end-to-end`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        let secret = "GOCSPX_SENTINEL_T007_NEVER_LEAK"
        let mutable tokenCalls = 0
        let mutable docsCalls = 0
        use fakeGoogle =
            new FakeGoogleDocsService(
                onToken = (fun _ _ ->
                    tokenCalls <- tokenCalls + 1
                    match tokenCalls with
                    | 1 -> Reply(200, """{"access_token":"tok-1","refresh_token":"ref-1","expires_in":3600,"scope":"https://www.googleapis.com/auth/documents.readonly"}""")
                    | 2 -> Reply(400, """{"error":"invalid_grant"}""")
                    | _ -> Reply(200, """{"access_token":"tok-reconnected","refresh_token":"ref-2","expires_in":3600,"scope":"https://www.googleapis.com/auth/documents.readonly"}""")),
                onDocs = (fun _ _ ->
                    docsCalls <- docsCalls + 1
                    match docsCalls with
                    | 1 -> Reply(200, docPayload "Dissertação — Versão 1" "Primeiro rascunho no Google Docs." "Nota da subaba v1.")
                    | 2 -> Reply(200, docPayload "Dissertação — Versão 1" "Primeiro rascunho após recarregar." "Nota da subaba v1.")
                    | 3 -> Reply(200, docPayload "Dissertação — Versão 2" "Texto atualizado externamente." "Nota da subaba v2.")
                    | 4 -> Status 401 // triggers refresh -> invalid_grant -> google_auth_expired
                    | _ -> Reply(200, docPayload "Dissertação — Reconectada" "Leitura retomada após reconectar." "Nota reconectada."))
            )
        use harness = TestHarness.Start(serveClient = true, googleHandler = fakeGoogle)
        do! Ui.withPage browser harness (fun page -> task {
            do! createAndSelectProject page "Pesquisa F007"

            // Intercept Google OAuth consent screen: deny first, grant second and third
            let mutable authAttempts = 0
            let! _ = page.RouteAsync("https://accounts.google.com/**", Func<IRoute, Task>(fun (route: IRoute) -> (task {
                let reqUri = Uri(route.Request.Url)
                let query = HttpUtility.ParseQueryString(reqUri.Query)
                Assert.Equal(GoogleOAuth.readOnlyScope, query["scope"])
                Assert.Equal("S256", query["code_challenge_method"])
                let redirectUri = query["redirect_uri"]
                let state = query["state"]
                Assert.StartsWith($"http://127.0.0.1:{harness.Client.BaseAddress.Port}/api/google/callback", redirectUri)
                authAttempts <- authAttempts + 1
                let callbackUrl =
                    if authAttempts = 1 then
                        $"{redirectUri}?state={Uri.EscapeDataString state}&error=access_denied"
                    else
                        $"{redirectUri}?state={Uri.EscapeDataString state}&code=auth-code-{authAttempts}"
                let html = $"<!doctype html><html><body><script>window.location.replace({JsonSerializer.Serialize callbackUrl});</script></body></html>"
                do! route.FulfillAsync(RouteFulfillOptions(Status = 200, ContentType = "text/html", Body = html))
            } :> Task)))

            // (1) Open dedicated Conta Google page -> expand disclosures -> verify all 4 Portuguese FR-001 items
            do! click (page.GetByTestId("google-account-open"))
            let panel = page.GetByTestId("google-account-view")
            do! Assertions.Expect(panel).ToBeVisibleAsync()
            do! panel.Locator("details.google-scopes-disclosure > summary").ClickAsync()
            do! Assertions.Expect(panel).ToContainTextAsync(Texts.googleDocsScopeDisclosureBroad)
            do! Assertions.Expect(panel).ToContainTextAsync(Texts.googleDocsScopeDisclosureExplicit)
            do! Assertions.Expect(panel).ToContainTextAsync(Texts.googleDocsScopeDisclosureNoWriteOrDrive)
            do! Assertions.Expect(panel).ToContainTextAsync(Texts.googleDocsScopeDisclosureNoAi)

            // (2) Save Desktop OAuth Client ID + Secret -> verify zero secret echo in DOM or browser storage
            do! panel.GetByLabel(Texts.googleDocsClientIdLabel).FillAsync("desk-client-t007.apps.googleusercontent.com")
            do! panel.GetByLabel(Texts.googleDocsClientSecretLabel).FillAsync(secret)
            do! click (button panel Texts.googleDocsSaveClient)
            do! Assertions.Expect(panel).ToContainTextAsync(Texts.googleDocsClientSaved)
            do! Assertions.Expect(panel.GetByLabel(Texts.googleDocsClientSecretOptionalLabel)).ToHaveValueAsync("")
            let! htmlAfterSave = page.ContentAsync()
            Assert.DoesNotContain(secret, htmlAfterSave)
            let! storageAfterSave = page.EvaluateAsync<string>("() => JSON.stringify({ local: Object.entries(localStorage), session: Object.entries(sessionStorage) })")
            Assert.DoesNotContain(secret, storageAfterSave)

            // (3) Attempt #1: user denies consent -> /?google=denied stripped, Portuguese denial shown, not connected
            let canonicalAppUrl = Uri(harness.Client.BaseAddress, "/index.html").ToString()
            do! click (panel.Locator("button.google-docs-connect"))
            do! Assertions.Expect(page.Locator(".google-docs-notice")).ToContainTextAsync(Texts.googleDocsReturnDenied)
            do! Assertions.Expect(page).ToHaveURLAsync(canonicalAppUrl)
            do! click (page.GetByTestId("google-account-open"))
            do! Assertions.Expect(panel.Locator(".google-status-card").First).ToContainTextAsync("Desconectado")

            // (4) Attempt #2: user grants consent -> /?google=connected stripped, status shows connected
            do! Assertions.Expect(panel).ToBeVisibleAsync()
            do! click (panel.Locator("button.google-docs-connect"))
            do! Assertions.Expect(page.Locator(".google-docs-notice")).ToContainTextAsync(Texts.googleDocsReturnConnected)
            do! Assertions.Expect(page).ToHaveURLAsync(canonicalAppUrl)
            do! click (page.GetByTestId("google-account-open"))
            do! Assertions.Expect(panel.Locator(".google-status-card").First).ToContainTextAsync("Conectado")

            // (5) Project sidebar Manuscrito: invalid URL rejected locally; valid URL links & opens multi-tab read-only viewer
            let sidebar = page.Locator(".manuscript-section")
            do! Assertions.Expect(sidebar).ToBeVisibleAsync()
            let! isOpen = sidebar.GetAttributeAsync("open")
            if isNull isOpen then do! sidebar.Locator("summary.manuscript-summary").ClickAsync()
            do! sidebar.GetByLabel(Texts.googleDocsLinkUrlLabel).FillAsync("https://docs.google.com/spreadsheets/d/not-a-doc/edit")
            do! click (button sidebar Texts.googleDocsLinkAction)
            do! Assertions.Expect(sidebar).ToContainTextAsync(Texts.googleDocsLinkUnsupported)
            Assert.Empty(fakeGoogle.DocsRequests)

            do! sidebar.GetByLabel(Texts.googleDocsLinkUrlLabel).FillAsync("https://docs.google.com/document/u/0/d/1ThesisDoc_T007/edit?usp=sharing")
            let! isOpenBeforeValid = sidebar.GetAttributeAsync("open")
            if isNull isOpenBeforeValid then do! sidebar.Locator("summary.manuscript-summary").ClickAsync()
            do! click (button sidebar Texts.googleDocsLinkAction)

            let mainArea = page.GetByTestId("main")
            let viewer = mainArea.Locator(".manuscript-workspace")
            do! Assertions.Expect(viewer).ToBeVisibleAsync()
            do! Assertions.Expect(viewer).ToContainTextAsync("Dissertação — Versão 1")
            do! Assertions.Expect(viewer).ToContainTextAsync(Texts.googleDocsReadOnlyBadge)
            do! Assertions.Expect(viewer).ToContainTextAsync("Primeiro rascunho no Google Docs.")
            do! Assertions.Expect(viewer).ToContainTextAsync("Item estruturado")
            do! Assertions.Expect(viewer).ToContainTextAsync("Coluna A")
            do! Assertions.Expect(viewer.Locator(".manuscript-read-at")).ToBeVisibleAsync()
            // Zero AI summary controls in manuscript viewer
            do! Assertions.Expect(mainArea.Locator("#summary-request")).ToHaveCountAsync(0)
            let openLink = viewer.Locator("a.open-google-doc")
            do! Assertions.Expect(openLink).ToHaveAttributeAsync("href", "https://docs.google.com/document/d/1ThesisDoc_T007/edit")
            do! Assertions.Expect(openLink).ToHaveAttributeAsync("target", "_blank")
            do! Assertions.Expect(openLink).ToHaveAttributeAsync("rel", "noopener")

            // Navigate to nested child tab
            let childTabBtn = viewer.Locator("button.manuscript-tab[data-tab-id='t.0.1']")
            do! Assertions.Expect(childTabBtn).ToHaveAttributeAsync("data-depth", "1")
            do! click childTabBtn
            do! Assertions.Expect(viewer.Locator(".manuscript-content")).ToContainTextAsync("Nota da subaba v1.")

            // (6) Reload page -> open manuscript again triggers fresh on-demand read
            let! _ = page.ReloadAsync()
            do! click (page.GetByTestId("google-account-open"))
            do! Assertions.Expect(panel.Locator(".google-status-card").First).ToContainTextAsync("Conectado")
            do! Assertions.Expect(page.Locator(".manuscript-section .manuscript-summary-state")).ToContainTextAsync("Vinculado")
            let! isOpenReload = page.Locator(".manuscript-section").GetAttributeAsync("open")
            if isNull isOpenReload then do! page.Locator(".manuscript-section summary.manuscript-summary").ClickAsync()
            do! click (page.Locator(".manuscript-section button.manuscript-open"))
            do! Assertions.Expect(viewer.Locator(".manuscript-content")).ToContainTextAsync("Primeiro rascunho após recarregar.")

            // (7) Click Atualizar -> fetches updated revision in memory
            do! click (viewer.Locator("button.manuscript-refresh"))
            do! Assertions.Expect(viewer).ToContainTextAsync("Dissertação — Versão 2")
            do! Assertions.Expect(viewer.Locator(".manuscript-content")).ToContainTextAsync("Texto atualizado externamente.")

            // (8) Upstream 401 + invalid_grant -> clears stale tokens, keeps link & client config, allows reconnect
            do! click (viewer.Locator("button.manuscript-refresh"))
            do! Assertions.Expect(viewer).ToContainTextAsync(Texts.googleDocsErrorAuthExpired)
            do! click (button viewer Texts.googleDocsConnect)
            do! Assertions.Expect(panel).ToBeVisibleAsync()
            do! click (panel.Locator("button.google-docs-connect"))
            do! Assertions.Expect(page.Locator(".google-docs-notice")).ToContainTextAsync(Texts.googleDocsReturnConnected)
            do! Assertions.Expect(page.Locator(".manuscript-section .manuscript-summary-state")).ToContainTextAsync("Vinculado")
            let! isOpenReconnect = page.Locator(".manuscript-section").GetAttributeAsync("open")
            if isNull isOpenReconnect then do! page.Locator(".manuscript-section summary.manuscript-summary").ClickAsync()
            do! click (page.Locator(".manuscript-section button.manuscript-open"))
            do! Assertions.Expect(viewer).ToContainTextAsync("Dissertação — Reconectada")
            do! Assertions.Expect(viewer.Locator(".manuscript-content")).ToContainTextAsync("Leitura retomada após reconectar.")
        })
    })

let private readFileUtf8Shared (path: string) =
    use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
    use ms = new MemoryStream()
    stream.CopyTo(ms)
    Encoding.UTF8.GetString(ms.ToArray())

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T009"); Trait("Category", "Browser")>]
let ``US2 confirmed unlink, live held-read disconnect with unconfirmed revocation notice, zero disk persistence, and AI isolation`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        let clientSecret = "GOCSPX_CANARY_T009_BROWSER_SECRET"
        let accessToken = "ya29.BROWSER_ACCESS_CANARY_T009"
        let refreshToken = "1//BROWSER_REFRESH_CANARY_T009"
        let docTitle = "MANUSCRITO-BROWSER-TITULO-T009"
        let docText = "MANUSCRITO-BROWSER-CONTEUDO-SECRETO-T009"

        let mutable docsCalls = 0
        use fakeGoogle =
            new FakeGoogleDocsService(
                onToken = (fun _ _ ->
                    Reply(200, $"""{{"access_token":"{accessToken}","refresh_token":"{refreshToken}","expires_in":3600,"scope":"https://www.googleapis.com/auth/documents.readonly"}}""")),
                onDocs = (fun _ _ ->
                    docsCalls <- docsCalls + 1
                    match docsCalls with
                    | 1 -> Reply(200, docPayload docTitle docText "Subaba sigilosa T009.")
                    | _ -> WaitUntilCancelled),
                onRevoke = (fun _ _ -> Status 503))
        use fakeChat = new FakeChatService(ChatScript.Status 500)
        use harness = TestHarness.Start(serveClient = true, summaryHandler = fakeChat, googleHandler = fakeGoogle)
        SummaryJobsAccess.seedProvider harness.Root

        do! Ui.withPage browser harness (fun page -> task {
            do! createAndSelectProject page "Projeto US2"

            let! _ = page.RouteAsync("https://accounts.google.com/**", Func<IRoute, Task>(fun (route: IRoute) -> (task {
                let query = HttpUtility.ParseQueryString(Uri(route.Request.Url).Query)
                let redirectUri = query["redirect_uri"]
                let state = query["state"]
                let callbackUrl = $"{redirectUri}?state={Uri.EscapeDataString state}&code=us2-code"
                let html = $"<!doctype html><html><body><script>window.location.replace({JsonSerializer.Serialize callbackUrl});</script></body></html>"
                do! route.FulfillAsync(RouteFulfillOptions(Status = 200, ContentType = "text/html", Body = html))
            } :> Task)))

            // Connect Google read-only via dedicated Conta Google page
            do! click (page.GetByTestId("google-account-open"))
            let panel = page.GetByTestId("google-account-view")
            do! panel.GetByLabel(Texts.googleDocsClientIdLabel).FillAsync("us2-client.apps.googleusercontent.com")
            do! panel.GetByLabel(Texts.googleDocsClientSecretLabel).FillAsync(clientSecret)
            do! click (button panel Texts.googleDocsSaveClient)
            do! Assertions.Expect(panel).ToContainTextAsync(Texts.googleDocsClientSaved)
            do! click (panel.Locator("button.google-docs-connect"))
            do! Assertions.Expect(page.Locator(".google-docs-notice")).ToContainTextAsync(Texts.googleDocsReturnConnected)
            do! click (page.GetByTestId("google-account-open"))
            do! Assertions.Expect(panel.Locator(".google-status-card").First).ToContainTextAsync("Conectado")

            // Link and read Doc #1 in memory
            let sidebar = page.Locator(".manuscript-section")
            let! isOpen = sidebar.GetAttributeAsync("open")
            if isNull isOpen then do! sidebar.Locator("summary.manuscript-summary").ClickAsync()
            do! sidebar.GetByLabel(Texts.googleDocsLinkUrlLabel).FillAsync("https://docs.google.com/document/d/1DocUS2_T009/edit")
            do! click (button sidebar Texts.googleDocsLinkAction)
            let viewer = page.GetByTestId("main").Locator(".manuscript-workspace")
            do! Assertions.Expect(viewer).ToContainTextAsync(docTitle)
            do! Assertions.Expect(viewer.Locator(".manuscript-content")).ToContainTextAsync(docText)

            // Zero manuscript text or title persisted anywhere on disk; zero secrets/doc text in browser storage
            for filePath in Directory.GetFiles(harness.Root, "*", SearchOption.AllDirectories) do
                if Path.GetFileName(filePath) = ".lexscholar.lock" then
                    Assert.Equal(0L, FileInfo(filePath).Length)
                else
                    let raw = readFileUtf8Shared filePath
                    Assert.DoesNotContain(docTitle, raw)
                    Assert.DoesNotContain(docText, raw)
            let! storageBefore = page.EvaluateAsync<string>("() => JSON.stringify({ local: Object.entries(localStorage), session: Object.entries(sessionStorage) })")
            for canary in [ clientSecret; accessToken; refreshToken; docTitle; docText ] do
                Assert.DoesNotContain(canary, storageBefore)
            Assert.Empty(fakeChat.Requests)

            // (1) Confirmed unlink: Cancel keeps link & viewer; Confirm removes link & viewer while keeping Google connected
            do! click (sidebar.Locator("button.manuscript-unlink"))
            let unlinkDialog = sidebar.Locator(".manuscript-unlink-confirm")
            do! Assertions.Expect(unlinkDialog).ToBeVisibleAsync()
            do! click (button unlinkDialog Texts.cancel)
            do! Assertions.Expect(unlinkDialog).ToHaveCountAsync(0)
            do! Assertions.Expect(viewer).ToBeVisibleAsync()

            do! click (sidebar.Locator("button.manuscript-unlink"))
            do! click (button unlinkDialog Texts.googleDocsUnlinkConfirm)
            do! Assertions.Expect(sidebar).ToContainTextAsync(Texts.googleDocsNoLink)
            do! Assertions.Expect(viewer).ToHaveCountAsync(0)

            // (2) Link Doc #2 whose read is held in flight -> click Desconectar Google -> cancels read, deletes auth file, shows unconfirmed revocation warning + link
            let authFile = Path.Combine(harness.Root, "google-docs-auth.json")
            Assert.True(File.Exists authFile)

            let! isOpenUnlink = sidebar.GetAttributeAsync("open")
            if isNull isOpenUnlink then do! sidebar.Locator("summary.manuscript-summary").ClickAsync()
            do! sidebar.GetByLabel(Texts.googleDocsLinkUrlLabel).FillAsync("https://docs.google.com/document/d/2LiveCancel_T009/edit")
            do! click (button sidebar Texts.googleDocsLinkAction)
            do! fakeGoogle.Waiting

            do! click (page.GetByTestId("google-account-open"))
            do! Assertions.Expect(panel).ToBeVisibleAsync()
            do! click (panel.Locator("button.google-docs-disconnect"))

            do! fakeGoogle.Cancelled
            let notice = page.Locator(".google-docs-notice")
            do! Assertions.Expect(notice).ToContainTextAsync(Texts.googleDocsDisconnectedUnconfirmed)
            let permLink = notice.Locator("a")
            do! Assertions.Expect(permLink).ToHaveAttributeAsync("href", Texts.googleDocsPermissionsUrl)
            do! Assertions.Expect(permLink).ToHaveAttributeAsync("target", "_blank")
            do! Assertions.Expect(permLink).ToHaveAttributeAsync("rel", "noopener")
            do! Assertions.Expect(page.Locator(".google-docs-status")).ToHaveCountAsync(0)
            do! Assertions.Expect(viewer).ToHaveCountAsync(0)

            Assert.False(File.Exists authFile)
            Assert.Single fakeGoogle.RevokeRequests |> ignore
            Assert.Empty(fakeChat.Requests)

            // Zero secrets or doc text remain in DOM or browser storage after disconnect
            let! htmlAfter = page.ContentAsync()
            let! storageAfter = page.EvaluateAsync<string>("() => JSON.stringify({ local: Object.entries(localStorage), session: Object.entries(sessionStorage) })")
            for canary in [ clientSecret; accessToken; refreshToken; docTitle; docText ] do
                Assert.DoesNotContain(canary, htmlAfter)
                Assert.DoesNotContain(canary, storageAfter)
        })
    })
