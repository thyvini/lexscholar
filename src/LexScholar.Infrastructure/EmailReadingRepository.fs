/// SQLite persistence for email reading schedules and delivery metadata
/// (F009 T003). Stores metadata only: no reading/email body, HTML, PDF text,
/// full recipient, or OAuth secret ever reaches these tables. Schedule
/// `LastSkipReason` is persisted (nullable) so the sanitized skip reason can
/// surface in the UI. Mutations run under `LibraryCoordination.Mutation`.
module LexScholar.Infrastructure.EmailReadingRepository

open System
open System.Globalization
open System.IO
open Microsoft.EntityFrameworkCore
open LexScholar.Application
open LexScholar.Domain

let private invalidRow () : 'a =
    raise (InvalidDataException("The stored email reading row has a shape this build does not support."))

let private utcText (value: DateTimeOffset) : string =
    value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)

let private parseUtcText (value: string) : DateTimeOffset =
    let parsed =
        try DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
        with _ -> invalidRow ()

    parsed.ToUniversalTime()

let private optText (value: string option) : string =
    value |> Option.toObj

let private textOpt (value: string) : string option =
    if isNull value then None else Some value

let private scheduleOf (row: EmailReadingScheduleRow) : EmailReadingSchedule =
    match ReadingTimeOfDay.create row.TimeOfDay with
    | Error _ -> invalidRow ()
    | Ok _ -> ()

    let normalizedTimeZoneId =
        match ReadingTimeZoneId.create row.TimeZoneId with
        | Error _ -> invalidRow ()
        | Ok value -> value.Value

    let lastFiredLocalDate = textOpt row.LastFiredLocalDate
    match lastFiredLocalDate with
    | Some value ->
        let mutable parsed = DateOnly.MinValue
        if not (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, &parsed)) then invalidRow ()
    | None -> ()

    let consent =
        match textOpt row.RecurringAiConsentUtc, textOpt row.RecurringAiProviderLabel, textOpt row.RecurringAiServiceHost, textOpt row.RecurringAiModel with
        | None, None, None, None -> None, None, None, None
        | Some consentText, Some label, Some host, Some model ->
            if String.IsNullOrWhiteSpace(label) || String.IsNullOrWhiteSpace(host) || String.IsNullOrWhiteSpace(model) then
                invalidRow ()
            else
                Some(parseUtcText consentText), Some label, Some host, Some model
        | _ -> invalidRow ()

    let consentUtc, providerLabel, serviceHost, model = consent

    let skipReason =
        match textOpt row.LastSkipReason with
        | None -> None
        | Some wire ->
            match ScheduleSkipReason.tryParse wire with
            | Some reason -> Some reason
            | None -> invalidRow ()

    { ProjectId = row.ProjectId
      Enabled = row.Enabled
      TimeOfDay = row.TimeOfDay
      TimeZoneId = normalizedTimeZoneId
      RecurringAiConsentUtc = consentUtc
      RecurringAiProviderLabel = providerLabel
      RecurringAiServiceHost = serviceHost
      RecurringAiModel = model
      LastFiredLocalDate = lastFiredLocalDate
      LastSkipReason = skipReason
      CreatedUtc = row.CreatedUtc
      UpdatedUtc = row.UpdatedUtc }

let private applySchedule (row: EmailReadingScheduleRow) (schedule: EmailReadingSchedule) : unit =
    row.Enabled <- schedule.Enabled
    row.TimeOfDay <- schedule.TimeOfDay
    row.TimeZoneId <- (ReadingTimeZoneId.create schedule.TimeZoneId |> Result.map _.Value |> Result.defaultWith (fun _ -> invalidRow ()))
    row.RecurringAiConsentUtc <- schedule.RecurringAiConsentUtc |> Option.map utcText |> optText
    row.RecurringAiProviderLabel <- optText schedule.RecurringAiProviderLabel
    row.RecurringAiServiceHost <- optText schedule.RecurringAiServiceHost
    row.RecurringAiModel <- optText schedule.RecurringAiModel
    row.LastFiredLocalDate <- optText schedule.LastFiredLocalDate
    row.LastSkipReason <- schedule.LastSkipReason |> Option.map ScheduleSkipReason.toWire |> optText
    row.UpdatedUtc <- schedule.UpdatedUtc

let private rowOfSchedule (schedule: EmailReadingSchedule) : EmailReadingScheduleRow =
    let row = EmailReadingScheduleRow(ProjectId = schedule.ProjectId, CreatedUtc = schedule.CreatedUtc)
    applySchedule row schedule
    // Fail closed before writing: the row must decode through the exact reader.
    scheduleOf row |> ignore
    row

