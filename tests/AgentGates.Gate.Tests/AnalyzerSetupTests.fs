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

/// Stands in for `dotnet`: writes what the real one would, keeps the calls that change something, and fails or
/// throws at one of them. `centralFile` is where the project has its package versions.
type private FakeDotnet(repo: FixtureRepo, failAt: string, ?throws: bool, ?centralFile: string) =
    let calls = ResizeArray<string>()

    let write (args: string list) =
        if args.Head = "new" then
            repo.Write(".config/dotnet-tools.json", "{\"version\":1,\"tools\":{}}")
        elif args.Head = "tool" && args[1] = "install" then
            let path =
                if File.Exists(repo.FullPath "dotnet-tools.json") then
                    "dotnet-tools.json"
                else
                    ".config/dotnet-tools.json"

            repo.Write(path, manifest "0.43.1")
        elif args.Head = "add" then
            repo.Write(args[1], project $"<PackageReference Include=\"{package}\" Version=\"0.2.0\" />")
            repo.Write("src/packages.lock.json", "{}")

            centralFile
            |> Option.iter (fun file -> repo.Write(file, "<Project>changed</Project>"))

    member _.Calls = List.ofSeq calls

    member _.Run(args: string list) : Async<Result<string, string>> =
        async {
            let call = String.concat " " args

            if args.Head = "msbuild" then
                let isCentral, file =
                    match centralFile with
                    | Some "" -> "true", ""
                    | Some file -> "true", Path.Combine(repo.Root, file).Replace('\\', '/')
                    | None -> "", ""

                return
                    Ok
                        $"{{\"Properties\":{{\"ManagePackageVersionsCentrally\":\"{isCentral}\",\"DirectoryPackagesPropsPath\":\"{file}\"}}}}"
            elif args.Head = "nuget" then
                return
                    Ok "E https://key-1@api.nuget.org/v3/index.json?key=key-2\nD https://off.example.org\nEM /machine\n"
            else
                calls.Add call
                // The real one can fail after it wrote something.
                write args

                if failAt <> "" && call.Contains failAt then
                    if defaultArg throws false then
                        invalidOp "stopped"

                    return Error "no network"
                else
                    return Ok ""
        }

let private hostWith (dotnet: FakeDotnet) toolState hasAnalyzers : AnalyzerSetup.Host =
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

let private setUpWith dotnet toolState hasAnalyzers (repo: FixtureRepo) force =
    let host = hostWith dotnet toolState hasAnalyzers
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
    "{nuget}/fsharp.cognitivecomplexity.analyzers/0.2.0/analyzers/dotnet/fs"

let private installTool = "tool install fsharp-analyzers --version 0.43.1"

