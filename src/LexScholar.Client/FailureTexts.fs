module LexScholar.Client.FailureTexts

let deletion () = Texts.deletionFailure

let export = function
    | Library.EmptyExport -> Texts.emptyExport
    | Library.ExportDocumentUnavailable name -> Texts.exportUnavailable name
    | Library.ExportRequestFailed -> Texts.exportFailed

let library = function
    | Library.NotAPdf -> Texts.notPdf
    | Library.CorruptPdf -> Texts.corruptPdf
    | Library.EncryptedPdf -> Texts.encryptedPdf
    | Library.TooLarge -> Texts.tooLarge
    | Library.TooManyPages -> Texts.tooManyPages
    | Library.DuplicateAssociation -> Texts.duplicateAssociation
    | Library.InvalidRole -> Texts.invalidRole
    | Library.NotFound -> Texts.missingProjectOrDocument
    | Library.DocumentNotFound -> Texts.missingDocument
    | Library.RequestFailed -> Texts.genericFailure

let project = function
    | Projects.InvalidName -> Texts.invalidProjectName
    | Projects.DuplicateName -> Texts.duplicateProjectName
    | Projects.NotFound -> Texts.missingProject
    | Projects.RequestFailed -> Texts.genericFailure

let invalidPageSelection (reason: string) = Texts.invalidPageSelection reason

let pageSelectionError = function
    | LexScholar.Domain.PageSelectionError.EmptySelection -> Texts.pageSelectionErrorEmpty
    | LexScholar.Domain.PageSelectionError.TooManySelectedPages _ -> Texts.pageSelectionErrorTooMany
    | LexScholar.Domain.PageSelectionError.PageOutOfRange(page, totalPages) -> Texts.pageSelectionErrorOutOfRange page totalPages
    | LexScholar.Domain.PageSelectionError.InvalidSyntax -> Texts.pageSelectionErrorInvalidFormat

let summary = function
    | Summary.Unavailable -> Texts.summaryUnavailable
    | Summary.NoText -> Texts.summaryNoText
    | Summary.NotEnoughText -> Texts.summaryNotEnoughText
    | Summary.TooManyPages -> Texts.summaryTooManyPages
    | Summary.NotConfigured -> Texts.summaryNotConfigured
    | Summary.RateLimited -> Texts.summaryRateLimited
    | Summary.ProviderChanged -> Texts.summaryProviderChanged
    | Summary.InvalidPageSelection reason -> invalidPageSelection reason
    | Summary.ServiceFailed _ | Summary.RequestFailed | Summary.ConfirmationRequired _ -> Texts.genericFailure

let summaryCode = function
    | "summary_not_configured" -> Texts.summaryNotConfigured
    | "rate_limited" -> Texts.summaryRateLimited
    | "provider_changed" -> Texts.summaryProviderChanged
    | _ -> Texts.genericFailure

let providerProblem = function
    | SummaryProvider.UnknownProvider -> Texts.providerUnknown
    | SummaryProvider.MissingModel -> Texts.providerMissingModel
    | SummaryProvider.InvalidModel -> Texts.providerInvalidModel
    | SummaryProvider.MissingApiKey -> Texts.providerMissingApiKey
    | SummaryProvider.InvalidApiKey -> Texts.providerInvalidApiKey
    | SummaryProvider.MissingEndpoint -> Texts.providerMissingEndpoint
    | SummaryProvider.InvalidEndpoint -> Texts.providerInvalidEndpoint
    | SummaryProvider.InsecureRemoteEndpoint -> Texts.providerInsecureRemoteEndpoint
    | SummaryProvider.RequestTooLarge -> Texts.providerRequestTooLarge
    | SummaryProvider.RequestFailed -> Texts.genericFailure

let providerNotice = function
    | SummaryProvider.Saved label -> Texts.providerSaved label
    | SummaryProvider.Removed -> Texts.providerRemoved
    | SummaryProvider.LoadFailed -> Texts.providerLoadFailed
    | SummaryProvider.RemoveFailed -> Texts.providerRemoveFailed
    | SummaryProvider.ValidationFailed problem -> providerProblem problem