let private deliveryOf (row: EmailReadingDeliveryRow) : EmailReadingDelivery =
    let status =
        match DeliveryStatus.ofWireString row.Status with
        | Some value -> value
        | None -> invalidRow ()

    let trigger =
        match DeliveryTrigger.ofWireString row.Trigger with
        | Some value -> value
        | None -> invalidRow ()

    if String.IsNullOrWhiteSpace(row.RecipientMasked) || row.SourceDocumentCount < 0 then
        invalidRow ()

    { Id = row.Id
      ProjectId = row.ProjectId
      Status = status
      Trigger = trigger
      AttemptedUtc = row.AttemptedUtc
      RecipientMasked = row.RecipientMasked
      SourceDocumentCount = row.SourceDocumentCount
      ProviderLabel = textOpt row.ProviderLabel
      ServiceHost = textOpt row.ServiceHost
      Model = textOpt row.Model
      GmailMessageId = textOpt row.GmailMessageId
      ErrorCode = textOpt row.ErrorCode }

let private rowOfDelivery (delivery: EmailReadingDelivery) : EmailReadingDeliveryRow =
    let row =
        EmailReadingDeliveryRow(
            Id = delivery.Id,
            ProjectId = delivery.ProjectId,
            Status = DeliveryStatus.toWireString delivery.Status,
            Trigger = DeliveryTrigger.toWireString delivery.Trigger,
            AttemptedUtc = delivery.AttemptedUtc,
            RecipientMasked = delivery.RecipientMasked,
            SourceDocumentCount = delivery.SourceDocumentCount,
            ProviderLabel = optText delivery.ProviderLabel,
            ServiceHost = optText delivery.ServiceHost,
            Model = optText delivery.Model,
            GmailMessageId = optText delivery.GmailMessageId,
            ErrorCode = optText delivery.ErrorCode)

    deliveryOf row |> ignore
    row

let projectExists (dataDirectory: string) (projectId: Guid) : bool =
    ProjectGoogleDocRepository.projectExists dataDirectory projectId

let findSchedule (dataDirectory: string) (projectId: Guid) : EmailReadingSchedule option =
    use db = WorkspaceDb.create dataDirectory

    query {
        for row in db.Set<EmailReadingScheduleRow>().AsNoTracking() do
        where (row.ProjectId = projectId)
        select row
    }
    |> Seq.tryHead
    |> Option.map scheduleOf

let listEnabledSchedules (dataDirectory: string) : EmailReadingSchedule list =
    use db = WorkspaceDb.create dataDirectory

    query {
        for row in db.Set<EmailReadingScheduleRow>().AsNoTracking() do
        where row.Enabled
        select row
    }
    |> Seq.map scheduleOf
    |> Seq.toList
    |> List.sortBy _.ProjectId

/// Upserts the single schedule row for a project. An existing row keeps its
/// original `CreatedUtc`; all other fields (including consent snapshot and
/// `LastSkipReason`) are replaced from `schedule`.
let upsertSchedule (coordination: LibraryCoordination) (dataDirectory: string) (schedule: EmailReadingSchedule) : unit =
    coordination.Mutation(fun () ->
        use db = WorkspaceDb.create dataDirectory
        let newRow = rowOfSchedule schedule

        let existing = db.Set<EmailReadingScheduleRow>().Find(schedule.ProjectId)

        if obj.ReferenceEquals(existing, null) then
            db.Add(newRow) |> ignore
        else
            applySchedule existing schedule

        db.SaveChanges() |> ignore)

let deleteSchedule (coordination: LibraryCoordination) (dataDirectory: string) (projectId: Guid) : unit =
    coordination.Mutation(fun () ->
        use db = WorkspaceDb.create dataDirectory

        query {
            for row in db.Set<EmailReadingScheduleRow>() do
            where (row.ProjectId = projectId)
            select row
        }
        |> fun rows -> rows.ExecuteDelete()
        |> ignore)

