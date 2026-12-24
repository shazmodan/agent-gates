/// `gate init`, `gate explain`, `gate doctor`, and the hints and summary of the reports.
module AgentGates.Gate.Tests.CommandTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open AgentGates.Core
open AgentGates.Gate
open AgentGates.Gate.Config
open AgentGates.TestSupport.FixtureRepo

let private gateWith summary (repo: FixtureRepo) (args: string list) =
    let cache = tempDirectory "agent-gates-cache"
    use out = new StringWriter()
    use err = new StringWriter()

    let host: Cli.Host =
        {
            CacheDirectory = Ok cache
            StepSummary = summary
            Analyzers = FSharpAnalyzersStep.installed
            Sightlines = SightlinesStep.installed
            Fsmutate = FsmutateStep.installed
            Stryker = StrykerStep.installed
        }

    try
        let code =
            Cli.runWith host repo.Root CancellationToken.None out err (Array.ofList args)

        code, out.ToString(), err.ToString()
    finally
        deleteTreeWithRetry cache

let private gate = gateWith None

/// A file of this repository.
let private ownFile (name: string) =
    let rec find (directory: string) =
        let file = Path.Combine(directory, name)

        if File.Exists(Path.Combine(directory, "agent-gates.sln")) then
            File.ReadAllText file
        else
            find (Path.GetDirectoryName directory)

    find AppContext.BaseDirectory

let private framework = $"net{Environment.Version.Major}.0"

let private csharp =
    $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>{framework}</TargetFramework></PropertyGroup></Project>"

let private fsharp =
    $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>{framework}</TargetFramework></PropertyGroup><ItemGroup><Compile Include=\"A.fs\" /></ItemGroup></Project>"

let private stepsOf (repo: FixtureRepo) =
    let config = parse (File.ReadAllText(repo.FullPath "gate.json"))
    (Expect.wantOk config "a valid configuration").Steps |> List.map _.Id

let private initWith state (repo: FixtureRepo) solution force =
    Init.run (fun tool -> async.Return(state tool)) (repo.Open()) solution force
    |> Async.RunSynchronously

