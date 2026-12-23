/// Changes of the files that decide what the gate runs.
module AgentGates.Gate.Tests.GateFilesTests

open System.IO
open System.Threading
open Expecto
open AgentGates.Core
open AgentGates.Gate
open AgentGates.TestSupport.FixtureRepo

let private git (repo: FixtureRepo) (args: string list) = repo.Git args |> ignore

let private commit (repo: FixtureRepo) =
    git repo [ "add"; "-A" ]
    git repo [ "commit"; "-m"; "change" ]

/// A gate with one step that always passes.
let private config since =
    let executable, args = Helper.command [ "print"; "x"; "0" ]

    let json (text: string) =
        "\"" + text.Replace("\\", "\\\\") + "\""

    let args = args |> List.map json |> String.concat ", "
    $"{{ \"since\": \"{since}\", \"steps\": [ {{ \"id\": \"a\", \"command\": {json executable}, \"args\": [{args}] }} ] }}"

let private gate (repo: FixtureRepo) args =
    use out = new StringWriter()
    use err = new StringWriter()
    let code = Cli.runIn repo.Root CancellationToken.None out err (Array.ofList args)
    code, out.ToString() + err.ToString()

/// The paths that the gate reports for uncommitted changes.
let private touched (repo: FixtureRepo) =
    async {
        let! opened = Git.openRepo repo.Root
        let opened = Expect.wantOk opened "the repository"
        return! GateFiles.check opened (Some "HEAD")
    }
    |> Async.RunSynchronously
    |> fun result -> Expect.wantOk result "a result"
    |> Option.map _.Findings
    |> Option.defaultValue []
    |> List.map _.Location.Value.Path
    |> List.sort

