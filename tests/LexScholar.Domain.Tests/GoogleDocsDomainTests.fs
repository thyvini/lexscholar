module LexScholar.Domain.Tests.GoogleDocsDomainTests

open System
open LexScholar.Domain
open Xunit

[<Fact; Trait("Task", "T001")>]
let ``GoogleDocUrl extracts canonical ID from standard, account-prefixed, query, and fragment Google Docs URLs`` () =
    let validCases =
        [ "https://docs.google.com/document/d/1AbCdEfGhIjKlMnOpQrStUvWxYz_0123-456/edit", "1AbCdEfGhIjKlMnOpQrStUvWxYz_0123-456"
          "https://docs.google.com/document/d/1AbCdEfGhIjKlMnOpQrStUvWxYz/edit?usp=sharing&tab=t.0#heading=h.123", "1AbCdEfGhIjKlMnOpQrStUvWxYz"
          "https://DOCS.GOOGLE.COM/document/u/0/d/abc-123_XYZ/view", "abc-123_XYZ"
          "  https://docs.google.com/document/u/2/d/doc_999/preview?foo=bar  ", "doc_999"
          "https://docs.google.com/document/d/minimalId", "minimalId" ]
    for rawUrl, expectedId in validCases do
        Assert.Equal(Ok expectedId, GoogleDocUrl.extractId rawUrl)
        Assert.Equal($"https://docs.google.com/document/d/{expectedId}/edit", GoogleDocUrl.canonicalUrl expectedId)

[<Fact; Trait("Task", "T001")>]
let ``GoogleDocUrl rejects empty, non-HTTPS, non-Docs, userinfo, Drive/Sheets/Slides, and malformed ID URLs`` () =
    Assert.Equal(Error GoogleDocLinkError.EmptyUrl, GoogleDocUrl.extractId "")
    Assert.Equal(Error GoogleDocLinkError.EmptyUrl, GoogleDocUrl.extractId "   ")

    let unsupported =
        [ "http://docs.google.com/document/d/abc123/edit"
          "https://docs.google.com:8443/document/d/abc123/edit"
          "https://user:pass@docs.google.com/document/d/abc123/edit"
          "https://evil.example/document/d/abc123/edit"
          "https://docs.google.com/spreadsheets/d/abc123/edit"
          "https://docs.google.com/presentation/d/abc123/edit"
          "https://drive.google.com/file/d/abc123/view"
          "https://docs.google.com/document/u/notdigits/d/abc123/edit"
          "not a url at all" ]
    for rawUrl in unsupported do
        Assert.Equal(Error GoogleDocLinkError.UnsupportedUrl, GoogleDocUrl.extractId rawUrl)

    let invalidIds =
        [ "https://docs.google.com/document/d/"
          "https://docs.google.com/document/u/0/d/"
          $"https://docs.google.com/document/d/{String('a', 129)}/edit"
          "https://docs.google.com/document/d/bad.id!here/edit" ]
    for rawUrl in invalidIds do
        Assert.Equal(Error GoogleDocLinkError.InvalidDocumentId, GoogleDocUrl.extractId rawUrl)

[<Fact; Trait("Task", "T001")>]
let ``GoogleOAuthClientRules validates client ID and secret, retains secret on same case-sensitive ID, and detects ID change`` () =
    // Fresh save requires both ID and secret
    Assert.Equal(
        Error GoogleClientValidationError.MissingClientId,
        GoogleOAuthClientRules.validate None { ClientId = "  "; ClientSecret = Some "sec" })
    Assert.Equal(
        Error GoogleClientValidationError.MissingClientSecret,
        GoogleOAuthClientRules.validate None { ClientId = "client-1"; ClientSecret = None })
    Assert.Equal(
        Error GoogleClientValidationError.InvalidClientId,
        GoogleOAuthClientRules.validate None { ClientId = "bad id with spaces"; ClientSecret = Some "sec" })
    Assert.Equal(
        Error GoogleClientValidationError.InvalidClientId,
        GoogleOAuthClientRules.validate None { ClientId = String('a', 257); ClientSecret = Some "sec" })
    Assert.Equal(
        Error GoogleClientValidationError.InvalidClientSecret,
        GoogleOAuthClientRules.validate None { ClientId = "client-1"; ClientSecret = Some "bad\nsecret" })
    Assert.Equal(
        Error GoogleClientValidationError.InvalidClientSecret,
        GoogleOAuthClientRules.validate None { ClientId = "client-1"; ClientSecret = Some (String('s', 513)) })

    let existing : GoogleOAuthClientConfig = { ClientId = "123.apps.googleusercontent.com"; ClientSecret = "GOCSPX-saved" }
    // Updating exact same ClientId with blank secret retains saved secret and reports clientChanged = false
    match GoogleOAuthClientRules.validate (Some existing) { ClientId = "  123.apps.googleusercontent.com  "; ClientSecret = None } with
    | Ok (cfg, changed) ->
        Assert.Equal(existing, cfg)
        Assert.False(changed)
    | Error err -> failwith $"Unexpected error: {err}"

    // Updating exact same ClientId with a rotated secret reports clientChanged = false
    match GoogleOAuthClientRules.validate (Some existing) { ClientId = "123.apps.googleusercontent.com"; ClientSecret = Some "GOCSPX-rotated" } with
    | Ok (cfg, changed) ->
        Assert.Equal("GOCSPX-rotated", cfg.ClientSecret)
        Assert.False(changed)
    | Error err -> failwith $"Unexpected error: {err}"

    // Case difference counts as a different ClientId and requires a new secret
    Assert.Equal(
        Error GoogleClientValidationError.MissingClientSecret,
        GoogleOAuthClientRules.validate (Some existing) { ClientId = "123.APPS.googleusercontent.com"; ClientSecret = None })

    match GoogleOAuthClientRules.validate (Some existing) { ClientId = "999.apps.googleusercontent.com"; ClientSecret = Some "GOCSPX-new" } with
    | Ok (cfg, changed) ->
        Assert.Equal("999.apps.googleusercontent.com", cfg.ClientId)
        Assert.Equal("GOCSPX-new", cfg.ClientSecret)
        Assert.True(changed)
    | Error err -> failwith $"Unexpected error: {err}"

