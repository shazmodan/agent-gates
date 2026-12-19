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

[<Tests>]
let tests =
    testList
        "Tool package"
        [
            testCase "installed from a local feed, --version prints the package version"
            <| fun () ->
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
                    let project =
                        Path.Combine(root, "src", "AgentGates.ChangeGuard", "AgentGates.ChangeGuard.fsproj")

                    // --no-build: the solution must be built first (both target frameworks), as CI and
                    // the fast checks do. Packing here would race with other test runs over obj/.
                    let code, out, err =
                        run root env "dotnet" [ "pack"; project; "-c"; configuration; "--no-build"; "-o"; feed ]

                    Expect.equal code 0 $"pack failed: {out} {err}"

                    let nupkg =
                        Directory.GetFiles(feed, "AgentGates.ChangeGuard.*.nupkg") |> Array.exactlyOne

                    let version =
                        Path.GetFileNameWithoutExtension(nupkg).Substring("AgentGates.ChangeGuard.".Length)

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
                        run work env "dotnet" [ "tool"; "install"; "AgentGates.ChangeGuard"; "--version"; version ]

                    Expect.equal code 0 $"tool install failed: {out} {err}"

                    let code, out, err = run work env "dotnet" [ "change-guard"; "--version" ]
                    Expect.equal code 0 $"change-guard --version failed: {err}"
                    // The file-name version equals the informational version because source revision
                    // metadata is disabled (IncludeSourceRevisionInInformationalVersion=false).
                    Expect.equal (out.Trim()) version "--version prints the package version"

                    if OperatingSystem.IsWindows() then
                        let userPath =
                            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User)
                            |> Option.ofObj
                            |> Option.defaultValue ""

                        Expect.isFalse (userPath.Contains(Path.GetFileName temp)) "the user's PATH is left alone"
                finally
                    try
                        Directory.Delete(temp, true)
                    with _ ->
                        ()
        ]
