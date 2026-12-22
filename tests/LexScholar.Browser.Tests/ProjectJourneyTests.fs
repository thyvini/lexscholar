module LexScholar.Browser.Tests.ProjectJourneyTests

open Microsoft.Playwright
open Xunit
open LexScholar.Server.Tests
open LexScholar.Client

// Real-browser journeys against an isolated in-process host serving the
// WebAssembly client. Browsers are Playwright's pinned builds; install them
// once with scripts/install-browsers.sh.

let private startHost (workspace: TemporaryWorkspace) =
    TestHarness.Start(serveClient = true, workspace = workspace)

let private row (page: IPage) (name: string) =
    page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = name))

let private createProject (page: IPage) (name: string) = task {
    do! Ui.openProjectMenu page
    do! page.GetByLabel(Texts.projectName).FillAsync(name)
    do! Ui.click (Ui.button (page.Locator("body")) Texts.createProject)
    do! Ui.openProjectMenu page
    do! Assertions.Expect(row page name).ToBeVisibleAsync() }

let private expectActive (page: IPage) (name: string) = task {
    do! Ui.openProjectMenu page
    do! Assertions.Expect(row page name).ToHaveCountAsync(1)
    do! Assertions.Expect(row page name).ToHaveClassAsync("selected")
    do! Assertions.Expect(row page name).ToHaveAttributeAsync("aria-current", "true")
    do! Assertions.Expect(page.Locator("ul.projects li.selected")).ToHaveCountAsync(1) }

let private expectSelectable (page: IPage) (name: string) = task {
    do! Ui.openProjectMenu page
    do! Assertions.Expect(Ui.button (row page name) Texts.select).ToBeVisibleAsync() }

let private select (page: IPage) (name: string) = task {
    do! Ui.openProjectMenu page
    do! Ui.click (Ui.button (row page name) Texts.select)
    do! Assertions.Expect(page.Locator(".project-switcher-name")).ToHaveTextAsync(name)
    do! Assertions.Expect(page.GetByTestId("project-switcher-menu")).ToHaveCountAsync(0) }

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T015"); Trait("Category", "Browser")>]
let ``active project title sits beside metadata inside the project switcher`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        use workspace = TemporaryWorkspace.Create()
        use harness = startHost workspace
        do! Ui.withPage browser harness (fun page -> task {
            do! createProject page "Dissertação"
            do! select page "Dissertação"
            do! Ui.openProjectMenu page
            let project = row page "Dissertação"
            do! Assertions.Expect(project.Locator(".project-name")).ToHaveTextAsync("Dissertação")
            do! Assertions.Expect(project.Locator(".project-metadata .project-count")).ToHaveTextAsync("0")
            do! Assertions.Expect(project.Locator("strong.active")).ToHaveCountAsync(0)
            do! Assertions.Expect(project).ToHaveAttributeAsync("aria-current", "true")
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T019"); Trait("Task", "T002"); Trait("Category", "Browser")>]
let ``restart over the same data directory restores the active project`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        use workspace = TemporaryWorkspace.Create()
        do!
            task {
                use harness = startHost workspace
                do! Ui.withPage browser harness (fun page -> task {
                    do! createProject page "Alpha"
                    do! createProject page "Beta"
                    do! select page "Beta"
                    do! expectActive page "Beta"
                })
            }
        // The first host is stopped and its data-directory lock released here.
        use restarted = startHost workspace
        do! Ui.withPage browser restarted (fun page -> task {
            do! Ui.openProjectMenu page
            do! Assertions.Expect(page.Locator("ul.projects li")).ToHaveCountAsync(2)
            do! expectSelectable page "Alpha"
            do! expectActive page "Beta"
        })
    })