[<Tests>]
let tests =
    testList
        "Files of the gate"
        [
            testCase "files that decide what runs"
            <| fun () ->
                for path in
                    [
                        "gate.json"
                        "dotnet-tools.json"
                        ".config/dotnet-tools.json"
                        "NuGet.Config"
                        "global.json"
                        "src/Directory.Build.rsp"
                        "src/a/.fantomasignore"
                    ] do
                    Expect.isTrue (GateFiles.isGuarded path) path

                Expect.isTrue (GateFiles.isGuarded "src/fcc.json") "the limits of the analyzers"
                Expect.isTrue (GateFiles.isGuarded "src/sightlines.json") "the rules of Sightlines"
                Expect.isTrue (GateFiles.isGuarded "src/floorplan.json") "the same with the name that they had before"

                for path in [ "src/gate.json"; "src/global.json"; "a-nuget.config"; "src/A.cs" ] do
                    Expect.isFalse (GateFiles.isGuarded path) path

            testCase "changed, new, removed, renamed and ignored files"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom
                        [
                            "gate.json", "{}"
                            "global.json", "{}"
                            "src/.fantomasignore", "a long enough text to see that this file was renamed\n"
                            ".gitignore", "nuget.config\n"
                            "src/A.cs", "a"
                        ]

                repo.Write("src/A.cs", "b")
                Expect.isEmpty (touched repo) "an ordinary change"
                repo.Write("gate.json", "{ }")
                repo.Write(".config/dotnet-tools.json", "{}")
                repo.Write("nuget.config", "<configuration />")
                File.Delete(repo.FullPath "global.json")
                git repo [ "mv"; "src/.fantomasignore"; "src/other" ]

                Expect.equal
                    (touched repo)
                    [
                        ".config/dotnet-tools.json"
                        "gate.json"
                        "global.json"
                        "nuget.config"
                        "src/.fantomasignore"
                    ]
                    "each of them"

            testCase "an ignored file in a directory with known files"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom
                        [ ".gitignore", "*.rsp\n.fantomasignore\nnode_modules/\n"; "src/a/b/A.fs", "a" ]

                repo.Write("src/Directory.Build.rsp", "-p:A=B")
                repo.Write("src/a/b/.fantomasignore", "*")
                repo.Write("new/B.fs", "b")
                repo.Write("new/MSBuild.rsp", "-p:A=B")
                // Nothing that is built is there.
                repo.Write("node_modules/x/MSBuild.rsp", "-p:A=B")

                Expect.equal
                    (touched repo)
                    [ "new/MSBuild.rsp"; "src/Directory.Build.rsp"; "src/a/b/.fantomasignore" ]
                    "each of them"

            testCase "a change cannot remove the check, also not with its own base, and a person can accept it"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "gate.json", config "main" ]
                git repo [ "checkout"; "-b"; "work" ]
                repo.Write("a.txt", "a")
                commit repo
                let code, output = gate repo []
                Expect.equal code 0 output
                repo.Write("gate.json", config "HEAD")
                commit repo
                let code, output = gate repo []
                Expect.equal code 1 output
                Expect.stringContains output "error (gate) GATE003 gate.json: " "why"
                let code, output = gate repo [ "--accept-gate-change" ]
                Expect.equal code 0 output
                Expect.stringContains output "1 notes" "it is counted"
                let sarif = File.ReadAllText(repo.FullPath ".gate/last.sarif")
                Expect.stringContains sarif "accepted with --accept-gate-change" "it stays in the SARIF report"
                let code, output = gate repo [ "--accept-gate-change"; "--since"; "main" ]
                Expect.equal code 0 output

            testCase "without a branch to compare with, the base of gate.json is not used"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "gate.json", config "main" ]
                repo.Write("gate.json", config "HEAD")
                commit repo
                let code, output = gate repo []
                Expect.equal code 2 output
                Expect.stringContains output "--since" "what to do"
                let code, output = gate repo [ "--accept-gate-change" ]
                Expect.equal code 0 output

                Expect.stringContains
                    output
                    "skipped (the files that decide what the gate runs were not checked: "
                    "said"

                Expect.stringContains output "'main' is the same commit as HEAD" "and why"
                let code, output = gate repo [ "--accept-gate-change"; "--since"; "missing" ]
                Expect.equal code 2 output
                let code, output = gate repo [ "--since"; "HEAD~1" ]
                Expect.equal code 1 output
                Expect.stringContains output "GATE003 gate.json" "why"
                let code, output = gate repo [ "--since"; "HEAD" ]
                Expect.equal code 0 output

                git repo [ "branch"; "-m"; "other" ]
                let code, output = gate repo []
                Expect.equal code 2 output

            testCase "the files with rules that sightlines.json names"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom
                        [
                            "app/sightlines.json",
                            "// rules\n{ \"catalogs\": [ \"rules/ours.json\", \"./hidden.json\", \"../../out.json\" ] }"
                            "app/rules/ours.json", "{}"
                            "app/other.json", "{}"
                            "lib/sightlines.json", "{ \"catalogs\": 1 }"
                            ".gitignore", "hidden.json\n"
                        ]

                Expect.equal (touched repo) [] "no change"
                repo.Write("app/other.json", "{ }")
                Expect.equal (touched repo) [] "not named"
                repo.Write("app/rules/ours.json", "{ \"remove\": [] }")
                Expect.equal (touched repo) [ "app/rules/ours.json" ] "changed"
                repo.Write("app/hidden.json", "{}")
                Expect.equal (touched repo |> List.sort) [ "app/hidden.json"; "app/rules/ours.json" ] "ignored by git"

            testCase "a file of the gate that is a link"
            <| fun () ->
                // Windows needs a right for it that not everybody has.
                if not (System.OperatingSystem.IsWindows()) then
                    use repo = FixtureRepo.CreateFrom [ "rules.json", "{}" ]
                    File.CreateSymbolicLink(repo.FullPath "sightlines.json", "rules.json") |> ignore
                    git repo [ "add"; "-A" ]
                    git repo [ "commit"; "-q"; "-m"; "link" ]
                    Expect.equal (touched repo) [ "sightlines.json" ] "its text is in another file"

            testCase "an ignored file that differs in case from a tracked one"
            <| fun () ->
                // Where that is one file, there is nothing to report.
                if not GateFiles.ignoreCase then
                    use repo =
                        FixtureRepo.CreateFrom [ "NuGet.Config", "<configuration />"; ".gitignore", "nuget.config\n" ]

                    repo.Write("nuget.config", "<configuration />")
                    Expect.equal (touched repo) [ "nuget.config" ] "the second file"
        ]
