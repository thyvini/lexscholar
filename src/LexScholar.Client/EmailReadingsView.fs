/// Modular Bolero view for self-contained email readings (F009 T008, US1):
/// Gmail send-only setup (Client ID/Secret + recipient, masked display),
/// connect/disconnect with the project-wide revocation caveat, the on-demand
/// **Gerar e Enviar Leitura** flow with its 3-way cloud confirmation preview
/// (loopback AI sends directly), accepted/uncertain outcomes (uncertain shows
/// the check-inbox-before-retrying disclosure with manual-only retry), the
/// daily schedule controls, and the delivery history with single-entry
/// deletion. Every researcher/model string renders strictly through Bolero
/// `text` nodes — zero raw HTML.
module LexScholar.Client.EmailReadingsView

open System
open Bolero
open Bolero.Html

let private noticeNode (model: EmailReadings.Model) (dispatch: EmailReadings.Message -> unit) : Node =
    cond model.ConnectionNotice <| function
        | None -> empty ()
        | Some notice ->
            let isError =
                match notice with
                | EmailReadings.ConnectionNotice.ClientValidationFailed _
                | EmailReadings.ConnectionNotice.ConnectFailed
                | EmailReadings.ConnectionNotice.DisconnectFailed
                | EmailReadings.ConnectionNotice.LoadFailed -> true
                | _ -> false
            div {
                attr.``class`` "email-readings-notice"
                "data-testid" => "email-readings-notice"
                "role" => (if isError then "alert" else "status")
                p { text (FailureTexts.emailConnectionNotice notice) }
                cond notice <| function
                    | EmailReadings.ConnectionNotice.Disconnected(_, disabledSchedules) ->
                        p {
                            attr.``class`` "email-readings-hint"
                            "data-testid" => "email-readings-disconnected-schedules"
                            text (Texts.emailReadingDisconnectedSchedulesDisabled disabledSchedules)
                        }
                    | _ -> empty ()
                cond notice <| function
                    | EmailReadings.ConnectionNotice.Disconnected(false, _) ->
                        p {
                            a {
                                attr.href Texts.emailReadingPermissionsUrl
                                "target" => "_blank"
                                "rel" => "noopener"
                                text Texts.emailReadingPermissionsLinkText
                            }
                        }
                    | _ -> empty ()
                button {
                    attr.``type`` "button"
                    attr.``class`` "email-readings-notice-dismiss"
                    "data-testid" => "email-readings-notice-dismiss"
                    on.click (fun _ -> dispatch EmailReadings.Message.DismissConnectionNotice)
                    text Texts.close
                }
            }

/// Return/disconnect banner shown outside the email-readings view (mirrors the
/// Google Docs banner): only transient return outcomes surface here.
let banner (model: EmailReadings.Model) (dispatch: EmailReadings.Message -> unit) : Node =
    cond model.ConnectionNotice <| function
        | Some (EmailReadings.ConnectionNotice.ReturnConnected as notice)
        | Some (EmailReadings.ConnectionNotice.ReturnDenied as notice)
        | Some (EmailReadings.ConnectionNotice.ReturnFailed as notice)
        | Some (EmailReadings.ConnectionNotice.Disconnected _ as notice) ->
            div {
                attr.``class`` "card email-readings-notice"
                "data-testid" => "email-readings-notice"
                "role" => "status"
                p { text (FailureTexts.emailConnectionNotice notice) }
                cond notice <| function
                    | EmailReadings.ConnectionNotice.Disconnected(_, disabledSchedules) ->
                        p {
                            attr.``class`` "email-readings-hint"
                            "data-testid" => "email-readings-disconnected-schedules"
                            text (Texts.emailReadingDisconnectedSchedulesDisabled disabledSchedules)
                        }
                    | _ -> empty ()
                cond notice <| function
                    | EmailReadings.ConnectionNotice.Disconnected(false, _) ->
                        p {
                            a {
                                attr.href Texts.emailReadingPermissionsUrl
                                "target" => "_blank"
                                "rel" => "noopener"
                                text Texts.emailReadingPermissionsLinkText
                            }
                        }
                    | _ -> empty ()
                button {
                    attr.``type`` "button"
                    "data-testid" => "email-readings-notice-dismiss"
                    on.click (fun _ -> dispatch EmailReadings.Message.DismissConnectionNotice)
                    text Texts.close
                }
            }
        | _ -> empty ()

