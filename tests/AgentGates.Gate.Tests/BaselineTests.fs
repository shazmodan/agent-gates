/// Old and new findings, with the steps run on the base.
module AgentGates.Gate.Tests.BaselineTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Gate
open AgentGates.Gate.Classify
open AgentGates.Gate.Config
open AgentGates.Gate.Step
open AgentGates.TestSupport.FixtureRepo

let private finding path line fingerprint : Finding =
    {
        Tool = "t"
        RuleId = "R1"
        Severity = Severity.Warning
        Message = "m"
        Location =
            Some
                { fileLocation path with
                    StartLine = line
                    EndLine = line
                }
        Fingerprint = fingerprint
        Properties = Map.empty
    }

let private measured direction (value: string) =
    { finding "a.cs" 1 "f" with
        Message = $"complexity {value}"
        Properties = Map [ "metric.value", value; "metric.direction", direction ]
    }

let private change path status lines : Diff.FileChange =
    {
        Path = path
        Status = status
        AddedLines = set lines
        RemovedLines = Set.empty
        IsBinary = false
    }

let private noChanges = changesOf false [] []

let private classes changes before now =
    byBaseline changes before now
    |> List.map (fun (f, c) -> f.Location.Value.StartLine, c)

let private pureTests =
    testList
        "Classification with a baseline"
        [
            testCase "new, old and gone"
            <| fun () ->
                Expect.equal
                    (classes
                        noChanges
                        [ finding "a.cs" 1 "a"; finding "a.cs" 2 "b" ]
                        [ finding "a.cs" 11 "a"; finding "a.cs" 3 "c" ])
                    [ 11, Legacy; 3, New; 2, Fixed ]
                    "a moved one is old"

            testCase "equal findings are counted, and those on changed lines are the new ones"
            <| fun () ->
                let changes = changesOf false [ change "a.cs" Diff.Modified [ 5 ] ] []
                let at line = finding "a.cs" line "a"
                Expect.equal (classes changes [ at 1 ] [ at 5; at 9 ]) [ 9, Legacy; 5, New ] "one more"

                Expect.equal
                    (classes changes [ at 1; at 2; at 3 ] [ at 1 ])
                    [ 1, Legacy; 2, Fixed; 3, Fixed ]
                    "two less"

            testCase "the tool and the rule are part of what is compared"
            <| fun () ->
                let old = finding "a.cs" 1 "a"

                for other in [ { old with Tool = "u" }; { old with RuleId = "R2" } ] do
                    Expect.equal (classes noChanges [ old ] [ other ]) [ 1, New; 1, Fixed ] "another one"

            testCase "a measured value that got worse"
            <| fun () ->
                let compare direction was is =
                    byBaseline noChanges [ measured direction was ] [ measured direction is ]
                    |> List.map (fun (f, c) -> f.Message, c)

                let higher = compare "higher-is-worse"
                Expect.equal (higher "12" "23") [ "complexity 23 (was 12 on the base)", Worsened ] "worse"
                Expect.equal (higher "12" "12") [ "complexity 12", Legacy ] "the same"
                Expect.equal (higher "12" "10") [ "complexity 10", Legacy ] "better, and not gone"
                Expect.equal (higher "9.5" "10") [ "complexity 10 (was 9.5 on the base)", Worsened ] "as numbers"
                let lower = compare "lower-is-worse"
                Expect.equal (lower "80" "70") [ "complexity 70 (was 80 on the base)", Worsened ] "worse"
                Expect.equal (lower "70" "80") [ "complexity 80", Legacy ] "better"
                Expect.equal (compare "sideways" "1" "2") [ "complexity 2", Legacy ] "an unknown direction"
                Expect.equal (higher "x" "2") [ "complexity 2", Legacy ] "no number"

            testCase "equal findings with values are compared from the worst"
            <| fun () ->
                let values = List.map (measured "higher-is-worse")

                Expect.equal
                    (byBaseline noChanges (values [ "5"; "20" ]) (values [ "20"; "5"; "3" ])
                     |> List.map snd)
                    [ Legacy; Legacy; New ]
                    "none got worse"

            testCase "worse is a regression, unless it is a note, and what is gone never is"
            <| fun () ->
                let warning = finding "a.cs" 1 "a"
                Expect.isTrue (isRegression Worsened warning) "worse"

                Expect.isFalse
                    (isRegression
                        Worsened
                        { warning with
                            Severity = Severity.Note
                        })
                    "a note"

                Expect.isFalse
                    (isRegression
                        Fixed
                        { warning with
                            Severity = Severity.Error
                        })
                    "gone"

            testCase "findings follow a file to its new name"
            <| fun () ->
                let own finding =
                    { finding with
                        Fingerprint = SarifInput.ownFingerprint "/r" finding
                    }

                let changes = changesOf false [ change "new.cs" (Diff.Renamed "old.cs") [] ] []
                let old = own (finding "old.cs" 1 "")
                let now = own (finding "new.cs" 1 "")
                Expect.equal (followRename "/r" changes old) now "the same finding"
                let ofTool = finding "old.cs" 1 "given"
                Expect.equal (followRename "/r" changes ofTool) ofTool "a fingerprint of the tool"
                let other = own (finding "other.cs" 1 "")
                Expect.equal (followRename "/r" changes other) other "another file"

            testCase "the directory of the repository is not part of a fingerprint"
            <| fun () ->
                let print root (message: string) =
                    SarifInput.ownFingerprint
                        root
                        { finding "a.cs" 1 "" with
                            Message = message
                        }

                let one = print @"C:\repo" @"see C:\repo\x and C:/repo/y"
                Expect.equal one (print @"D:\tmp\base" @"see D:\tmp\base\x and D:/tmp/base/y") "the same"
                Expect.notEqual one (print @"C:\repo" @"see C:\other\x and C:/repo/y") "another one"
        ]

