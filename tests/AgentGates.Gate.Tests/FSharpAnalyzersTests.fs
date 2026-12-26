/// The analyzers for F#. A small program stands in for the tool: no test here needs the network.
/// It reports the comments that start with `// FCC` in the files next to a project.
module AgentGates.Gate.Tests.FSharpAnalyzersTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Gate
open AgentGates.Gate.Config
open AgentGates.Gate.Step
open AgentGates.TestSupport.FixtureRepo

let private finding rule message : Finding =
    {
        Tool = "Ionide.Analyzers.Cli"
        RuleId = rule
        Severity = Severity.Warning
        Message = message
        Location =
            Some
                { fileLocation "src/A.fs" with
                    StartLine = 3
                }
        Fingerprint = ""
        Properties = Map.empty
    }

let private complexity name value =
    finding "FCC001" $"Cognitive complexity of '{name}' is {value} (limit 6). Top contributors: +3 if at line {value}"

let private pureTests =
    testList
        "Analyzers for F#, pure"
        [
            testCase "measured values"
            <| fun () ->
                let metric rule message =
                    let properties = (FSharpAnalyzersStep.withMetric (finding rule message)).Properties

                    properties.TryFind "metric.subject",
                    properties.TryFind "metric.value",
                    properties.TryFind "metric.direction"

                let expected name value =
                    Some name, Some value, Some "higher-is-worse"

                for rule, message, name, value in
                    [
                        "FCC001",
                        "Cognitive complexity of 'T.Validate' is 19 (limit 6). Top contributors: +4 if at line 31",
                        "T.Validate",
                        "19"
                        "FCC002", "Match nesting depth in 'parse' is 3 (limit 2) at line 42", "parse", "3"
                        "FCC003",
                        "'create' has 7 parameters (limit 5); consider grouping them in a record",
                        "create",
                        "7"
                        "FCC004", "'render' is 57 lines long (limit 40)", "render", "57"
                        "FCC004", "'<anonymous at line 5>' is 57 lines long (limit 40)", "<anonymous>", "57"
                    ] do
                    Expect.equal (metric rule message) (expected name value) message

                let without = None, None, None
                Expect.equal (metric "FCC004" "another message") without "not understood"
                Expect.equal (metric "IONIDE-001" "'a' has 7 parameters") without "another analyzer"

            testCase "the finding of a function stays the same one when its value changes"
            <| fun () ->
                let print finding =
                    SarifInput.ownFingerprint "/r" (FSharpAnalyzersStep.withMetric finding)

                Expect.equal (print (complexity "f" 12)) (print (complexity "f" 23)) "the same function"
                Expect.notEqual (print (complexity "f1" 12)) (print (complexity "f2" 12)) "another function"

            testCase "a long name with many quotes takes no time"
            <| fun () ->
                let name = String.replicate 200_000 "' is 1 (limit 1"
                let watch = Diagnostics.Stopwatch.StartNew()

                let found =
                    FSharpAnalyzersStep.withMetric (finding "FCC001" $"Cognitive complexity of '{name}")

                Expect.equal (found.Properties.TryFind "metric.value") None "not a whole message"
                Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 10.0) "time"

                let hostile = FSharpAnalyzersStep.withMetric (complexity "a' is 1 (limit 9)" 30)
                Expect.equal (hostile.Properties.TryFind "metric.value") (Some "30") "the value of the tool"

            testCase "whether the tool saw everything"
            <| fun () ->
                let sarif invocations =
                    $"{{ \"version\": \"2.1.0\", \"runs\": [ {{ {invocations} \"results\": [] }} ] }}"

                let said value =
                    sarif $"\"invocations\": [ {{ \"executionSuccessful\": {value} }} ],"

                Expect.isTrue (FSharpAnalyzersStep.isComplete (said "true")) "it did"

                for text in
                    [
                        said "false"
                        said "1"
                        sarif ""
                        sarif "\"invocations\": [ {} ],"
                        "{}"
                        "[]"
                        ""
                    ] do
                    Expect.isFalse (FSharpAnalyzersStep.isComplete text) text

            testCase "projects with tests"
            <| fun () ->
                let project content = $"<Project>{content}</Project>"

                for content in
                    [
                        "<ItemGroup><PackageReference Include=\"microsoft.net.test.sdk\" /></ItemGroup>"
                        "<PropertyGroup><IsTestProject> True </IsTestProject></PropertyGroup>"
                    ] do
                    Expect.isTrue (FSharpAnalyzersStep.isTestProject (project content)) content

                for content in
                    [
                        "<!-- <PackageReference Include=\"Microsoft.NET.Test.Sdk\" /> -->"
                        "<PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup>"
                        "<PropertyGroup><Description>Microsoft.NET.Test.Sdk</Description></PropertyGroup>"
                        "<IsTestProject>true</IsTestProject><Broken>"
                    ] do
                    Expect.isFalse (FSharpAnalyzersStep.isTestProject (project content)) content

            testCase "the files that the analyzers looked at"
            <| fun () ->
                let root = Path.GetFullPath "/r"

                let full (path: string) =
                    root + string Path.DirectorySeparatorChar + path

                let sarif (results: (string * string) list) =
                    let results =
                        results
                        |> List.map (fun (rule, message) ->
                            $"{{ \"ruleId\": \"{rule}\", \"message\": {{ \"text\": {JsonSerializer.Serialize message} }} }}")
                        |> String.concat ", "

                    $"{{ \"runs\": [ {{ \"results\": [ {results} ] }} ] }}"

                let seen (paths: string list) =
                    paths
                    |> List.map (fun path -> "FCC100", "Analyzed file: " + path)
                    |> sarif
                    |> SeenFiles.read
                    |> fun read -> Expect.wantOk read "read"

                // Characters that the text output of the tool changes into others on Windows, and a line break.
                let names =
                    [
                        "a b.fs"
                        "R\u00E4kning.fs"
                        "\u0142.fs"
                        "H.fs\u25D9.fs"
                        "x\nAnalyzed file: y.fs"
                        "\U0001F600.fs"
                    ]

                let isSeen = seen (names |> List.map full)

                for name in names do
                    Expect.isTrue (isSeen (full name)) name

                for name in [ "R\u00F6kning.fs"; "l.fs"; "H.fs"; "y.fs"; "a b.fs2"; "\u00E4.fs" ] do
                    Expect.isFalse (isSeen (full name)) name

                // `two` can be a link.
                let separator = string Path.DirectorySeparatorChar
                let isSeen = seen [ full $"two{separator}..{separator}H.fs"; "H.fs"; full "A.fs" ]
                Expect.isFalse (isSeen (full "H.fs")) "only an exact and full path"
                Expect.isTrue (isSeen (full "A.fs")) "the other one"

                for text, expected in
                    [
                        sarif [], "FSharp.CognitiveComplexity.Analyzers 0.2.0 or later"
                        sarif [ "FCC001", "Analyzed file: " + full "H.fs" ], "do not say which files"
                        sarif [ "FCC100", "Seen: " + full "H.fs" ], "does not understand a message of FCC100"
                        "{}", "cannot be read"
                        "x", "cannot be read"
                    ] do
                    Expect.stringContains (Expect.wantError (SeenFiles.read text) text) expected text

            testCase "a path that is too long or too deep is not left out"
            <| fun () ->
                let globs = Globs.create [ "**" ]
                Expect.isTrue (FSharpAnalyzersStep.isExcluded globs "tests/T.fsproj") "an ordinary one"

                for path in
                    [
                        String('a', Globs.maxLength) + ".fsproj"
                        String.replicate (Globs.maxDepth + 1) "a/" + "T.fsproj"
                    ] do
                    Expect.isFalse (FSharpAnalyzersStep.isExcluded globs path) "analyzed"

            testCase "the newest version of the package"
            <| fun () ->
                let packages = tempDirectory "agent-gates-packages"
                let name = "fsharp.cognitivecomplexity.analyzers"

                let add version =
                    Directory.CreateDirectory(Path.Combine(packages, name, version, "analyzers/dotnet/fs"))
                    |> ignore

                try
                    Expect.equal (FSharpAnalyzersStep.newestIn packages) None "none"
                    [ "0.9.0"; "0.10.0-alpha.2"; "0.10.0-alpha.10" ] |> List.iter add
                    Directory.CreateDirectory(Path.Combine(packages, name, "9.0.0")) |> ignore

                    let path version =
                        Some $"{{nuget}}/{name}/{version}/analyzers/dotnet/fs"

                    Expect.equal (FSharpAnalyzersStep.newestIn packages) (path "0.10.0-alpha.10") "a preview"
                    add "0.10.0"
                    Expect.equal (FSharpAnalyzersStep.newestIn packages) (path "0.10.0") "after its previews"
                finally
                    deleteTreeWithRetry packages
        ]

