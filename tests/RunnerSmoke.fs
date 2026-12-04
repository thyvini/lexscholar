module LexScholar.RunnerSmoke

open System.Runtime.InteropServices
open Xunit

[<Fact>]
let ``test runner executes on a supported platform`` () =
    Assert.True(
        RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
        || (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            && RuntimeInformation.ProcessArchitecture = Architecture.Arm64))