let private field
    (labelFor: string)
    (labelText: string)
    (testId: string)
    (inputType: string)
    (placeholder: string)
    (value: string)
    (busy: bool)
    (onEdit: string -> unit)
    : Node =
    div {
        attr.``class`` "email-readings-field"
        label {
            "for" => labelFor
            text labelText
        }
        input {
            attr.id labelFor
            attr.``type`` inputType
            "data-testid" => testId
            "autocomplete" => "off"
            attr.placeholder placeholder
            attr.disabled busy
            attr.value value
            on.input (fun event -> onEdit (string event.Value))
        }
    }

let setupSection (model: EmailReadings.Model) (dispatch: EmailReadings.Message -> unit) : Node =
    let secretLabel =
        if EmailReadings.requiresClientSecret model then Texts.emailReadingClientSecretLabel
        else Texts.emailReadingClientSecretOptionalLabel
    section {
        attr.``class`` "email-readings-setup"
        "data-testid" => "email-readings-setup"
        "aria-label" => Texts.emailReadingSetupHeading
        h3 { text Texts.emailReadingSetupHeading }
        section {
            attr.``class`` "email-readings-disclosure"
            h4 { text Texts.emailReadingScopeTitle }
            ul {
                li { text Texts.emailReadingScopeSendOnly }
                li { text Texts.emailReadingScopeRecipient }
                li { text Texts.emailReadingScopeSeparate }
                li { text Texts.emailReadingScopeRevocationCaveat }
            }
        }
        cond model.Connection <| function
            | EmailReadings.LoadStatus.Unavailable ->
                p {
                    attr.``class`` "error"
                    "role" => "alert"
                    text Texts.emailReadingLoadFailed
                    text Texts.space
                    button {
                        attr.``type`` "button"
                        "data-testid" => "email-readings-retry"
                        on.click (fun _ -> dispatch EmailReadings.Message.LoadConnection)
                        text Texts.retry
                    }
                }
            | _ ->
                concat {
                    cond (EmailReadings.maskedRecipient model) <| function
                        | None -> empty ()
                        | Some masked ->
                            p {
                                attr.``class`` "email-readings-recipient"
                                "data-testid" => "email-readings-recipient-masked"
                                text $"{Texts.emailReadingRecipientMaskedLabel}: {masked}"
                            }
                    cond (EmailReadings.isConnected model) <| function
                        | true ->
                            p {
                                attr.``class`` "email-readings-status"
                                "data-testid" => "email-readings-connected"
                                text Texts.emailReadingConnected
                            }
                        | false ->
                            cond (EmailReadings.isClientConfigured model) <| function
                                | true -> empty ()
                                | false ->
                                    p {
                                        attr.``class`` "email-readings-status"
                                        "data-testid" => "email-readings-not-configured"
                                        text Texts.emailReadingNotConfigured
                                    }
                    form {
                        attr.``class`` "email-readings-form"
                        "novalidate" => true
                        on.submit (fun _ -> dispatch EmailReadings.Message.SubmitClient)
                        "onsubmit:preventDefault" => true
                        h4 { text Texts.emailReadingClientHeading }
                        elt "details" {
                            attr.``class`` "oauth-help"
                            "data-testid" => "email-oauth-help"
                            elt "summary" { text Texts.emailReadingClientHelpSummary }
                            p { attr.``class`` "muted"; text Texts.emailReadingClientHelpIntro }
                            ol {
                                li { text Texts.emailReadingClientHelpStep1 }
                                li { text Texts.emailReadingClientHelpStep2 }
                                li { text Texts.emailReadingClientHelpStep3 }
                                li { text Texts.emailReadingClientHelpStep4 }
                            }
                            p {
                                a {
                                    attr.href Texts.emailReadingClientHelpCredentialsUrl
                                    attr.target "_blank"
                                    attr.rel "noopener noreferrer"
                                    text Texts.emailReadingClientHelpCredentialsLink
                                }
                                text " · "
                                a {
                                    attr.href Texts.emailReadingClientHelpGmailApiUrl
                                    attr.target "_blank"
                                    attr.rel "noopener noreferrer"
                                    text Texts.emailReadingClientHelpGmailApiLink
                                }
                            }
                        }
                        field "email-client-id" Texts.emailReadingClientIdLabel "email-client-id" "text" "" model.ClientDraft.ClientId model.ConnectionBusy (fun value -> dispatch (EmailReadings.Message.EditClientId value))
                        field "email-client-secret" secretLabel "email-client-secret" "password" "" model.ClientDraft.ClientSecret model.ConnectionBusy (fun value -> dispatch (EmailReadings.Message.EditClientSecret value))
                        cond (EmailReadings.retainsExistingClientSecret model) <| function
                            | true ->
                                small {
                                    attr.``class`` "email-readings-hint"
                                    text Texts.emailReadingClientSecretSavedHint
                                }
                            | false -> empty ()
                        field "email-recipient" Texts.emailReadingRecipientLabel "email-recipient-email" "email" Texts.emailReadingRecipientPlaceholder model.ClientDraft.RecipientEmail model.ConnectionBusy (fun value -> dispatch (EmailReadings.Message.EditRecipientEmail value))
                        p {
                            attr.``class`` "email-readings-hint"
                            text Texts.emailReadingRecipientHint
                        }
                        div {
                            attr.``class`` "email-readings-actions"
                            button {
                                attr.``type`` "submit"
                                attr.``class`` "email-readings-save-client"
                                "data-testid" => "email-client-save"
                                attr.disabled model.ConnectionBusy
                                text (if model.ConnectionBusy then Texts.emailReadingSavingClient else Texts.emailReadingSaveClient)
                            }
                            cond (EmailReadings.isClientConfigured model && not (EmailReadings.isConnected model)) <| function
                                | true ->
                                    button {
                                        attr.``type`` "button"
                                        attr.``class`` "email-readings-connect summary-primary"
                                        "data-testid" => "email-connect"
                                        attr.disabled model.ConnectionBusy
                                        on.click (fun _ -> dispatch EmailReadings.Message.StartConnect)
                                        text (if model.ConnectionBusy then Texts.emailReadingConnecting else Texts.emailReadingConnect)
                                    }
                                | false -> empty ()
                            cond (EmailReadings.isConnected model || EmailReadings.isClientConfigured model) <| function
                                | true ->
                                    button {
                                        attr.``type`` "button"
                                        attr.``class`` "email-readings-disconnect"
                                        "data-testid" => "email-disconnect"
                                        attr.disabled model.ConnectionBusy
                                        on.click (fun _ -> dispatch EmailReadings.Message.RequestDisconnect)
                                        text (if model.ConnectionBusy then Texts.emailReadingDisconnecting else Texts.emailReadingDisconnect)
                                    }
                                | false -> empty ()
                        }
                    }
                    cond model.ConfirmingDisconnect <| function
                        | false -> empty ()
                        | true ->
                            div {
                                attr.``class`` "email-readings-disconnect-confirm"
                                "data-testid" => "email-disconnect-confirm"
                                "role" => "alertdialog"
                                "aria-label" => Texts.emailReadingDisconnectConfirm
                                p { text Texts.emailReadingDisconnectConfirm }
                                p { text Texts.emailReadingDisconnectNote }
                                div {
                                    attr.``class`` "email-readings-actions"
                                    button {
                                        attr.``type`` "button"
                                        attr.``class`` "email-disconnect-confirm-action"
                                        "data-testid" => "email-disconnect-confirm-action"
                                        attr.disabled model.ConnectionBusy
                                        on.click (fun _ -> dispatch EmailReadings.Message.ConfirmDisconnect)
                                        text Texts.emailReadingDisconnectConfirmAction
                                    }
                                    button {
                                        attr.``type`` "button"
                                        attr.``class`` "email-disconnect-cancel"
                                        "data-testid" => "email-disconnect-cancel"
                                        attr.disabled model.ConnectionBusy
                                        on.click (fun _ -> dispatch EmailReadings.Message.CancelDisconnect)
                                        text Texts.emailReadingCancelDisconnect
                                    }
                                }
                            }
                }
    }