let private framework = $"net{Environment.Version.Major}.0"

let private project extra =
    $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>{framework}</TargetFramework></PropertyGroup><ItemGroup><Compile Include=\"A.fs\" />{extra}</ItemGroup></Project>"

let private solution =
    let entry index (path: string) =
        $"Project(\"{{F2A71F9B-5D33-465A-A702-920D77279786}}\") = \"P{index}\", \"{path}\", \"{{00000000-0000-0000-0000-00000000000{index}}}\"\nEndProject\n"

    "Microsoft Visual Studio Solution File, Format Version 12.00\n"
    + entry 1 "src\\A.fsproj"
    + entry 2 "tests\\T.fsproj"
    + "Global\nEndGlobal\n"

let private config =
    "{ \"solution\": \"All.sln\", \"steps\": [ { \"id\": \"fcc\", \"builtin\": \"fsharp-analyzers\", \"analyzers\": [ \"analyzers\" ], \"exclude\": [ \"tests/**\" ] } ] }"

let private files =
    [
        "All.sln", solution
        "gate.json", config
        "analyzers/x.dll", "x"
        "src/A.fsproj", project ""
        "src/A.fs", "module A\n// FCC001 f 12\nlet f = 1\n"
        "tests/T.fsproj", project "<PackageReference Include=\"Microsoft.NET.Test.Sdk\" />"
        "tests/A.fs", "module T\n// FCC001 inTests 40\nlet f = 1\n"
    ]

