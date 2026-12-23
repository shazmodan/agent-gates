/// The steps in a solution with projects in C# and F# that call each other: a problem is found in both languages.
module AgentGates.Gate.Tests.MixedTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Gate
open AgentGates.Gate.Config
open AgentGates.TestSupport.FixtureRepo

let private repository =
    let rec find (directory: DirectoryInfo) =
        if isNull directory then
            failwith "agent-gates.sln is not above the tests"
        elif File.Exists(Path.Combine(directory.FullName, "agent-gates.sln")) then
            directory.FullName
        else
            find directory.Parent

    find (DirectoryInfo AppContext.BaseDirectory)

let private config =
    let step id dependsOn =
        $"{{ \"id\": \"{id}\", \"builtin\": \"{id}\", \"modes\": [ \"full\" ], \"dependsOn\": [ {dependsOn} ] }}"

    [
        step "build" ""
        step "format" ""
        step "test" "\"build\""
        step "diff-coverage" "\"test\""
    ]
    |> String.concat ", "
    |> sprintf "{ \"solution\": \"Mixed.slnx\", \"steps\": [ %s ] }"

let private files =
    let source = Path.Combine(repository, "tests", "fixtures", "Mixed")

    [
        for file in Directory.GetFiles(source, "*", SearchOption.AllDirectories) do
            let path = Path.GetRelativePath(source, file).Replace('\\', '/')
            let parts = path.Split '/'

            if not (Array.contains "bin" parts || Array.contains "obj" parts) then
                path, (File.ReadAllText file).ReplaceLineEndings "\n"

        // The same SDK and Fantomas as here.
        for path in [ "global.json"; "dotnet-tools.json" ] do
            path, File.ReadAllText(Path.Combine(repository, path))

        ".gitignore", "bin/\nobj/\n.gate/\n"
        "gate.json", config
    ]

let private withGate (work: (FixtureRepo -> int * (string * string) list * string) -> unit) =
    let cache = tempDirectory "agent-gates-cache"

    let gate (repo: FixtureRepo) =
        use out = new StringWriter()
        use err = new StringWriter()

        let host: Cli.Host =
            {
                CacheDirectory = Ok cache
                StepSummary = None
                Analyzers = FSharpAnalyzersStep.installed
                Sightlines = SightlinesStep.installed
                Fsmutate = FsmutateStep.installed
                Stryker = StrykerStep.installed
            }

        let code =
            Cli.runWith
                host
                repo.Root
                CancellationToken.None
                out
                err
                [| "--full"; "--since"; "HEAD"; "--format"; "agent" |]

        let text = out.ToString() + err.ToString()
        use report = JsonDocument.Parse(out.ToString())

        let found =
            [
                for finding in report.RootElement.GetProperty("regressions").EnumerateArray() do
                    // A test that fails has no file.
                    let place =
                        match finding.TryGetProperty "file" with
                        | true, file -> file.GetString()
                        | false, _ -> finding.GetProperty("message").GetString()

                    finding.GetProperty("rule").GetString(), place
            ]

        code, List.sort found, text

    try
        work gate
    finally
        deleteTreeWithRetry cache

/// The rules of the architecture, with a module of each language that must stay pure.
let private architectureFiles =
    let manifest =
        "{ \"version\": 1, \"isRoot\": true, \"tools\": { \"sightlines\": { \"version\": \"0.1.1\", \"commands\": [ \"sightlines\" ] } } }"

    let step =
        "{ \"id\": \"arch\", \"builtin\": \"sightlines-diff\", \"modes\": [ \"full\" ] }"

    (files
     |> List.filter (fun (path, _) -> path <> "dotnet-tools.json" && path <> "gate.json"))
    @ [
        "dotnet-tools.json", manifest
        "gate.json", $"{{ \"solution\": \"Mixed.slnx\", \"steps\": [ {step} ] }}"
        "sightlines.json", "{ \"pure\": [ \"FsLib.Discount\", \"CsLib\" ] }"
        // The tool comes from nuget.org, whatever sources this computer has.
        "nuget.config",
        "<configuration><packageSources><clear /><add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" /></packageSources></configuration>"
    ]