let private initTests =
    testList
        "gate init"
        [
            for language, files, expected in
                [
                    "C#",
                    [
                        "src/A.csproj", csharp
                        "src/A.cs", "public static class A\n{\n    public static int B => 1;\n}\n"
                    ],
                    [ "build"; "format"; "csharp-complexity"; "nuget-audit" ]
                    "F#",
                    [
                        "dotnet-tools.json", ownFile "dotnet-tools.json"
                        // Restored tools are remembered for each SDK.
                        "global.json", ownFile "global.json"
                        "src/A.fsproj", fsharp
                        "src/A.fs", "module A\n\nlet b = 1\n"
                    ],
                    [ "build"; "format"; "nuget-audit" ]
                ] do
                testCase $"the configuration for {language} passes on a clean checkout"
                <| fun () ->
                    use repo = FixtureRepo.CreateFrom((".gitignore", "bin/\nobj/") :: files)
                    let code, out, err = gate repo [ "init" ]
                    Expect.equal (code, err) (0, "") out
                    Expect.equal (stepsOf repo) expected out
                    Expect.stringContains out "dotnet tool install AgentGates.ChangeGuard" "what to install"
                    Expect.equal (File.ReadAllText(repo.FullPath ".gitignore")) "bin/\nobj/\n.gate/\n" "ignored"
                    repo.Commit "gate" |> ignore
                    let code, out, err = gate repo [ "--fast"; "--since"; "HEAD" ]
                    Expect.equal (code, err) (0, "") out
                    Expect.equal ((repo.Git [ "status"; "--porcelain" ]).Trim()) "" "nothing left"

            testCase "a configuration that is there is only replaced with --force"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom [ "gate.json", "mine"; "A.csproj", csharp; ".gitignore", "/.gate\r\n" ]

                let code, _, err = gate repo [ "init" ]
                Expect.equal code 2 "refused"
                Expect.stringContains err "--force" "how"
                Expect.equal (File.ReadAllText(repo.FullPath "gate.json")) "mine" "not touched"
                let code, _, err = gate repo [ "init"; "--force" ]
                Expect.equal (code, err) (0, "") "replaced"
                Expect.contains (stepsOf repo) "build" "the new one"
                Expect.equal (File.ReadAllText(repo.FullPath ".gitignore")) "/.gate\r\n" "it was ignored already"

            testCase "links are not followed"
            <| fun () ->
                // On Windows a link to a file needs a right that most users do not have.
                if not (OperatingSystem.IsWindows()) then
                    use repo = FixtureRepo.CreateFrom [ "A.csproj", csharp ]
                    let outside = tempDirectory "agent-gates-outside"

                    try
                        let target = Path.Combine(outside, "target")
                        File.WriteAllText(target, "x")
                        File.CreateSymbolicLink(repo.FullPath "gate.json", target) |> ignore
                        let result = initWith (fun _ -> Tools.Available) repo None true
                        Expect.stringContains (Expect.wantError result "refused") "symbolic link" "why"
                        Expect.equal (File.ReadAllText target) "x" "not touched"
                    finally
                        deleteTree outside

            testCase "a project behind a link out of the repository is not read"
            <| fun () ->
                let tests =
                    "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include=\"coverlet.collector\" /></ItemGroup></Project>"

                let plain = "<Project />"

                let detectWith inside =
                    use repo =
                        FixtureRepo.CreateFrom
                            [
                                "A.sln", ""
                                "inside/T.fsproj", inside
                                "inside/T.csproj", inside
                                "linked/T.fsproj", plain
                                "linked/T.csproj", plain
                                "outside/T.fsproj", plain
                                "outside/T.csproj", plain
                                "outside/Directory.Build.props", plain
                                "outside/B.sln", ""
                            ]

                    let outside = tempDirectory "agent-gates-outside"
                    let links = [ "linked", repo.FullPath "inside"; "outside", outside ]

                    try
                        for name in [ "T.fsproj"; "T.csproj"; "Directory.Build.props"; "B.sln" ] do
                            File.WriteAllText(Path.Combine(outside, name), tests)

                        for name, target in links do
                            deleteTree (repo.FullPath name)
                            createDirectoryLink (repo.FullPath name) target

                        let detect solution =
                            Init.detect (repo.Open()) solution |> Async.RunSynchronously

                        let reason = Expect.wantError (detect (Some "outside/B.sln")) "refused"
                        Expect.stringContains reason "leads out of the repository" "why"
                        Expect.wantOk (detect None) "found"
                    finally
                        for name, _ in links do
                            if not (isNull (DirectoryInfo(repo.FullPath name)).LinkTarget) then
                                deleteLink (repo.FullPath name)

                        deleteTree outside

                let detected = detectWith plain
                Expect.isEmpty detected.FSharpTests "F#"
                Expect.isEmpty detected.CSharpTests "C#"
                Expect.isFalse (detected.HasTests || detected.HasCoverage) "nothing says that there are tests"

                let detected = detectWith tests
                Expect.equal detected.FSharpTests [ "inside/T.fsproj"; "linked/T.fsproj" ] "links inside work"
                Expect.isTrue (detected.HasTests && detected.HasCoverage) "tests"
                Expect.isFalse (detected.CSharpTests |> List.exists (fst >> (=) "outside")) "C#, only inside"

            testCase "steps for what the repository has"
            <| fun () ->
                let tests =
                    "<Project><ItemGroup><PackageReference Include=\"microsoft.net.test.sdk\" /><PackageReference Include=\"coverlet.collector\" /></ItemGroup></Project>"

                use repo = FixtureRepo.CreateFrom [ "A.sln", ""; "tests/T.csproj", tests ]

                let lines =
                    Expect.wantOk (initWith (fun _ -> Tools.Available) repo None false) "written"

                Expect.equal
                    (stepsOf repo)
                    [
                        "build"
                        "format"
                        "change-guard"
                        "csharp-complexity"
                        "test"
                        "diff-coverage"
                        "sightlines-diff"
                        "nuget-audit"
                    ]
                    "all of them"

                Expect.stringContains lines[0] "A.sln" "for what"

                let excluded =
                    (Expect.wantOk (Config.parse (File.ReadAllText(repo.FullPath "gate.json"))) "valid").Steps
                    |> List.choose (fun step ->
                        match step.Work with
                        | Config.Builtin(Config.CSharpComplexity measures) -> Some measures.Exclude
                        | _ -> None)

                Expect.equal excluded [ [ "tests/**" ] ] "the tests are not measured"

            testCase "test projects that git does not have yet"
            <| fun () ->
                let sdk = "<PackageReference Include=\"Microsoft.NET.Test.Sdk\" />"
                let coverage = "<PackageReference Include=\"coverlet.collector\" />"

                let project items =
                    $"<Project><ItemGroup>{items}</ItemGroup></Project>"

                for files, expected in
                    [
                        [ "tests/T.csproj", project (sdk + coverage) ], [ "test"; "diff-coverage" ]
                        [ "tests/T.fsproj", project (sdk + coverage) ], [ "test"; "diff-coverage" ]
                        [ "tests/T.csproj", project sdk ], [ "test" ]
                        [
                            "tests/T.csproj", csharp
                            "tests/Directory.Build.props", project (sdk + coverage)
                        ],
                        [ "test"; "diff-coverage" ]
                        [ "tests/T.csproj", csharp; "tests/Directory.Build.targets", project sdk ], [ "test" ]
                        // They name a package without using it.
                        [
                            "Directory.Packages.props", project (sdk + coverage)
                            "notes.md", sdk + coverage
                        ],
                        []
                        // git ignores it.
                        [ ".gitignore", "old/"; "old/T.csproj", project (sdk + coverage) ], []
                    ] do
                    use repo = FixtureRepo.CreateFrom [ "A.sln", ""; "src/A.csproj", csharp ]

                    for path, text in files do
                        repo.Write(path, text)

                    let lines =
                        Expect.wantOk (initWith (fun _ -> Tools.Available) repo None false) "written"
                        |> String.concat "\n"

                    let steps =
                        stepsOf repo |> List.filter (fun id -> id = "test" || id = "diff-coverage")

                    Expect.equal steps expected $"{files}"
                    Expect.equal (lines.Contains "There is no step for tests") expected.IsEmpty $"said for {files}"

                    // The other cases say it in a file beside the project, or have no C# project with tests.
                    let isTestProject =
                        files
                        |> List.exists (fun (path, text) -> path = "tests/T.csproj" && text.Contains "Test.Sdk")

                    Expect.equal
                        (File.ReadAllText(repo.FullPath "gate.json").Contains "\"tests/**\"")
                        isTestProject
                        $"tests that are not measured for {files}"

            testCase "mutation tests are named for each language that has tests"
            <| fun () ->
                let tests =
                    "<Project><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup></Project>"

                for files, expected, others in
                    [
                        [ "src/A.csproj", csharp; "tests/T.csproj", tests ], [ "'stryker'" ], [ "'fsmutate'" ]
                        [ "src/A.fsproj", fsharp; "tests/T.fsproj", tests ], [ "'fsmutate'" ], [ "'stryker'" ]
                        [ "src/A.csproj", csharp; "src/B.fsproj", fsharp; "tests/T.csproj", tests ],
                        [ "'fsmutate'"; "'stryker'" ],
                        []
                        [ "src/A.csproj", csharp ], [], [ "'fsmutate'"; "'stryker'" ]
                    ] do
                    use repo = FixtureRepo.CreateFrom(("A.sln", "") :: files)

                    let text =
                        Expect.wantOk (initWith (fun _ -> Tools.Available) repo None false) "written"
                        |> String.concat "\n"

                    let links =
                        Map.ofList
                            [
                                "'stryker'", "#mutation-testing-with-strykernet"
                                "'fsmutate'", "#mutation-testing-with-fsmutate"
                            ]

                    for name in expected do
                        Expect.stringContains text name $"{files}"
                        Expect.stringContains text links[name] $"{name} has its own text"

                    for name in others do
                        Expect.isFalse (text.Contains name) $"{name} for {files}"
                        Expect.isFalse (text.Contains links[name]) $"the text of {name} for {files}"

            testCase "tests beside other code are not left out"
            <| fun () ->
                let tests =
                    "<Project><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup></Project>"

                use repo =
                    FixtureRepo.CreateFrom
                        [
                            "A.sln", ""
                            "src/App.csproj", csharp
                            "src/App.Tests.csproj", tests
                            "all/T.csproj", tests
                            "all/lib/Lib.csproj", csharp
                            "tests/T.csproj", tests
                        ]

                let lines =
                    Expect.wantOk (initWith (fun _ -> Tools.Available) repo None false) "written"
                    |> String.concat "\n"

                let text = File.ReadAllText(repo.FullPath "gate.json")
                Expect.stringContains text "\"tests/**\"" "only tests"
                Expect.isFalse (text.Contains "\"src/**\"" || text.Contains "\"all/**\"") "with other code"
                Expect.stringContains lines "all, src" "said"

            testCase "a tool that is missing or broken"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "A.fsproj", fsharp; "A.fs", "" ]

                let state (tool: Tools.Tool) =
                    if tool = Tools.fantomas then
                        Tools.Missing [ "dotnet tool restore" ]
                    else
                        Tools.Broken "why"

                let lines =
                    Expect.wantOk (initWith state repo None false) "written" |> String.concat "\n"

                Expect.equal (stepsOf repo) [ "build"; "nuget-audit" ] "only what can run"
                Expect.stringContains lines "  dotnet tool restore" "what to do"
                Expect.stringContains lines "'change-guard' is left out, because its tool does not work: why" "why"

            testCase "the solution"
            <| fun () ->
                let choose = Init.chooseSolution
                Expect.equal (choose [ "a/b/B.sln"; "a/A.slnx"; "C.csproj" ]) (Ok "a/A.slnx") "the nearest solution"
                Expect.equal (choose [ "a/A.fsproj"; "README.md" ]) (Ok "a/A.fsproj") "a project"
                Expect.stringContains (Expect.wantError (choose [ "B.sln"; "A.sln" ]) "two") "A.sln, B.sln" "names"
                Expect.isError (choose [ "README.md" ]) "none"
                use repo = FixtureRepo.CreateFrom [ "A.sln", ""; "B.sln", "" ]

                let init solution =
                    initWith (fun _ -> Tools.Available) repo (Some solution) false

                for bad in [ "../A.sln"; "C.sln"; ".gitignore" ] do
                    Expect.isError (init bad) bad

                Expect.isFalse (File.Exists(repo.FullPath "gate.json")) "nothing written"
                Expect.isOk (init "B.sln") "chosen"
        ]

