module AgentGates.ChangeGuard.IntegrationTests.ToolPackageTests

open System
open System.Diagnostics
open System.IO
open Expecto

let private configuration =
#if DEBUG
    "Debug"
#else
    "Release"
#endif

let rec private findRepoRoot (dir: DirectoryInfo) =
    if isNull dir then
        failwith "could not find agent-gates.sln above the test assembly"
    elif File.Exists(Path.Combine(dir.FullName, "agent-gates.sln")) then
        dir.FullName
    else
        findRepoRoot dir.Parent

/// Runs a process without a shell and returns (exit code, stdout, stderr).
let private run (workDir: string) (env: (string * string) list) (fileName: string) (args: string list) =
    let psi = ProcessStartInfo(fileName, WorkingDirectory = workDir)
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.UseShellExecute <- false

    for a in args do
        psi.ArgumentList.Add a

    for (k, v) in env do
        psi.Environment[k] <- v

    use p = Process.Start psi
    let stdout = p.StandardOutput.ReadToEndAsync()
    let stderr = p.StandardError.ReadToEndAsync()

    if not (p.WaitForExit(TimeSpan.FromMinutes 5.0)) then
        p.Kill true
        failwithf "%s %A timed out" fileName args

    // Something the process started (such as a build node) can outlive it and keep the pipes open.
    let output = Threading.Tasks.Task.WhenAll(stdout, stderr)

    if not (output.Wait(TimeSpan.FromMinutes 1.0)) then
        failwithf "%s %A exited with %d, but its output stayed open" fileName args p.ExitCode

    p.ExitCode, stdout.Result, stderr.Result

/// What an installed tool did.
type private Installed =
    {
        /// The version in the name of the package file.
        PackageVersion: string
        ExitCode: int
        Output: string
        Errors: string
        /// Whether the PATH of the user's account now has the directory of the test.
        IsInUserPath: bool
    }

/// Packs tools, installs them from a directory, and calls `work` with their versions, the directory where they are
/// installed, and the environment for programs there.
let private withInstalled
    (packages: string list)
    (use': string list -> string -> (string * string) list -> string -> 'a)
    : 'a =
    let root = findRepoRoot (DirectoryInfo AppContext.BaseDirectory)

    let temp =
        Path.Combine(Path.GetTempPath(), "agent-gates-it-" + Guid.NewGuid().ToString("N"))

    let feed = Path.Combine(temp, "feed")
    let work = Path.Combine(temp, "work")
    Directory.CreateDirectory work |> ignore
    File.WriteAllText(Path.Combine(temp, "gitconfig"), "")
    // Isolate the package cache and the CLI home (which holds the tool resolver cache)
    // so a re-packed version is never served stale.
    let env =
        [
            "NUGET_PACKAGES", Path.Combine(temp, "packages")
            "DOTNET_CLI_HOME", Path.Combine(temp, "home")
            "DOTNET_CLI_TELEMETRY_OPTOUT", "1"
            // No build processes that stay behind and keep the output pipes open.
            "MSBUILDDISABLENODEREUSE", "1"
            "DOTNET_CLI_USE_MSBUILD_SERVER", "0"
            // On Windows the first command in a new CLI home adds that home's tools folder
            // to the PATH of the user's account, where it would stay after this test.
            "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH", "false"
            // Not the settings of the user, such as hooks and signing.
            "GIT_CONFIG_NOSYSTEM", "1"
            "GIT_CONFIG_GLOBAL", Path.Combine(temp, "gitconfig")
            // Not the page of the workflow that runs this test. Empty is none.
            "GITHUB_STEP_SUMMARY", ""
        ]

    try
        // --no-build: the solution must be built first (both target frameworks), as CI and
        // the fast checks do. Packing here would race with other test runs over obj/.
        let versions =
            packages
            |> List.map (fun package ->
                let project = Path.Combine(root, "src", package, package + ".fsproj")

                let code, out, err =
                    run root env "dotnet" [ "pack"; project; "-c"; configuration; "--no-build"; "-o"; feed ]

                Expect.equal code 0 $"pack failed: {out} {err}"

                let nupkg = Directory.GetFiles(feed, package + ".*.nupkg") |> Array.exactlyOne
                Path.GetFileNameWithoutExtension(nupkg).Substring(package.Length + 1))

        // Only the local feed is a package source, so a package with the same id and
        // version on nuget.org can never be installed instead.
        File.WriteAllText(
            Path.Combine(work, "nuget.config"),
            $"""<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="{feed}" />
  </packageSources>
</configuration>
"""
        )

        let code, out, err = run work env "dotnet" [ "new"; "tool-manifest" ]
        Expect.equal code 0 $"tool-manifest failed: {out} {err}"

        for package, version in List.zip packages versions do
            let code, out, err =
                run work env "dotnet" [ "tool"; "install"; package; "--version"; version ]

            Expect.equal code 0 $"tool install failed: {out} {err}"

        use' versions work env temp
    finally
        try
            Directory.Delete(temp, true)
        with _ ->
            ()