/// Atomically claims `localDate` for a schedule: returns `true` only when the
/// stored `LastFiredLocalDate` differed, so restarts/repeated ticks cannot
/// duplicate a fire. Claiming does not clear `LastSkipReason`; the caller
/// records or clears it via `setLastSkipReason`.
let tryClaimScheduleDate
    (coordination: LibraryCoordination)
    (dataDirectory: string)
    (projectId: Guid)
    (localDate: string)
    (updatedUtc: DateTimeOffset)
    : bool =
    coordination.Mutation(fun () ->
        use db = WorkspaceDb.create dataDirectory

        let row = db.Set<EmailReadingScheduleRow>().Find(projectId)

        let mutable parsedDate = DateOnly.MinValue
        let validDate = DateOnly.TryParseExact(localDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, &parsedDate)
        if not validDate || obj.ReferenceEquals(row, null) || textOpt row.LastFiredLocalDate = Some localDate then
            false
        else
            row.LastFiredLocalDate <- localDate
            row.UpdatedUtc <- updatedUtc
            db.SaveChanges() |> ignore
            true)

/// Persists (or clears, with `None`) the sanitized skip reason. Returns
/// `false` when no schedule row exists for the project.
let setLastSkipReason
    (coordination: LibraryCoordination)
    (dataDirectory: string)
    (projectId: Guid)
    (reason: ScheduleSkipReason option)
    (updatedUtc: DateTimeOffset)
    : bool =
    coordination.Mutation(fun () ->
        use db = WorkspaceDb.create dataDirectory

        let row = db.Set<EmailReadingScheduleRow>().Find(projectId)

        if obj.ReferenceEquals(row, null) then
            false
        else
            row.LastSkipReason <- reason |> Option.map ScheduleSkipReason.toWire |> optText
            row.UpdatedUtc <- updatedUtc
            db.SaveChanges() |> ignore
            true)

/// Disconnect seam: disables every enabled schedule and clears its consent
/// snapshot, retaining `LastFiredLocalDate`. Returns how many schedules were
/// enabled (and thus disabled).
let disableAllSchedules (coordination: LibraryCoordination) (dataDirectory: string) (updatedUtc: DateTimeOffset) : int =
    coordination.Mutation(fun () ->
        use db = WorkspaceDb.create dataDirectory

        let rows =
            query {
                for row in db.Set<EmailReadingScheduleRow>() do
                where row.Enabled
                select row
            }
            |> Seq.toList

        for row in rows do
            row.Enabled <- false
            row.RecurringAiConsentUtc <- null
            row.RecurringAiProviderLabel <- null
            row.RecurringAiServiceHost <- null
            row.RecurringAiModel <- null
            row.UpdatedUtc <- updatedUtc

        db.SaveChanges() |> ignore
        rows.Length)

let insertDelivery (coordination: LibraryCoordination) (dataDirectory: string) (delivery: EmailReadingDelivery) : unit =
    coordination.Mutation(fun () ->
        use db = WorkspaceDb.create dataDirectory
        db.Add(rowOfDelivery delivery) |> ignore
        db.SaveChanges() |> ignore)

/// Delivery history of one project, `AttemptedUtc` descending then `Id`
/// ascending (the `(ProjectId, AttemptedUtc, Id)` index order).
let listDeliveries (dataDirectory: string) (projectId: Guid) : EmailReadingDelivery list =
    use db = WorkspaceDb.create dataDirectory

    query {
        for row in db.Set<EmailReadingDeliveryRow>().AsNoTracking() do
        where (row.ProjectId = projectId)
        select row
    }
    |> Seq.map deliveryOf
    |> Seq.toList
    |> List.sortWith (fun a b ->
        let byAttempted = compare b.AttemptedUtc a.AttemptedUtc
        if byAttempted <> 0 then byAttempted else compare a.Id b.Id)

let findDelivery (dataDirectory: string) (projectId: Guid) (deliveryId: Guid) : EmailReadingDelivery option =
    use db = WorkspaceDb.create dataDirectory

    query {
        for row in db.Set<EmailReadingDeliveryRow>().AsNoTracking() do
        where (row.ProjectId = projectId && row.Id = deliveryId)
        select row
    }
    |> Seq.tryHead
    |> Option.map deliveryOf

/// Deletes exactly one delivery of one project. Returns `true` only when a
/// row was removed.
let deleteDelivery (coordination: LibraryCoordination) (dataDirectory: string) (projectId: Guid) (deliveryId: Guid) : bool =
    coordination.Mutation(fun () ->
        use db = WorkspaceDb.create dataDirectory

        query {
            for row in db.Set<EmailReadingDeliveryRow>() do
            where (row.ProjectId = projectId && row.Id = deliveryId)
            select row
        }
        |> fun rows -> rows.ExecuteDelete()
        |> fun deleted -> deleted = 1)