let googleClientProblem = function
    | GoogleDocs.ClientProblem.MissingClientId -> Texts.googleDocsClientMissingId
    | GoogleDocs.ClientProblem.InvalidClientId -> Texts.googleDocsClientInvalidId
    | GoogleDocs.ClientProblem.MissingClientSecret -> Texts.googleDocsClientMissingSecret
    | GoogleDocs.ClientProblem.InvalidClientSecret -> Texts.googleDocsClientInvalidSecret
    | GoogleDocs.ClientProblem.RequestTooLarge -> Texts.googleDocsClientRequestTooLarge
    | GoogleDocs.ClientProblem.RequestFailed -> Texts.genericFailure

let googleConnectionNotice = function
    | GoogleDocs.ConnectionNotice.ClientSaved -> Texts.googleDocsClientSaved
    | GoogleDocs.ConnectionNotice.ReturnConnected -> Texts.googleDocsReturnConnected
    | GoogleDocs.ConnectionNotice.ReturnDenied -> Texts.googleDocsReturnDenied
    | GoogleDocs.ConnectionNotice.ReturnFailed -> Texts.googleDocsReturnFailed
    | GoogleDocs.ConnectionNotice.Disconnected true -> Texts.googleDocsDisconnectedRevoked
    | GoogleDocs.ConnectionNotice.Disconnected false -> Texts.googleDocsDisconnectedUnconfirmed
    | GoogleDocs.ConnectionNotice.ConnectFailed -> Texts.googleDocsConnectFailed
    | GoogleDocs.ConnectionNotice.DisconnectFailed -> Texts.googleDocsDisconnectFailed
    | GoogleDocs.ConnectionNotice.LoadFailed -> Texts.googleDocsLoadFailed
    | GoogleDocs.ConnectionNotice.ClientValidationFailed problem -> googleClientProblem problem

let googleLinkProblem = function
    | GoogleDocs.LinkProblem.EmptyUrl -> Texts.googleDocsLinkEmpty
    | GoogleDocs.LinkProblem.UnsupportedUrl -> Texts.googleDocsLinkUnsupported
    | GoogleDocs.LinkProblem.InvalidDocumentId -> Texts.googleDocsLinkInvalidId
    | GoogleDocs.LinkProblem.ProjectNotFound -> Texts.missingProject
    | GoogleDocs.LinkProblem.RequestTooLarge -> Texts.googleDocsLinkRequestTooLarge
    | GoogleDocs.LinkProblem.RequestFailed -> Texts.genericFailure

let googleReadProblem = function
    | GoogleDocs.ReadProblem.NotLinked -> Texts.googleDocsErrorNotLinked
    | GoogleDocs.ReadProblem.NotConnected -> Texts.googleDocsErrorNotConnected
    | GoogleDocs.ReadProblem.AuthorizationExpired -> Texts.googleDocsErrorAuthExpired
    | GoogleDocs.ReadProblem.AccessDenied -> Texts.googleDocsErrorAccessDenied
    | GoogleDocs.ReadProblem.DocumentNotFound -> Texts.googleDocsErrorDocNotFound
    | GoogleDocs.ReadProblem.UnsupportedDocument -> Texts.googleDocsErrorUnsupportedDoc
    | GoogleDocs.ReadProblem.RateLimited -> Texts.googleDocsErrorRateLimited
    | GoogleDocs.ReadProblem.Disconnected -> Texts.googleDocsErrorDisconnected
    | GoogleDocs.ReadProblem.Unreachable -> Texts.googleDocsErrorUnreachable
    | GoogleDocs.ReadProblem.RequestFailed -> Texts.genericFailure

let retrievalProblem = function
    | Retrieval.RetrievalProblem.InvalidQuery "empty_query" -> Texts.retrievalErrorEmptyQuery
    | Retrieval.RetrievalProblem.InvalidQuery "query_too_long" -> Texts.retrievalErrorQueryTooLong
    | Retrieval.RetrievalProblem.InvalidQuery "no_searchable_terms" -> Texts.retrievalErrorNoSearchableTerms
    | Retrieval.RetrievalProblem.InvalidQuery "too_many_clauses" -> Texts.retrievalErrorTooManyClauses
    | Retrieval.RetrievalProblem.InvalidQuery _ -> Texts.retrievalErrorNoSearchableTerms
    | Retrieval.RetrievalProblem.InvalidScope -> Texts.retrievalErrorInvalidScope
    | Retrieval.RetrievalProblem.InvalidPagination -> Texts.retrievalErrorInvalidPagination
    | Retrieval.RetrievalProblem.ProjectNotFound -> Texts.retrievalErrorProjectNotFound
    | Retrieval.RetrievalProblem.DocumentNotFound -> Texts.retrievalErrorDocumentNotFound
    | Retrieval.RetrievalProblem.Transport -> Texts.retrievalErrorTransport