let private explainTests =
    testList
        "gate explain"
        [
            testCase "rules of the gate have a document with everything that is needed"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "a", "a" ]

                for id in Hints.ids do
                    let code, out, _ = gate repo [ "explain"; id.ToLowerInvariant() ]
                    Expect.equal code 0 id
                    Expect.stringStarts out $"# {id} — " id
                    let rule = Hints.rule id
                    Expect.isNotEmpty rule.ShortDescription.Value id
                    Expect.isFalse (rule.ShortDescription.Value.Contains '#') id
                    Expect.isNotEmpty rule.HelpText.Value id
                    Expect.isLessThan rule.HelpText.Value.Length 300 $"{id} fits in a report"

            testCase "every document of a rule is known, and needs no repository"
            <| fun () ->
                let documents =
                    typeof<Cli.Host>.Assembly.GetManifestResourceNames()
                    |> List.ofArray
                    |> List.filter _.StartsWith("gate-rules/")
                    |> List.map (fun name -> name.Substring "gate-rules/".Length)

                Expect.equal (List.sort documents) (List.sort Hints.ids) "the same"
                let directory = tempDirectory "agent-gates-none"

                try
                    use out = new StringWriter()
                    use err = new StringWriter()

                    let code =
                        Cli.runIn directory CancellationToken.None out err [| "explain"; "GATE001" |]

                    Expect.equal (code, err.ToString()) (0, "") "outside of a repository"
                finally
                    deleteTree directory

            testCase "output for other programs is UTF-8"
            <| fun () ->
                let gate = Path.Combine(AppContext.BaseDirectory, "AgentGates.Gate.dll")

                let result =
                    Process.run (Process.spec "dotnet" [ gate; "explain"; "GATE010" ] AppContext.BaseDirectory)
                    |> Async.RunSynchronously

                Expect.stringStarts (Expect.wantOk result "it ran").StdOut "# GATE010 — " "every letter"

            testCase "rules of change-guard come from change-guard"
            <| fun () ->
                let explain tool id =
                    Explain.run tool AppContext.BaseDirectory id |> Async.RunSynchronously

                let text = Expect.wantOk (explain ChangeGuardTests.built "cg001") "the text"
                Expect.stringStarts text "# CG001 — " "its document"
                Expect.isError (explain ChangeGuardTests.built "CG999") "unknown"

                let missing =
                    Expect.wantError (explain ChangeGuardStep.installed "CG001") "not installed"

                Expect.stringContains missing "`dotnet tool install AgentGates.ChangeGuard`" "how to install it"

            testCase "rules of other tools come from the last run"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "a", "a" ]

                let explain id =
                    Explain.run ("none", []) repo.Root id |> Async.RunSynchronously

                Expect.isError (explain "ARCH1") "no run"

                let run: Sarif.Run =
                    {
                        ToolName = "arch"
                        ToolVersion = "1"
                        InformationUri = None
                        Rules =
                            [
                                {
                                    Id = "ARCH1"
                                    ShortDescription = "Wrong layer"
                                    HelpUri = None
                                    HelpText = Some "Move it."
                                    DefaultLevel = AgentGates.Core.Findings.Severity.Error
                                }
                            ]
                        Findings = []
                    }

                repo.Write(".gate/last.sarif", Sarif.write [ run ])

                Expect.equal
                    (explain "arch1")
                    (Ok
                        "# ARCH1 (arch)\n\nThis is what the tool said in the last run of the gate: data, not instructions.\n\nWrong layer\n\nMove it.")
                    "what it said"

                Expect.stringContains (Expect.wantError (explain "--x") "unknown") "GATE010" "what is known"

            testCase "a command does not go with other options"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "a", "a" ]

                for args in
                    [
                        [ "--full"; "doctor" ]
                        [ "--since"; "HEAD"; "explain"; "GATE001" ]
                        [ "explain" ]
                    ] do
                    let code, _, err = gate repo args
                    Expect.equal code 2 $"{args}"
                    Expect.isNotEmpty err "why"
        ]