/// Installs a tool and runs it with `--version`.
let private installAndRun (package: string) (command: string) : Installed =
    withInstalled [ package ] (fun versions work env temp ->
        let code, out, err = run work env "dotnet" [ command; "--version" ]

        // Always empty on other systems than Windows.
        let userPath =
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User)
            |> Option.ofObj
            |> Option.defaultValue ""

        {
            PackageVersion = List.exactlyOne versions
            ExitCode = code
            Output = out.Trim()
            Errors = err
            IsInUserPath = userPath.Contains(Path.GetFileName temp)
        })

[<Tests>]
let tests =
    testSequenced
    <| testList
        "Tool package"
        [
            testCase "installed from a local feed, --version prints the package version"
            <| fun () ->
                let tool = installAndRun "AgentGates.ChangeGuard" "change-guard"
                Expect.equal tool.ExitCode 0 $"change-guard --version failed: {tool.Errors}"
                // The file-name version equals the informational version because source revision
                // metadata is disabled (IncludeSourceRevisionInInformationalVersion=false).
                Expect.equal tool.Output tool.PackageVersion "--version prints the package version"
                Expect.isFalse tool.IsInUserPath "the user's PATH is left alone"

            testCase "gate: installed from a local feed, --version prints the package version"
            <| fun () ->
                let tool = installAndRun "AgentGates.Gate" "gate"
                Expect.equal tool.ExitCode 0 $"gate --version failed: {tool.Errors}"
                Expect.equal tool.Output tool.PackageVersion "--version prints the package version"
                Expect.isFalse tool.IsInUserPath "the user's PATH is left alone"

            testCase "fsmutate: installed from a local feed, --version prints the package version"
            <| fun () ->
                let tool = installAndRun "AgentGates.FsMutate" "fsmutate"
                Expect.equal tool.ExitCode 0 $"fsmutate --version failed: {tool.Errors}"
                Expect.equal tool.Output tool.PackageVersion "--version prints the package version"
                Expect.isFalse tool.IsInUserPath "the user's PATH is left alone"

            testCase "gate init with both tools gives a configuration that passes"
            <| fun () ->
                withInstalled [ "AgentGates.ChangeGuard"; "AgentGates.Gate" ] (fun _ work env _ ->
                    let write (name: string) (text: string) =
                        File.WriteAllText(Path.Combine(work, name), text)

                    let git args =
                        let code, out, err =
                            run work env "git" ([ "-c"; "user.name=t"; "-c"; "user.email=t@example.invalid" ] @ args)

                        Expect.equal code 0 $"git {args}: {out} {err}"

                    write
                        "A.csproj"
                        "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"

                    write "A.cs" "public static class A\n{\n    public static int B => 1;\n}\n"
                    write ".gitignore" "bin/\nobj/\n"
                    git [ "init"; "--quiet"; "--initial-branch=main" ]
                    git [ "add"; "--all" ]
                    git [ "commit"; "--quiet"; "--message=first" ]

                    let code, out, err = run work env "dotnet" [ "gate"; "init" ]
                    Expect.equal code 0 $"{out} {err}"
                    Expect.stringContains out "build, format, change-guard, csharp-complexity, nuget-audit" "all steps"
                    Expect.isFalse (out.Contains "left out") "every tool is there"
                    git [ "add"; "--all" ]
                    git [ "commit"; "--quiet"; "--message=gate" ]

                    // Not on the base: that would write to the directory of the user.
                    let gate = [ "gate"; "--fast"; "--since"; "HEAD"; "--no-baseline" ]
                    let code, out, err = run work env "dotnet" gate
                    Expect.equal code 0 $"{out} {err}"

                    // An agent that suppresses a warning gets the hint of change-guard.
                    write
                        "A.cs"
                        "#pragma warning disable CS8602\npublic static class A\n{\n    public static int B => 1;\n}\n"

                    let code, out, err = run work env "dotnet" gate
                    Expect.equal code 1 $"{out} {err}"
                    Expect.stringContains out "error change-guard CG001 A.cs:1:" "found"
                    Expect.stringContains out "    fix: Fix the code the warning points at." "how to fix it")
        ]
