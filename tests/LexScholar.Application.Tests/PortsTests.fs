module LexScholar.Application.Tests.PortsTests

open System
open LexScholar.Application
open Xunit

[<Fact; Trait("Task", "T011")>]
let ``application contracts do not depend on host or infrastructure assemblies`` () =
    let references = typeof<Projects.Store>.Assembly.GetReferencedAssemblies() |> Array.map (fun name -> name.Name)
    let forbidden = [ "LexScholar.Infrastructure"; "LexScholar.Server"; "Microsoft.EntityFrameworkCore"; "Microsoft.Data.Sqlite"; "Microsoft.AspNetCore" ]
    for prefix in forbidden do
        Assert.False(references |> Array.exists (fun name -> name.StartsWith(prefix, StringComparison.Ordinal)), $"Application references {prefix}.")