let private addPackage target =
    $"add {target} package {package} --version 0.2.0"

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

                Expect.stringContains
                    lines
                    "sources of this repository are https://api.nuget.org/v3/index.json, /machine."
                    "from where"

            testCase "a project with central package versions"
            <| fun () ->
                let central = "Directory.Packages.props"
                use repo = FixtureRepo.CreateFrom((central, "<Project />") :: oneProject)
                let dotnet = FakeDotnet(repo, "", centralFile = central)
                Expect.isOk (setUp dotnet repo) "set up"
                Expect.contains dotnet.Calls (addPackage "./src/A.fsproj") "added"
                Expect.equal (stepOf repo) (Some [ path ]) "the step"

            testCase "central package versions in a file that is not of the repository are refused"
            <| fun () ->
                for file in [ "../Directory.Packages.props"; "ignored.props"; "versions.xml" ] do
                    use repo =
                        FixtureRepo.CreateFrom(
                            (".gitignore", "ignored.props")
                            :: ("ignored.props", "<Project />")
                            :: ("versions.xml", "<Project />")
                            :: oneProject
                        )

                    let before = snapshot repo
                    let dotnet = FakeDotnet(repo, "", centralFile = file)
                    let reason = Expect.wantError (setUp dotnet repo) file
                    Expect.stringContains reason "not a .props or .targets file of this repository" $"{file}: why"
                    Expect.isEmpty dotnet.Calls $"{file}: nothing ran"
                    Expect.equal (snapshot repo) before $"{file}: not touched"

            testCase "central package versions without a file for them"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom oneProject
                let dotnet = FakeDotnet(repo, "", centralFile = "")
                let reason = Expect.wantError (setUp dotnet repo) "refused"
                Expect.stringContains reason "has no Directory.Packages.props" "why"
                Expect.isEmpty dotnet.Calls "nothing ran"

            testCase "a file that cannot be read could name another version, so it is refused"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom(("Directory.Build.targets", "<Project />") :: oneProject)

                use _ =
                    new FileStream(
                        repo.FullPath "Directory.Build.targets",
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.None
                    )

                let dotnet = FakeDotnet(repo, "")

                // Without git, which cannot read it either.
                let result =
                    AnalyzerSetup.run
                        (hostWith dotnet Tools.Available true)
                        repo.Root
                        [ "Directory.Build.targets"; "src/A.fsproj" ]
                        "src/A.fsproj"
                        (fun _ _ -> async.Return(Ok()))
                    |> Async.RunSynchronously

                let reason = Expect.wantError result "refused"
                Expect.stringContains reason "Directory.Build.targets cannot be read" "why"
                Expect.isEmpty dotnet.Calls "nothing ran"

            testCase "a failure also says where packages come from"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom oneProject

                let reason =
                    Expect.wantError (setUp (FakeDotnet(repo, "tool install")) repo) "failed"

                Expect.stringContains
                    reason
                    "sources of this repository are https://api.nuget.org/v3/index.json"
                    "from where"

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
                            "src/A.fsproj", project $"<PackageReference Include=\"{package}\" Version=\"0.2.0\" />"
                            "src/A.fs", "module A\n"
                        ]

                let dotnet = FakeDotnet(repo, "")
                let lines = Expect.wantOk (setUp dotnet repo) "set up" |> String.concat "\n"
                Expect.equal dotnet.Calls [ "tool restore"; "restore ./src/A.fsproj" ] "nothing installed"
                Expect.stringContains lines "Restored the tools of the tool manifest." "all of them"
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
                        "the package, with its version in an element",
                        [
                            "src/A.fsproj",
                            project
                                $"<PackageReference Include=\"{package}\"><Version>0.9.0</Version></PackageReference>"
                            "src/A.fs", "module A\n"
                        ]
                        "the package, with names in another case",
                        [
                            "src/A.fsproj", project $"<PackageReference Include=\"{package}\" version=\"0.9.0\" />"
                            "src/A.fs", "module A\n"
                        ]
                        "the package, for all projects",
                        ("Directory.Packages.props",
                         $"<Project><ItemGroup><GlobalPackageReference Include=\"{package}\" Version=\"0.9.0\" /></ItemGroup></Project>")
                        :: oneProject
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

            testCase "the version of something else is not that of the package"
            <| fun () ->
                let text =
                    $"<Project><ItemGroup><PackageReference Include=\"{package}\" /><PackageReference Include=\"Other\"><Version>9.0.0</Version></PackageReference></ItemGroup><PropertyGroup><Version>3.0.0</Version></PropertyGroup></Project>"

                use repo = FixtureRepo.CreateFrom [ "src/A.fsproj", text; "src/A.fs", "module A\n" ]
                Expect.isOk (setUp (FakeDotnet(repo, "")) repo) "set up"

            testCase "a failure after gate.json was written puts every file back"
            <| fun () ->
                // Too large to add to it, which is seen last.
                let ignored = String('#', 1_000_001)
                use repo = FixtureRepo.CreateFrom((".gitignore", ignored) :: oneProject)
                let before = snapshot repo
                let dotnet = FakeDotnet(repo, "")
                let reason = Expect.wantError (setUp dotnet repo) "refused"
                Expect.stringContains reason ".gitignore is too large" "why"
                Expect.isNonEmpty dotnet.Calls "it installed"
                Expect.equal (snapshot repo) before "as before"

            testCase "something unexpected puts every file back"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom oneProject
                let before = snapshot repo
                let dotnet = FakeDotnet(repo, "add ", throws = true)
                Expect.throws (fun () -> setUp dotnet repo |> ignore) "not hidden"
                Expect.isNonEmpty dotnet.Calls "it started"
                Expect.equal (snapshot repo) before "as before"

            testCase "gate init without the option names it, and the version of the tool that fits"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom oneProject

                let find (tool: Tools.Tool) =
                    async.Return(Tools.Missing(Tools.installCommands repo.Root tool))

                let lines =
                    Init.run find (repo.Open()) None false
                    |> Async.RunSynchronously
                    |> fun result -> Expect.wantOk result "written"
                    |> String.concat "\n"

                Expect.stringContains lines "dotnet tool install fsharp-analyzers --version 0.43.1" "the version"
                Expect.stringContains lines "`dotnet gate init --force --fsharp-analyzers`" "the option"

            testCase "the option of the command line"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "A.csproj", "<Project />" ]
                use out = new StringWriter()
                use err = new StringWriter()

                let host: Cli.Host =
                    {
                        CacheDirectory = Error "none"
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
                        Threading.CancellationToken.None
                        out
                        err
                        [| "init"; "--fsharp-analyzers" |]

                Expect.equal code 2 "refused"
                Expect.stringContains (err.ToString()) "has no F# project" "by the setup"

            testCase "gate init keeps the version that the project uses"
            <| fun () ->
                let packages = tempDirectory "agent-gates-packages"

                try
                    let at version =
                        $"{{nuget}}/fsharp.cognitivecomplexity.analyzers/{version}/analyzers/dotnet/fs"

                    for version in [ "0.1.1"; "0.2.0" ] do
                        Directory.CreateDirectory((at version).Replace("{nuget}", packages)) |> ignore

                    let used = FSharpAnalyzersStep.usedIn packages
                    Expect.equal (used [ "0.1.1" ]) (Some(at "0.1.1")) "not the newest"
                    Expect.equal (used [ "0.3.0" ]) None "it is not there"
                    Expect.equal (used [ "../0.1.1" ]) (Some(at "0.2.0")) "no version"
                    Expect.equal (used []) (Some(at "0.2.0")) "not known"
                finally
                    deleteTreeWithRetry packages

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
                    let dotnet = FakeDotnet(repo, failAt, centralFile = "Directory.Packages.props")
                    Expect.isError (setUpWith dotnet toolState hasAnalyzers repo true) name
                    Expect.isNonEmpty dotnet.Calls $"{name}: it started"
                    Expect.equal (snapshot repo) before $"{name}: as before"
                    Expect.isFalse (Directory.Exists(repo.FullPath ".config")) $"{name}: no empty directory"

            testCase "a file behind a link out of the repository is refused, and nothing runs"
            <| fun () ->
                for name in
                    [
                        "B.fsproj"
                        "B.csproj"
                        "Directory.Build.props"
                        "Directory.Build.targets"
                        "packages.lock.json"
                    ] do
                    use repo = FixtureRepo.CreateFrom((("lib/" + name), project "") :: oneProject)
                    let outside = tempDirectory "agent-gates-outside"

                    try
                        File.WriteAllText(Path.Combine(outside, name), project "")
                        deleteTree (repo.FullPath "lib")
                        createDirectoryLink (repo.FullPath "lib") outside
                        let dotnet = FakeDotnet(repo, "add ")
                        let reason = Expect.wantError (setUp dotnet repo) name
                        Expect.stringContains reason $"lib/{name} is a symbolic link or behind one" "why"
                        Expect.isEmpty dotnet.Calls $"{name}: nothing ran"
                        Expect.isFalse (File.Exists(repo.FullPath "gate.json")) $"{name}: nothing written"
                    finally
                        if not (isNull (DirectoryInfo(repo.FullPath "lib")).LinkTarget) then
                            deleteLink (repo.FullPath "lib")

                        deleteTree outside

            testCase "a project that the solution names through a link, and one that git does not list"
            <| fun () ->
                let slnx =
                    "<Solution><Project Path=\"link/A.fsproj\" /><Project Path=\"ignored/I.fsproj\" /></Solution>"

                use repo =
                    FixtureRepo.CreateFrom((".gitignore", "link\nignored/\n") :: ("All.slnx", slnx) :: oneProject)

                repo.Write("ignored/I.fsproj", project "")
                createDirectoryLink (repo.FullPath "link") (repo.FullPath "src")

                try
                    let dotnet = FakeDotnet(repo, "")
                    let lines = Expect.wantOk (setUp dotnet repo) "set up" |> String.concat "\n"
                    Expect.contains dotnet.Calls (addPackage "./src/A.fsproj") "by the name that git has"
                    Expect.stringContains lines "names ignored/I.fsproj, which git does not list" "said"
                    Expect.isFalse (lines.Contains "names link/A.fsproj") "it was looked at"
                finally
                    deleteLink (repo.FullPath "link")

            testCase "without a project to use, it names those that git does not list"
            <| fun () ->
                let slnx = "<Solution><Project Path=\"ignored/I.fsproj\" /></Solution>"

                use repo =
                    FixtureRepo.CreateFrom((".gitignore", "ignored/\n") :: ("All.slnx", slnx) :: oneProject)

                repo.Write("ignored/I.fsproj", project "")
                let dotnet = FakeDotnet(repo, "")
                let reason = Expect.wantError (setUp dotnet repo) "refused"
                Expect.stringContains reason "has no F# project without tests" "why"
                Expect.stringContains reason "names ignored/I.fsproj, which git does not list" "which one"
                Expect.isEmpty dotnet.Calls "nothing ran"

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
                            let dotnet = FakeDotnet(repo, "", centralFile = "Directory.Packages.props")
                            let reason = Expect.wantError (setUp dotnet repo) link
                            Expect.stringContains reason $"{link} is a symbolic link" "why"
                            Expect.isEmpty dotnet.Calls $"{link}: nothing ran"
                            Expect.equal (File.ReadAllText target) (project "") $"{link}: not touched"
                    finally
                        deleteTree outside
        ]
