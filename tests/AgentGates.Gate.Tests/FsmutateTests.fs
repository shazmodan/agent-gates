/// The step that runs fsmutate. In the first tests a small program stands in for it (see `Helper.main`).
module AgentGates.Gate.Tests.FsmutateTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open AgentGates.Gate
open AgentGates.TestSupport.FixtureRepo

let private root =
    let rec find (directory: string) =
        if File.Exists(Path.Combine(directory, "agent-gates.sln")) then
            directory
        else
            find (Path.GetDirectoryName directory)

    find AppContext.BaseDirectory

let private config (more: string) (policy: string) =
    $"{{ {policy} \"steps\": [ {{ \"id\": \"mutants\", \"builtin\": \"fsmutate\", \"project\": \"src/A.fsproj\", \"tests\": [ \"tests/T.fsproj\", \"tests/U.fsproj\" ]{more} }} ] }}"

let private run (tool: string * string list) (repo: FixtureRepo) =
    use out = new StringWriter()
    use err = new StringWriter()

    let host: Cli.Host =
        {
            CacheDirectory = Error "nothing runs on the base"
            StepSummary = None
            Analyzers = FSharpAnalyzersStep.installed
            Sightlines = SightlinesStep.installed
            Fsmutate = tool
            Stryker = StrykerStep.installed
        }

    let code =
        Cli.runWith host repo.Root CancellationToken.None out err [| "--full"; "--since"; "HEAD"; "--format"; "agent" |]

    Expect.equal (err.ToString()) "" "no tool error"
    code, out.ToString()

let private regressions (output: string) =
    use report = JsonDocument.Parse output

    [
        for item in report.RootElement.GetProperty("regressions").EnumerateArray() ->
            item.GetProperty("rule").GetString()
    ]

/// Calls `work` with a function that runs the gate, and gives its arguments for fsmutate too.
let private withGate config (work: FixtureRepo -> (string -> int * string * string list) -> unit) =
    let directory = tempDirectory "agent-gates-mutants"

    try
        use repo = FixtureRepo.CreateFrom [ "gate.json", config; "src/A.fs", "module A\n" ]
        let log = Path.Combine(directory, "log.txt")

        work repo (fun mode ->
            let code, output = run (Helper.command [ "mutate"; mode; log ]) repo
            code, output, List.ofArray (File.ReadAllLines log))
    finally
        deleteTreeWithRetry directory

let private stepTests =
    testList
        "Step"
        [
            testCase "a low score fails with all that no test notices"
            <| fun () ->
                withGate (config "" "") (fun repo gate ->
                    let code, output, args = gate "low"

                    Expect.equal (code, regressions output) (1, [ "FSM003"; "FSM001"; "FSM002" ]) output
                    Expect.stringContains output "Add or strengthen a test that fails for the changed version" "hint"

                    Expect.equal
                        args
                        [
                            "--project"
                            "src/A.fsproj"
                            "--tests"
                            "tests/T.fsproj"
                            "--tests"
                            "tests/U.fsproj"
                            "--since"
                            repo.Git [ "rev-parse"; "HEAD" ] |> _.Trim()
                            "--threshold"
                            "70"
                            "--format"
                            "sarif"
                            "--output"
                            ".gate/run/mutants/fsmutate.sarif"
                        ]
                        "arguments")

            testCase "with a good score the survivors are for information"
            <| fun () ->
                withGate (config "" "") (fun _ gate ->
                    let code, output, _ = gate "good"
                    Expect.equal (code, regressions output) (0, []) output
                    Expect.stringContains output "\"notes\":2" "they are counted")

            testCase "the threshold is that of the step, or else of the policy"
            <| fun () ->
                let policy = "\"policy\": { \"newCode\": { \"mutationScore\": 55 } },"

                for more, expected in [ "", "55"; ", \"threshold\": 90", "90" ] do
                    withGate (config more policy) (fun _ gate ->
                        let _, _, args = gate "good"
                        Expect.equal (args |> List.skipWhile ((<>) "--threshold") |> List.item 1) expected more)

            testCase "a tool that is missing, or could not do its work"
            <| fun () ->
                withGate (config "" "") (fun _ gate ->
                    for mode, expected in
                        [
                            "missing", "GATE002: fsmutate is not installed"
                            "crash", "fsmutate ended with exit code 2"
                            "nothing", "fsmutate gave no result"
                            "wrong-code", "does not fit its result"
                            "wrong-result", "does not fit its result"
                        ] do
                        let code, output, _ = gate mode
                        Expect.equal (code, regressions output) (1, []) output
                        use report = JsonDocument.Parse output
                        Expect.stringContains (report.RootElement.GetProperty("failedSteps").ToString()) expected mode)
        ]

