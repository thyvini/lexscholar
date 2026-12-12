# Verification Evidence — F008 T011 (Backfill, Deletion-Race, Export/Log Hygiene & F011 Port)

- **Branch**: `feat/f008-retrieval-hygiene`
- **Scope**: `tests/LexScholar.Server.Tests/RetrievalHygieneTests.fs`, `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`.

## GREEN

Command (SDK 10.0.116, which ships the `Microsoft.AspNetCore.App` shared framework; the .NET 10.0.16 package bump from #264 applied locally to restore past NU1903, then reverted):
```sh
dotnet restore LexScholar.sln -warnaserror
dotnet build LexScholar.sln -c Release --no-restore -warnaserror
XDG_DATA_HOME=/tmp/xdg dotnet test --solution LexScholar.sln -c Release --no-build --filter-not-trait 'Category=Browser'
```

Result:
- Build: 0 warnings, 0 errors.
- `Aprovado! total: 855, falhou: 0, ignorados: 0` — includes `Trait("Task", "T011")`: startup backfill skips pending deletions, mid-indexing deletion fences the indexer and clears FTS5 (`integrity-check` passes), ZIP export omits derived index data, `CapturingProvider` logs carry no queries/PDF text/snippets, and `Retrieval.search` + `Retrieval.loadPassages` ground the F011 port.

## Notes

- The branch is stacked on T008 (`feat/f008-large-pdf-summary-server`) and merges its tip, so the full suite also exercises the step-2/step-4 `selectedPages` ordering fix.
- CI has not run on this branch yet: every lane fails restore with NU1903 until #264 merges into `release/0.7.0`.
