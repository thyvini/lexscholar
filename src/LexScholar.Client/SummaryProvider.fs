/// In-app summary provider setup: pure Elmish state machine, no HTTP or DOM rendering (F013 T005).
module LexScholar.Client.SummaryProvider

open System
open LexScholar.Domain

type Preset =
    { Provider: string
      Label: string
      Endpoint: string
      DefaultModel: string
      RequiresApiKey: bool
      IsLocal: bool }

type Active =
    { Provider: string
      Label: string
      Endpoint: string
      Host: string
      Model: string
      IsLocal: bool
      HasApiKey: bool
      Confirmed: bool }

type Payload =
    { Presets: Preset list
      Active: Active option }

type LoadStatus =
    | Unknown
    | Unavailable
    | Ready of Active option

type Draft =
    { Provider: string
      Endpoint: string
      Model: string
      ApiKey: string
      ClearApiKey: bool }

type SaveRequest =
    { Provider: string
      Endpoint: string option
      Model: string
      ApiKey: string option
      ClearApiKey: bool }

type ValidationProblem =
    | UnknownProvider
    | MissingModel
    | InvalidModel
    | MissingApiKey
    | InvalidApiKey
    | MissingEndpoint
    | InvalidEndpoint
    | InsecureRemoteEndpoint
    | RequestTooLarge
    | RequestFailed

type Notice =
    | Saved of label: string
    | Removed
    | LoadFailed
    | RemoveFailed
    | ValidationFailed of ValidationProblem

type Model =
    { Presets: Preset list
      Status: LoadStatus
      Open: bool
      Draft: Draft
      Busy: bool
      Notice: Notice option
      Request: int }

type Message =
    | Load
    | Loaded of request: int * Result<Payload, unit>
    | OpenPanel
    | ClosePanel
    | SelectProvider of code: string
    | EditEndpoint of string
    | EditModel of string
    | EditApiKey of string
    | ToggleClearApiKey of bool
    | Submit
    | SavedResult of Result<Payload, ValidationProblem>
    | Remove
    | RemovedResult of Result<unit, unit>
    | DismissNotice

type Effect =
    | FetchProvider of request: int
    | SaveProvider of SaveRequest
    | DeleteProvider

let private emptyDraft : Draft =
    { Draft.Provider = ""
      Endpoint = ""
      Model = ""
      ApiKey = ""
      ClearApiKey = false }

let initial : Model =
    { Presets = []
      Status = Unknown
      Open = false
      Draft = emptyDraft
      Busy = false
      Notice = None
      Request = 0 }

let activeOf (model: Model) : Active option =
    match model.Status with
    | Ready active -> active
    | Unknown | Unavailable -> None

let isConfigured (model: Model) : bool = (activeOf model).IsSome

let selectedPreset (model: Model) : Preset option =
    model.Presets |> List.tryFind (fun p -> p.Provider = model.Draft.Provider)

let showsEndpointField (model: Model) : bool = model.Draft.Provider = "custom"

let showsApiKeyField (model: Model) : bool =
    match selectedPreset model with
    | Some preset -> preset.RequiresApiKey
    | None -> model.Draft.Provider = "custom"

let retainsExistingKey (model: Model) : bool =
    match activeOf model with
    | Some active when active.HasApiKey && active.Provider = model.Draft.Provider ->
        if active.Provider = "custom" then
            match Uri.TryCreate(model.Draft.Endpoint.Trim(), UriKind.Absolute), Uri.TryCreate(active.Endpoint, UriKind.Absolute) with
            | (true, draftUri), (true, activeUri) ->
                String.Equals(draftUri.Scheme, activeUri.Scheme, StringComparison.OrdinalIgnoreCase)
                && String.Equals(draftUri.Host, activeUri.Host, StringComparison.OrdinalIgnoreCase)
                && draftUri.Port = activeUri.Port
            | _ -> false
        else
            true
    | _ -> false

let requiresApiKey (model: Model) : bool =
    match selectedPreset model with
    | Some preset -> preset.RequiresApiKey && not (retainsExistingKey model)
    | None -> false

let canClearApiKey (model: Model) : bool =
    model.Draft.Provider = "custom"
    && retainsExistingKey model
    && String.IsNullOrWhiteSpace model.Draft.ApiKey

