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

/// Packs a tool, installs it from a directory, and runs it with `--version`.
let private installAndRun (package: string) (command: string) : Installed =
    let root = findRepoRoot (DirectoryInfo AppContext.BaseDirectory)

    let temp =
        Path.Combine(Path.GetTempPath(), "agent-gates-it-" + Guid.NewGuid().ToString("N"))

    let feed = Path.Combine(temp, "feed")
    let work = Path.Combine(temp, "work")
    Directory.CreateDirectory work |> ignore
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
        ]

    try
        let project = Path.Combine(root, "src", package, package + ".fsproj")

        // --no-build: the solution must be built first (both target frameworks), as CI and
        // the fast checks do. Packing here would race with other test runs over obj/.
        let code, out, err =
            run root env "dotnet" [ "pack"; project; "-c"; configuration; "--no-build"; "-o"; feed ]

        Expect.equal code 0 $"pack failed: {out} {err}"

        let nupkg = Directory.GetFiles(feed, package + ".*.nupkg") |> Array.exactlyOne

        let version = Path.GetFileNameWithoutExtension(nupkg).Substring(package.Length + 1)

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

        let code, out, err =
            run work env "dotnet" [ "tool"; "install"; package; "--version"; version ]

        Expect.equal code 0 $"tool install failed: {out} {err}"

        let code, out, err = run work env "dotnet" [ command; "--version" ]

        // Always empty on other systems than Windows.
        let userPath =
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User)
            |> Option.ofObj
            |> Option.defaultValue ""

        {
            PackageVersion = version
            ExitCode = code
            Output = out.Trim()
            Errors = err
            IsInUserPath = userPath.Contains(Path.GetFileName temp)
        }
    finally
        try
            Directory.Delete(temp, true)
        with _ ->
            ()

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
        ]