let private step: Step =
    {
        Id = "s"
        Work = Builtin Build
        Args = []
        Modes = set [ Fast ]
        DependsOn = []
        Timeout = TimeSpan.FromMinutes 1.0
        Threshold = None
    }

let private finished (findings: Finding list) : StepResult =
    { failed "s" "" [] with
        Outcome = Finished
        Findings = findings
    }

/// Calls `work` with a directory that is removed afterwards.
let private withDirectory (work: string -> 'a) : 'a =
    let directory = tempDirectory "agent-gates-cache"

    try
        work directory
    finally
        deleteTreeWithRetry directory

let private settingOf (directory: string) (repo: FixtureRepo) runStep : Baseline.Setting =
    {
        Directory = directory
        Repo = repo.Open()
        BaseSha = (repo.Git [ "rev-parse"; "HEAD" ]).Trim()
        ConfigText = "{}"
        Refresh = false
        RunStep = runStep
        Models = System.Collections.Generic.Dictionary()
    }

let private worktrees (repo: FixtureRepo) =
    Git.worktrees (repo.Open())
    |> Async.RunSynchronously
    |> fun result -> Expect.wantOk result "the working trees"

let private runIn setting =
    let result = Baseline.run setting [ step ] |> Async.RunSynchronously
    (Expect.wantOk result "a baseline")["s"]

let private worktreeTests =
    testList
        "Runs on the base"
        [
            testCase "a result is remembered for the same base, configuration and repository"
            <| fun () ->
                withDirectory (fun directory ->
                    let files = [ "a.txt", "base" ]
                    use repo = FixtureRepo.CreateFrom files
                    let runs = ref 0

                    let found =
                        { measured "higher-is-worse" "12" with
                            Location = Some(fileLocation "å b/#.cs")
                        }

                    let runStep (tree: Git.Repo) _ =
                        async {
                            runs.Value <- runs.Value + 1
                            let text = File.ReadAllText(Path.Combine(Git.repoRoot tree, "a.txt"))
                            Expect.equal text "base" "the base, not the change"
                            let place = Path.Combine(Git.repoRoot tree, "x")
                            return finished [ { found with Message = $"see {place}" } ]
                        }

                    repo.Write("a.txt", "changed")
                    let setting = settingOf directory repo runStep
                    let place = Path.Combine(repo.Root, "x")
                    let expected = Ok [ { found with Message = $"see {place}" } ]
                    Expect.equal (runIn setting) expected "found"
                    Expect.equal (runIn setting) expected "remembered"
                    Expect.equal runs.Value 1 "it ran once"
                    Expect.equal (worktrees repo).Length 1 "only the main working tree"

                    runIn { setting with Refresh = true } |> ignore
                    Expect.equal runs.Value 2 "refreshed"
                    runIn { setting with ConfigText = "{ }" } |> ignore
                    Expect.equal runs.Value 3 "another configuration"

                    use other = FixtureRepo.CreateFrom files
                    let otherSetting = settingOf directory other runStep
                    Expect.equal otherSetting.BaseSha setting.BaseSha "the same commit"
                    runIn otherSetting |> ignore
                    Expect.equal runs.Value 4 "another repository"

                    // Its messages have other paths.
                    let second = Path.Combine(directory, "second")

                    Expect.isOk
                        (Git.addWorktree setting.Repo second setting.BaseSha |> Async.RunSynchronously)
                        "a tree"

                    let tree =
                        Expect.wantOk (Git.openRepo second |> Async.RunSynchronously) "the second tree"

                    let place = Path.Combine(Git.repoRoot tree, "x")

                    Expect.equal
                        (runIn { setting with Repo = tree })
                        (Ok [ { found with Message = $"see {place}" } ])
                        "another working tree"

                    Expect.equal runs.Value 5 "it ran"
                    repo.Git [ "remote"; "add"; "origin"; "https://example.invalid/x" ] |> ignore
                    runIn setting |> ignore
                    Expect.equal runs.Value 6 "another remote")

            testCase "a step that fails is tried again, and says why"
            <| fun () ->
                withDirectory (fun directory ->
                    use repo = FixtureRepo.CreateFrom [ "a.txt", "a" ]
                    let runs = ref 0

                    let runStep _ _ =
                        runs.Value <- runs.Value + 1
                        async.Return(failed "s" "broken" [])

                    let setting = settingOf directory repo runStep
                    Expect.equal (runIn setting) (Error "broken") "why"
                    runIn setting |> ignore
                    Expect.equal runs.Value 2 "again")

            testCase "results that are damaged or old are not used"
            <| fun () ->
                withDirectory (fun directory ->
                    use repo = FixtureRepo.CreateFrom [ "a.txt", "a" ]
                    let runs = ref 0

                    let runStep _ _ =
                        runs.Value <- runs.Value + 1
                        async.Return(finished [])

                    let setting = settingOf directory repo runStep
                    runIn setting |> ignore
                    runIn setting |> ignore
                    Expect.equal runs.Value 1 "no finding is a result too"

                    let file =
                        Directory.GetFiles(Path.Combine(directory, "baselines")) |> Array.exactlyOne

                    File.WriteAllText(file, "{")
                    runIn setting |> ignore
                    Expect.equal runs.Value 2 "damaged"
                    File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays -31.0)
                    let unrelated = Path.Combine(directory, "baselines", "old.sarif")
                    File.WriteAllText(unrelated, "x")
                    File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddDays -31.0)
                    runIn setting |> ignore
                    Expect.equal runs.Value 3 "old"
                    Expect.isFalse (File.Exists unrelated) "old ones are removed")

            testCase "the model of a step is remembered with its result"
            <| fun () ->
                withDirectory (fun directory ->
                    use repo = FixtureRepo.CreateFrom [ "a.txt", "a" ]
                    let runs = ref 0

                    let step =
                        { step with
                            Work = Builtin SightlinesDiff
                        }

                    /// With the text of the model that the step makes.
                    let runWith (model: string option) refresh =
                        let runStep (tree: Git.Repo) _ =
                            runs.Value <- runs.Value + 1

                            match model with
                            | None -> async.Return(failed "s" "broken" [])
                            | Some text ->
                                let file = Path.Combine(Git.repoRoot tree, ".gate/run/s", SightlinesStep.modelPath)
                                Directory.CreateDirectory(Path.GetDirectoryName file) |> ignore

                                if text <> "" then
                                    File.WriteAllText(file, text)

                                async.Return(finished [])

                        let setting =
                            { settingOf directory repo runStep with
                                Refresh = refresh
                            }

                        let result = Baseline.run setting [ step ] |> Async.RunSynchronously
                        let result = (Expect.wantOk result "a baseline")["s"]

                        let model =
                            match setting.Models.TryGetValue "s" with
                            | true, model -> Some model
                            | false, _ -> None

                        result, model, runs.Value

                    let file pattern =
                        Directory.GetFiles(Path.Combine(directory, "baselines"), pattern)
                        |> Array.exactlyOne

                    Expect.equal (runWith (Some "[1]") false) (Ok [], Some "[1]", 1) "made"
                    Expect.equal (runWith (Some "[2]") false) (Ok [], Some "[1]", 1) "remembered"
                    File.Delete(file "*.model.json")
                    Expect.equal (runWith (Some "[3]") false) (Ok [], Some "[3]", 2) "no model"
                    File.WriteAllText(file "*.model.json", "[")
                    Expect.equal (runWith (Some "[4]") false) (Ok [], Some "[4]", 3) "a damaged model"
                    File.Delete(file "*.sarif")
                    Expect.equal (runWith (Some "[5]") false) (Ok [], Some "[5]", 4) "no result"

                    // A step that fails, or makes none, never gives the one of an earlier run.
                    Expect.equal (runWith None true) (Error "broken", None, 5) "it failed"
                    let result, model, _ = runWith (Some "") true
                    Expect.isError result "it made no model"
                    Expect.equal model None "nothing old"

                    // Another program has it open, and nobody can write or read it.
                    use _ =
                        new FileStream(file "*.model.json", FileMode.Open, FileAccess.ReadWrite, FileShare.None)

                    let result, model, _ = runWith (Some "[6]") true
                    Expect.equal (result, model) (Ok [], Some "[6]") "this run has it"

                    Expect.equal
                        (Directory.GetFiles(Path.Combine(directory, "baselines"))).Length
                        2
                        "nothing unfinished is left")

            testCase "a run that is cancelled leaves no working tree"
            <| fun () ->
                withDirectory (fun directory ->
                    use repo = FixtureRepo.CreateFrom [ "a.txt", "a" ]
                    use cancellation = new CancellationTokenSource()

                    let runStep _ _ =
                        async {
                            cancellation.Cancel()
                            do! Async.Sleep 60_000
                            return finished []
                        }

                    let run = Baseline.run (settingOf directory repo runStep) [ step ]

                    Expect.throwsT<OperationCanceledException>
                        (fun () -> Async.RunSynchronously(run, cancellationToken = cancellation.Token) |> ignore)
                        "cancelled"

                    Expect.equal (worktrees repo).Length 1 "only the main working tree"
                    Expect.isEmpty (Directory.GetDirectories(Path.Combine(directory, "worktrees"))) "no files")

            testCase "what a killed run left is removed by the next one, and other working trees are not"
            <| fun () ->
                withDirectory (fun directory ->
                    use repo = FixtureRepo.CreateFrom [ "a.txt", "a" ]
                    let tree = ref ""

                    let runStep (repo: Git.Repo) _ =
                        tree.Value <- Git.repoRoot repo
                        async.Return(finished [])

                    let setting = settingOf directory repo runStep
                    runIn setting |> ignore

                    let add path =
                        let result =
                            Git.addWorktree setting.Repo path setting.BaseSha |> Async.RunSynchronously

                        Expect.isOk result "a working tree"

                    let mine = Path.Combine(directory, "mine")
                    let killed, killedWithoutFiles = tree.Value + "1", tree.Value + "2"
                    List.iter add [ mine; killed; killedWithoutFiles ]
                    deleteTree killedWithoutFiles
                    // As a drive that is not connected.
                    let away = Path.Combine(directory, "away")
                    add away
                    deleteTree away
                    Expect.equal (worktrees repo).Length 5 "all of them"

                    runIn setting |> ignore

                    Expect.equal
                        (worktrees repo |> List.map Path.GetFileName |> List.sort)
                        ([ Path.GetFileName repo.Root; "away"; "mine" ] |> List.sort)
                        "those of others"

                    Expect.isFalse (Directory.Exists killed) "no files")

            testCase "cleaning up does not follow links"
            <| fun () ->
                withDirectory (fun directory ->
                    use repo = FixtureRepo.CreateFrom [ "a.txt", "a" ]
                    let tree = ref ""

                    let runStep (repo: Git.Repo) _ =
                        tree.Value <- Git.repoRoot repo
                        async.Return(finished [])

                    let setting = settingOf directory repo runStep
                    runIn setting |> ignore
                    let outside = tempDirectory "agent-gates-outside"

                    try
                        let keep = Path.Combine(outside, "keep", "file")
                        Directory.CreateDirectory(Path.GetDirectoryName keep) |> ignore
                        File.WriteAllText(keep, "x")
                        let link = tree.Value + "1"
                        createDirectoryLink link outside
                        runIn setting |> ignore
                        Expect.isTrue (File.Exists keep) "not touched"
                        Expect.isFalse (Directory.Exists link) "the link is gone"

                        // The directory of all of them is a link.
                        let worktrees = Path.Combine(directory, "worktrees")
                        Directory.Delete worktrees
                        createDirectoryLink worktrees outside

                        Directory.CreateDirectory(Path.Combine(outside, Path.GetFileName link))
                        |> ignore

                        let result = Baseline.run setting [ step ] |> Async.RunSynchronously
                        Expect.stringContains (Expect.wantError result "refused") "is a link" "why"
                        Expect.equal (Directory.GetDirectories outside).Length 2 "not touched"
                        deleteLink worktrees
                    finally
                        deleteTree outside)

            testCase "a directory that others can write to is refused"
            <| fun () ->
                if not (OperatingSystem.IsWindows()) then
                    withDirectory (fun directory ->
                        use repo = FixtureRepo.CreateFrom [ "a.txt", "a" ]
                        let setting = settingOf directory repo (fun _ _ -> async.Return(finished []))
                        runIn setting |> ignore
                        let shared = Path.Combine(directory, "baselines")
                        File.SetUnixFileMode(shared, File.GetUnixFileMode shared ||| UnixFileMode.OtherWrite)
                        let result = Baseline.run setting [ step ] |> Async.RunSynchronously
                        Expect.stringContains (Expect.wantError result "refused") "other users" "why")

            testCase "only steps with a baseline run on the base"
            <| fun () ->
                let command baseline =
                    Command
                        {
                            Executable = "x"
                            Sarif = None
                            Baseline = baseline
                        }

                for work, expected in
                    [
                        Builtin Build, true
                        Builtin Builtin.Format, true
                        Builtin Test, false
                        Builtin DiffCoverage, false
                        Builtin ChangeGuard, false
                        Builtin NugetAudit, true
                        Builtin SightlinesDiff, true
                        Builtin(FSharpAnalyzers { Paths = []; IncludeTests = false }), true
                        Builtin(Fsmutate { Project = "a.fsproj"; Tests = [] }), false
                        command true, true
                        command false, false
                    ] do
                    Expect.equal (Baseline.hasBaseline { step with Work = work }) expected $"{work}"
        ]

