module LexScholar.Infrastructure.Tests.GoogleDocsAuthStoreTests

open System
open System.IO
open LexScholar.Domain
open LexScholar.Infrastructure
open LexScholar.Infrastructure.Tests.SchemaTestSupport
open Xunit

let private ownerOnly = UnixFileMode.UserRead ||| UnixFileMode.UserWrite

[<Fact; Trait("Task", "T003")>]
let ``GoogleDocsAuthStore saves client-only and full token records with 0600 permissions and deletes idempotently`` () =
    use dir = new TemporaryDirectory()
    Assert.Equal(None, GoogleDocsAuthStore.read dir.Path)

    let clientOnly : GoogleDocsAuthRecord =
        { Client = { ClientId = "cid-1.apps.googleusercontent.com"; ClientSecret = "GOCSPX-secret-1" }
          Tokens = None }
    GoogleDocsAuthStore.save dir.Path clientOnly
    let filePath = Path.Combine(dir.Path, "google-docs-auth.json")
    Assert.True(File.Exists filePath)
    Assert.Equal(ownerOnly, File.GetUnixFileMode filePath)
    Assert.Equal(Some clientOnly, GoogleDocsAuthStore.read dir.Path)

    let now = DateTimeOffset(2026, 12, 8, 16, 0, 0, TimeSpan.Zero)
    let full : GoogleDocsAuthRecord =
        { clientOnly with
            Tokens =
                Some
                    { AccessToken = "ya29.access"
                      RefreshToken = "1//refresh"
                      ExpiresAtUtc = now.AddHours(1.0)
                      Scope = GoogleOAuth.readOnlyScope } }
    GoogleDocsAuthStore.save dir.Path full
    Assert.Equal(ownerOnly, File.GetUnixFileMode filePath)
    Assert.Equal(Some full, GoogleDocsAuthStore.read dir.Path)

    GoogleDocsAuthStore.delete dir.Path
    Assert.False(File.Exists filePath)
    Assert.Equal(None, GoogleDocsAuthStore.read dir.Path)
    // Idempotent delete
    GoogleDocsAuthStore.delete dir.Path

[<Fact; Trait("Task", "T003")>]
let ``GoogleDocsAuthStore deletes malformed or invalid-scope files and cleans stale tmp files`` () =
    use dir = new TemporaryDirectory()
    let filePath = Path.Combine(dir.Path, "google-docs-auth.json")
    let staleTmp = Path.Combine(dir.Path, "google-docs-auth.json.leftover.tmp")

    // Malformed JSON is deleted and returns None
    File.WriteAllText(filePath, "{broken")
    File.WriteAllText(staleTmp, "leftover")
    Assert.Equal(None, GoogleDocsAuthStore.read dir.Path)
    Assert.False(File.Exists filePath)
    Assert.False(File.Exists staleTmp)

    // Wrong scope in tokens is rejected and deleted
    File.WriteAllText(
        filePath,
        """{"version":1,"clientId":"cid","clientSecret":"sec","tokens":{"accessToken":"at","refreshToken":"rt","expiresAtUtc":"2026-12-08T18:00:00Z","scope":"https://www.googleapis.com/auth/drive"}}""")
    Assert.Equal(None, GoogleDocsAuthStore.read dir.Path)
    Assert.False(File.Exists filePath)

    // Unsupported version is rejected and deleted
    File.WriteAllText(filePath, """{"version":2,"clientId":"cid","clientSecret":"sec"}""")
    Assert.Equal(None, GoogleDocsAuthStore.read dir.Path)
    Assert.False(File.Exists filePath)
