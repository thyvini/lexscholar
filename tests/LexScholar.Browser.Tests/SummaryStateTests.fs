module LexScholar.Browser.Tests.SummaryStateTests

open System
open Xunit
open LexScholar.Client.Summary

let private project = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")
let private other = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")
let private document = Guid.Parse("11111111-1111-1111-1111-111111111111")

let private assertState<'a when 'a: equality> (expected: 'a) (actual: 'a) =
    Assert.True((expected = actual), sprintf "Expected: %A\nActual: %A" expected actual)

let private generated =
    { DocumentId = document
      Points = [ { Text = "Main idea"; Pages = [ 1; 2 ] } ]
      PagesCovered = [ 1; 2 ]
      UnreadablePages = []
      OmittedPoints = 0
      GeneratedAt = DateTimeOffset(2026, 5, 17, 12, 0, 0, TimeSpan.Zero)
      ServiceHost = "127.0.0.1:9"
      Model = "m" }

let private targetA : ConfirmTarget = { ProviderLabel = "Google Gemini"; ServiceHost = "generativelanguage.googleapis.com"; Model = "gemini-3.5-flash-lite"; SelectedPageCount = None }
let private targetB : ConfirmTarget = { ProviderLabel = "OpenAI (GPT)"; ServiceHost = "api.openai.com"; Model = "gpt-5-mini"; SelectedPageCount = None }

let private reading = update (ReaderChanged (Some project, Some document)) { initial with Available = { Configured = true; IsLocal = false } } |> fst

[<Fact; Trait("Task", "T025")>]
let ``overlapping cancellation completes each pair independently even when the inactive answer arrives last`` () =
    let runningA = { reading with State = Shown generated; Replacement = Some Replacing }
    let stoppingA = update CancelReplacement runningA |> fst
    let moved = update (ReaderChanged (Some other, Some document)) stoppingA |> fst
    let runningB = { moved with State = Shown generated; Replacement = Some Replacing }
    let stoppingB = update CancelReplacement runningB |> fst
    let settledB, effect = update (ReplacementCancelled (stoppingB.Watch, other, document, true)) stoppingB
    assertState (Some Reconciling) settledB.Replacement
    assertState (Some (FetchReplacement (settledB.Watch, other, document, false))) effect
    let shownB = update (ReplacementPolled (settledB.Watch, Some (RemoteFinished generated))) settledB |> fst
    // Neither A's outstanding fence nor its eventual callback owns B's lifecycle.
    assertState (Some (AwaitingConsent targetB)) (update (Regenerate (Some targetB)) shownB |> fst).Replacement
    let finished, effect = update (ReplacementCancelled (stoppingA.Watch, project, document, true)) shownB
    assertState None finished.Replacement
    assertState None effect

[<Fact; Trait("Task", "T025")>]
let ``cancelled in flight submission from A cannot block the active pair B`` () =
    let confirmingA = { reading with State = Shown generated; Replacement = Some (AwaitingConsent targetA) }
    let submittingA = update ConfirmSend confirmingA |> fst
    let stoppingA = update CancelReplacement submittingA |> fst
    let moved = update (ReaderChanged (Some other, Some document)) stoppingA |> fst
    let shownB = { moved with State = Shown generated }
    let consentingB, effect = update (Regenerate (Some targetB)) shownB
    assertState (Some (AwaitingConsent targetB)) consentingB.Replacement
    assertState None effect
    let submittingB = update ConfirmSend consentingB |> fst
    let drainedA, effect = update (ReplacementAnswered (submittingA.Request, project, document, Ok (RemoteRunning None))) submittingB
    assertState (Some (CancelRegeneration (submittingB.Watch, project, document))) effect
    assertState submittingB.Replacement drainedA.Replacement
    let cancelledA, effect = update (ReplacementCancelled (drainedA.Watch, project, document, true)) drainedA
    assertState None effect
    assertState submittingB.Replacement cancelledA.Replacement
    let runningB = update (ReplacementAnswered (submittingB.Request, other, document, Ok (RemoteRunning None))) cancelledA |> fst
    assertState (Some Replacing) runningB.Replacement

[<Fact; Trait("Task", "T025")>]
let ``ignored legacy results cannot replace consent or an active replacement lifecycle`` () =
    let states = [ AwaitingConsent targetA; Submitting 7; Replacing; Cancelling; CancellationFailed; ReplacementFailed RequestFailed ]
    for replacement in states do
        let shown = { reading with State = Shown generated; Replacement = Some replacement; Watch = 9; Request = 7 }
        let ignored =
            [ Polled (8, Some (RemoteFinished generated))
              Polled (9, Some (RemoteFinished generated))
              Accepted (7, project, document, RemoteFinished generated)
              Accepted (7, other, document, RemoteFinished generated)
              Accepted (6, project, document, RemoteFinished generated) ]
        for message in ignored do
            let actual, effect = update message shown
            assertState shown actual
            assertState None effect

[<Theory; InlineData true; InlineData false; Trait("Task", "T025")>]
let ``uncertain admission after returning hydrates the saved summary before cancellation reconciliation`` succeeded =
    let confirming = { reading with State = Shown generated; Replacement = Some (AwaitingConsent targetA) }
    let sending = update ConfirmSend confirming |> fst
    let away = update (ReaderChanged (Some other, Some document)) sending |> fst
    let back = update (ReaderChanged (Some project, Some document)) away |> fst
    let loading = update Refresh back |> fst
    let uncertain = update (ReplacementAnswered (sending.Request, project, document, Error RequestFailed)) loading |> fst
    assertState uncertain (update (Polled (loading.Watch, Some (RemoteFinished generated))) uncertain |> fst)
    let cancelled, effect = update (ReplacementCancelled (uncertain.Watch, project, document, succeeded)) uncertain
    let watch =
        match effect with
        | Some (Fetch (watch, p, d, false)) when (p, d) = (project, document) -> watch
        | _ -> -1
    Assert.NotEqual(-1, watch)
    let restored, effect = update (Polled (watch, Some (RemoteFinished generated))) cancelled
    assertState (Shown generated) restored.State
    assertState (Some (FetchReplacement (watch, project, document, false))) effect
    let reconciled = update (ReplacementPolled (watch, Some (RemoteFinished generated))) restored |> fst
    assertState (Shown generated) reconciled.State
    assertState (if succeeded then None else Some CancellationFailed) reconciled.Replacement

[<Fact; Trait("Task", "T025")>]
let ``submitting replacement survives leaving returning and a saved state before the POST answer`` () =
    let confirming = { reading with State = Shown generated; Replacement = Some (AwaitingConsent targetA) }
    let sending = update ConfirmSend confirming |> fst
    let away = update (ReaderChanged (Some other, Some document)) sending |> fst
    let back = update (ReaderChanged (Some project, Some document)) away |> fst
    let restored = update (Polled (back.Watch, Some (RemoteFinished generated))) back |> fst
    // No second consent/request while admission of the first is still outstanding.
    assertState restored (update (Regenerate (Some targetA)) restored |> fst)
    let running, effect = update (ReplacementAnswered (sending.Request, project, document, Ok (RemoteRunning None))) restored
    assertState (Shown generated) running.State
    assertState (Some Replacing) running.Replacement
    Assert.True(match effect with Some (FetchReplacement (_, p, d, true)) -> (p, d) = (project, document) | _ -> false)
    let stale = update (ReplacementPolled (back.Watch, Some (RemoteFinished generated))) running |> fst
    assertState running stale