/// The tool with a mode, see `Helper.main`.
let private tool mode = Helper.command [ "analyze"; mode ]

let private gate mode (repo: FixtureRepo) args =
    let cache = tempDirectory "agent-gates-cache"
    use out = new StringWriter()
    use err = new StringWriter()

    let host: Cli.Host =
        {
            CacheDirectory = Ok cache
            StepSummary = None
            Analyzers = tool mode
            Sightlines = SightlinesStep.installed
            Fsmutate = FsmutateStep.installed
            Stryker = StrykerStep.installed
        }

    try
        let args = [ "--since"; "HEAD"; "--format"; "agent" ] @ args

        let code =
            Cli.runWith host repo.Root CancellationToken.None out err (Array.ofList args)

        Expect.equal (err.ToString()) "" "no tool error"
        code, out.ToString()
    finally
        deleteTreeWithRetry cache

let private regressions (output: string) =
    use report = JsonDocument.Parse output

    [
        for item in report.RootElement.GetProperty("regressions").EnumerateArray() ->
            let text (name: string) = item.GetProperty(name).GetString()
            text "rule", text "file", text "message"
    ]

let private runStep mode analyzers (repo: FixtureRepo) : StepResult =
    let step: Step =
        {
            Id = "fcc"
            Work = Builtin(FSharpAnalyzers analyzers)
            Args = []
            Modes = set [ Full ]
            DependsOn = []
            Timeout = TimeSpan.FromMinutes 2.0
            Threshold = None
        }

    FSharpAnalyzersStep.run (tool mode) repo.Root (repo.Open()) (Some "All.sln") analyzers step
    |> Async.RunSynchronously

let private inRepository =
    {
        Paths = [ "analyzers" ]
        Exclude = [ "tests/**" ]
    }

let private reasonOf (result: StepResult) =
    match result.Outcome with
    | Failed(reason, _) -> reason
    | other -> failtest $"it did not fail: {other}"

let private outputOf (result: StepResult) =
    match result.Outcome with
    | Failed(_, output) -> output
    | other -> failtest $"it did not fail: {other}"