let private sendConfirmation (model: EmailReadings.Model) (dispatch: EmailReadings.Message -> unit) : Node =
    cond model.Send <| function
        | EmailReadings.SendState.AwaitingCloudConfirmation preview ->
            div {
                attr.``class`` "email-readings-confirmation"
                "data-testid" => "email-send-confirmation"
                "role" => "alertdialog"
                "aria-label" => Texts.emailReadingSendConfirmTitle
                h3 { text Texts.emailReadingSendConfirmTitle }
                p { text (Texts.emailReadingSendConfirmBody preview.ProviderLabel preview.ServiceHost preview.Model) }
                p {
                    attr.``class`` "email-readings-confirmation-sources-heading"
                    text Texts.emailReadingSendConfirmSources
                }
                ul {
                    attr.``class`` "email-readings-confirmation-sources"
                    "data-testid" => "email-send-confirmation-sources"
                    forEach preview.Sources <| fun source ->
                        li {
                            attr.``class`` "email-readings-confirmation-source"
                            "data-testid" => "email-send-confirmation-source"
                            text source.FileName
                        }
                }
                cond preview.RecipientMasked <| function
                    | None -> empty ()
                    | Some masked ->
                        p {
                            attr.``class`` "email-readings-confirmation-recipient"
                            "data-testid" => "email-send-confirmation-recipient"
                            text $"{Texts.emailReadingSendConfirmRecipient}: {masked}"
                        }
                p {
                    attr.``class`` "email-readings-confirmation-privacy"
                    text Texts.emailReadingSendConfirmPrivacyNote
                }
                div {
                    attr.``class`` "email-readings-actions"
                    button {
                        attr.``type`` "button"
                        attr.``class`` "email-send-confirm summary-primary"
                        "data-testid" => "email-send-confirm"
                        attr.disabled (EmailReadings.isBusy model)
                        on.click (fun _ -> dispatch EmailReadings.Message.ConfirmSend)
                        text Texts.emailReadingSendConfirmAction
                    }
                    button {
                        attr.``type`` "button"
                        attr.``class`` "email-send-cancel"
                        "data-testid" => "email-send-cancel"
                        attr.disabled (EmailReadings.isBusy model)
                        on.click (fun _ -> dispatch EmailReadings.Message.CancelSendConfirmation)
                        text Texts.emailReadingSendCancel
                    }
                }
            }
        | _ -> empty ()