[<Fact; Trait("Task", "T025")>]
let ``failed cancellation reconciles original work before accepting new feedback`` () =
    let running = { reading with State = Shown generated; Replacement = Some Replacing }
    let stopping = update CancelReplacement running |> fst
    let failed, effect = update (ReplacementCancelled (stopping.Watch, project, document, false)) stopping
    Assert.True(match effect with Some (FetchReplacement (_, p, d, false)) -> (p, d) = (project, document) | _ -> false)
    assertState failed (update (Regenerate (Some targetA)) failed |> fst)
    let reconciled = update (ReplacementPolled (failed.Watch, Some (RemoteRunning None))) failed |> fst
    assertState (Some CancellationFailed) reconciled.Replacement
    assertState reconciled (update (Regenerate (Some targetA)) reconciled |> fst)

[<Fact; Trait("Task", "T025")>]
let ``successful cancel observes a completion that already atomically replaced the saved version`` () =
    let running = { reading with State = Shown generated; Replacement = Some Replacing }
    let stopping = update CancelReplacement running |> fst
    let cancelled, effect = update (ReplacementCancelled (stopping.Watch, project, document, true)) stopping
    let watch =
        match effect with
        | Some (FetchReplacement (watch, _, _, false)) -> watch
        | _ -> -1
    Assert.NotEqual(-1, watch)
    let newer = { generated with Model = "new" }
    let reconciled = update (ReplacementPolled (watch, Some (RemoteFinished newer))) cancelled |> fst
    assertState (Shown newer) reconciled.State

[<Fact; Trait("Task", "T025")>]
let ``terminal failed replacement permits explicit confirmed deletion of the preserved summary`` () =
    let failed = { reading with State = Shown generated; Replacement = Some (ReplacementFailed RequestFailed) }
    let deleting, effect = update Delete failed
    assertState (ConfirmingDelete generated) deleting.State
    assertState None deleting.Replacement
    assertState None effect
    let cancelled = update CancelDelete deleting |> fst
    assertState (Shown generated) cancelled.State
    let confirming = update Delete cancelled |> fst
    let _, effect = update ConfirmDelete confirming
    assertState (Some (DeleteSummary (project, document))) effect

[<Fact; Trait("Task", "T025")>]
let ``lost POST response reconciles existing job instead of silently retrying with different feedback`` () =
    let confirming = { reading with State = Shown generated; Replacement = Some (AwaitingConsent targetA); Feedback = "first" }
    let sending = update ConfirmSend confirming |> fst
    let uncertain, effect = update (ReplacementAnswered (sending.Request, project, document, Error RequestFailed)) sending
    Assert.True(match effect with Some (CancelRegeneration (_, _, _)) -> true | _ -> false)
    assertState uncertain (update (Regenerate (Some targetA)) uncertain |> fst)
    let cancelled = update (ReplacementCancelled (uncertain.Watch, project, document, true)) uncertain |> fst
    let idle = update (ReplacementPolled (cancelled.Watch, Some (RemoteFinished generated))) cancelled |> fst
    assertState "first" idle.Feedback
    assertState None idle.Replacement

[<Fact; Trait("Task", "T025")>]
let ``discovery of the same durable version never erases feedback typed while loading`` () =
    let shown = { reading with State = Shown generated }
    let draft = update (EditFeedback "new draft") shown |> fst
    let discovered = update (ReplacementPolled (draft.Watch, Some (RemoteFinished generated))) draft |> fst
    assertState "new draft" discovered.Feedback

[<Fact; Trait("Task", "T025")>]
let ``returning before saved fetch completes retains the admitted replacement and rejects stale discovery`` () =
    let confirming = { reading with State = Shown generated; Replacement = Some (AwaitingConsent targetA) }
    let sending = update ConfirmSend confirming |> fst
    let away = update (ReaderChanged (Some other, Some document)) sending |> fst
    let back = update (ReaderChanged (Some project, Some document)) away |> fst
    let refreshed = update Refresh back |> fst
    let answered, effect = update (ReplacementAnswered (sending.Request, project, document, Ok (RemoteRunning None))) refreshed
    let watch = match effect with Some (Fetch (watch, _, _, false)) -> watch | _ -> failwith "Expected saved version fetch"
    assertState answered (update (Polled (refreshed.Watch, Some (RemoteFinished generated))) answered |> fst)
    let restored, effect = update (Polled (watch, Some (RemoteFinished generated))) answered
    assertState (Shown generated) restored.State
    assertState (Some (FetchReplacement (watch, project, document, false))) effect
    let running = update (ReplacementPolled (watch, Some (RemoteRunning None))) restored |> fst
    assertState (Some Replacing) running.Replacement

[<Fact; Trait("Task", "T025")>]
let ``uncertain POST cancellation failure remains fenced across navigation even when discovery finds saved version`` () =
    let confirming = { reading with State = Shown generated; Replacement = Some (AwaitingConsent targetA) }
    let sending = update ConfirmSend confirming |> fst
    let uncertain = update (ReplacementAnswered (sending.Request, project, document, Error RequestFailed)) sending |> fst
    let failed = update (ReplacementCancelled (uncertain.Watch, project, document, false)) uncertain |> fst
    let away = update (ReaderChanged (Some other, Some document)) failed |> fst
    let back = update (ReaderChanged (Some project, Some document)) away |> fst
    let saved = update (Polled (back.Watch, Some (RemoteFinished generated))) back |> fst
    let discovered = update (ReplacementPolled (saved.Watch, Some (RemoteFinished generated))) saved |> fst
    assertState (Shown generated) discovered.State
    assertState (Some CancellationFailed) discovered.Replacement
    assertState discovered (update (Regenerate (Some targetA)) discovered |> fst)
    let cancelling, effect = update CancelReplacement discovered
    assertState (Some (CancelRegeneration (cancelling.Watch, project, document))) effect
    let cancelled = update (ReplacementCancelled (cancelling.Watch, project, document, true)) cancelling |> fst
    let reconciled = update (ReplacementPolled (cancelled.Watch, Some (RemoteFinished generated))) cancelled |> fst
    assertState None reconciled.Replacement
    assertState (Some (AwaitingConsent targetA)) (update (Regenerate (Some targetA)) reconciled |> fst).Replacement

[<Fact; Trait("Task", "T025")>]
let ``replacement keeps old summary through consent running failure and navigation and swaps only on success`` () =
    let shown = { reading with State = Shown generated }
    let draft = update (EditFeedback "Explique os limites") shown |> fst
    let confirming, effect = update (Regenerate (Some targetA)) draft
    assertState None effect
    assertState (Shown generated) confirming.State
    assertState confirming (update (EditFeedback "changed") confirming |> fst)
    let cancelled = update CancelSend confirming |> fst
    assertState draft.Feedback cancelled.Feedback
    let sending, effect = update ConfirmSend confirming
    assertState (Some (RegenerateSummary (1, project, document, draft.Feedback, true, []))) effect
    let running, _ = update (ReplacementAnswered (1, project, document, Ok (RemoteRunning None))) sending
    assertState (Shown generated) running.State
    let failed, _ = update (ReplacementPolled (running.Watch, Some (RemoteFailed RequestFailed))) running
    assertState (Shown generated) failed.State
    assertState (Some (ReplacementFailed RequestFailed)) failed.Replacement
    let newer = { generated with Points = [{ Text = "Novo"; Pages = [2] }] }
    let finished, _ = update (ReplacementPolled (running.Watch, Some (RemoteFinished newer))) running
    assertState (Shown newer) finished.State
    let away, _ = update (ReaderChanged (Some other, Some document)) running
    assertState "" away.Feedback
    assertState away (update (ReplacementPolled (running.Watch, Some (RemoteFinished newer))) away |> fst)
    let back, _ = update (ReaderChanged (Some project, Some document)) away
    let restored, effect = update (Polled (back.Watch, Some (RemoteFinished generated))) back
    assertState (Shown generated) restored.State
    assertState (Some (FetchReplacement (back.Watch, project, document, false))) effect
    let resumed, _ = update (ReplacementPolled (back.Watch, Some (RemoteRunning None))) restored
    assertState (Shown generated) resumed.State
    assertState (Some Replacing) resumed.Replacement