let problemOfReason (reason: string option) : ValidationProblem =
    match reason with
    | Some "unknown_provider" -> UnknownProvider
    | Some "missing_model" -> MissingModel
    | Some "invalid_model" -> InvalidModel
    | Some "missing_api_key" -> MissingApiKey
    | Some "invalid_api_key" -> InvalidApiKey
    | Some "missing_endpoint" -> MissingEndpoint
    | Some "invalid_endpoint" -> InvalidEndpoint
    | Some "insecure_remote_endpoint" -> InsecureRemoteEndpoint
    | Some "request_too_large" -> RequestTooLarge
    | _ -> RequestFailed

let private draftFromState (presets: Preset list) (active: Active option) : Draft =
    match active with
    | Some current ->
        { Draft.Provider = current.Provider
          Endpoint = if current.Provider = "custom" then current.Endpoint else ""
          Model = current.Model
          ApiKey = ""
          ClearApiKey = false }
    | None ->
        match presets with
        | first :: _ ->
            { Draft.Provider = first.Provider
              Endpoint = ""
              Model = first.DefaultModel
              ApiKey = ""
              ClearApiKey = false }
        | [] -> emptyDraft

let private draftForProvider (presets: Preset list) (active: Active option) (code: string) : Draft =
    match active with
    | Some current when current.Provider = code ->
        { Draft.Provider = code
          Endpoint = if code = "custom" then current.Endpoint else ""
          Model = current.Model
          ApiKey = ""
          ClearApiKey = false }
    | _ ->
        match presets |> List.tryFind (fun p -> p.Provider = code) with
        | Some preset ->
            { Draft.Provider = preset.Provider
              Endpoint = ""
              Model = preset.DefaultModel
              ApiKey = ""
              ClearApiKey = false }
        | None ->
            { Draft.Provider = code
              Endpoint = ""
              Model = ""
              ApiKey = ""
              ClearApiKey = false }

let private mapDomainError = function
    | ProviderValidationError.UnknownProvider -> UnknownProvider
    | ProviderValidationError.MissingModel -> MissingModel
    | ProviderValidationError.InvalidModel -> InvalidModel
    | ProviderValidationError.MissingApiKey -> MissingApiKey
    | ProviderValidationError.InvalidApiKey -> InvalidApiKey
    | ProviderValidationError.MissingEndpoint -> MissingEndpoint
    | ProviderValidationError.InvalidEndpoint -> InvalidEndpoint
    | ProviderValidationError.InsecureRemoteEndpoint -> InsecureRemoteEndpoint

let private validateDraft (model: Model) : Result<SaveRequest, ValidationProblem> =
    let existingConfig : SummaryProviderConfig option =
        activeOf model
        |> Option.bind (fun active ->
            match SummaryProvider.tryParseCode active.Provider, Uri.TryCreate(active.Endpoint, UriKind.Absolute) with
            | Some providerId, (true, uri) ->
                Some
                    { Provider = providerId
                      Endpoint = uri
                      Model = active.Model
                      // Placeholder used solely for local key-retention validation; never transmitted.
                      ApiKey = if active.HasApiKey then Some "retained-on-server" else None
                      Confirmed = active.Confirmed }
            | _ -> None)
    let rawKey =
        if String.IsNullOrWhiteSpace model.Draft.ApiKey && not (model.Draft.ApiKey |> String.exists Char.IsControl) then
            None
        else
            Some model.Draft.ApiKey
    let input : ProviderSaveInput =
        { ProviderCode = model.Draft.Provider
          Endpoint = if model.Draft.Provider = "custom" then Some model.Draft.Endpoint else None
          Model = model.Draft.Model
          ApiKey = rawKey
          ClearApiKey = model.Draft.ClearApiKey }
    match SummaryProvider.validate existingConfig input with
    | Error err -> Error (mapDomainError err)
    | Ok validated ->
        let outgoingKey =
            if validated.Provider = ProviderId.Ollama || model.Draft.ClearApiKey then None
            else rawKey |> Option.map (fun k -> k.Trim())
        Ok
            { Provider = SummaryProvider.codeOf validated.Provider
              Endpoint = if validated.Provider = ProviderId.Custom then Some (validated.Endpoint.AbsoluteUri.TrimEnd('/')) else None
              Model = validated.Model
              ApiKey = outgoingKey
              ClearApiKey = model.Draft.ClearApiKey && validated.Provider = ProviderId.Custom }