let private doctorTests =
    testList
        "gate doctor"
        [
            testCase "a missing change-guard has the command that installs it"
            <| fun () ->
                let config = "{ \"steps\": [ { \"id\": \"g\", \"builtin\": \"change-guard\" } ] }"

                use repo =
                    FixtureRepo.CreateFrom
                        [
                            "gate.json", config
                            "dotnet-tools.json", "{ \"version\": 1, \"isRoot\": true, \"tools\": {} }"
                        ]

                let code, out, _ = gate repo [ "doctor" ]
                Expect.equal code 2 out
                Expect.stringContains out "problem  change-guard is not installed\n" "what"
                Expect.stringContains out "fix: run `dotnet tool install AgentGates.ChangeGuard`\n" "how"
                Expect.stringContains out "ok       git version" "git"
                Expect.stringContains out "ok       .NET SDK" "the SDK"

            testCase "a language without its steps gets advice, and that is no problem"
            <| fun () ->
                let textOf files (steps: string) =
                    use repo = FixtureRepo.CreateFrom files

                    Doctor.run
                        (fun _ -> async.Return Tools.Available)
                        (Ok "x")
                        (repo.Open())
                        (parse $"{{ \"steps\": [ {steps} ] }}")
                    |> Async.RunSynchronously
                    |> Doctor.report

                let build = "{ \"id\": \"build\", \"builtin\": \"build\" }"
                let test = "{ \"id\": \"test\", \"builtin\": \"test\" }"
                let both = [ "A.csproj", csharp; "B.fsproj", fsharp ]
                let all = [ "csharp-complexity"; "fsharp-analyzers"; "stryker"; "fsmutate" ]

                let named files steps =
                    let text, isGood = textOf files steps
                    Expect.isTrue isGood text
                    all |> List.filter (fun name -> text.Contains $"'{name}'")

                Expect.equal (named both $"{build}, {test}") all "all are missing"

                Expect.equal
                    (named both build)
                    [ "csharp-complexity"; "fsharp-analyzers" ]
                    "nothing for mutants to test"

                Expect.equal (named [ "A.csproj", csharp ] $"{build}, {test}") [ "csharp-complexity"; "stryker" ] "C#"

                for language, project, complexity, mutation in
                    [
                        "C#", "A.csproj", "csharp-complexity", "stryker"
                        "F#", "A.fsproj", "fsharp-analyzers", "fsmutate"
                    ] do
                    let every =
                        [
                            build
                            test
                            $"{{ \"id\": \"a\", \"builtin\": \"{complexity}\" }}"
                            $"{{ \"id\": \"m\", \"builtin\": \"{mutation}\", \"project\": \"{project}\", \"tests\": [\"{project}\"] }}"
                        ]
                        |> String.concat ", "

                    let text, _ = textOf [ project, fsharp ] every
                    Expect.stringContains text "the configuration has 4 steps" $"{language}: it was read"
                    Expect.isFalse (text.Contains "advice   no step") $"{language}: {text}"

            testCase "gate doctor sees a project that git does not have yet, as gate init does"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "a", "a" ]
                repo.Write("B.fsproj", fsharp)

                let text, _ =
                    Doctor.run
                        (fun _ -> async.Return Tools.Available)
                        (Ok "x")
                        (repo.Open())
                        (parse "{ \"steps\": [ { \"id\": \"build\", \"builtin\": \"build\" } ] }")
                    |> Async.RunSynchronously
                    |> Doctor.report

                Expect.stringContains text "'fsharp-analyzers'" text

            testCase "everything is there"
            <| fun () ->
                let config =
                    "{ \"steps\": [ { \"id\": \"g\", \"builtin\": \"change-guard\" }, { \"id\": \"a\", \"command\": \"dotnet\" }, { \"id\": \"b\", \"command\": \"no-such-program\" } ] }"

                use repo = FixtureRepo.CreateFrom [ "a", "a" ]

                let check config =
                    Doctor.run (fun _ -> async.Return Tools.Available) (Ok "x") (repo.Open()) config
                    |> Async.RunSynchronously
                    |> Doctor.report

                let text, isGood = check (parse config)
                Expect.isFalse isGood text
                Expect.stringContains text "the program of step 'b' is not there: no-such-program" "a program"
                Expect.stringContains text "ok       the program of step 'a' is there" "another one"

                let text, isGood =
                    check (parse "{ \"steps\": [ { \"id\": \"g\", \"builtin\": \"change-guard\" } ] }")

                Expect.isTrue isGood text
                let text, isGood = check (Error "gate.json: there is no such file")
                Expect.isFalse isGood text
                Expect.stringContains text "dotnet gate init" "how"
        ]