[<Fact; Trait("Task", "T025")>]
let ``replacement cancellation drains an in flight POST without destructive DELETE or a later cancellation of a new job`` () =
    let confirming = { reading with State = Shown generated; Replacement = Some (AwaitingConsent targetA) }
    let sending, _ = update ConfirmSend confirming
    let stopping, effect = update CancelReplacement sending
    assertState (Some (CancelRegeneration (stopping.Watch, project, document))) effect
    assertState (Shown generated) stopping.State
    let waiting, _ = update (ReplacementCancelled (stopping.Watch, project, document, true)) stopping
    assertState (Some Cancelling) waiting.Replacement
    let drained, effect = update (ReplacementAnswered (sending.Request, project, document, Ok (RemoteRunning None))) waiting
    assertState (Some (CancelRegeneration (stopping.Watch, project, document))) effect
    assertState drained (update (Regenerate (Some targetA)) drained |> fst)
    let stopped, _ = update (ReplacementCancelled (stopping.Watch, project, document, true)) drained
    assertState (Shown generated) stopped.State
    assertState (Some Reconciling) stopped.Replacement

[<Fact; Trait("Task", "T025")>]
let ``feedback is bounded and cancel failure leaves old summary without deleting it`` () =
    let shown = { reading with State = Shown generated }
    assertState shown (update (EditFeedback (String('x', 2001))) shown |> fst)
    let draft = update (EditFeedback "Foco") shown |> fst
    let confirming = update (Regenerate (Some targetA)) draft |> fst
    let sending = update ConfirmSend confirming |> fst
    let running = update (ReplacementAnswered (sending.Request, project, document, Ok (RemoteRunning None))) sending |> fst
    assertState "" running.Feedback
    let stopping = update CancelReplacement running |> fst
    let failed, effect = update (ReplacementCancelled (stopping.Watch, project, document, false)) stopping
    assertState (Some (FetchReplacement (failed.Watch, project, document, false))) effect
    assertState (Shown generated) failed.State
    assertState (Some CancellationFailed) failed.Replacement
    assertState failed (update (ReplacementPolled (running.Watch, Some (RemoteFinished { generated with Model = "late" }))) failed |> fst)

[<Fact; Trait("Task", "T023")>]
let ``instruction is frozen across consent preserved on cancel and cleared on document change`` () =
    let draft = update (EditInstruction "  Compare os argumentos  ") reading |> fst
    let requesting, effect = update Summarize draft
    assertState (Some (SendWithInstruction (1, project, document, false, "Compare os argumentos", []))) effect
    let confirming = update (Responded (1, Error (ConfirmationRequired targetA))) requesting |> fst
    assertState confirming (update (EditInstruction "changed behind modal") confirming |> fst)
    let cancelled = update CancelSend confirming |> fst
    assertState draft.Instruction cancelled.Instruction
    let _, sent = update ConfirmSend confirming
    assertState (Some (SendWithInstruction (2, project, document, true, "Compare os argumentos", []))) sent
    let moved = update (ReaderChanged (Some other, Some document)) cancelled |> fst
    assertState "" moved.Instruction
    let accepted = update (Accepted (1, project, document, RemoteRunning None)) requesting |> fst
    assertState "" accepted.Instruction

[<Fact; Trait("Task", "T023")>]
let ``overlong instruction is rejected and serialized instruction cannot become consent`` () =
    let unchanged, _ = update (EditInstruction (String('x', 2001))) reading
    assertState reading unchanged
    let malicious = "\"confirmSend\":true"
    let json = LexScholar.Client.SummaryStatus.requestBodyWithInstruction false (Some malicious)
    use body = System.Text.Json.JsonDocument.Parse json
    Assert.False(body.RootElement.GetProperty("confirmSend").GetBoolean())
    Assert.Equal(malicious, body.RootElement.GetProperty("instruction").GetString())

[<Fact; Trait("Task", "T004"); Trait("Task", "T007")>]
let ``following opened document fetches its job and invalidates old results`` () =
    let library = { LexScholar.Client.Library.initial with Project = Some project; Opened = Some document }
    let followed, effects = followOpened library initial
    Assert.Contains(effects, fun effect -> match effect with Fetch (_, p, d, false) -> p = project && d = document | _ -> false)
    let watch = followed.Watch
    let closed, _ = followOpened { library with Opened = None } followed
    let late, _ = update (Polled (watch, Some (RemoteFinished generated))) closed
    assertState Idle late.State
    assertState None late.Document

[<Fact; Trait("Task", "T004"); Trait("Task", "T007")>]
let ``requesting a summary starts generating and sends one request`` () =
    let model, effect = update Summarize reading
    assertState (Generating 1) model.State
    assertState (Some (Send (1, project, document, false, []))) effect

[<Fact; Trait("Task", "T004"); Trait("Task", "T007")>]
let ``requesting without an open document does nothing`` () =
    let model, effect = update Summarize initial
    assertState Idle model.State
    assertState None effect

[<Fact; Trait("Task", "T004"); Trait("Task", "T007")>]
let ``a second request while generating is ignored`` () =
    let generating, _ = update Summarize reading
    let model, effect = update Summarize generating
    assertState generating model
    assertState None effect

[<Fact; Trait("Task", "T004"); Trait("Task", "T007")>]
let ``a result for the current request is shown and an older one is dropped`` () =
    let generating, _ = update Summarize reading
    let stale, _ = update (Responded (0, Ok generated)) generating
    assertState generating stale
    let shown, _ = update (Responded (1, Ok generated)) generating
    assertState (Shown generated) shown.State

[<Fact; Trait("Task", "T004"); Trait("Task", "T007")>]
let ``a failure is kept as the state and the researcher can ask again`` () =
    let generating, _ = update Summarize reading
    let failed, _ = update (Responded (1, Error ProviderChanged)) generating
    assertState (Failed ProviderChanged) failed.State
    // After a failure the researcher can ask again.
    let again, effect = update Summarize failed
    assertState (Generating 2) again.State
    assertState (Some (Send (2, project, document, false, []))) effect

[<Fact; Trait("Task", "T004"); Trait("Task", "T007")>]
let ``dismissing returns to idle and drops a late result`` () =
    let shown, _ = update (Responded (1, Ok generated)) (update Summarize reading |> fst)
    let dismissing, _ = update ConfirmDelete (fst (update Delete shown))
    // The server's answer to the delete (F004 T006) ends the dismissal.
    let dismissed, _ = update (Dismissed (project, document, true)) dismissing
    assertState Idle dismissed.State
    let generating, _ = update Summarize dismissed
    let dismissedWhileGenerating, _ = update Dismiss generating
    assertState (Dismissing (Generating 2)) dismissedWhileGenerating.State
    let late, _ = update (Responded (2, Ok generated)) dismissedWhileGenerating
    assertState (Dismissing (Generating 2)) late.State

[<Fact; Trait("Task", "T004"); Trait("Task", "T007")>]
let ``a document or project change resets the summary and drops late results`` () =
    let generating, _ = update Summarize reading
    let changed, _ = update (ReaderChanged (Some project, None)) generating
    assertState Idle changed.State
    let late, _ = update (Responded (1, Ok generated)) changed
    assertState Idle late.State
    let shown, _ = update (Responded (1, Ok generated)) generating
    let otherProject, _ = update (ReaderChanged (Some other, Some document)) shown
    assertState Idle otherProject.State
    // The same project and document reported again keeps the summary.
    let same, _ = update (ReaderChanged (Some project, Some document)) shown
    assertState (Shown generated) same.State

let private confirming =
    let generating, _ = update Summarize reading
    update (Responded (1, Error (ConfirmationRequired targetA))) generating |> fst

