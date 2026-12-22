/// `gate init --fsharp-analyzers`: what it installs, and that a failure leaves nothing half done.
module AgentGates.Gate.Tests.AnalyzerSetupTests

open System
open System.IO
open Expecto
open AgentGates.Gate
open AgentGates.Gate.Config
open AgentGates.TestSupport.FixtureRepo

let private package = "FSharp.CognitiveComplexity.Analyzers"

let private project extra =
    $"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><Compile Include=\"A.fs\" />{extra}</ItemGroup></Project>"

let private testProject =
    project "<PackageReference Include=\"Microsoft.NET.Test.Sdk\" />"

let private manifest version =
    $"{{\"version\":1,\"isRoot\":true,\"tools\":{{\"fsharp-analyzers\":{{\"version\":\"{version}\",\"commands\":[\"fsharp-analyzers\"]}}}}}}"

let private oneProject = [ "src/A.fsproj", project ""; "src/A.fs", "module A\n" ]

/// Stands in for `dotnet`: writes what the real one would, keeps the calls, and fails at one of them.
type private FakeDotnet(repo: FixtureRepo, failAt: string) =
    let calls = ResizeArray<string>()

    member _.Calls = List.ofSeq calls

    member _.Run(args: string list) : Async<Result<unit, string>> =
        async {
            let call = String.concat " " args
            calls.Add call

            // The real one can fail after it wrote something.
            match args with
            | [ "new"; _ ] -> repo.Write(".config/dotnet-tools.json", "{\"version\":1,\"tools\":{}}")
            | "tool" :: "install" :: _ ->
                let path =
                    if File.Exists(repo.FullPath "dotnet-tools.json") then
                        "dotnet-tools.json"
                    else
                        ".config/dotnet-tools.json"

                repo.Write(path, manifest "0.43.1")
            | "add" :: path :: _ ->
                repo.Write(path, project $"<PackageReference Include=\"{package}\" Version=\"0.1.1\" />")

                if File.Exists(repo.FullPath "Directory.Packages.props") then
                    repo.Write("Directory.Packages.props", "<Project>changed</Project>")
            | _ -> ()

            return
                if failAt <> "" && call.Contains failAt then
                    Error "no network"
                else
                    Ok()
        }

let private setUpWith (dotnet: FakeDotnet) toolState hasAnalyzers (repo: FixtureRepo) force =
    let host: AnalyzerSetup.Host =
        {
            Dotnet = dotnet.Run
            Find =
                fun tool ->
                    async.Return(
                        if tool = Tools.fsharpAnalyzers then
                            toolState
                        else
                            Tools.Available
                    )
            FindAnalyzers =
                fun paths ->
                    async.Return(
                        if hasAnalyzers then
                            Ok paths
                        else
                            Error "GATE002: there are no analyzers"
                    )
        }

    Init.runWithAnalyzers host (repo.Open()) None force |> Async.RunSynchronously

let private setUp dotnet repo =
    setUpWith dotnet Tools.Available true repo false

let private snapshot (repo: FixtureRepo) =
    Directory.GetFiles(repo.Root, "*", SearchOption.AllDirectories)
    |> Array.map (fun path -> Path.GetRelativePath(repo.Root, path).Replace('\\', '/'))
    |> Array.filter (fun path -> not (path.StartsWith ".git/"))
    |> Array.sort
    |> Array.map (fun path -> path, File.ReadAllText(repo.FullPath path))
    |> List.ofArray

let private stepOf (repo: FixtureRepo) =
    let config =
        Expect.wantOk (parse (File.ReadAllText(repo.FullPath "gate.json"))) "valid"

    config.Steps
    |> List.tryPick (fun step ->
        match step.Work with
        | Builtin(FSharpAnalyzers analyzers) -> Some analyzers.Paths
        | _ -> None)

let private path =
    "{nuget}/fsharp.cognitivecomplexity.analyzers/0.1.1/analyzers/dotnet/fs"

let private installTool = "tool install fsharp-analyzers --version 0.43.1"

let private addPackage target =
    $"add {target} package {package} --version 0.1.1"