let retrievalIndexError = function
    | "document_unavailable" -> Texts.retrievalDocIndexFailedUnavailable
    | _ -> Texts.retrievalDocIndexFailed

let notebookValidationError (error: LexScholar.Domain.NoteValidationError) : string =
    Texts.notebookValidationError error

let notebookProblem = function
    | Notebook.Problem.InvalidNote error -> notebookValidationError error
    | Notebook.Problem.ProjectNotFound -> Texts.missingProject
    | Notebook.Problem.NoteNotFound -> Texts.notebookErrorNoteNotFound
    | Notebook.Problem.Transport -> Texts.notebookErrorTransport

let questionsValidationError (error: LexScholar.Domain.QuestionValidationError) : string =
    Texts.questionsValidationError error

/// Maps a Q&A HTTP problem `code` (and optional contract `reason`) to the
/// Brazilian Portuguese message the App seam puts in `Questions.Model.Error`
/// / an `AskOutcome.Failed`. Unrecognized codes degrade to the generic text.
let questionsCode (code: string) (reason: string option) : string =
    match code, reason with
    | "invalid_question", Some "blank_question" -> Texts.questionsErrorBlank
    | "invalid_question", Some "question_too_long" -> Texts.questionsErrorTooLong
    | "invalid_question", Some "invalid_question_character" -> Texts.questionsErrorInvalidCharacter
    | "invalid_question", _ -> Texts.questionsErrorBlank
    | "invalid_scope", _ -> Texts.questionsErrorInvalidScope
    | "project_not_found", _ -> Texts.missingProject
    | "document_not_found", _ -> Texts.missingDocument
    | "qa_entry_not_found", _ -> Texts.questionsErrorNotFound
    | "summary_not_configured", _ -> Texts.questionsErrorProviderNotConfigured
    | "rate_limited", _ -> Texts.questionsErrorRateLimited
    | "provider_changed", _ -> Texts.questionsErrorProviderChanged
    | _, _ -> Texts.questionsErrorTransport

let questionsCitationStatusText (status: Questions.QaCitationStatus) : string =
    Questions.citationStatusText status

let emailClientProblem = function
    | EmailReadings.ClientProblem.MissingClientId -> Texts.emailReadingClientMissingId
    | EmailReadings.ClientProblem.InvalidClientId -> Texts.emailReadingClientInvalidId
    | EmailReadings.ClientProblem.MissingClientSecret -> Texts.emailReadingClientMissingSecret
    | EmailReadings.ClientProblem.InvalidClientSecret -> Texts.emailReadingClientInvalidSecret
    | EmailReadings.ClientProblem.BlankRecipient -> Texts.emailReadingRecipientBlank
    | EmailReadings.ClientProblem.RecipientTooLong -> Texts.emailReadingRecipientTooLong
    | EmailReadings.ClientProblem.InvalidRecipient -> Texts.emailReadingRecipientInvalid
    | EmailReadings.ClientProblem.RequestTooLarge -> Texts.emailReadingErrorPayloadTooLarge
    | EmailReadings.ClientProblem.RequestFailed -> Texts.genericFailure