let private sendOutcome (model: EmailReadings.Model) (dispatch: EmailReadings.Message -> unit) : Node =
    match model.Send with
    | EmailReadings.SendState.Accepted _ ->
        div {
            attr.``class`` "email-readings-outcome email-readings-accepted"
            "data-testid" => "email-send-accepted"
            "role" => "status"
            p { text Texts.emailReadingAccepted }
            button {
                attr.``type`` "button"
                "data-testid" => "email-send-dismiss"
                on.click (fun _ -> dispatch EmailReadings.Message.DismissSendOutcome)
                text Texts.emailReadingOutcomeDismiss
            }
        }
    | EmailReadings.SendState.Uncertain _ ->
        div {
            attr.``class`` "email-readings-outcome email-readings-uncertain"
            "data-testid" => "email-send-uncertain"
            "role" => "alert"
            p { text Texts.emailReadingUncertain }
            button {
                attr.``type`` "button"
                "data-testid" => "email-send-dismiss"
                on.click (fun _ -> dispatch EmailReadings.Message.DismissSendOutcome)
                text Texts.emailReadingOutcomeDismiss
            }
        }
    | EmailReadings.SendState.Failed(message, _) ->
        div {
            attr.``class`` "email-readings-outcome email-readings-failed"
            "data-testid" => "email-send-failed"
            "role" => "alert"
            p { text message }
            button {
                attr.``type`` "button"
                "data-testid" => "email-send-dismiss"
                on.click (fun _ -> dispatch EmailReadings.Message.DismissSendOutcome)
                text Texts.emailReadingOutcomeDismiss
            }
        }
    | EmailReadings.SendState.Sending ->
        p {
            attr.``class`` "email-readings-sending"
            "data-testid" => "email-send-sending"
            "role" => "status"
            text Texts.emailReadingSending
            text Texts.space
            button {
                attr.``type`` "button"
                "data-testid" => "email-send-cancel-in-flight"
                on.click (fun _ -> dispatch EmailReadings.Message.CancelInFlightSend)
                text Texts.cancel
            }
        }
    | EmailReadings.SendState.Idle
    | EmailReadings.SendState.AwaitingCloudConfirmation _ -> empty ()

let private sendSection (model: EmailReadings.Model) (dispatch: EmailReadings.Message -> unit) : Node =
    let canSend =
        model.ActiveProjectId.IsSome
        && EmailReadings.isConnected model
        && model.Send = EmailReadings.SendState.Idle
        && not (EmailReadings.isBusy model)
    section {
        attr.``class`` "email-readings-send settings-card"
        "data-testid" => "email-readings-send"
        "aria-label" => "Envio rápido"
        h3 { text "Envio rápido" }
        p { attr.``class`` "email-readings-hint"; text "Gere uma leitura focada no seu projeto atual e envie em PDF para o e-mail configurado." }
        div {
            attr.``class`` "email-readings-actions"
            button {
                attr.``type`` "button"
                attr.``class`` "email-send summary-primary"
                "data-testid" => "email-send"
                attr.disabled (not canSend)
                on.click (fun _ -> dispatch EmailReadings.Message.SubmitSend)
                text (if model.Send = EmailReadings.SendState.Sending then Texts.emailReadingSending else Texts.emailReadingSend)
            }
        }
        sendConfirmation model dispatch
        sendOutcome model dispatch
    }

