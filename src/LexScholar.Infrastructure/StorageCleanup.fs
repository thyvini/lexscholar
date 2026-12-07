/// Startup cleanup of import/export leftovers; the caller holds the data-directory lock
/// and runs it after migrations and before serving requests.
module LexScholar.Infrastructure.StorageCleanup

open System.IO
open System.Threading
open LexScholar.Application

/// What cleanup changed. Quarantined and Conflicting hold storage keys (file
/// names), never paths. Conflicting keys are unreferenced originals left in place
/// because quarantine already holds different bytes under the same key.
type CleanupReport =
    { DeletedStagingFiles: int
      Quarantined: string list
      Conflicting: string list
      ExportCleanupIncomplete: bool
      DeletionJournalReadFailed: bool
      LegacyCredentialCleanupIncomplete: bool }

let private sameContent (left: string) (right: string) =
    use leftStream = File.OpenRead(left)
    use rightStream = File.OpenRead(right)
    (ImportDocument.contentEquals leftStream rightStream CancellationToken.None).GetAwaiter().GetResult()

/// Export leftovers are disposable, not required workspace data. Leave an
/// inaccessible entry private and retry next startup; never change permissions
/// or prevent access to the library merely because temporary cleanup failed.
let private cleanupExports directory =
    let mutable incomplete = false
    let attempt action =
        try action () with
        | :? IOException
        | :? System.UnauthorizedAccessException -> incomplete <- true
    attempt (fun () ->
        if Directory.Exists(directory) then
            for entry in Directory.GetFileSystemEntries(directory) do
                attempt (fun () ->
                    if Directory.Exists(entry) then Directory.Delete(entry, true) else File.Delete(entry)))
    incomplete

/// Deletes all import/export staging contents (no operation is active at startup) and moves
/// stored originals that no document row references to quarantine/, without
/// overwriting: when quarantine already holds different bytes under the same
/// key, both files are left in place and the key is reported as Conflicting.
/// Referenced originals, unfinished deletion keys and rows are never touched.
let run (dataDirectory: string) : CleanupReport =
    DocumentStore.ensureDirectories dataDirectory
    let staging = DocumentStore.stagingDirectory dataDirectory
    let originals = DocumentStore.originalsDirectory dataDirectory
    let quarantine = DocumentStore.quarantineDirectory dataDirectory
    let leftovers = Directory.GetFileSystemEntries(staging)
    for entry in leftovers do
        if Directory.Exists(entry) then Directory.Delete(entry, true) else File.Delete(entry)
    // No transfer can be active while startup holds the workspace lock.
    let exportCleanupIncomplete = cleanupExports (DocumentStore.exportDirectory dataDirectory)
    let legacyCredentialCleanupIncomplete = not (SummaryProviderStore.cleanupLegacyChatGpt dataDirectory)
    let referenced = LibraryRepository.storageKeys dataDirectory
    // The retained journal is authority even after the library row is gone.
    // Query failure skips ALL orphan cleanup rather than guessing which files
    // are orphans. Preserve originals without blocking access to the workspace.
    // This protection applies even while production recovery is gated off.
    let deleting =
        try
            use db = WorkspaceDb.create dataDirectory
            db.Set<DeletionItemRow>()
            |> Seq.filter (fun item -> item.Status <> "deleted")
            |> Seq.map _.StorageKey
            |> Set.ofSeq
            |> Some
        with _ -> None
    let moves =
        match deleting with
        | None -> []
        | Some deleting ->
            [ for path in Directory.GetFiles(originals) |> Array.sort do
                let key = Path.GetFileName(path)
                if not (referenced.Contains key || deleting.Contains key) then
                    let destination = Path.Combine(quarantine, key)
                    if not (File.Exists(destination)) then
                        File.Move(path, destination, false)
                        yield Ok key
                    // A move interrupted after linking the quarantine name leaves the
                    // same bytes under both names; removing the original completes it.
                    elif sameContent path destination then
                        File.Delete(path)
                        yield Ok key
                    else
                        yield Error key ]
    { DeletedStagingFiles = leftovers.Length
      Quarantined = moves |> List.choose (function Ok key -> Some key | Error _ -> None)
      Conflicting = moves |> List.choose (function Error key -> Some key | Ok _ -> None)
      ExportCleanupIncomplete = exportCleanupIncomplete
      DeletionJournalReadFailed = deleting.IsNone
      LegacyCredentialCleanupIncomplete = legacyCredentialCleanupIncomplete }
