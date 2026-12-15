namespace LexScholar.Server

open Microsoft.AspNetCore.Builder
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open LexScholar.Application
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
        GoogleDocsEndpoints.map app configuration
        NotebookEndpoints.map app directory coordination
        QuestionsEndpoints.map app directory coordination vault
        EmailReadingEndpoints.map app directory coordination vault
        LibraryDeletionEndpoints.mapProduction app directory