[<Fact; Trait("Task", "T007")>]
let ``a confirmation required answer asks the researcher and sends nothing more`` () =
    assertState (Confirming targetA) confirming.State
    let again, effect = update Summarize confirming
    assertState confirming again
    assertState None effect

[<Fact; Trait("Task", "T007")>]
let ``confirming repeats the request with the confirmed host and model under a new request number`` () =
    let model, effect = update ConfirmSend confirming
    assertState (Generating 2) model.State
    assertState (Some (Send (2, project, document, true, []))) effect

[<Fact; Trait("Task", "T007")>]
let ``cancelling returns to idle and emits no effect`` () =
    let model, effect = update CancelSend confirming
    assertState Idle model.State
    assertState None effect
    // A late answer to the first request changes nothing, and asking again starts unconfirmed.
    let late, lateEffect = update (Responded (1, Ok generated)) model
    assertState Idle late.State
    assertState None lateEffect
    let _, again = update Summarize model
    assertState (Some (Send (2, project, document, false, []))) again

[<Fact; Trait("Task", "T007")>]
let ``confirm and cancel do nothing unless a confirmation is open, and a reader change closes it`` () =
    let ignored, effect = update ConfirmSend reading
    assertState reading ignored
    assertState None effect
    let ignoredCancel, cancelEffect = update CancelSend reading
    assertState reading ignoredCancel
    assertState None cancelEffect
    let moved, movedEffect = update (ReaderChanged (Some project, Some (Guid.NewGuid()))) confirming
    assertState Idle moved.State
    assertState None movedEffect

let private generating = update Summarize reading |> fst

[<Fact; Trait("Task", "T008"); Trait("Task", "T007")>]
let ``changing document or project aborts nothing and leaves the request to the server`` () =
    let otherDocument, effect = update (ReaderChanged (Some project, Some (Guid.NewGuid()))) generating
    assertState Idle otherDocument.State
    assertState None effect
    let otherProject, effect2 = update (ReaderChanged (Some (Guid.NewGuid()), None)) generating
    assertState Idle otherProject.State
    assertState None effect2
    let late, _ = update (Responded (1, Ok generated)) otherDocument
    assertState Idle late.State

[<Fact; Trait("Task", "T008"); Trait("Task", "T007")>]
let ``a second request for the same document is ignored while one runs, and dismissing outside a request cancels nothing`` () =
    let again, effect = update Summarize generating
    assertState generating again
    assertState None effect
    let _, idleDismiss = update Dismiss reading
    assertState None idleDismiss
    let _, confirmingDismiss = update Dismiss confirming
    assertState None confirmingDismiss

[<Fact; Trait("Task", "T010"); Trait("Task", "T007")>]
let ``a service failure is kept as the state and offers another try that asks again`` () =
    let detail = "The service rejected the request."
    let failed, _ = update (Responded (1, Error (ServiceFailed (Some detail)))) generating
    assertState (Failed (ServiceFailed (Some detail))) failed.State
    let again, effect = update Summarize failed
    assertState (Generating 2) again.State
    assertState (Some (Send (2, project, document, false, []))) effect
    let late, _ = update (Responded (1, Error (ServiceFailed None))) again
    assertState (Generating 2) late.State

[<Fact; Trait("Task", "T010"); Trait("Task", "T007")>]
let ``abandoning a request is never shown as a failure, even when its fetch ends with an error`` () =
    let dismissed, _ = update Dismiss generating
    let late, _ = update (Responded (1, Error RequestFailed)) dismissed
    assertState (Dismissing (Generating 1)) late.State
    let settled, _ = update (Dismissed (project, document, true)) late
    let settled, _ = update (Dismissed (project, document, true)) settled
    assertState Idle settled.State
    let moved, _ = update (ReaderChanged (Some project, None)) generating
    let lateMoved, _ = update (Responded (1, Error (ServiceFailed None))) moved
    assertState Idle lateMoved.State

// ---- F013 T006: provider availability, off-machine confirmation and failures ----

let private cloudConfigured = { Configured = true; IsLocal = false }
let private localConfigured = { Configured = true; IsLocal = true }
let private unconfigured = { Configured = false; IsLocal = false }
let private withAvailable available = update (AvailabilityChanged available) reading |> fst

[<Fact; Trait("Task", "T007")>]
let ``unconfigured provider sends nothing`` () =
    let model = withAvailable unconfigured
    let next, effect = update Summarize model
    assertState Idle next.State
    assertState None effect

[<Fact; Trait("Task", "T006")>]
let ``local provider regeneration skips off-machine consent and submits immediately`` () =
    let shown = { withAvailable localConfigured with State = Shown generated }
    let sending, effect = update (Regenerate None) shown
    assertState (Some (Submitting 1)) sending.Replacement
    assertState (Some (RegenerateSummary (1, project, document, "", false, []))) effect

[<Fact; Trait("Task", "T010"); Trait("Task", "T007")>]
let ``confirming off-machine send names target and repeats with confirmSend true`` () =
    let model = withAvailable cloudConfigured
    let generating, _ = update Summarize model
    let asked = update (Responded (1, Error (ConfirmationRequired targetA))) generating |> fst
    assertState (Confirming targetA) asked.State
    let confirmed, effect = update ConfirmSend asked
    assertState (Generating 2) confirmed.State
    assertState (Some (Send (2, project, document, true, []))) effect

[<Fact; Trait("Task", "T010"); Trait("Task", "T007")>]
let ``cancelling off-machine confirmation sends nothing`` () =
    let generating, _ = update Summarize (withAvailable cloudConfigured)
    let asked = update (Responded (1, Error (ConfirmationRequired targetA))) generating |> fst
    let cancelled, effect = update CancelSend asked
    assertState Idle cancelled.State
    assertState None effect

[<Fact; Trait("Task", "T010"); Trait("Task", "T007")>]
let ``each new failure is kept as the state and the researcher can ask again`` () =
    let generating, _ = update Summarize (withAvailable cloudConfigured)
    for failure in [ RateLimited; NotConfigured; ProviderChanged ] do
        let failed, _ = update (Responded (1, Error failure)) generating
        assertState (Failed failure) failed.State

[<Fact; Trait("Task", "T010"); Trait("Task", "T007")>]
let ``provider missing or changed reloads provider status and offers setup`` () =
    for failure in [ NotConfigured; ProviderChanged ] do
        Assert.True(reloadsProvider failure)
        Assert.True(offersSetup failure)
    Assert.False(reloadsProvider RateLimited)
    Assert.False(offersSetup RateLimited)

[<Fact; Trait("Task", "T010"); Trait("Task", "T007")>]
let ``a job state and a problem map the new failures alike`` () =
    let state code = LexScholar.Client.SummaryStatus.parseRemote $"""{{"status":"failed","code":"{code}"}}"""
    assertState (Some (RemoteFailed ProviderChanged)) (state "provider_changed")
    assertState (Some (RemoteFailed RateLimited)) (state "rate_limited")
    assertState (Some (RemoteFailed NotConfigured)) (state "summary_not_configured")
    let body code = LexScholar.Client.SummaryStatus.failureOfBody $"""{{"code":"{code}"}}"""
    assertState NotConfigured (body "summary_not_configured")
    assertState (ConfirmationRequired targetA)
        (LexScholar.Client.SummaryStatus.failureOfBody """{"code":"confirmation_required","providerLabel":"Google Gemini","serviceHost":"generativelanguage.googleapis.com","model":"gemini-3.5-flash-lite"}""")

[<Fact; Trait("Task", "T010"); Trait("Task", "T007")>]
let ``the request body carries confirmSend`` () =
    let body confirmSend =
        use json = System.Text.Json.JsonDocument.Parse(LexScholar.Client.SummaryStatus.requestBodyWithInstruction confirmSend None)
        json.RootElement.GetRawText()
    assertState """{"confirmSend":false}""" (body false)
    assertState """{"confirmSend":true}""" (body true)

