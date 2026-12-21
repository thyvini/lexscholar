namespace LexScholar.Server

open System
open Microsoft.AspNetCore.Builder
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure

module Endpoints =
    let map (app: WebApplication) (configuration: WorkspaceConfiguration) =
        ProjectEndpoints.map app configuration.DataDirectory
        let directory = configuration.DataDirectory
        let coordination = app.Services.GetRequiredService<LibraryCoordination>()
        let retrievalLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LexScholar.RetrievalIndexer")
        let injectedIndexExtraction = app.Services.GetService<RetrievalEndpoints.IndexExtraction>()
        let extractAllPages =
            if isNull (box injectedIndexExtraction) then
                PdfText.extractAllPages directory
            else
                fun docId ct -> injectedIndexExtraction.Invoke(directory, docId, ct)
        let indexer =
            RetrievalIndexer(
                { ExtractAllPages = extractAllPages
                  SaveIndexedPages = RetrievalRepository.saveIndexedPages coordination directory
                  MarkFailed = RetrievalRepository.markFailed coordination directory
                  ListPendingOrMissing = fun () -> RetrievalRepository.listPendingOrMissing directory
                  IsPendingDeletion = LibraryDeletionRepository.isPending directory },
                onFailure = (fun docId code ->
                    retrievalLogger.LogWarning("Local retrieval indexing failed for document {DocumentId} ({ErrorCode}).", docId, code)))
        (app :> IApplicationBuilder).Properties["LexScholar.RetrievalIndexer"] <- indexer
        app.Lifetime.ApplicationStarted.Register(fun () -> indexer.Start(app.Lifetime.ApplicationStopping)) |> ignore
        app.Lifetime.ApplicationStopping.Register(fun () -> indexer.StopAsync().GetAwaiter().GetResult()) |> ignore
        LibraryControlEndpoints.map app directory coordination
        // One registry for the process, over the stored summaries.
        let jobs =
            SummaryJobs(
                { Find = SummaryRepository.find directory
                  Save = fun key summary ->
                      LibraryDeletionRepository.unlessPending directory key.Document (fun () -> SummaryRepository.save directory key summary)
                  Delete = fun key ->
                      LibraryDeletionRepository.unlessPending directory key.Document (fun () -> SummaryRepository.delete directory key)
                  AssociationExists =
                    fun key ->
                        not (LibraryDeletionRepository.isPending directory key.Document)
                        && (match LibraryRepository.listForProject directory key.Project with
                            | Ok associations -> associations |> List.exists (fun (item, _) -> item.DocumentId = key.Document)
                            | Error _ -> false) }, coordination = coordination,
                isPending = LibraryDeletionRepository.isPending directory)
        LibraryEndpoints.map app configuration jobs coordination indexer
        DocumentEndpoints.map app configuration coordination
        RetrievalEndpoints.map app directory coordination indexer
        let vault = SummaryProviderEndpoints.map app configuration
        SummaryEndpoints.map app configuration vault jobs
        let injectedEmailClock = app.Services.GetService<EmailReadingScheduler.EmailClock>()
        let emailClock =
            if isNull (box injectedEmailClock) then
                EmailReadingScheduler.EmailClock(DateTimeOffset.UtcNow)
            else
                injectedEmailClock
        let emailClockFn () = emailClock.Now()
        let emailVault = EmailReadingEndpoints.vaultFor directory emailClockFn
        let googleVault = GoogleDocsEndpoints.mapWithEmailVault app configuration (Some emailVault)
        NotebookEndpoints.map app directory coordination
        QuestionsEndpoints.map app directory coordination vault
        // F009 email readings (T009): one vault/store/clock shared verbatim by
        // the HTTP endpoints and the hosted daily scheduler, so disconnect
        // cancellation reaches scheduled runs. The scheduler starts here —
        // after WorkspaceDb.initialize/cleanup in Program.create — and drains
        // on ApplicationStopping. Tests may inject an EmailClock (and options)
        // via DI; production ticks every 30 seconds on the real clock.
        let emailStore = EmailReadingEndpoints.storeFor directory coordination
        EmailReadingEndpoints.mapWithServices app vault emailVault emailStore emailClockFn (Some directory) (Some googleVault)
        let emailSchedulerLogger =
            app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LexScholar.EmailReadingScheduler")
        let injectedEmailOptions = app.Services.GetService<EmailReadingScheduler.EmailReadingSchedulerOptions>()

        let emailInterval =
            if not (isNull (box injectedEmailOptions)) then
                injectedEmailOptions.Interval
            elif not (isNull (box injectedEmailClock)) then
                TimeSpan.FromDays(365.0)
            else
                TimeSpan.FromSeconds(30.0)

        let emailScheduler =
            new EmailReadingScheduler.EmailReadingScheduler(
                tick = (fun now ct ->
                    task {
                        let ctx = EmailReadingEndpoints.sendContextFor app.Services emailVault vault emailClockFn (Some directory) (Some googleVault)
                        let! outcomes = EmailReadings.evaluateDueSchedules emailStore ctx now ct

                        for outcome in outcomes do
                            match outcome.Result with
                            | EmailReadings.TickResult.Skipped reason ->
                                emailSchedulerLogger.LogWarning(
                                    "Scheduled email reading skipped for project {ProjectId} ({SkipReason}).",
                                    outcome.ProjectId,
                                    ScheduleSkipReason.toWire reason)
                            | EmailReadings.TickResult.FailedBeforeSend err ->
                                let errorKind =
                                    match err with
                                    | EmailReadings.EmailReadingError.ProjectNotFound -> "project_not_found"
                                    | EmailReadings.EmailReadingError.NoSources -> "no_sources"
                                    | EmailReadings.EmailReadingError.EmailNotConnected -> "email_not_connected"
                                    | EmailReadings.EmailReadingError.EmailDisconnected -> "email_disconnected"
                                    | EmailReadings.EmailReadingError.EmailAuthExpired -> "email_auth_expired"
                                    | EmailReadings.EmailReadingError.EmailServiceUnavailable -> "gmail_unavailable"
                                    | EmailReadings.EmailReadingError.AiNotConfigured -> "summary_not_configured"
                                    | EmailReadings.EmailReadingError.ConfirmationRequired _ -> "confirmation_required"
                                    | EmailReadings.EmailReadingError.ProviderChanged -> "provider_changed"
                                    | EmailReadings.EmailReadingError.AiServiceFailure (Summarize.ServiceError.RateLimited _) -> "rate_limited"
                                    | EmailReadings.EmailReadingError.AiServiceFailure _ -> "ai_service_failed"
                                    | EmailReadings.EmailReadingError.AiUnusableResponse -> "ai_unusable_response"
                                    | EmailReadings.EmailReadingError.Cancelled -> "cancelled"
                                    | EmailReadings.EmailReadingError.InvalidSchedule -> "invalid_schedule"
                                emailSchedulerLogger.LogWarning(
                                    "Scheduled email reading did not send for project {ProjectId} ({ErrorCode}).",
                                    outcome.ProjectId,
                                    errorKind)
                            | EmailReadings.TickResult.Delivered sendResult ->
                                let deliveryStatus, deliveryId =
                                    match sendResult with
                                    | EmailReadings.SendNowResult.Accepted d -> "accepted", d.Id
                                    | EmailReadings.SendNowResult.Uncertain d -> "uncertain", d.Id
                                    | EmailReadings.SendNowResult.Failed d -> "failed", d.Id
                                emailSchedulerLogger.LogInformation(
                                    "Scheduled email reading delivered for project {ProjectId}: {Status} (delivery={DeliveryId}).",
                                    outcome.ProjectId,
                                    deliveryStatus,
                                    deliveryId)
                            | EmailReadings.TickResult.AlreadyClaimed ->
                                emailSchedulerLogger.LogInformation(
                                    "Scheduled email reading already claimed today for project {ProjectId}.",
                                    outcome.ProjectId)
                    }),
                clock = emailClockFn,
                options = EmailReadingScheduler.EmailReadingSchedulerOptions(emailInterval),
                onFailure = (fun () ->
                    emailSchedulerLogger.LogWarning("Scheduled email reading tick failed; it will run again on a later tick.")))
        (app :> IApplicationBuilder).Properties["LexScholar.EmailReadingScheduler"] <- emailScheduler
        emailScheduler.Start(app.Lifetime.ApplicationStopping)
        emailSchedulerLogger.LogInformation("EmailReadingScheduler started (interval={Interval}).", emailInterval)
        app.Lifetime.ApplicationStopping.Register(fun () -> emailScheduler.StopAsync(System.Threading.CancellationToken.None).GetAwaiter().GetResult()) |> ignore
        LibraryDeletionEndpoints.mapProduction app directory
