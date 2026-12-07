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

let summary = function
    | Summary.Unavailable -> Texts.summaryUnavailable
    | Summary.NoText -> Texts.summaryNoText
    | Summary.NotEnoughText -> Texts.summaryNotEnoughText
    | Summary.TooManyPages -> Texts.summaryTooManyPages
    | Summary.NotConfigured -> Texts.summaryNotConfigured
    | Summary.RateLimited -> Texts.summaryRateLimited
    | Summary.ProviderChanged -> Texts.summaryProviderChanged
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