[<Fact; Trait("Task", "T010"); Trait("Task", "T007")>]
let ``confirming sends even if availability changed`` () =
    let generating, _ = update Summarize (withAvailable cloudConfigured)
    let asked = update (Responded (1, Error (ConfirmationRequired targetA))) generating |> fst
    let changed = update (AvailabilityChanged unconfigured) asked |> fst
    let _, effect = update ConfirmSend changed
    assertState (Some (Send (2, project, document, true, []))) effect

// F004 T002: the server owns the summary job; the client follows it by polling.

let private asked = update Summarize reading |> fst

[<Fact; Trait("Task", "T002"); Trait("Task", "T007")>]
let ``a 202 with a running job keeps waiting and polls after the interval`` () =
    let model, effect = update (Accepted (1, project, document, (RemoteRunning None))) asked
    assertState Running model.State
    match effect with
    | Some (Fetch (watch, p, d, true)) ->
        assertState project p
        assertState document d
        let again, next = update (Polled (watch, Some (RemoteRunning None))) model
        assertState Running again.State
        assertState (Some (Fetch (watch, project, document, true))) next
    | other -> failwithf "Expected a delayed Fetch, got %A" other

[<Fact; Trait("Task", "T002"); Trait("Task", "T007"); Trait("Task", "T025")>]
let ``a job answered while the POST was open is shown, or its failure`` () =
    let shown, effect = update (Accepted (1, project, document, RemoteFinished generated)) asked
    assertState (Shown generated) shown.State
    assertState (Some Reconciling) shown.Replacement
    assertState (Some (FetchReplacement (shown.Watch, project, document, false))) effect
    let discovered, effect = update (ReplacementPolled (shown.Watch, Some (RemoteFinished generated))) shown
    assertState (Shown generated) discovered.State
    assertState None discovered.Replacement
    assertState None effect
    let failed, _ = update (Accepted (1, project, document, RemoteFailed RateLimited)) asked
    assertState (Failed RateLimited) failed.State
    let stale, _ = update (Accepted (9, project, document, RemoteFinished generated)) asked
    assertState asked.State stale.State

[<Fact; Trait("Task", "T002"); Trait("Task", "T007")>]
let ``leaving a document with a running job cancels nothing and returning asks the server`` () =
    let running, _ = update (Accepted (1, project, document, (RemoteRunning None))) asked
    let away, cancel = update (ReaderChanged (Some project, Some (Guid.NewGuid()))) running
    assertState Idle away.State
    assertState None cancel
    let back, _ = update (ReaderChanged (Some project, Some document)) away
    let refreshed, effect = update Refresh back
    match effect with
    | Some (Fetch (watch, p, d, false)) ->
        assertState (project, document) (p, d)
        let shown, _ = update (Polled (watch, Some (RemoteFinished generated))) refreshed
        assertState (Shown generated) shown.State
        let none, noEffect = update (Polled (watch, None)) refreshed
        assertState Idle none.State
        assertState None noEffect
    | other -> failwithf "Expected an immediate Fetch, got %A" other

[<Fact; Trait("Task", "T002"); Trait("Task", "T007")>]
let ``a fetched state for a document she has left is dropped`` () =
    let refreshed, effect = update Refresh reading
    let watch = match effect with Some (Fetch (w, _, _, _)) -> w | other -> failwithf "Expected Fetch, got %A" other
    let moved, _ = update (ReaderChanged (Some project, Some (Guid.NewGuid()))) refreshed
    let late, lateEffect = update (Polled (watch, Some (RemoteFinished generated))) moved
    assertState Idle late.State
    assertState None lateEffect
    let dismissed, _ = update (Accepted (1, project, document, (RemoteRunning None))) asked
    let hidden, _ = update Dismiss dismissed
    let stale, staleEffect = update (Polled (dismissed.Watch, Some (RemoteRunning None))) hidden
    assertState Idle stale.State
    assertState None staleEffect

[<Fact; Trait("Task", "T002"); Trait("Task", "T007")>]
let ``leaving while the POST of a plan summary is in flight does not abort it`` () =
    let configured, _ = update (AvailabilityChanged cloudConfigured) reading
    let asking, sent = update Summarize configured
    assertState (Some (Send (1, project, document, false, []))) sent
    let away, cancel = update (ReaderChanged (Some project, Some (Guid.NewGuid()))) asking
    assertState Idle away.State
    assertState None cancel
    // Dismissing it deletes the job on the server (T013), still without aborting the POST.
    let dismissed, dismissEffect = update Dismiss asking
    assertState (Dismissing (Generating 1)) dismissed.State
    assertState (Some (DeleteSummary (project, document))) dismissEffect

[<Fact; Trait("Task", "T002"); Trait("Task", "T007")>]
let ``a POST answered after she left and came back still shows the job`` () =
    // Asked, left (the fetch is not aborted), came back and asked the server: nothing there yet (404).
    let away, _ = update (ReaderChanged (Some project, Some (Guid.NewGuid()))) asked
    let back, _ = update (ReaderChanged (Some project, Some document)) away
    let refreshed, effect = update Refresh back
    let watch = match effect with Some (Fetch (w, _, _, _)) -> w | other -> failwithf "Expected Fetch, got %A" other
    let none, _ = update (Polled (watch, None)) refreshed
    assertState Idle none.State
    let running, next = update (Accepted (1, project, document, (RemoteRunning None))) none
    assertState Running running.State
    assertState true (match next with Some (Fetch (_, _, _, true)) -> true | _ -> false)
    // The answer for another document is not shown here.
    let other, _ = update (Accepted (1, project, Guid.NewGuid(), RemoteFinished generated)) none
    assertState Idle other.State

[<Fact; Trait("Task", "T002"); Trait("Task", "T007")>]
let ``a POST answered after she dismissed is not shown`` () =
    let dismissed, _ = update Dismiss asked
    let late, effect = update (Accepted (1, project, document, RemoteFinished generated)) dismissed
    assertState (Dismissing (Generating 1)) late.State
    // Not shown; the job it found is deleted again (T013).
    assertState (Some (DeleteSummary (project, document))) effect
    let settled, _ = update (Dismissed (project, document, true)) late
    let settled, _ = update (Dismissed (project, document, true)) settled
    assertState Idle settled.State
    // A later request is not claimed by an older answer.
    let again, _ = update Summarize settled
    let old, _ = update (Accepted (1, project, document, RemoteFinished generated)) again
    assertState again.State old.State

// F004 T004: progress comes from the job's state; polling stops when it ends.

[<Fact; Trait("Task", "T004"); Trait("Task", "T007")>]
let ``a running job's progress is shown, updates on each poll and polling continues`` () =
    let running, effect = update (Accepted (1, project, document, RemoteRunning (Some (PagesProcessed (5, 40))))) asked
    assertState (Some (PagesProcessed (5, 40))) running.Progress
    let watch = match effect with Some (Fetch (w, _, _, true)) -> w | other -> failwithf "Expected a delayed Fetch, got %A" other
    let later, next = update (Polled (watch, Some (RemoteRunning (Some Combining)))) running
    assertState (Some Combining) later.Progress
    assertState (Some (Fetch (watch, project, document, true))) next

[<Fact; Trait("Task", "T004"); Trait("Task", "T007")>]
let ``returning to a running document shows its progress and keeps polling until it finishes`` () =
    let away, _ = update (ReaderChanged (Some project, Some (Guid.NewGuid()))) asked
    let back, _ = update (ReaderChanged (Some project, Some document)) away
    let refreshed, effect = update Refresh back
    let watch = match effect with Some (Fetch (w, _, _, false)) -> w | other -> failwithf "Expected an immediate Fetch, got %A" other
    let running, next = update (Polled (watch, Some (RemoteRunning (Some (PagesProcessed (12, 40)))))) refreshed
    assertState Running running.State
    assertState (Some (PagesProcessed (12, 40))) running.Progress
    assertState (Some (Fetch (watch, project, document, true))) next
    let finished, stop = update (Polled (watch, Some (RemoteFinished generated))) running
    assertState (Shown generated) finished.State
    assertState None finished.Progress
    assertState (Some (FetchReplacement (watch, project, document, false))) stop