[<Tests>]
let tests =
    testList
        "gate init --fsharp-analyzers"
        [
            testCase "a repository without anything gets the tool, the package and the step"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom oneProject
                let dotnet = FakeDotnet(repo, "")
                let lines = Expect.wantOk (setUp dotnet repo) "set up" |> String.concat "\n"

                Expect.equal
                    dotnet.Calls
                    [ "new tool-manifest"; installTool; addPackage "./src/A.fsproj" ]
                    "what it ran"

                Expect.equal (stepOf repo) (Some [ path ]) "the step"
                Expect.stringContains lines "src/A.fsproj" "which project"
                Expect.stringContains lines "fsharp-analyzers 0.43.1" "which tool"

            testCase "a tool manifest that is there is used"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom(("dotnet-tools.json", "{\"version\":1,\"tools\":{}}") :: oneProject)

                let dotnet = FakeDotnet(repo, "")
                Expect.isOk (setUp dotnet repo) "set up"
                Expect.equal dotnet.Calls [ installTool; addPackage "./src/A.fsproj" ] "no new manifest"

            testCase "what is installed already is only restored"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom
                        [
                            "dotnet-tools.json", manifest "0.43.1"
                            "src/A.fsproj", project $"<PackageReference Include=\"{package}\" Version=\"0.1.1\" />"
                            "src/A.fs", "module A\n"
                        ]

                let dotnet = FakeDotnet(repo, "")
                Expect.isOk (setUp dotnet repo) "set up"
                Expect.equal dotnet.Calls [ "tool restore"; "restore ./src/A.fsproj" ] "nothing installed"
                Expect.equal (stepOf repo) (Some [ path ]) "the step"

            testCase "other versions are refused, because the tool and the package have to fit together"
            <| fun () ->
                for name, files in
                    [
                        "the tool", ("dotnet-tools.json", manifest "0.39.2") :: oneProject
                        "the package",
                        [
                            "src/A.fsproj", project $"<PackageReference Include=\"{package}\" Version=\"0.9.0\" />"
                            "src/A.fs", "module A\n"
                        ]
                        "the package, with central versions",
                        [
                            "Directory.Packages.props",
                            $"<Project><ItemGroup><PackageVersion Include=\"{package}\" Version=\"0.9.0\" /></ItemGroup></Project>"
                            "src/A.fsproj", project $"<PackageReference Include=\"{package}\" />"
                            "src/A.fs", "module A\n"
                        ]
                    ] do
                    use repo = FixtureRepo.CreateFrom files
                    let before = snapshot repo
                    let dotnet = FakeDotnet(repo, "")
                    let reason = Expect.wantError (setUp dotnet repo) name
                    Expect.stringContains reason "0." $"{name}: which version"
                    Expect.isEmpty dotnet.Calls $"{name}: nothing ran"
                    Expect.equal (snapshot repo) before $"{name}: not touched"

            testCase "the package goes to a project without tests, the nearest to the top"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom
                        [
                            "All.slnx",
                            "<Solution><Project Path=\"a/deep/D.fsproj\" /><Project Path=\"src/B.fsproj\" /><Project Path=\"atests/T.fsproj\" /></Solution>"
                            "a/deep/D.fsproj", project ""
                            "src/B.fsproj", project ""
                            "atests/T.fsproj", testProject
                            "a/NotInTheSolution.fsproj", project ""
                        ]

                let dotnet = FakeDotnet(repo, "")
                Expect.isOk (setUp dotnet repo) "set up"
                Expect.contains dotnet.Calls (addPackage "./src/B.fsproj") "which one"

            testCase "nothing is changed without a project for the package"
            <| fun () ->
                for name, files in
                    [
                        "only C#", [ "A.csproj", "<Project />" ]
                        "only tests", [ "T.fsproj", testProject ]
                    ] do
                    use repo = FixtureRepo.CreateFrom files
                    let before = snapshot repo
                    let dotnet = FakeDotnet(repo, "")
                    let reason = Expect.wantError (setUp dotnet repo) name
                    Expect.stringContains reason "F# project" $"{name}: why"
                    Expect.isEmpty dotnet.Calls $"{name}: nothing ran"
                    Expect.equal (snapshot repo) before $"{name}: not touched"

            testCase "a gate.json that is there stops it before anything is installed"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom(("gate.json", "mine") :: oneProject)
                let dotnet = FakeDotnet(repo, "")
                let reason = Expect.wantError (setUp dotnet repo) "refused"
                Expect.stringContains reason "--force" "how"
                Expect.isEmpty dotnet.Calls "nothing ran"
                Expect.isOk (setUpWith dotnet Tools.Available true repo true) "with --force"
                Expect.equal (stepOf repo) (Some [ path ]) "replaced"

            testCase "a failure puts every file back"
            <| fun () ->
                let files =
                    ("Directory.Packages.props", "<Project>\r\n</Project>")
                    :: (".gitignore", "bin/")
                    :: ("gate.json", "mine")
                    :: oneProject

                for name, failAt, toolState, hasAnalyzers in
                    [
                        "the manifest", "new tool-manifest", Tools.Available, true
                        "the tool", "tool install", Tools.Available, true
                        "the package", "add ", Tools.Available, true
                        "the tool does not start", "", Tools.Broken "why", true
                        "the package has no analyzers", "", Tools.Available, false
                    ] do
                    use repo = FixtureRepo.CreateFrom files
                    let before = snapshot repo
                    let dotnet = FakeDotnet(repo, failAt)
                    Expect.isError (setUpWith dotnet toolState hasAnalyzers repo true) name
                    Expect.isNonEmpty dotnet.Calls $"{name}: it started"
                    Expect.equal (snapshot repo) before $"{name}: as before"
                    Expect.isFalse (Directory.Exists(repo.FullPath ".config")) $"{name}: no empty directory"

            testCase "links are not followed"
            <| fun () ->
                // On Windows a link to a file needs a right that most users do not have.
                if not (OperatingSystem.IsWindows()) then
                    let outside = tempDirectory "agent-gates-outside"

                    try
                        let target = Path.Combine(outside, "target")

                        for link in [ "dotnet-tools.json"; "src/A.fsproj"; "Directory.Packages.props" ] do
                            use repo = FixtureRepo.CreateFrom oneProject
                            File.WriteAllText(target, project "")
                            File.Delete(repo.FullPath link)
                            File.CreateSymbolicLink(repo.FullPath link, target) |> ignore
                            let dotnet = FakeDotnet(repo, "")
                            let reason = Expect.wantError (setUp dotnet repo) link
                            Expect.stringContains reason "symbolic link" $"{link}: why"
                            Expect.isEmpty dotnet.Calls $"{link}: nothing ran"
                            Expect.equal (File.ReadAllText target) (project "") $"{link}: not touched"
                    finally
                        deleteTree outside
        ]