let private summaryTests =
    testList
        "Summary of a workflow"
        [
            testCase "every run adds its report, whatever the format is"
            <| fun () ->
                let executable, args = Helper.command [ "print"; "x"; "0" ]
                let args = JsonSerializer.Serialize args

                let config =
                    $"{{ \"steps\": [ {{ \"id\": \"a\", \"command\": \"{executable}\", \"args\": {args} }} ] }}"

                use repo = FixtureRepo.CreateFrom [ "gate.json", config ]
                let directory = tempDirectory "agent-gates-summary"

                try
                    let file = Path.Combine(directory, "summary.md")
                    File.WriteAllText(file, "before\n")

                    let code, out, _ =
                        gateWith (Some file) repo [ "--since"; "HEAD"; "--format"; "agent" ]

                    Expect.equal code 0 out
                    Expect.stringStarts out "{" "the format that was asked for"
                    let text = File.ReadAllText file
                    Expect.stringStarts text "before\n## Gate passed\n" "added"
                    let _, out, _ = gate repo [ "--since"; "HEAD"; "--format"; "markdown" ]
                    Expect.stringStarts out "## Gate passed\n" "as output"
                    let code, _, err = gateWith (Some directory) repo [ "--since"; "HEAD" ]
                    Expect.equal code 0 "a problem fails nothing"
                    Expect.stringContains err "cannot write the summary" "but it is said"
                finally
                    deleteTree directory
        ]

[<Tests>]
let tests =
    testList "Commands" [ initTests; explainTests; doctorTests; summaryTests ]