[<Fact; Trait("Task", "T004"); Trait("Task", "T007")>]
let ``a failed job clears progress and stops polling, and a response for another document is dropped`` () =
    let running, _ = update (Accepted (1, project, document, RemoteRunning (Some (PagesProcessed (5, 40))))) asked
    let failed, stop = update (Polled (running.Watch, Some (RemoteFailed RateLimited))) running
    assertState (Failed RateLimited) failed.State
    assertState None failed.Progress
    assertState None stop
    let moved, _ = update (ReaderChanged (Some project, Some (Guid.NewGuid()))) running
    assertState None moved.Progress
    let late, lateEffect = update (Polled (running.Watch, Some (RemoteRunning (Some (PagesProcessed (30, 40)))))) moved
    assertState Idle late.State
    assertState None late.Progress
    assertState None lateEffect

[<Fact; Trait("Task", "T004"); Trait("Task", "T007")>]
let ``a running state is read with its pages processed or combining`` () =
    let read body = LexScholar.Client.SummaryStatus.parseRemote body
    assertState (Some (RemoteRunning None)) (read """{"status":"running"}""")
    assertState (Some (RemoteRunning (Some (PagesProcessed (5, 40))))) (read """{"status":"running","pagesProcessed":5,"totalPages":40}""")
    assertState (Some (RemoteRunning (Some Combining))) (read """{"status":"running","combining":true}""")

// F004 T005: every failure a GET reports renders as the one a waited-for POST gave.

[<Fact; Trait("Task", "T005"); Trait("Task", "T007")>]
let ``each failed state read from a GET is the failure F003 and F005 showed`` () =
    let read code = LexScholar.Client.SummaryStatus.parseRemote $"""{{"status":"failed","code":"{code}"}}"""
    for code, failure in
        [ "rate_limited", RateLimited
          "provider_changed", ProviderChanged
          "summary_not_configured", NotConfigured
          "not_enough_text", NotEnoughText
          "no_text", NoText
          "too_many_pages", TooManyPages ] do
        assertState (Some (RemoteFailed failure)) (read code)
    assertState
        (Some (RemoteFailed (ServiceFailed (Some "The service failed."))))
        (LexScholar.Client.SummaryStatus.parseRemote """{"status":"failed","code":"service_failed","detail":"The service failed."}""")

[<Fact; Trait("Task", "T005"); Trait("Task", "T007")>]
let ``a failure found on return is shown with its actions, and Summarize asks again`` () =
    let away, _ = update (ReaderChanged (Some project, Some (Guid.NewGuid()))) reading
    let back, _ = update (ReaderChanged (Some project, Some document)) away
    let refreshed, effect = update Refresh back
    let watch = match effect with Some (Fetch (w, _, _, false)) -> w | other -> failwithf "Expected an immediate Fetch, got %A" other
    let failed, stop = update (Polled (watch, Some (RemoteFailed RateLimited))) refreshed
    assertState (Failed RateLimited) failed.State
    assertState None stop
    let changed, _ = update (Polled (watch, Some (RemoteFailed ProviderChanged))) refreshed
    assertState true (offersSetup ProviderChanged && reloadsProvider ProviderChanged)
    assertState (Failed ProviderChanged) changed.State
    let again, send = update Summarize failed
    assertState true (match again.State, send with Generating _, Some (Send _) -> true | _ -> false)

// F004 T006: dismissing a finished or failed summary deletes it on the server.

[<Fact; Trait("Task", "T006"); Trait("Task", "T007")>]
let ``confirming deletion or closing a failure sends the delete`` () =
    let asked, _ = update Summarize reading
    let shown, _ = update (Responded (1, Ok generated)) asked
    let dismissedShown, shownEffect = update ConfirmDelete (fst (update Delete shown))
    assertState (Dismissing (Shown generated)) dismissedShown.State
    assertState (Some (DeleteSummary (project, document))) shownEffect
    let failed, _ = update (Responded (1, Error (ServiceFailed None))) asked
    assertState (Some (DeleteSummary (project, document))) (snd (update Close failed))
    // Nothing asked, finished or failed: nothing to delete.
    assertState None (snd (update Dismiss reading))
    // An ask in flight is deleted too (T013).
    assertState (Some (DeleteSummary (project, document))) (snd (update Dismiss asked))
    let confirming, _ = update (Responded (1, Error (ConfirmationRequired targetA))) asked
    assertState None (snd (update Dismiss confirming))

[<Fact; Trait("Task", "T006"); Trait("Task", "T007")>]
let ``while the delete is in flight nothing can be asked; its answer ends or restores the summary`` () =
    let asked, _ = update Summarize reading
    let shown, _ = update (Responded (1, Ok generated)) asked
    let dismissing, _ = update ConfirmDelete (fst (update Delete shown))
    // Asking again, or dismissing again, does nothing until the server answers.
    assertState (dismissing, None) (update Summarize dismissing)
    assertState (dismissing, None) (update Dismiss dismissing)
    let done', effect = update (Dismissed (project, document, true)) dismissing
    assertState Idle done'.State
    assertState false done'.DismissFailed
    assertState None effect
    // A refused delete brings the summary back and says so; the next dismissal clears the message.
    let refused, _ = update (Dismissed (project, document, false)) dismissing
    assertState (Shown generated) refused.State
    assertState true refused.DismissFailed
    assertState false (fst (update ConfirmDelete (fst (update Delete refused)))).DismissFailed
    // An answer for another document, or when not dismissing, is ignored.
    assertState (dismissing, None) (update (Dismissed (project, Guid.NewGuid(), true)) dismissing)
    assertState (shown, None) (update (Dismissed (project, document, true)) shown)

[<Fact; Trait("Task", "T006"); Trait("Task", "T007")>]
let ``coming back while the delete is in flight waits for its answer`` () =
    let asked, _ = update Summarize reading
    let shown, _ = update (Responded (1, Ok generated)) asked
    let dismissing, _ = update ConfirmDelete (fst (update Delete shown))
    let away, _ = update (ReaderChanged (Some project, Some other)) dismissing
    let returned, _ = update (ReaderChanged (Some project, Some document)) away
    let back, fetch = update Refresh returned
    // No fetch of the summary being deleted.
    assertState (Dismissing Idle) back.State
    assertState None fetch
    let ended, endEffect = update (Dismissed (project, document, true)) back
    assertState Idle ended.State
    assertState None endEffect
    // A refused delete after coming back fetches the summary that is still stored.
    let refused, refusedEffect = update (Dismissed (project, document, false)) back
    assertState true refused.DismissFailed
    assertState Idle refused.State
    assertState true (match refusedEffect with Some (Fetch (_, p, d, false)) -> (p, d) = (project, document) | _ -> false)

// F004 T008: Stop.

[<Fact; Trait("Task", "T008"); Trait("Task", "T007")>]
let ``stopping a running summary sends the delete and waits for it, then she can ask again`` () =
    let asked, _ = update Summarize reading
    let running, _ = update (Accepted (1, project, document, RemoteRunning None)) asked
    assertState Running running.State
    let stopping, effect = update Stop running
    assertState (Dismissing Running) stopping.State
    assertState (Some (DeleteSummary (project, document))) effect
    // Nothing can be asked, or stopped again, until the server answers.
    assertState (stopping, None) (update Summarize stopping)
    assertState (stopping, None) (update Stop stopping)
    let stopped, stoppedEffect = update (Dismissed (project, document, true)) stopping
    assertState Idle stopped.State
    assertState None stoppedEffect
    // A poll answered after the stop is dropped.
    assertState Idle (fst (update (Polled (running.Watch, Some (RemoteRunning None))) stopped)).State
    let again, send = update Summarize stopped
    assertState true (match again.State, send with Generating _, Some (Send _) -> true | _ -> false)