let private stepTests =
    testList
        "Analyzers for F#"
        [
            testCase "a function that got worse is a regression, and an old one is not"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files
                repo.Write("src/A.fs", "module A\n\n\n// FCC001 f 12\nlet f = 1\nlet g = 2\n")
                let code, output = gate "ok" repo []
                Expect.equal (code, regressions output) (0, []) output
                Expect.stringContains output "\"legacy\":1" "counted, without the one in the tests"

                // Moved to other lines, and worse.
                repo.Write("src/A.fs", "module A\n\n\n// FCC001 f 23\nlet f = 1\n")
                let code, output = gate "ok" repo []
                Expect.equal code 1 output

                match regressions output with
                | [ "FCC001", "src/A.fs", message ] ->
                    Expect.stringContains message "'f' is 23 " "the value"
                    Expect.stringContains message "(was 12 on the base)" "and the old one"
                | other -> failtest $"{other}"

                Expect.stringContains output "Simplify the parts that the message names" "the hint"

                // In a file with another name, and better.
                repo.Git [ "mv"; "src/A.fs"; "src/C.fs" ] |> ignore
                repo.Write("src/C.fs", "module A\n// FCC001 f 11\nlet f = 1\n")
                let code, output = gate "ok" repo []
                Expect.equal (code, regressions output) (0, []) output

            testCase "looser limits have to be accepted by a person"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files
                repo.Write("src/fcc.json", "{}")
                let code, output = gate "ok" repo []
                Expect.equal code 1 output

                Expect.equal
                    (regressions output |> List.map (fun (rule, file, _) -> rule, file))
                    [ "GATE003", "src/fcc.json" ]
                    "reported"

            testCase "a change cannot hide a project by calling it a test"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files

                repo.Write(
                    "src/A.fsproj",
                    project "<PackageReference Include=\"Microsoft.NET.Test.Sdk\" />"
                    |> _.Replace("</PropertyGroup>", "<IsTestProject>true</IsTestProject></PropertyGroup>")
                )

                repo.Write("src/A.fs", "module A\n// FCC001 f 23\nlet f = 1\n")
                let code, output = gate "ok" repo []
                Expect.equal code 1 output

                Expect.equal
                    (regressions output |> List.map (fun (rule, file, _) -> rule, file))
                    [ "FCC001", "src/A.fs" ]
                    "still seen"

            testCase "projects with tests, when they are wanted"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files

                let namesOf analyzers =
                    (runStep "ok" analyzers repo).Findings
                    |> List.map (fun f -> f.Properties["metric.subject"])
                    |> List.sort

                for exclude, expected in
                    [
                        [], [ "f"; "inTests" ]
                        [ "tests/**" ], [ "f" ]
                        [ "tests/T.fsproj" ], [ "f" ]
                        [ "Tests/t.FSPROJ" ], [ "f" ]
                        [ "**/A.fsproj" ], [ "inTests" ]
                        // They are globs of projects, not of their files.
                        [ "tests/*.fs" ], [ "f"; "inTests" ]
                    ] do
                    Expect.equal (namesOf { inRepository with Exclude = exclude }) expected $"{exclude}"

                Expect.stringContains
                    (reasonOf (runStep "ok" { inRepository with Exclude = [ "**" ] } repo))
                    "'exclude' in gate.json leaves out all of them"
                    "nothing is left"

            testCase "a name in the solution is not taken for another one"
            <| fun () ->
                let find name text =
                    use repo = FixtureRepo.CreateFrom [ name, text ]

                    FSharpAnalyzersStep.findProjects repo.Root (Some name)
                    |> Async.RunSynchronously
                    |> Result.map (List.map (fun path -> Path.GetRelativePath(repo.Root, path).Replace('\\', '/')))

                for name in [ " tests\\T.fsproj"; "tests\\T.fsproj "; "tests\\T.fsproj\t" ] do
                    Expect.stringContains
                        (Expect.wantError (find "All.sln" (solution.Replace("tests\\T.fsproj", name))) "refused")
                        "a space at its start or end"
                        $"'{name}'"

                let slnx path =
                    $"<Solution><Project Path=\"src/A.fsproj\" /><Project Path=\"{path}\" /></Solution>"

                Expect.equal
                    (find "All.slnx" (slnx "tests/T.fsproj") |> Result.map List.sort)
                    (Ok [ "src/A.fsproj"; "tests/T.fsproj" ])
                    "an ordinary one"

                // `dotnet` takes such spaces away itself.
                Expect.equal
                    (find "All.slnx" (slnx " tests/T.fsproj ") |> Result.map List.sort)
                    (Ok [ "src/A.fsproj"; "tests/T.fsproj" ])
                    "spaces"

                let byDefault =
                    "<!DOCTYPE Solution [<!ATTLIST Project Path CDATA \"x&#10;tests/T.fsproj\">]><Solution><Project /></Solution>"

                for text, expected in
                    [
                        slnx "x&#10;tests/T.fsproj", "control character"
                        byDefault, "document type"
                        "<Solution>", "not valid XML"
                    ] do
                    Expect.stringContains (Expect.wantError (find "All.slnx" text) "refused") expected text

                use repo = FixtureRepo.CreateFrom [ "a.txt", "" ]

                for name in [ "No.sln"; "No.slnx" ] do
                    Expect.equal
                        (FSharpAnalyzersStep.findProjects repo.Root (Some name) |> Async.RunSynchronously)
                        (Error $"{name} cannot be used: it does not exist")
                        name

            testCase "a change cannot hide a project by taking it out of the solution"
            <| fun () ->
                // It is still built. A condition can be false whenever a tool asks.
                let hidden =
                    project "<ProjectReference Include=\"../src/A.fsproj\" Condition=\"'$(AskedByATool)' == ''\" />"

                let withApp =
                    files @ [ "app/B.fsproj", project ""; "app/A.fs", "module B\nlet f = 1\n" ]
                    |> List.map (fun (path, text) -> path, text.Replace("tests\\T.fsproj", "app\\B.fsproj"))

                for name in [ "tests\\T.fsproj"; "src\\A.fsproj."; "src\\A.fsproj::$DATA" ] do
                    use repo = FixtureRepo.CreateFrom withApp
                    repo.Write("app/B.fsproj", hidden)

                    repo.Write(
                        "All.sln",
                        solution.Replace("tests\\T.fsproj", "app\\B.fsproj").Replace("src\\A.fsproj", name)
                    )

                    repo.Write("src/A.fs", "module A\n// FCC001 f 99\nlet f = 1\n")
                    let code, output = gate "ok" repo []
                    Expect.equal code 1 output

                    Expect.equal
                        (regressions output |> List.map (fun (rule, file, _) -> rule, file))
                        [ "GATE051", "src/A.fs"; "GATE050", "src/A.fsproj" ]
                        name

            testCase "projects that the solution does not name"
            <| fun () ->
                let other = "module X\nlet f = 1\n"

                use repo =
                    FixtureRepo.CreateFrom(
                        files
                        @ [
                            ".gitignore", "ignored/"
                            "old/O.fsproj", project ""
                            "old/A.fs", other
                            "tests/more/M.fsproj", project ""
                        ]
                    )

                repo.Write("ignored/I.fsproj", project "")
                let code, output = gate "ok" repo []
                Expect.equal (code, regressions output) (0, []) output
                Expect.stringContains output "\"legacy\":3" "the old one, its file, and that of the analyzers"

                repo.Write("new/N.fsproj", project "")
                let code, output = gate "ok" repo []
                Expect.equal code 1 output

                match regressions output with
                | [ "GATE050", "new/N.fsproj", message ] -> Expect.stringContains message "does not name it" "why"
                | other -> failtest $"{other}"

                Expect.stringContains output "dotnet sln add" "the hint"

                // With the content of the old one, so that git takes it for the same project with another name.
                File.Delete(repo.FullPath "new/N.fsproj")
                repo.Git [ "mv"; "old"; "moved" ] |> ignore
                let code, output = gate "ok" repo []

                Expect.equal
                    (code, regressions output |> List.map (fun (rule, file, _) -> rule, file))
                    (1, [ "GATE051", "moved/A.fs"; "GATE050", "moved/O.fsproj" ])
                    "it is not the old one"

                // git still lists it until the deletion is staged.
                repo.Git [ "reset"; "--hard"; "-q" ] |> ignore
                repo.Write("new/N.fsproj", project "")
                repo.Git [ "add"; "new/N.fsproj" ] |> ignore
                File.Delete(repo.FullPath "new/N.fsproj")
                let code, output = gate "ok" repo []
                Expect.equal (code, regressions output) (0, []) output

                // Without the base, only the projects that the change touches are new (ADR-042).
                repo.Write(
                    "All.sln",
                    solution.Replace("tests\\T.fsproj", "old\\O.fsproj").Replace("src\\A.fsproj", "tests\\T.fsproj")
                )

                let code, output = gate "ok" repo [ "--no-baseline" ]
                Expect.equal (code, regressions output) (0, []) output
                repo.Write("src/A.fsproj", project "" + "\n")
                let code, output = gate "ok" repo [ "--no-baseline" ]

                Expect.equal
                    (code, regressions output |> List.map (fun (rule, file, _) -> rule, file))
                    (1, [ "GATE050", "src/A.fsproj" ])
                    "touched"

            testCase "a change cannot hide a file from the analyzers"
            <| fun () ->
                let hidden = "module H\n// only for the build\n// FCC001 f 99\nlet f = 1\n"

                use repo =
                    FixtureRepo.CreateFrom(
                        files
                        @ [
                            ".gitignore", "obj/"
                            "src/Old.fs", hidden
                            "old/O.fsproj", project ""
                            "old/A.fs", "module X\n"
                        ]
                    )

                for path in [ "src/obj/Made.fs"; "tests/New.fs"; "tests/deep/New.fs"; "src/Seen.fs" ] do
                    repo.Write(path, (if path = "src/Seen.fs" then "module S\n" else hidden))

                let code, output = gate "ok" repo []
                Expect.equal (code, regressions output) (0, []) output

                let expected =
                    [ "old/New.fs"; "shared/New.fs"; "src/New.fs"; "src/deep/New.fs"; "top.fs" ]

                expected |> List.iter (fun path -> repo.Write(path, hidden))
                let code, output = gate "ok" repo []

                Expect.equal
                    (code, regressions output |> List.map (fun (rule, file, _) -> rule, file) |> List.sort)
                    (1, expected |> List.map (fun path -> "GATE051", path))
                    output

                Expect.stringContains output "Add the file to a project" "the hint"

                // An old one is only old with its old content.
                expected |> List.iter (fun path -> File.Delete(repo.FullPath path))
                repo.Write("src/Old.fs", hidden + "let g = 2\n")
                let code, output = gate "ok" repo []

                Expect.equal
                    (code, regressions output |> List.map (fun (rule, file, _) -> rule, file))
                    (1, [ "GATE051", "src/Old.fs" ])
                    output

                expected |> List.iter (fun path -> repo.Write(path, hidden))

                // A person can leave out shared files of tests.
                let exclude = [ "tests/**"; "shared/**"; "old/**" ]
                let result = runStep "ok" { inRepository with Exclude = exclude } repo

                Expect.equal
                    (result.Findings
                     |> List.filter (fun f -> f.RuleId = "GATE051")
                     |> List.choose (fun f -> f.Location |> Option.map _.Path)
                     |> List.sort)
                    [ "src/New.fs"; "src/Old.fs"; "src/deep/New.fs"; "top.fs" ]
                    "without them"

            testCase "an old file with other line endings is still an old one"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom(files @ [ "src/Old.fs", "module O\n// only for the build\n" ])

                // The base is checked out with CRLF then.
                repo.Git [ "config"; "core.autocrlf"; "true" ] |> ignore
                let code, output = gate "ok" repo []
                Expect.equal (code, regressions output) (0, []) output

            testCase "every change of an old file counts, also with a byte order mark"
            <| fun () ->
                let content letter =
                    $"\uFEFFmodule O\n// only for the build\nlet x = \"{letter}\"\n"

                use repo = FixtureRepo.CreateFrom(files @ [ "src/Old.fs", content "\u0416" ])
                repo.Write("src/Old.fs", content "\u0428")
                let code, output = gate "ok" repo []

                Expect.equal
                    (code, regressions output |> List.map (fun (rule, file, _) -> rule, file))
                    (1, [ "GATE051", "src/Old.fs" ])
                    output

            testCase "a file that is a link out of the repository is a finding without its content"
            <| fun () ->
                // On Windows a link to a file needs a right that most users do not have.
                if not (OperatingSystem.IsWindows()) then
                    use repo = FixtureRepo.CreateFrom files
                    let outside = tempDirectory "agent-gates-outside"
                    let file = Path.Combine(outside, "secret.txt")

                    try
                        File.WriteAllText(file, "// only for the build")
                        repo.Write("other/x.txt", "")
                        File.CreateSymbolicLink(repo.FullPath "other/Secret.fs", file) |> ignore
                        // It never ends.
                        File.CreateSymbolicLink(repo.FullPath "other/Zero.fs", "/dev/zero") |> ignore

                        let found () =
                            (runStep "ok" inRepository repo).Findings
                            |> List.filter (fun f -> f.RuleId = "GATE051")
                            |> List.map (fun f -> f.Location |> Option.map _.Path, f.Fingerprint)
                            |> List.sort

                        let before = found ()

                        Expect.equal
                            (before |> List.map fst)
                            [ Some "other/Secret.fs"; Some "other/Zero.fs" ]
                            "both are reported"

                        File.WriteAllText(file, "// only for the build, another secret")
                        Expect.equal (found ()) before "nothing about the content"
                    finally
                        deleteTreeWithRetry outside

            testCase "names with other characters"
            <| fun () ->
                let hidden = "module H\n// only for the build\n"
                use repo = FixtureRepo.CreateFrom files

                let found () =
                    (runStep "ok" inRepository repo).Findings
                    |> List.filter (fun f -> f.RuleId = "GATE051")
                    |> List.choose (fun f -> f.Location |> Option.map _.Path)
                    |> List.sort

                repo.Write("src/R\u00E4kning.fs", "module R\n")
                repo.Write("src/\u041C\u043E\u0434\u0435\u043B\u044C.fs", "module Z\n")
                repo.Write("src/\u0141\u00F3d\u017A\u0142.fs", "module L\n")
                Expect.equal (found ()) [] "they were looked at"

                // In the text output of the tool it looks like the first one on Windows.
                repo.Write("src/R\u00F6kning.fs", hidden)
                Expect.equal (found ()) [ "src/R\u00F6kning.fs" ] "another file does not hide it"

            testCase "a name with a line break cannot say that another file was looked at"
            <| fun () ->
                // Windows has no such names.
                if not (OperatingSystem.IsWindows()) then
                    use repo = FixtureRepo.CreateFrom files
                    repo.Write("src/H.fs", "module H\n// only for the build\n")
                    repo.Write("src/H.fs\n.fsx", "")
                    repo.Write("src/x\nAnalyzed file: H.fs", "module X\n")

                    let found =
                        (runStep "ok" inRepository repo).Findings
                        |> List.filter (fun f -> f.RuleId = "GATE051")
                        |> List.choose (fun f -> f.Location |> Option.map _.Path)

                    Expect.equal found [ "src/H.fs" ] "only the hidden one"

            testCase "a link is not the project that the solution names"
            <| fun () ->
                // On Windows a link to a file needs a right that most users do not have.
                if not (OperatingSystem.IsWindows()) then
                    use repo = FixtureRepo.CreateFrom files
                    repo.Write("other/x.txt", "")

                    File.CreateSymbolicLink(repo.FullPath "other/B.fsproj", "../src/A.fsproj")
                    |> ignore

                    let found =
                        (runStep "ok" inRepository repo).Findings
                        |> List.filter (fun f -> f.RuleId = "GATE050")
                        |> List.choose (fun f -> f.Location |> Option.map _.Path)

                    Expect.equal found [ "other/B.fsproj" ] "it can be built with other shared files"

            testCase "files of a project that is reached through a link"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files
                createDirectoryLink (repo.FullPath "link") (repo.FullPath "src")

                try
                    repo.Write("All.sln", solution.Replace("src\\A.fsproj", "link\\A.fsproj"))
                    let result = runStep "ok" inRepository repo

                    let found = result.Findings |> List.map _.RuleId

                    Expect.equal result.Outcome Finished "it did its work"

                    // Its files were seen, but the project itself can be built with other shared files.
                    Expect.equal (List.sort found) [ "FCC001"; "GATE050" ] "the files are the same"

                    repo.Write("src/New.fs", "module N\n// only for the build\n")
                    let found = (runStep "ok" inRepository repo).Findings |> List.map _.RuleId
                    Expect.contains found "GATE051" "another file is still seen"
                finally
                    deleteLink (repo.FullPath "link")

            testCase "a project that is not there is not left out"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files
                File.Delete(repo.FullPath "tests/T.fsproj")
                let result = runStep "ok" { inRepository with Exclude = [ "**" ] } repo
                Expect.isFalse ((string result.Outcome).Contains "leaves out all of them") "the tool gets it"

            testCase "errors of an analyzer are findings"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files
                let result = runStep "error" inRepository repo
                Expect.equal result.Outcome Finished "it did its work"
                Expect.equal (result.Findings |> List.map _.Severity) [ Severity.Error ] "an error"

            testCase "a result that is not complete fails the step"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files

                for mode, expected in
                    [
                        "incomplete", "did not see everything"
                        "crash", "no error that explains its exit code"
                        "unwritten", "Could not write sarif"
                        "unknown", "does not understand a message of FCC001"
                        "nothing", "gave no result"
                        "silent", "do not say which files they looked at"
                        "forged", "does not understand a message of FCC100"
                        "missing", "GATE002: fsharp-analyzers is not installed"
                    ] do
                    let result = runStep mode inRepository repo
                    Expect.stringContains (reasonOf result) expected mode

                    let output = outputOf result

                    Expect.isFalse
                        (output |> List.exists _.Contains("Analyzed file: "))
                        "the names of files do not take the place of an error"

                    if mode = "crash" then
                        Expect.contains output "the reason" "it is still there"

                    Expect.isEmpty result.Findings mode

            testCase "analyzers that are not there"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom(("empty/a.txt", "x") :: files)

                for paths in
                    [
                        []
                        [ "nowhere" ]
                        [ "empty" ]
                        [ "analyzers"; "{nuget}/no.such.package/1.0" ]
                    ] do
                    let reason = reasonOf (runStep "ok" { Paths = paths; Exclude = [] } repo)

                    Expect.stringStarts reason "GATE002: " $"{paths}"

            testCase "other analyzers are seen"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files

                let describe () =
                    FSharpAnalyzersStep.describeAnalyzers repo.Root [ "analyzers" ]
                    |> Async.RunSynchronously

                let before = describe ()
                Expect.equal (describe ()) before "the same"
                let time = File.GetLastWriteTimeUtc(repo.FullPath "analyzers/x.dll")
                repo.Write("analyzers/x.dll", "y")
                File.SetLastWriteTimeUtc(repo.FullPath "analyzers/x.dll", time)
                Expect.notEqual (describe ()) before "another content with the same size and time"

            testCase "gate doctor looks for the tool and the analyzers"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files

                let check state text =
                    Doctor.run (fun _ -> async.Return state) (Ok "x") (repo.Open()) (parse text)
                    |> Async.RunSynchronously
                    |> Doctor.report

                let text, isGood = check Tools.Available config
                Expect.isTrue isGood text
                Expect.stringContains text "ok       fsharp-analyzers is installed" "the tool"
                Expect.stringContains text "ok       the analyzers for F# are there" "the analyzers"

                let text, isGood =
                    check (Tools.Missing [ "install it" ]) (config.Replace("\"analyzers\" ]", "\"none\" ]"))

                Expect.isFalse isGood text
                Expect.stringContains text "problem  fsharp-analyzers is not installed" "no tool"
                Expect.stringContains text "problem  GATE002: there are no analyzers in none" "no analyzers"

            testCase "a solution without F#"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom(
                        files |> List.map (fun (path, text) -> path, text.Replace("fsproj", "csproj"))
                    )

                Expect.stringContains (reasonOf (runStep "ok" inRepository repo)) "no F# project" "said"
        ]