let private doctorTests =
    testCase "gate doctor looks for the tool"
    <| fun () ->
        use repo = FixtureRepo.CreateFrom [ "a", "a" ]

        for state, expected, isGood in
            [
                Tools.Available, "ok       fsmutate is installed", true
                Tools.Missing [ "install it" ], "problem  fsmutate is not installed", false
            ] do
            let find tool =
                async.Return(if tool = Tools.fsmutate then state else Tools.Available)

            let text, good =
                Doctor.run find (Ok "x") (repo.Open()) (Config.parse (config "" ""))
                |> Async.RunSynchronously
                |> Doctor.report

            Expect.stringContains text expected "the tool"
            Expect.equal good isGood text

let private toolTests =
    testCase "the real tool: a limit without a test for it fails, and passes with the test"
    <| fun () ->
        let framework = $"net{Environment.Version.Major}.0"

        let tool =
            let name = "AgentGates.FsMutate"
            let configuration = DirectoryInfo(AppContext.BaseDirectory).Parent.Name
            Path.Combine(root, "src", name, "bin", configuration, framework, $"{name}.dll")

        let project (kind: string) (items: string) =
            $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>{framework}</TargetFramework>{kind}</PropertyGroup><ItemGroup>{items}</ItemGroup></Project>"

        let tests (more: string) =
            "module Tests\n\nopen Expecto\n\n[<Tests>]\nlet tests =\n    testCase \"limit\" (fun () ->\n"
            + "        Expect.isFalse (Rules.isFree 10) \"low\"\n"
            + more
            + "        Expect.isTrue (Rules.isFree 200) \"high\")\n\n"
            + "[<EntryPoint>]\nlet main args = runTestsInAssemblyWithCLIArgs [] args\n"

        use repo =
            FixtureRepo.CreateFrom
                [
                    "gate.json",
                    "{ \"steps\": [ { \"id\": \"mutants\", \"builtin\": \"fsmutate\", \"project\": \"src/A.fsproj\", \"tests\": [ \"tests/T.fsproj\" ] } ] }"
                    "global.json", File.ReadAllText(Path.Combine(root, "global.json"))
                    ".gitignore", "bin/\nobj/\n"
                    "src/A.fsproj", project "" "<Compile Include=\"Rules.fs\" />"
                    "src/Rules.fs", "module Rules\n\nlet isFree (total: int) = false\n"
                    "tests/T.fsproj",
                    project
                        "<OutputType>Exe</OutputType>"
                        "<Compile Include=\"Tests.fs\" /><ProjectReference Include=\"../src/A.fsproj\" /><PackageReference Include=\"Expecto\" Version=\"10.2.3\" />"
                    "tests/Tests.fs", tests ""
                ]

        repo.Write("src/Rules.fs", "module Rules\n\nlet isFree (total: int) = total >= 100\n")
        let code, output = run ("dotnet", [ tool ]) repo
        Expect.equal (code, regressions output) (1, [ "FSM003"; "FSM001" ]) output
        Expect.stringContains output "`total >= 100` becomes `total > 100`" "the change"

        repo.Write("tests/Tests.fs", tests "        Expect.isTrue (Rules.isFree 100) \"limit\"\n")
        let code, output = run ("dotnet", [ tool ]) repo
        Expect.equal (code, regressions output) (0, []) output

[<Tests>]
let tests = testSequenced (testList "Mutants" [ stepTests; doctorTests; toolTests ])