[<Fact; Trait("Task", "T001")>]
let ``GoogleOAuth generates RFC 7636 S256 PKCE challenge, builds read-only authorization URL, checks scope, and detects refresh window`` () =
    // RFC 7636 Appendix B test vector
    let rfcVerifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"
    let expectedChallenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"
    Assert.Equal(expectedChallenge, GoogleOAuth.challengeOf rfcVerifier)

    let verifier, challenge = GoogleOAuth.createPkce ()
    Assert.True(verifier.Length >= 43)
    Assert.Equal(GoogleOAuth.challengeOf verifier, challenge)
    let state1, state2 = GoogleOAuth.createState (), GoogleOAuth.createState ()
    Assert.NotEqual<string>(state1, state2)

    let url = GoogleOAuth.authorizationUrl "cid-1" "http://127.0.0.1:5000/api/google/callback" state1 challenge
    let uri = Uri(url)
    Assert.Equal("https", uri.Scheme)
    Assert.Equal("accounts.google.com", uri.Host)
    Assert.Equal("/o/oauth2/v2/auth", uri.AbsolutePath)
    Assert.Contains("response_type=code", uri.Query)
    Assert.Contains("access_type=offline", uri.Query)
    Assert.Contains("prompt=consent", uri.Query)
    Assert.Contains("code_challenge_method=S256", uri.Query)
    Assert.Contains($"code_challenge={challenge}", uri.Query)
    Assert.Contains($"state={state1}", uri.Query)
    Assert.Contains("scope=https%3A%2F%2Fwww.googleapis.com%2Fauth%2Fdocuments.readonly", uri.Query)

    Assert.True(GoogleOAuth.hasReadOnlyScope "https://www.googleapis.com/auth/documents.readonly")
    Assert.True(GoogleOAuth.hasReadOnlyScope "openid https://www.googleapis.com/auth/documents.readonly")
    Assert.False(GoogleOAuth.hasReadOnlyScope "https://www.googleapis.com/auth/documents")
    Assert.False(GoogleOAuth.hasReadOnlyScope "https://www.googleapis.com/auth/documents.readonly.extra")
    Assert.False(GoogleOAuth.hasReadOnlyScope "")

    let now = DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero)
    let fresh : GoogleTokens =
        { AccessToken = "at"; RefreshToken = "rt"; ExpiresAtUtc = now.AddMinutes(10.0); Scope = GoogleOAuth.readOnlyScope }
    let expiring = { fresh with ExpiresAtUtc = now.AddMinutes(5.0) }
    Assert.False(GoogleOAuth.needsRefresh now fresh)
    Assert.True(GoogleOAuth.needsRefresh now expiring)
    Assert.True(GoogleOAuth.validateTokens fresh)
    Assert.False(GoogleOAuth.validateTokens { fresh with Scope = "https://www.googleapis.com/auth/drive" })
    Assert.False(GoogleOAuth.validateTokens { fresh with RefreshToken = "" })

[<Fact; Trait("Task", "T001")>]
let ``GoogleDocsAuth.statusOf projects safe connection status without secrets`` () =
    Assert.Equal(
        { ClientConfigured = false; ClientId = None; Connected = false },
        GoogleDocsAuth.statusOf None)
    let client : GoogleOAuthClientConfig = { ClientId = "cid-1"; ClientSecret = "secret-never-exposed" }
    Assert.Equal(
        { ClientConfigured = true; ClientId = Some "cid-1"; Connected = false },
        GoogleDocsAuth.statusOf (Some { Client = client; Tokens = None }))
    let tokens =
        { AccessToken = "at"; RefreshToken = "rt"; ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1.0); Scope = GoogleOAuth.readOnlyScope }
    Assert.Equal(
        { ClientConfigured = true; ClientId = Some "cid-1"; Connected = true },
        GoogleDocsAuth.statusOf (Some { Client = client; Tokens = Some tokens }))