let private initTests =
    testCase "gate init adds the analyzers when they are there"
    <| fun () ->
        let path = "{nuget}/fsharp.cognitivecomplexity.analyzers/0.1.0/analyzers/dotnet/fs"

        let initIn files (found: string option) state =
            use repo = FixtureRepo.CreateFrom files

            let result =
                Init.runWith
                    (fun _ -> async.Return found)
                    (fun tool -> async.Return(state tool))
                    (repo.Open())
                    None
                    false

            let lines =
                Expect.wantOk (Async.RunSynchronously result) "written" |> String.concat "\n"

            let config =
                Expect.wantOk (parse (File.ReadAllText(repo.FullPath "gate.json"))) "valid"

            config.Steps |> List.tryFind (fun s -> s.Id = "fsharp-analyzers"), lines

        let init = initIn [ "A.fsproj", project ""; "A.fs", "module A" ]
        let step, _ = init (Some path) (fun _ -> Tools.Available)

        Expect.equal
            (step |> Option.map (fun s -> s.Work, s.DependsOn))
            (Some(Builtin(FSharpAnalyzers { Paths = [ path ]; Exclude = [] }), [ "build" ]))
            "the step"

        let step, lines =
            initIn
                [
                    "All.sln", solution
                    "src/A.fsproj", project ""
                    "src/A.fs", "module A"
                    // A project in the same directory stays in.
                    "src/A.Tests.fsproj", project "<PackageReference Include=\"Microsoft.NET.Test.Sdk\" />"
                    "tests/T.fsproj",
                    "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>"
                ]
                (Some path)
                (fun _ -> Tools.Available)

        Expect.equal
            (step |> Option.map _.Work)
            (Some(
                Builtin(
                    FSharpAnalyzers
                        {
                            Paths = [ path ]
                            Exclude = [ "src/A.Tests.fsproj"; "tests/T.fsproj" ]
                        }
                )
            ))
            "the projects with tests are left out, by their names"

        Expect.stringContains lines "leaves out src/A.Tests.fsproj, tests/T.fsproj" "and it says so"

        // Windows has no such names.
        if not (OperatingSystem.IsWindows()) then
            let step, _ =
                initIn
                    [
                        "src/A.fsproj", project ""
                        "src/*.fsproj", project "<PackageReference Include=\"Microsoft.NET.Test.Sdk\" />"
                        "All.sln", solution
                    ]
                    (Some path)
                    (fun _ -> Tools.Available)

            Expect.equal
                (step |> Option.map _.Work)
                (Some(Builtin(FSharpAnalyzers { Paths = [ path ]; Exclude = [] })))
                "a name that would match others is not written"

        let step, lines = init None (fun _ -> Tools.Available)
        Expect.isNone step "no analyzers"
        Expect.stringContains lines "Add FSharp.CognitiveComplexity.Analyzers to a project" "what to do"

        let step, lines =
            init (Some path) (fun tool ->
                if tool = Tools.fsharpAnalyzers then
                    Tools.Missing [ "dotnet tool install fsharp-analyzers" ]
                else
                    Tools.Available)

        Expect.isNone step "no tool"
        Expect.stringContains lines "  dotnet tool install fsharp-analyzers" "what to do"

        let step, lines =
            initIn [ "A.csproj", "<Project />"; "x.fsx", "" ] None (fun _ -> Tools.Available)

        Expect.isNone step "only a script"
        Expect.isFalse (lines.Contains "fsharp-analyzers") "nothing about it"

[<Tests>]
let tests =
    testSequenced (testList "FSharpAnalyzers" [ pureTests; stepTests; initTests ])