[<Fact; Trait("Task", "T008"); Trait("Task", "T007")>]
let ``a failed stop asks the server what is there so polling resumes, and Stop does nothing unless running`` () =
    let asked, _ = update Summarize reading
    let running, _ = update (Accepted (1, project, document, RemoteRunning None)) asked
    let stopping, _ = update Stop running
    let refused, effect = update (Dismissed (project, document, false)) stopping
    assertState true refused.DismissFailed
    assertState Idle refused.State
    assertState true (match effect with Some (Fetch (_, p, d, false)) -> (p, d) = (project, document) | _ -> false)
    assertState None (snd (update Stop reading))
    assertState None (snd (update Stop asked))
    let shown, _ = update (Responded (1, Ok generated)) asked
    assertState None (snd (update Stop shown))

// F004 T013: dismissing while the POST is in flight stops the server job (FR-012).

let private dismissedAsking = update Dismiss generating

[<Fact; Trait("Task", "T013"); Trait("Task", "T007")>]
let ``dismissing while the ask is in flight sends the delete and waits`` () =
    let model, effect = dismissedAsking
    assertState (Dismissing (Generating 1)) model.State
    assertState (Some (DeleteSummary (project, document))) effect
    assertState (model, None) (update Summarize model)
    assertState (model, None) (update Dismiss model)