let emailConnectionNotice = function
    | EmailReadings.ConnectionNotice.ClientSaved -> Texts.emailReadingClientSaved
    | EmailReadings.ConnectionNotice.ReturnConnected -> Texts.emailReadingReturnConnected
    | EmailReadings.ConnectionNotice.ReturnDenied -> Texts.emailReadingReturnDenied
    | EmailReadings.ConnectionNotice.ReturnFailed -> Texts.emailReadingReturnFailed
    | EmailReadings.ConnectionNotice.Disconnected(true, _) -> Texts.emailReadingDisconnectedRevoked
    | EmailReadings.ConnectionNotice.Disconnected(false, _) -> Texts.emailReadingDisconnectedUnconfirmed
    | EmailReadings.ConnectionNotice.ConnectFailed -> Texts.emailReadingConnectFailed
    | EmailReadings.ConnectionNotice.DisconnectFailed -> Texts.emailReadingDisconnectFailed
    | EmailReadings.ConnectionNotice.LoadFailed -> Texts.emailReadingLoadFailed
    | EmailReadings.ConnectionNotice.ClientValidationFailed problem -> emailClientProblem problem

let emailScheduleProblem = function
    | EmailReadings.ScheduleProblem.InvalidTimeOfDay -> Texts.emailReadingErrorInvalidTimeOfDay
    | EmailReadings.ScheduleProblem.BlankTimezone -> Texts.emailReadingErrorBlankTimezone
    | EmailReadings.ScheduleProblem.TimezoneTooLong -> Texts.emailReadingErrorTimezoneTooLong
    | EmailReadings.ScheduleProblem.InvalidTimezone -> Texts.emailReadingErrorInvalidTimezone
    | EmailReadings.ScheduleProblem.RequestTooLarge -> Texts.emailReadingErrorPayloadTooLarge
    | EmailReadings.ScheduleProblem.RequestFailed -> Texts.genericFailure

/// Maps every F009 HTTP problem `code` in `contracts/http-api.yaml` to the
/// Brazilian Portuguese message the App seam puts in `Model` errors /
/// `SendState.Failed`. Unrecognized codes degrade to the transport text and
/// never leak provider details. `confirmation_required` is normally handled
/// as a state (preview), never shown as an error; its mapping is a fallback.
let emailCode (code: string) : string =
    match code with
    | "confirmation_required" -> Texts.emailReadingErrorConfirmationRequired
    | "email_not_connected" -> Texts.emailReadingErrorNotConnected
    | "email_client_not_configured" -> Texts.emailReadingErrorClientNotConfigured
    | "email_auth_expired" -> Texts.emailReadingErrorAuthExpired
    | "provider_changed" -> Texts.emailReadingErrorProviderChanged
    | "no_sources" -> Texts.emailReadingErrorNoSources
    | "invalid_email_client" -> Texts.emailReadingErrorInvalidClient
    | "invalid_email_reading_request" -> Texts.emailReadingErrorInvalidRequest
    | "invalid_schedule" -> Texts.emailReadingErrorInvalidSchedule
    | "gmail_rejected" -> Texts.emailReadingErrorGmailRejected
    | "gmail_unavailable" -> Texts.emailReadingErrorGmailUnavailable
    | "ai_unusable_response" -> Texts.emailReadingErrorAiUnusable
    | "summary_not_configured" -> Texts.emailReadingErrorProviderNotConfigured
    | "project_not_found" -> Texts.missingProject
    | "payload_too_large" -> Texts.emailReadingErrorPayloadTooLarge
    | "rate_limited" -> Texts.emailReadingErrorRateLimited
    | "antiforgery_failed" -> Texts.emailReadingErrorAntiforgery
    | _ -> Texts.emailReadingErrorTransport

/// Maps a sanitized delivery `errorCode` recorded by the server to copy.
let emailDeliveryErrorCode (code: string option) : string =
    match code with
    | Some "gmail_ambiguous" -> Texts.emailReadingUncertain
    | Some "gmail_rejected" -> Texts.emailReadingErrorGmailRejected
    | Some "gmail_auth_expired" -> Texts.emailReadingErrorAuthExpired
    | Some _ -> Texts.genericFailure
    | None -> ""

let emailSkipReasonText (reason: LexScholar.Domain.ScheduleSkipReason option) : string =
    EmailReadings.skipReasonText reason

let emailDeliveryStatusText (status: LexScholar.Domain.DeliveryStatus) : string =
    EmailReadings.deliveryStatusText status

let emailDeliveryTriggerText (trigger: LexScholar.Domain.DeliveryTrigger) : string =
    EmailReadings.deliveryTriggerText trigger