/// The next local fire of an enabled daily schedule, as wall-clock text in
/// the schedule's own timezone: today at `HH:MM` when that instant is still
/// ahead today and the schedule has not already fired today, otherwise
/// tomorrow at `HH:MM`. Unknown zones (or a DST-invalid wall time) fall back
/// to the stored `HH:MM` plus timezone instead of failing the render; the
/// server scheduler remains the authority on the actual fire.
let private nextFireText (schedule: EmailReadings.ScheduleState) : string option =
    match schedule.Enabled, schedule.TimeOfDay, schedule.TimezoneId with
    | true, Some timeOfDay, Some timezoneId ->
        let fallback = $"{timeOfDay} ({timezoneId})"
        let parsed =
            match timeOfDay.Split(':') with
            | [| hours; minutes |] ->
                match Int32.TryParse hours, Int32.TryParse minutes with
                | (true, h), (true, m) when h >= 0 && h <= 23 && m >= 0 && m <= 59 -> Some(h, m)
                | _ -> None
            | _ -> None
        match parsed with
        | None -> Some fallback
        | Some (hours, minutes) ->
            try
                let zone = TimeZoneInfo.FindSystemTimeZoneById(timezoneId)
                let localNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone)
                let today = localNow.Date.AddHours(float hours).AddMinutes(float minutes)
                let todayText = today.ToString("yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture)
                let candidate =
                    if today > localNow && schedule.LastFiredLocalDate <> Some todayText then today
                    else today.AddDays(1.0)
                if zone.IsInvalidTime(candidate) then Some fallback
                else
                    let formatted = candidate.ToString("dd/MM/yyyy HH:mm", Globalization.CultureInfo.InvariantCulture)
                    Some $"{formatted} ({timezoneId})"
            with _ -> Some fallback
    | _ -> None

let private scheduleSection (model: EmailReadings.Model) (dispatch: EmailReadings.Message -> unit) : Node =
    section {
        attr.``class`` "email-readings-schedule settings-card"
        "data-testid" => "email-readings-schedule"
        "aria-label" => Texts.emailReadingScheduleTitle
        h3 { text Texts.emailReadingScheduleTitle }
        p {
            attr.``class`` "email-readings-hint"
            text Texts.emailReadingScheduleSkipMissed
        }
        cond model.Schedule <| function
            | None -> empty ()
            | Some schedule ->
                div {
                    attr.``class`` "email-readings-schedule-status"
                    "data-testid" => "email-readings-schedule-status"
                    cond schedule.Enabled <| function
                        | true ->
                            cond schedule.TimeOfDay <| function
                                | None -> empty ()
                                | Some timeOfDay ->
                                    p {
                                        attr.``class`` "email-readings-hint"
                                        text $"{Texts.emailReadingScheduleEnabled}: {timeOfDay}"
                                    }
                        | false -> empty ()
                    cond (nextFireText schedule) <| function
                        | None -> empty ()
                        | Some whenText ->
                            p {
                                attr.``class`` "email-readings-hint"
                                "data-testid" => "email-readings-schedule-next-fire"
                                text (Texts.emailReadingScheduleNextFire whenText)
                            }
                    cond schedule.LastFiredLocalDate <| function
                        | None -> empty ()
                        | Some date ->
                            p {
                                attr.``class`` "email-readings-hint"
                                "data-testid" => "email-readings-schedule-last-fired"
                                text (Texts.emailReadingScheduleLastFired date)
                            }
                    cond schedule.LastSkipReason <| function
                        | None -> empty ()
                        | Some _ ->
                            p {
                                attr.``class`` "email-readings-schedule-skip"
                                "data-testid" => "email-readings-schedule-skip-reason"
                                text $"{Texts.emailReadingScheduleSkipReasonLabel}: {EmailReadings.skipReasonText schedule.LastSkipReason}"
                            }
                }
        cond model.LoadingSchedule <| function
            | false -> empty ()
            | true ->
                p {
                    attr.``class`` "email-readings-loading"
                    "role" => "status"
                    text Texts.emailReadingDeliveriesLoading
                }
        form {
            attr.``class`` "email-readings-schedule-form"
            "novalidate" => true
            on.submit (fun _ -> dispatch EmailReadings.Message.SubmitSchedule)
            "onsubmit:preventDefault" => true
            let scheduleBusy = model.SavingSchedule || model.LoadingSchedule
            div {
                attr.``class`` "email-readings-checkbox-row"
                input {
                    attr.id "email-schedule-enabled"
                    attr.``type`` "checkbox"
                    "data-testid" => "email-schedule-enabled"
                    attr.``checked`` model.ScheduleDraft.Enabled
                    attr.disabled scheduleBusy
                    on.change (fun event -> dispatch (EmailReadings.Message.EditScheduleEnabled (event.Value :?> bool)))
                }
                label {
                    "for" => "email-schedule-enabled"
                    text Texts.emailReadingScheduleEnableLabel
                }
            }
            field "email-schedule-time" Texts.emailReadingScheduleTimeLabel "email-schedule-time" "text" Texts.emailReadingScheduleTimePlaceholder model.ScheduleDraft.TimeOfDay scheduleBusy (fun value -> dispatch (EmailReadings.Message.EditScheduleTimeOfDay value))
            let gmtOptions =
                [ "Etc/GMT+12", "GMT-12:00"
                  "Etc/GMT+11", "GMT-11:00"
                  "Etc/GMT+10", "GMT-10:00"
                  "Etc/GMT+9", "GMT-09:00"
                  "Etc/GMT+8", "GMT-08:00"
                  "Etc/GMT+7", "GMT-07:00"
                  "Etc/GMT+6", "GMT-06:00"
                  "Etc/GMT+5", "GMT-05:00"
                  "Etc/GMT+4", "GMT-04:00"
                  "Etc/GMT+3", "GMT-03:00 (Brasília)"
                  "Etc/GMT+2", "GMT-02:00"
                  "Etc/GMT+1", "GMT-01:00"
                  "Etc/GMT", "GMT+00:00 (UTC)"
                  "Etc/GMT-1", "GMT+01:00"
                  "Etc/GMT-2", "GMT+02:00"
                  "Etc/GMT-3", "GMT+03:00"
                  "Etc/GMT-4", "GMT+04:00"
                  "Etc/GMT-5", "GMT+05:00"
                  "Etc/GMT-6", "GMT+06:00"
                  "Etc/GMT-7", "GMT+07:00"
                  "Etc/GMT-8", "GMT+08:00"
                  "Etc/GMT-9", "GMT+09:00"
                  "Etc/GMT-10", "GMT+10:00"
                  "Etc/GMT-11", "GMT+11:00"
                  "Etc/GMT-12", "GMT+12:00"
                  "Etc/GMT-13", "GMT+13:00"
                  "Etc/GMT-14", "GMT+14:00" ]
            let currentTz =
                if String.IsNullOrWhiteSpace model.ScheduleDraft.TimezoneId then "Etc/GMT+3"
                else model.ScheduleDraft.TimezoneId
            let options =
                if not (String.IsNullOrWhiteSpace currentTz)
                   && not (gmtOptions |> List.exists (fun (id, _) -> id = currentTz)) then
                    (currentTz, currentTz) :: gmtOptions
                else gmtOptions
            div {
                attr.``class`` "email-readings-field"
                label {
                    "for" => "email-schedule-timezone"
                    text Texts.emailReadingScheduleTimezoneLabel
                }
                select {
                    attr.id "email-schedule-timezone"
                    "data-testid" => "email-schedule-timezone"
                    attr.value currentTz
                    attr.disabled scheduleBusy
                    on.change (fun event -> dispatch (EmailReadings.Message.EditScheduleTimezone (string event.Value)))
                    forEach options (fun (id, labelText) ->
                        option {
                            attr.value id
                            attr.selected (id = currentTz)
                            text labelText
                        })
                }
            }
            cond model.ScheduleError <| function
                | None -> empty ()
                | Some problem ->
                    p {
                        attr.``class`` "error"
                        "role" => "alert"
                        "data-testid" => "email-readings-schedule-error"
                        text problem
                    }
            div {
                attr.``class`` "email-readings-actions"
                button {
                    attr.``type`` "submit"
                    attr.``class`` "email-readings-schedule-save"
                    "data-testid" => "email-schedule-save"
                    attr.disabled scheduleBusy
                    text (if model.SavingSchedule then Texts.emailReadingScheduleSaving else Texts.emailReadingScheduleSave)
                }
                cond model.Schedule <| function
                    | None -> empty ()
                    | Some _ ->
                        button {
                            attr.``type`` "button"
                            attr.``class`` "email-readings-schedule-delete"
                            "data-testid" => "email-schedule-delete"
                            attr.disabled model.SavingSchedule
                            on.click (fun _ -> dispatch EmailReadings.Message.DeleteSchedule)
                            text Texts.emailReadingScheduleDelete
                        }
                cond model.Schedule <| function
                    | Some schedule when schedule.Enabled ->
                        p {
                            attr.``class`` "email-readings-schedule-saved"
                            "data-testid" => "email-readings-schedule-saved"
                            "role" => "status"
                            text Texts.emailReadingScheduleSaved
                        }
                    | _ -> empty ()
            }
        }
        cond model.PendingRecurringConfirmation <| function
            | None -> empty ()
            | Some preview ->
                div {
                    attr.``class`` "modal-backdrop"
                    div {
                        attr.``class`` "email-readings-confirmation modal-dialog"
                        "data-testid" => "email-recurring-confirmation"
                        "role" => "alertdialog"
                        "aria-modal" => "true"
                        "aria-label" => Texts.emailReadingScheduleRecurringTitle
                        h3 { text Texts.emailReadingScheduleRecurringTitle }
                        p { text (Texts.emailReadingScheduleRecurringBody preview.ProviderLabel preview.ServiceHost preview.Model) }
                        div {
                            attr.``class`` "email-readings-actions modal-actions"
                            button {
                                attr.``type`` "button"
                                attr.``class`` "email-recurring-cancel"
                                "data-testid" => "email-recurring-cancel"
                                attr.disabled model.SavingSchedule
                                on.click (fun _ -> dispatch EmailReadings.Message.CancelRecurringConfirmation)
                                text Texts.emailReadingScheduleRecurringCancel
                            }
                            button {
                                attr.``type`` "button"
                                attr.``class`` "email-recurring-confirm summary-primary"
                                "data-testid" => "email-recurring-confirm"
                                attr.disabled model.SavingSchedule
                                on.click (fun _ -> dispatch EmailReadings.Message.ConfirmRecurringAi)
                                text Texts.emailReadingScheduleRecurringConfirmAction
                            }
                        }
                    }
                }
    }

let private deliveryNode (model: EmailReadings.Model) (dispatch: EmailReadings.Message -> unit) (delivery: EmailReadings.SendDelivery) : Node =
    let statusClass =
        match delivery.Status with
        | LexScholar.Domain.DeliveryStatus.Accepted -> "email-delivery-status-accepted"
        | LexScholar.Domain.DeliveryStatus.Uncertain -> "email-delivery-status-uncertain"
        | LexScholar.Domain.DeliveryStatus.Failed -> "email-delivery-status-failed"
    li {
        attr.``class`` "email-reading-delivery"
        "data-testid" => "email-delivery"
        span {
            attr.``class`` $"email-reading-delivery-status {statusClass}"
            "data-testid" => "email-delivery-status"
            text (EmailReadings.deliveryStatusText delivery.Status)
        }
        span {
            attr.``class`` "email-reading-delivery-trigger"
            text (EmailReadings.deliveryTriggerText delivery.Trigger)
        }
        span {
            attr.``class`` "email-reading-delivery-attempted"
            text $"{Texts.emailReadingDeliveryAttemptedAt}: {Texts.dateTime delivery.AttemptedUtc}"
        }
        span {
            attr.``class`` "email-reading-delivery-recipient"
            "data-testid" => "email-delivery-recipient"
            text $"{Texts.emailReadingRecipientMaskedLabel}: {delivery.RecipientMasked}"
        }
        span {
            attr.``class`` "email-reading-delivery-sources"
            text (Texts.emailReadingDeliverySourceCount delivery.SourceDocumentCount)
        }
        cond (match delivery.ProviderLabel, delivery.ServiceHost, delivery.Model with
              | Some label, Some host, Some model -> Some (Texts.emailReadingDeliveryProvenance label host model)
              | _ -> None) <| function
            | None -> empty ()
            | Some provenance ->
                span {
                    attr.``class`` "email-reading-delivery-provenance"
                    "data-testid" => "email-delivery-provenance"
                    text provenance
                }
        cond delivery.GmailMessageId <| function
            | None -> empty ()
            | Some messageId ->
                span {
                    attr.``class`` "email-reading-delivery-gmail-id"
                    "data-testid" => "email-delivery-gmail-id"
                    text (Texts.emailReadingDeliveryGmailMessageId messageId)
                }
        cond (String.IsNullOrEmpty (FailureTexts.emailDeliveryErrorCode delivery.ErrorCode)) <| function
            | true -> empty ()
            | false ->
                span {
                    attr.``class`` "email-reading-delivery-error"
                    "data-testid" => "email-delivery-error"
                    text (FailureTexts.emailDeliveryErrorCode delivery.ErrorCode)
                }
        cond (model.ConfirmingDeleteDeliveryId = Some delivery.Id) <| function
            | false ->
                button {
                    attr.``type`` "button"
                    attr.``class`` "email-delivery-delete"
                    "data-testid" => "email-delivery-delete"
                    attr.disabled (model.DeletingDeliveryId = Some delivery.Id)
                    on.click (fun _ -> dispatch (EmailReadings.Message.RequestDeleteDelivery delivery.Id))
                    text (if model.DeletingDeliveryId = Some delivery.Id then Texts.emailReadingDeliveryDeleting else Texts.emailReadingDeliveryDelete)
                }
            | true ->
                div {
                    attr.``class`` "email-readings-delete-confirm"
                    "data-testid" => "email-delivery-delete-confirm"
                    "role" => "alertdialog"
                    "aria-label" => Texts.emailReadingDeliveryDeleteConfirm
                    p { text Texts.emailReadingDeliveryDeleteConfirm }
                    div {
                        attr.``class`` "email-readings-actions"
                        button {
                            attr.``type`` "button"
                            attr.``class`` "email-delivery-delete-confirm-action"
                            "data-testid" => "email-delivery-delete-confirm-action"
                            attr.disabled (model.DeletingDeliveryId = Some delivery.Id)
                            on.click (fun _ -> dispatch EmailReadings.Message.ConfirmDeleteDelivery)
                            text Texts.emailReadingDeliveryDeleteConfirmAction
                        }
                        button {
                            attr.``type`` "button"
                            attr.``class`` "email-delivery-delete-cancel"
                            "data-testid" => "email-delivery-delete-cancel"
                            attr.disabled (model.DeletingDeliveryId = Some delivery.Id)
                            on.click (fun _ -> dispatch EmailReadings.Message.CancelDeleteDelivery)
                            text Texts.emailReadingDeliveryDeleteCancel
                        }
                    }
                }
    }

let private deliveriesSection (model: EmailReadings.Model) (dispatch: EmailReadings.Message -> unit) : Node =
    section {
        attr.``class`` "email-readings-deliveries settings-card"
        "data-testid" => "email-readings-deliveries"
        "aria-label" => Texts.emailReadingDeliveriesTitle
        h3 { text Texts.emailReadingDeliveriesTitle }
        cond model.DeliveryError <| function
            | None -> empty ()
            | Some problem ->
                p {
                    attr.``class`` "error"
                    "role" => "alert"
                    "data-testid" => "email-readings-deliveries-error"
                    text problem
                }
        cond model.LoadingDeliveries <| function
            | false -> empty ()
            | true ->
                p {
                    attr.``class`` "email-readings-loading"
                    "role" => "status"
                    text Texts.emailReadingDeliveriesLoading
                }
        cond (not model.LoadingDeliveries && model.Deliveries.IsEmpty) <| function
            | false -> empty ()
            | true ->
                p {
                    attr.``class`` "email-readings-empty"
                    "data-testid" => "email-deliveries-empty"
                    text Texts.emailReadingDeliveriesEmpty
                }
        cond model.Deliveries.IsEmpty <| function
            | true -> empty ()
            | false ->
                ul {
                    attr.``class`` "email-readings-deliveries-list"
                    "data-testid" => "email-deliveries"
                    forEach model.Deliveries (deliveryNode model dispatch)
                }
    }

/// The Leituras por e-mail main workspace: connection status link, on-demand send
/// with cloud confirmation, daily schedule controls, and delivery history.
let mainView
    (model: EmailReadings.Model)
    (dispatch: EmailReadings.Message -> unit)
    (openGoogleAccount: unit -> unit)
    : Node =
    section {
        attr.``class`` "email-readings-view"
        "data-testid" => "email-readings-view"
        "aria-label" => Texts.emailReadingTitle
        div {
            attr.``class`` "email-readings-header"
            h2 { text Texts.emailReadingTitle }
            button {
                attr.``type`` "button"
                attr.``class`` "email-readings-refresh"
                "data-testid" => "email-readings-refresh"
                attr.disabled (model.LoadingSchedule || model.LoadingDeliveries)
                on.click (fun _ -> dispatch EmailReadings.Message.Refresh)
                text Texts.refresh
            }
        }
        noticeNode model dispatch
        div {
            attr.``class`` "settings-inline-status"
            cond (EmailReadings.isConnected model) <| function
                | true ->
                    concat {
                        span { attr.``class`` "status-pill status-pill-ok"; text Texts.emailReadingConnected }
                        cond (EmailReadings.maskedRecipient model) <| function
                            | Some masked -> span { attr.``class`` "muted"; text masked }
                            | None -> empty ()
                        button {
                            attr.``type`` "button"
                            attr.``class`` "ghost-button"
                            on.click (fun _ -> openGoogleAccount ())
                            text "Gerenciar Conta Google"
                        }
                    }
                | false ->
                    concat {
                        span { attr.``class`` "status-pill status-pill-off"; text "Gmail não conectado" }
                        span { attr.``class`` "muted"; text "Configure sua conta Google em um único lugar para enviar leituras." }
                        button {
                            attr.``type`` "button"
                            attr.``class`` "summary-primary"
                            "data-testid" => "email-open-google-account"
                            on.click (fun _ -> openGoogleAccount ())
                            text "Configurar Conta Google"
                        }
                    }
        }
        sendSection model dispatch
        scheduleSection model dispatch
        deliveriesSection model dispatch
    }