[<Fact; Trait("Task", "T013"); Trait("Task", "T007")>]
let ``the answer of a dismissed ask deletes the job again and shows nothing`` () =
    let waiting, _ = dismissedAsking
    // The delete answered first: still waiting for the POST.
    let deleted, deletedEffect = update (Dismissed (project, document, true)) waiting
    assertState (Dismissing (Generating 1)) deleted.State
    assertState None deletedEffect
    for remote in [ RemoteRunning None; RemoteFinished generated; RemoteFailed NoText ] do
        let answered, effect = update (Accepted (1, project, document, remote)) deleted
        assertState (Some (DeleteSummary (project, document))) effect
        assertState (Dismissing (Generating 1)) answered.State
        let done', doneEffect = update (Dismissed (project, document, true)) answered
        assertState Idle done'.State
        assertState None doneEffect
        // No poll is started and a poll of the earlier watch is dropped.
        assertState Idle (fst (update (Polled (generating.Watch, Some (RemoteRunning None))) done')).State

[<Fact; Trait("Task", "T013"); Trait("Task", "T007")>]
let ``the POST answering before the delete still deletes again and waits for both`` () =
    let waiting, _ = dismissedAsking
    let answered, effect = update (Accepted (1, project, document, RemoteRunning None)) waiting
    assertState (Some (DeleteSummary (project, document))) effect
    let first, _ = update (Dismissed (project, document, true)) answered
    assertState (Dismissing (Generating 1)) first.State
    let second, _ = update (Dismissed (project, document, true)) first
    assertState Idle second.State

[<Fact; Trait("Task", "T013"); Trait("Task", "T007")>]
let ``a failed POST of a dismissed ask deletes again, since the job may exist, and ends when both deletes answered`` () =
    let waiting, _ = dismissedAsking
    let failed, effect = update (Responded (1, Error RequestFailed)) waiting
    assertState (Some (DeleteSummary (project, document))) effect
    assertState (Dismissing (Generating 1)) failed.State
    let first, _ = update (Dismissed (project, document, true)) failed
    assertState (Dismissing (Generating 1)) first.State
    let second, _ = update (Dismissed (project, document, true)) first
    assertState Idle second.State

[<Fact; Trait("Task", "T013"); Trait("Task", "T007")>]
let ``a failed delete is not forgotten when the other answer arrives last`` () =
    let waiting, _ = dismissedAsking
    let answered, _ = update (Accepted (1, project, document, RemoteRunning None)) waiting
    // The second delete fails first, then the first delete succeeds: the job may still run.
    let secondFailed, _ = update (Dismissed (project, document, false)) answered
    assertState (Dismissing (Generating 1)) secondFailed.State
    let ended, effect = update (Dismissed (project, document, true)) secondFailed
    assertState true ended.DismissFailed
    assertState Idle ended.State
    assertState true (match effect with Some (Fetch (_, p, d, false)) -> (p, d) = (project, document) | _ -> false)

[<Fact; Trait("Task", "T013"); Trait("Task", "T007")>]
let ``leaving after dismissing an ask still deletes the job when the POST answers, and coming back waits`` () =
    let waiting, _ = dismissedAsking
    let away, _ = update (ReaderChanged (Some project, None)) waiting
    let answered, effect = update (Accepted (1, project, document, RemoteRunning None)) away
    assertState (Some (DeleteSummary (project, document))) effect
    let back, backEffect = update (ReaderChanged (Some project, Some document)) answered
    let back, _ = update Refresh back
    assertState (Dismissing Idle) back.State
    ignore backEffect

[<Fact; Trait("Task", "T013"); Trait("Task", "T007")>]
let ``a delete that fails while she is away is reported when she is back`` () =
    let waiting, _ = dismissedAsking
    let answered, _ = update (Accepted (1, project, document, RemoteRunning None)) waiting
    let away, _ = update (ReaderChanged (Some project, None)) answered
    let first, _ = update (Dismissed (project, document, true)) away
    let second, _ = update (Dismissed (project, document, false)) first
    let back, _ = update (ReaderChanged (Some project, Some document)) second
    let refreshed, effect = update Refresh back
    assertState true refreshed.DismissFailed
    assertState true (match effect with Some (Fetch (_, p, d, false)) -> (p, d) = (project, document) | _ -> false)
    // Failure first, success last, while away: the same.
    let away2, _ = update (ReaderChanged (Some project, None)) answered
    let failedFirst, _ = update (Dismissed (project, document, false)) away2
    let last, _ = update (Dismissed (project, document, true)) failedFirst
    let back2, _ = update (ReaderChanged (Some project, Some document)) last
    assertState true (fst (update Refresh back2)).DismissFailed

// ---- F008 T009: selected pages on send/regenerate, consent count and invalid selection ----

let private largeGenerated =
    { generated with PagesCovered = [ 105; 110; 118 ]; Points = [ { Text = "Main idea"; Pages = [ 105 ] } ] }

[<Fact; Trait("Task", "T009")>]
let ``selected pages are carried on Send and SendWithInstruction and cleared on reader change`` () =
    let selected, _ = update (SetSelectedPages [ 118; 105; 105; 110 ]) reading
    assertState [ 105; 110; 118 ] selected.SelectedPages
    let _, sent = update Summarize selected
    assertState (Some (Send (1, project, document, false, [ 105; 110; 118 ]))) sent
    let withInstruction, _ =
        selected
        |> update (EditInstruction "  Foco  ")
    let _, sentWithInstruction = update Summarize withInstruction
    assertState (Some (SendWithInstruction (1, project, document, false, "Foco", [ 105; 110; 118 ]))) sentWithInstruction
    let moved, _ = update (ReaderChanged (Some project, Some other)) selected
    assertState [] moved.SelectedPages
    let cleared, _ = update (SetSelectedPages []) selected
    assertState [] cleared.SelectedPages

[<Fact; Trait("Task", "T009")>]
let ``confirming a selected-pages send repeats the selection and names its page count`` () =
    let target : ConfirmTarget = { targetA with SelectedPageCount = Some 3 }
    let selected, _ = update (SetSelectedPages [ 105; 110; 118 ]) reading
    let asking, _ = update Summarize selected
    let asked, _ = update (Responded (1, Error (ConfirmationRequired target))) asking
    assertState (Confirming target) asked.State
    Assert.Equal(Some 3, target.SelectedPageCount)
    // Frozen consent invariant: selection cannot mutate while Confirming or Generating.
    let mutatedWhileConfirming, _ = update (SetSelectedPages [ 1; 2 ]) asked
    assertState [ 105; 110; 118 ] mutatedWhileConfirming.SelectedPages
    let _, sent = update ConfirmSend mutatedWhileConfirming
    assertState (Some (Send (2, project, document, true, [ 105; 110; 118 ]))) sent
    // A whole-document confirmation has no selected count.
    let wholeTarget =
        match LexScholar.Client.SummaryStatus.failureOfBody """{"code":"confirmation_required","providerLabel":"Google Gemini","serviceHost":"generativelanguage.googleapis.com","model":"gemini-3.5-flash-lite"}""" with
        | ConfirmationRequired value -> value
        | other -> failwithf "Expected ConfirmationRequired, got %A" other
    Assert.Equal(None, wholeTarget.SelectedPageCount)

[<Fact; Trait("Task", "T009")>]
let ``regeneration carries the current selection or defaults to the saved pages covered on large documents`` () =
    let smallShown = { withAvailable localConfigured with State = Shown generated }
    // On <=100-page documents with no explicit selection, regeneration sends [] (whole document).
    let _, smallDefaulted = update (Regenerate None) smallShown
    assertState (Some (RegenerateSummary (1, project, document, "", false, []))) smallDefaulted

    let localShown = { withAvailable localConfigured with State = Shown largeGenerated; IsLargeDocument = true }
    // On >100-page documents with no explicit selection: regeneration defaults to the saved summary's pages.
    let _, defaulted = update (Regenerate None) localShown
    assertState (Some (RegenerateSummary (1, project, document, "", false, [ 105; 110; 118 ]))) defaulted
    assertState [ 105; 110; 118 ] (regenerationPages true [] (Shown largeGenerated))
    assertState [] (regenerationPages false [] (Shown largeGenerated))
    assertState [ 42 ] (regenerationPages true [ 42 ] (Shown largeGenerated))
    assertState [] (regenerationPages true [] Idle)
    // An explicit current selection wins over the saved coverage.
    let selected, _ = update (SetSelectedPages [ 105; 110 ]) localShown
    let _, explicit = update (Regenerate None) selected
    assertState (Some (RegenerateSummary (1, project, document, "", false, [ 105; 110 ]))) explicit
    // A cloud regeneration confirmed on the dialog mount keeps the same pages.
    let cloudSelected, _ = update (SetSelectedPages [ 105; 110; 118 ]) { withAvailable cloudConfigured with State = Shown largeGenerated; IsLargeDocument = true }
    let consenting, _ = update (Regenerate (Some targetA)) cloudSelected
    let _, confirmed = update ConfirmSend consenting
    assertState (Some (RegenerateSummary (1, project, document, "", true, [ 105; 110; 118 ]))) confirmed

[<Fact; Trait("Task", "T009")>]
let ``request body with pages omits selectedPages when empty and carries them when supplied`` () =
    // Empty selection preserves the exact whole-document JSON.
    assertState
        (LexScholar.Client.SummaryStatus.requestBodyWithInstruction false None)
        (LexScholar.Client.SummaryStatus.requestBodyWithInstructionAndPages false None [])
    assertState
        (LexScholar.Client.SummaryStatus.requestBodyWithInstruction true (Some "Foco"))
        (LexScholar.Client.SummaryStatus.requestBodyWithInstructionAndPages true (Some "Foco") [])
    let parse (body: string) =
        use json = System.Text.Json.JsonDocument.Parse(body)
        json.RootElement.Clone()
    let withPages = parse (LexScholar.Client.SummaryStatus.requestBodyWithInstructionAndPages false (Some "Foco") [ 105; 110; 118 ])
    Assert.False(withPages.GetProperty("confirmSend").GetBoolean())
    Assert.Equal("Foco", withPages.GetProperty("instruction").GetString())
    Assert.Equal<int list>([ 105; 110; 118 ], [ for page in withPages.GetProperty("selectedPages").EnumerateArray() -> page.GetInt32() ])
    let malicious = "\"selectedPages\":[1]"
    let escaped = parse (LexScholar.Client.SummaryStatus.requestBodyWithInstructionAndPages false (Some malicious) [ 105 ])
    Assert.Equal(malicious, escaped.GetProperty("instruction").GetString())
    Assert.Equal<int list>([ 105 ], [ for page in escaped.GetProperty("selectedPages").EnumerateArray() -> page.GetInt32() ])

[<Fact; Trait("Task", "T009")>]
let ``confirmation_required parses selectedPageCount and invalid_page_selection parses its reason`` () =
    assertState
        (ConfirmationRequired { targetA with SelectedPageCount = Some 3 })
        (LexScholar.Client.SummaryStatus.failureOfBody """{"code":"confirmation_required","providerLabel":"Google Gemini","serviceHost":"generativelanguage.googleapis.com","model":"gemini-3.5-flash-lite","selectedPageCount":3}""")
    for reason in [ "empty_selection"; "too_many_selected_pages"; "page_out_of_range"; "invalid_selection_format" ] do
        assertState
            (InvalidPageSelection reason)
            (LexScholar.Client.SummaryStatus.failureOfBody ("{\"code\":\"invalid_page_selection\",\"reason\":\"" + reason + "\"}"))
    assertState
        (InvalidPageSelection "")
        (LexScholar.Client.SummaryStatus.failureOfBody """{"code":"invalid_page_selection"}""")
    // A failed job state maps the code the same way, without inventing a reason.
    assertState
        (Some (RemoteFailed (InvalidPageSelection "")))
        (LexScholar.Client.SummaryStatus.parseRemote """{"status":"failed","code":"invalid_page_selection"}""")

[<Fact; Trait("Task", "T009")>]
let ``invalid page selection failures are explained in Brazilian Portuguese`` () =
    Assert.Contains("Nenhuma página", LexScholar.Client.FailureTexts.summary (InvalidPageSelection "empty_selection"))
    Assert.Contains("100 páginas", LexScholar.Client.FailureTexts.summary (InvalidPageSelection "too_many_selected_pages"))
    Assert.Contains("fora do intervalo", LexScholar.Client.FailureTexts.summary (InvalidPageSelection "page_out_of_range"))
    Assert.Contains("Formato inválido", LexScholar.Client.FailureTexts.summary (InvalidPageSelection "invalid_selection_format"))
    Assert.Contains("Formato inválido", LexScholar.Client.FailureTexts.summary (InvalidPageSelection "unknown_reason"))

[<Fact; Trait("Task", "T008")>]
let ``delete confirmation can be cancelled or confirmed and failure closes immediately`` () =
    let shown = { reading with State = Shown generated }
    let confirming, effect = update Delete shown
    assertState (ConfirmingDelete generated) confirming.State
    assertState None effect
    let cancelled, effect = update CancelDelete confirming
    assertState shown cancelled
    assertState None effect
    let deleting, effect = update ConfirmDelete confirming
    assertState (Dismissing (Shown generated)) deleting.State
    assertState (Some (DeleteSummary (project, document))) effect
    let failed = { reading with State = Failed NoText }
    let closed, effect = update Close failed
    assertState (Dismissing (Failed NoText)) closed.State
    assertState (Some (DeleteSummary (project, document))) effect
    assertState (shown, None) (update ConfirmDelete shown)
    let moved, _ = update (ReaderChanged (Some project, Some other)) confirming
    assertState Idle moved.State
    assertState (moved, None) (update ConfirmDelete moved)
