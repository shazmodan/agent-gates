/// The step that compares the architecture. A small program stands in for Sightlines (see `Helper.main`),
/// because it is fast and can fail on demand. `MixedTests.fs` has a test with the real one.
module AgentGates.Gate.Tests.SightlinesTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open AgentGates.Gate
open AgentGates.Gate.Config
open AgentGates.TestSupport.FixtureRepo

let private configWith (policy: string) =
    $"{{ \"solution\": \"app/All.sln\", {policy} \"steps\": [ {{ \"id\": \"arch\", \"builtin\": \"sightlines-diff\", \"modes\": [ \"full\" ] }} ] }}"

let private files =
    [
        "gate.json", configWith ""
        "app/All.sln", ""
        "app/sightlines.json", "{ \"pure\": [ \"Clean\", \"Old\" ] }"
        "app/src/Clean.fs", "module Clean\nlet f x = x\n"
        "app/src/Free.fs", "module Free\nlet f x = x\n"
        "app/src/Old.fs", "module Old\n// effect\n"
    ]

/// Runs gates that share a directory for the results of the base. The number is how often a model was made.
let private withGate (work: (string -> FixtureRepo -> string list -> int * string * int) -> unit) =
    let cache = tempDirectory "agent-gates-cache"
    let log = Path.Combine(cache, "log.txt")

    let gate mode (repo: FixtureRepo) args =
        use out = new StringWriter()
        use err = new StringWriter()
        File.WriteAllText(log, "")

        let host: Cli.Host =
            {
                CacheDirectory = Ok cache
                StepSummary = None
                Analyzers = FSharpAnalyzersStep.installed
                Sightlines = Helper.command [ "sightlines"; mode; log ]
                Fsmutate = FsmutateStep.installed
                Stryker = StrykerStep.installed
            }

        let args = [ "--full"; "--since"; "HEAD"; "--format"; "agent" ] @ args

        let code =
            Cli.runWith host repo.Root CancellationToken.None out err (Array.ofList args)

        Expect.equal (err.ToString()) "" "no tool error"
        code, out.ToString(), (File.ReadAllLines log).Length

    try
        work gate
    finally
        deleteTreeWithRetry cache

let private regressions (output: string) =
    use report = JsonDocument.Parse output

    [
        for item in report.RootElement.GetProperty("regressions").EnumerateArray() ->
            let text (name: string) = item.GetProperty(name).GetString()
            text "rule", text "file"
    ]

let private failures (output: string) =
    use report = JsonDocument.Parse output
    report.RootElement.GetProperty("failedSteps").ToString()