let update (message: Message) (model: Model) : Model * Effect option =
    match message with
    | Load ->
        let request = model.Request + 1
        { model with Request = request }, Some (FetchProvider request)
    | Loaded (request, result) when request = model.Request ->
        match result with
        | Ok payload ->
            let draft =
                if model.Open && model.Draft.Provider <> "" then model.Draft
                else draftFromState payload.Presets payload.Active
            { model with
                Presets = payload.Presets
                Status = Ready payload.Active
                Draft = draft
                Notice = if model.Notice = Some LoadFailed then None else model.Notice },
            None
        | Error () ->
            { model with Status = Unavailable; Notice = Some LoadFailed }, None
    | Loaded _ -> model, None
    | OpenPanel when not model.Busy ->
        { model with
            Open = true
            Draft = draftFromState model.Presets (activeOf model)
            Notice = None },
        None
    | OpenPanel -> model, None
    | ClosePanel when not model.Busy ->
        { model with
            Open = false
            Draft = { model.Draft with ApiKey = ""; ClearApiKey = false }
            Notice = None },
        None
    | ClosePanel -> model, None
    | SelectProvider code when not model.Busy ->
        { model with
            Draft = draftForProvider model.Presets (activeOf model) code
            Notice = None },
        None
    | SelectProvider _ -> model, None
    | EditEndpoint value when not model.Busy ->
        let value = if isNull value then "" else value
        let updated = { model with Draft = { model.Draft with Endpoint = value }; Notice = None }
        if updated.Draft.ClearApiKey && not (retainsExistingKey updated) then
            { updated with Draft = { updated.Draft with ClearApiKey = false } }, None
        else
            updated, None
    | EditEndpoint _ -> model, None
    | EditModel value when not model.Busy ->
        let value = if isNull value then "" else value
        { model with Draft = { model.Draft with Model = value }; Notice = None }, None
    | EditModel _ -> model, None
    | EditApiKey value when not model.Busy ->
        let value = if isNull value then "" else value
        let clearFlag = if String.IsNullOrWhiteSpace value then model.Draft.ClearApiKey else false
        { model with Draft = { model.Draft with ApiKey = value; ClearApiKey = clearFlag }; Notice = None }, None
    | EditApiKey _ -> model, None
    | ToggleClearApiKey clear when not model.Busy ->
        let key = if clear then "" else model.Draft.ApiKey
        { model with Draft = { model.Draft with ClearApiKey = clear; ApiKey = key }; Notice = None }, None
    | ToggleClearApiKey _ -> model, None
    | Submit when not model.Busy ->
        match validateDraft model with
        | Error problem -> { model with Notice = Some (ValidationFailed problem) }, None
        | Ok request -> { model with Busy = true; Notice = None }, Some (SaveProvider request)
    | Submit -> model, None
    | SavedResult result when model.Busy ->
        match result with
        | Ok payload ->
            let label = payload.Active |> Option.map (fun a -> a.Label) |> Option.defaultValue ""
            { model with
                Presets = payload.Presets
                Status = Ready payload.Active
                Open = false
                Busy = false
                Draft = draftFromState payload.Presets payload.Active
                Notice = Some (Saved label) },
            None
        | Error problem ->
            { model with Busy = false; Notice = Some (ValidationFailed problem) }, None
    | SavedResult _ -> model, None
    | Remove when not model.Busy && isConfigured model ->
        { model with Busy = true; Notice = None }, Some DeleteProvider
    | Remove -> model, None
    | RemovedResult result when model.Busy ->
        match result with
        | Ok () ->
            { model with
                Status = Ready None
                Open = false
                Busy = false
                Draft = draftFromState model.Presets None
                Notice = Some Removed },
            None
        | Error () ->
            { model with Busy = false; Notice = Some RemoveFailed }, None
    | RemovedResult _ -> model, None
    | DismissNotice -> { model with Notice = None }, None
