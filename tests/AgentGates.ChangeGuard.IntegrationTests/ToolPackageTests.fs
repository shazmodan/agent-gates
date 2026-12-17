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
                    ]

                try
                    let project =
                        Path.Combine(root, "src", "AgentGates.ChangeGuard", "AgentGates.ChangeGuard.fsproj")

                    let code, out, err =
                        run root env "dotnet" [ "pack"; project; "-c"; configuration; "--no-build"; "-o"; feed ]

                    Expect.equal code 0 $"pack failed: {out} {err}"

                    let nupkg =
                        Directory.GetFiles(feed, "AgentGates.ChangeGuard.*.nupkg") |> Array.exactlyOne

                    let version =
                        Path.GetFileNameWithoutExtension(nupkg).Substring("AgentGates.ChangeGuard.".Length)

                    let code, out, err = run work env "dotnet" [ "new"; "tool-manifest" ]
                    Expect.equal code 0 $"tool-manifest failed: {out} {err}"

                    let code, out, err =
                        run
                            work
                            env
                            "dotnet"
                            [
                                "tool"
                                "install"
                                "AgentGates.ChangeGuard"
                                "--version"
                                version
                                "--add-source"
                                feed
                            ]

                    Expect.equal code 0 $"tool install failed: {out} {err}"

                    let code, out, err = run work env "dotnet" [ "change-guard"; "--version" ]
                    Expect.equal code 0 $"change-guard --version failed: {err}"
                    Expect.equal (out.Trim()) version "--version prints the package version"
                finally
                    try
                        Directory.Delete(temp, true)
                    with _ ->
                        ()
        ]