let private stepTests =
    testList
        "Architecture"
        [
            testCase "an effect in a module that must be pure is a regression, and an old one is not"
            <| fun () ->
                withGate (fun gate ->
                    use repo = FixtureRepo.CreateFrom files
                    repo.Write("app/src/Free.fs", "module Free\nlet f x = x + 1\n")
                    repo.Write("app/src/Old.fs", "module Old\n\n// effect\nlet g = 1\n")
                    let code, output, models = gate "ok" repo []
                    Expect.equal (code, regressions output, models) (0, [], 2) output

                    repo.Write("app/src/Clean.fs", "module Clean\n// effect\n")
                    let code, output, models = gate "ok" repo []
                    Expect.equal (code, regressions output) (1, [ "FP013", "app/src/Clean.fs" ]) output
                    Expect.equal models 1 "the model of the base is remembered"
                    Expect.stringContains output "pass the data in as a value" "the hint"

                    let _, _, models = gate "ok" repo [ "--refresh-baseline" ]
                    Expect.equal models 2 "made again")

            testCase "a module that broke the rule already and gets worse is a regression"
            <| fun () ->
                withGate (fun gate ->
                    use repo = FixtureRepo.CreateFrom files
                    repo.Write("app/src/Old.fs", "module Old\n// effect more\n")
                    let code, output, _ = gate "ok" repo []
                    Expect.equal (code, regressions output) (1, [ "FP013", "app/src/Old.fs" ]) output)

            testCase "warnings fail the gate only when the policy says so"
            <| fun () ->
                withGate (fun gate ->
                    for policy, expected in
                        [
                            "", (0, [])
                            "\"policy\": { \"failOn\": \"warning\" },", (1, [ "FP001", "app/src/Free.fs" ])
                        ] do
                        let files =
                            files
                            |> List.map (fun (path, text) ->
                                path, (if path = "gate.json" then configWith policy else text))

                        use repo = FixtureRepo.CreateFrom files
                        repo.Write("app/src/Free.fs", "module Free\n// effect\n")
                        let code, output, _ = gate "ok" repo []
                        Expect.equal (code, regressions output) expected output)

            testCase "a rule that is new makes nothing new of what the base has"
            <| fun () ->
                withGate (fun gate ->
                    let before =
                        files
                        |> List.map (fun (path, text) -> path, (if path = "app/sightlines.json" then "{ }" else text))

                    use repo = FixtureRepo.CreateFrom before
                    repo.Write("app/sightlines.json", "{ \"pure\": [ \"Clean\", \"Old\" ] }")
                    let code, output, _ = gate "ok" repo []

                    Expect.equal
                        (code, regressions output)
                        (1, [ "GATE003", "app/sightlines.json" ])
                        "only the change of the rules")

            testCase "without the base, broken rules in changed files"
            <| fun () ->
                withGate (fun gate ->
                    use repo = FixtureRepo.CreateFrom files
                    repo.Write("app/src/Clean.fs", "module Clean\n// effect\n")
                    let code, output, models = gate "ok" repo [ "--no-baseline" ]
                    Expect.equal (code, regressions output, models) (1, [ "FP013", "app/src/Clean.fs" ], 1) output)

            testCase "a tool that is missing, or could not do its work"
            <| fun () ->
                withGate (fun gate ->
                    use repo = FixtureRepo.CreateFrom files
                    repo.Write("app/src/Clean.fs", "module Clean\n// effect\n")

                    for mode, expected in
                        [
                            "missing", "GATE002: Sightlines is not installed"
                            "crash", "sightlines analyze ended with exit code 2"
                            "stale", "sightlines analyze could not build the solution"
                            "stale-failed", "sightlines analyze could not build the solution"
                            "wrong-code", "does not fit its result"
                        ] do
                        let code, output, _ = gate mode repo [ "--refresh-baseline" ]
                        Expect.equal code 1 output
                        Expect.stringContains (failures output) expected mode

                        Expect.equal
                            (output.Contains "`dotnet tool install Sightlines`")
                            (mode = "missing")
                            "how to install it, only when it is missing")

            testCase "rules in a file with the name that it had before are not left out without a word"
            <| fun () ->
                withGate (fun gate ->
                    for path in [ "app/floorplan.json"; "floorplan.json" ] do
                        use repo = FixtureRepo.CreateFrom((path, "{ \"pure\": [ \"Clean\" ] }") :: files)
                        let code, output, _ = gate "ok" repo []
                        Expect.equal code 1 output
                        Expect.stringContains (failures output) $"{path} is not read any more" path

                        File.Delete(repo.FullPath path)
                        let code, output, _ = gate "ok" repo []
                        Expect.equal (code, regressions output) (1, [ "GATE003", path ]) "a person looks at it")

            testCase "a project is not a solution"
            <| fun () ->
                withGate (fun gate ->
                    let config = (configWith "").Replace("All.sln", "A.fsproj")
                    use repo = FixtureRepo.CreateFrom [ "gate.json", config; "app/A.fsproj", "" ]
                    let code, output, _ = gate "ok" repo []
                    Expect.equal code 1 output
                    Expect.stringContains (failures output) "Sightlines needs a solution" "said")
        ]

let private initTests =
    testCase "gate init adds the step to a solution with F# when the tool is there"
    <| fun () ->
        let init files state =
            use repo = FixtureRepo.CreateFrom files

            let result =
                Init.runWith
                    (fun _ -> async.Return None)
                    (fun tool -> async.Return(if tool = Tools.sightlines then state else Tools.Available))
                    (repo.Open())
                    None
                    false

            let lines =
                Expect.wantOk (Async.RunSynchronously result) "written" |> String.concat "\n"

            let config =
                Expect.wantOk (parse (File.ReadAllText(repo.FullPath "gate.json"))) "valid"

            config.Steps |> List.exists (fun s -> s.Work = Builtin SightlinesDiff), lines

        let withSolution = [ "A.sln", ""; "A.fsproj", "<Project />" ]
        Expect.isTrue (fst (init withSolution Tools.Available)) "there"
        Expect.isFalse (fst (init [ "A.fsproj", "<Project />" ] Tools.Available)) "no solution"
        Expect.isTrue (fst (init [ "A.sln", ""; "A.csproj", "<Project />" ] Tools.Available)) "with C# only, too"

        let isThere, lines =
            init withSolution (Tools.Missing(Tools.installCommands "none" Tools.sightlines))

        Expect.isFalse isThere "no tool"
        let commands = lines.Split '\n' |> Array.map (fun line -> line.Trim())
        Expect.contains commands "dotnet tool install Sightlines" "from the sources of the repository"

[<Tests>]
let tests = testSequenced (testList "Sightlines" [ stepTests; initTests ])