[<Tests>]
let tests =
    testSequenced (
        testList
            "Mixed solution"
            [
                testCase "a problem in each language is found by each step"
                <| fun () ->
                    withGate (fun gate ->
                        use repo = FixtureRepo.CreateFrom files

                        repo.Write(
                            "CsLib/Price.cs",
                            "namespace CsLib;\n\npublic static class Price\n{\n    public static int Total(int price, int count) => price * count;\n"
                            + "    public static int Half(int price) { int unused;   return price / 2; }\n}\n"
                        )

                        repo.Write(
                            "FsLib/Discount.fs",
                            "module FsLib.Discount\n\nopen CsLib\n\nlet total price count =\n    let full = Price.Total(price, count)\n    if full >= 100 then full - 10 else full\n\n"
                            + "let first   items =\n    match items with\n    | x :: _ -> x + 1\n"
                        )

                        repo.Write(
                            "CsApp.Tests/MoreTests.cs",
                            "using Xunit;\n\nnamespace CsApp.Tests;\n\npublic class MoreTests\n{\n    [Fact]\n    public void Bad_cs() => Assert.Equal(1, 2);\n}\n"
                        )

                        repo.Write(
                            "FsLib.Tests/Tests.fs",
                            "module FsLib.Tests.DiscountTests\n\nopen Xunit\n\n[<Fact>]\nlet ``bad fs`` () = Assert.Equal(1, 2)\n"
                        )

                        let code, found, text = gate repo
                        Expect.equal code 1 text

                        Expect.equal
                            found
                            [
                                "CS0168", "CsLib/Price.cs"
                                "FS0025", "FsLib/Discount.fs"
                                "GATE010", "CsLib/Price.cs"
                                "GATE010", "FsLib/Discount.fs"
                                "GATE020", "CsApp.Tests/MoreTests.cs"
                                "GATE020", "FsLib.Tests/Tests.fs"
                                "GATE030",
                                "tests run 0.0 % of the changed lines (0 of 3), and 80 % are needed; not run: FsLib/Discount.fs: 10-11; CsLib/Price.cs: 6"
                            ]
                            text)

                testCase "the real Sightlines finds a new effect in a pure module of each language"
                <| fun () ->
                    withGate (fun gate ->
                        use repo = FixtureRepo.CreateFrom architectureFiles

                        let restored =
                            { Process.spec "dotnet" [ "tool"; "restore" ] repo.Root with
                                Timeout = TimeSpan.FromMinutes 2.0
                            }
                            |> Process.run
                            |> Async.RunSynchronously

                        let restored = Expect.wantOk restored "dotnet tool restore"
                        Expect.equal restored.ExitCode 0 (restored.StdOut + restored.StdErr)

                        repo.Write(
                            "CsLib/Price.cs",
                            "namespace CsLib;\n\npublic static class Price\n{\n    public static int Total(int price, int count) => price * count;\n"
                            + "    public static void Log(string path) => System.IO.File.WriteAllText(path, \"x\");\n}\n"
                        )

                        repo.Write(
                            "FsLib/Discount.fs",
                            File.ReadAllText(repo.FullPath "FsLib/Discount.fs")
                            + "\nlet log (path: string) = System.IO.File.WriteAllText(path, \"x\")\n"
                        )

                        let code, found, text = gate repo

                        Expect.equal
                            (code, found)
                            (1, [ "FP013", "CsLib/Price.cs"; "FP013", "FsLib/Discount.fs" ])
                            text

                        // Without a model of the base, the same two would be found.
                        use report = JsonDocument.Parse text

                        Expect.equal
                            (report.RootElement.GetProperty("classification").GetString())
                            "compared with the base"
                            text)

                testCase "change-guard finds suppressions in both languages"
                <| fun () ->
                    use repo = FixtureRepo.CreateFrom files

                    for path, line in
                        [
                            "CsLib/Price.cs", "#pragma warning disable CS0168\n"
                            "FsLib/Discount.fs", "#nowarn \"25\"\n"
                        ] do
                        repo.Write(path, File.ReadAllText(repo.FullPath path) + line)

                    let step: Step =
                        {
                            Id = "change-guard"
                            Work = Builtin ChangeGuard
                            Args = []
                            Modes = set [ Fast ]
                            DependsOn = []
                            Timeout = TimeSpan.FromMinutes 2.0
                            Threshold = None
                        }

                    let result =
                        async {
                            let! opened = Git.openRepo repo.Root

                            return!
                                ChangeGuardStep.run
                                    ChangeGuardTests.built
                                    (Expect.wantOk opened "the repository")
                                    (Some "HEAD")
                                    Severity.Error
                                    false
                                    step
                        }
                        |> Async.RunSynchronously

                    let found =
                        result.Findings
                        |> List.choose (fun f -> f.Location |> Option.map (fun l -> f.RuleId, l.Path))
                        |> List.sort

                    Expect.equal found [ "CG001", "CsLib/Price.cs"; "CG001", "FsLib/Discount.fs" ] "both"
            ]
    )
