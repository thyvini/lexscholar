// Representative project permission rules; not a shell scanner or sandbox test.
open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions

let root = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))

type Rule =
    { Action: string
      Resource: string
      Effect: string }

let loadRules () : Rule list =
    let lines = File.ReadAllLines(Path.Combine(root, "opencode.jsonc"))
    let json =
        lines
        |> Array.filter (fun line -> not (line.TrimStart().StartsWith("//", StringComparison.Ordinal)))
        |> String.concat "\n"
    use doc = JsonDocument.Parse(json)
    [ for elem in doc.RootElement.GetProperty("permissions").EnumerateArray() do
        { Action = elem.GetProperty("action").GetString()
          Resource = elem.GetProperty("resource").GetString()
          Effect = elem.GetProperty("effect").GetString() } ]

let globMatch (text: string) (pattern: string) : bool =
    let sb = StringBuilder("^")
    let mutable i = 0
    while i < pattern.Length do
        match pattern[i] with
        | '*' -> sb.Append(".*") |> ignore; i <- i + 1
        | '?' -> sb.Append('.') |> ignore; i <- i + 1
        | '[' ->
            let closeIdx = pattern.IndexOf(']', i + 1)
            if closeIdx < 0 then
                sb.Append(@"\[") |> ignore
                i <- i + 1
            else
                let inner = pattern.Substring(i + 1, closeIdx - i - 1)
                let negated = inner.StartsWith("!")
                let body = if negated then "^" + inner.Substring(1) else inner
                sb.Append('[').Append(body).Append(']') |> ignore
                i <- closeIdx + 1
        | ch ->
            sb.Append(Regex.Escape(string ch)) |> ignore
            i <- i + 1
    sb.Append('$') |> ignore
    Regex.IsMatch(text, sb.ToString(), RegexOptions.Singleline)

let rules = loadRules ()

let effect (action: string) (resource: string) : string =
    let mutable result = "allow" // OpenCode V2's base policy
    for rule in rules do
        let pattern = rule.Resource
        let mutable matches = globMatch resource pattern
        if action = "shell" && pattern.EndsWith(" *", StringComparison.Ordinal) then
            matches <- matches || (resource = pattern.Substring(0, pattern.Length - 2))
        if globMatch action rule.Action && matches then
            result <- rule.Effect
    result

let mutable failures = 0
let assertEffect (expected: string) (action: string) (resource: string) =
    let actual = effect action resource
    if actual <> expected then
        eprintfn "FAIL: effect(%s, %s) = %s, expected %s" action resource actual expected
        failures <- failures + 1

for command in
    [ "git status --short"
      "scripts/check.sh T001"
      "git push -u origin fix/example"
      "gh pr view 1"
      "dotnet run --project src/LexScholar.Server"
      "git commit -F /home/user/message" ] do
    assertEffect "allow" "shell" command

for command in
    [ "python3 --version"
      "curl https://example.com"
      "rm -rf /"
      "git push origin unexpected" ] do
    assertEffect "ask" "shell" command

for command in
    [ "git push origin fix/example --force"
      "gh pr merge 1"
      "scripts/gpt-review.sh 1 --post" ] do
    assertEffect "deny" "shell" command

assertEffect "ask" "external_directory" "/etc/*"
assertEffect "allow" "external_directory" "/tmp/opencode/bridge/*"

if failures > 0 then
    eprintfn "%d OpenCode permission check(s) failed." failures
    exit 1

printfn "OpenCode permission checks passed."