let private framework = $"net{Environment.Version.Major}.0"

let private project =
    $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>{framework}</TargetFramework><Nullable>enable</Nullable></PropertyGroup></Project>"

let private warningIn (name: string) =
    $"public static class {name}\n{{\n    public static int F(string? s) => s.Length;\n}}\n"

let private host cacheDirectory : Cli.Host =
    {
        CacheDirectory = cacheDirectory
        StepSummary = None
        Analyzers = FSharpAnalyzersStep.installed
        Sightlines = SightlinesStep.installed
        Fsmutate = FsmutateStep.installed
        Stryker = StrykerStep.installed
    }

let private gate directory (repo: FixtureRepo) args =
    use out = new StringWriter()
    use err = new StringWriter()
    let args = [ "--since"; "HEAD"; "--format"; "agent" ] @ args

    let code =
        Cli.runWith (host (Ok directory)) repo.Root CancellationToken.None out err (Array.ofList args)

    Expect.equal (err.ToString()) "" "no tool error"
    code, out.ToString()

let private counts (output: string) =
    use report = JsonDocument.Parse output
    let counts = report.RootElement.GetProperty "counts"

    [ "regressions"; "legacy"; "fixed" ]
    |> List.map (fun name -> counts.GetProperty(name).GetInt32())

let private gateTests =
    testList
        "Gate with a baseline"
        [
            testCase "a build with one new, one old and one fixed warning"
            <| fun () ->
                withDirectory (fun directory ->
                    use repo =
                        FixtureRepo.CreateFrom
                            [
                                "a.csproj", project
                                ".gitignore", "bin/\nobj/\n"
                                "gate.json", "{ \"steps\": [ { \"id\": \"build\", \"builtin\": \"build\" } ] }"
                                "Old.cs", warningIn "Old"
                                "Gone.cs", warningIn "Gone"
                            ]

                    // It moves down, and the line that it is on now is no added one.
                    repo.Write("Old.cs", String.replicate 10 "// A comment.\n" + warningIn "Old")
                    repo.Write("Gone.cs", "public static class Gone { }\n")
                    repo.Write("New.cs", warningIn "New")
                    let code, first = gate directory repo []
                    Expect.equal code 1 first
                    Expect.equal (counts first) [ 1; 1; 1 ] first
                    Expect.stringContains first "\"file\":\"New.cs\"" "the new one"
                    Expect.stringContains first "\"classification\":\"compared with the base\"" "how"
                    let code, second = gate directory repo []
                    Expect.equal (code, second) (1, first) "the same with the remembered result"
                    let sarif = File.ReadAllText(repo.FullPath ".gate/last.sarif")

                    for name in [ "new"; "legacy"; "fixed" ] do
                        Expect.stringContains sarif $"\"gateClass\": \"{name}\"" name)

            testCase "a base on which a step cannot run is in the report, and changed lines count"
            <| fun () ->
                withDirectory (fun directory ->
                    let executable, args =
                        Helper.command [ "copy"; "result.json"; "{out}/a.sarif"; "0" ]

                    let args = JsonSerializer.Serialize args

                    let config =
                        $"{{ \"steps\": [ {{ \"id\": \"arch\", \"command\": \"{executable}\", \"args\": {args}, "
                        + "\"produces\": { \"sarif\": \"{out}/a.sarif\" }, \"baseline\": true } ] }"

                    use repo = FixtureRepo.CreateFrom [ "gate.json", config; "a.cs", "a\nb\n" ]

                    let write lines =
                        repo.Write(
                            "result.json",
                            Sarif.write
                                [
                                    {
                                        ToolName = "t"
                                        ToolVersion = "1"
                                        InformationUri = None
                                        Rules = []
                                        Findings = lines |> List.map (fun line -> finding "a.cs" line $"f{line}")
                                    }
                                ]
                        )

                    // There is no result on the base.
                    repo.Write("a.cs", "a\nc\n")
                    write [ 1; 2 ]
                    let code, output = gate directory repo []
                    Expect.equal code 1 output
                    Expect.equal (counts output) [ 1; 1; 0 ] output
                    Expect.stringContains output "'arch' could not run on the base (" "why"

                    let code, output = gate directory repo [ "--no-baseline" ]
                    Expect.equal code 1 output
                    Expect.stringContains output "no baseline: only findings on changed lines" "chosen"

                    // Now there is one.
                    repo.Commit "result" |> ignore
                    write [ 1; 2; 3 ]
                    let _, output = gate directory repo []
                    Expect.equal (counts output) [ 1; 2; 0 ] output)

            testCase "options that do not fit together"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "gate.json", "{}" ]
                use out = new StringWriter()
                use err = new StringWriter()
                let args = [| "--no-baseline"; "--refresh-baseline" |]

                let code =
                    Cli.runWith (host (Error "none")) repo.Root CancellationToken.None out err args

                Expect.equal code 2 "refused"
                Expect.stringContains (err.ToString()) "either" "why"
        ]

[<Tests>]
let tests = testList "Baseline" [ pureTests; worktreeTests; gateTests ]
