module AgentGates.FsMutate.Tests.CliTests

open System.IO
open System.Threading
open Expecto
open AgentGates.FsMutate
open AgentGates.TestSupport.FixtureRepo

/// Nothing here gets as far as a copy.
let private host: Cli.Host = { Directory = Error "no directory" }

let private run (args: string list) =
    use out = new StringWriter()
    use err = new StringWriter()

    let code =
        Cli.runIn host (Directory.GetCurrentDirectory()) CancellationToken.None out err (Array.ofList args)

    code, out.ToString(), err.ToString()

[<Tests>]
let tests =
    testList
        "Command line"
        [
            testCase "--help and --version"
            <| fun () ->
                let code, out, err = run [ "--help" ]
                Expect.equal (code, err) (0, "") "help"
                Expect.stringContains out "dotnet fsmutate" "the command"
                let code, out, err = run [ "--version" ]
                Expect.equal (code, err) (0, "") "version"
                Expect.isMatch (out.Trim()) @"^\d+\.\d+\.\d+" "a version"

            testCase "an unknown option is an error of the tool"
            <| fun () ->
                let code, out, err = run [ "--no-such-option" ]
                Expect.equal (code, out) (2, "") "exit code"
                Expect.stringContains err "--no-such-option" "which one"

            testCase "wrong options are errors before anything runs"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom [ "src/A.fsproj", "<Project />"; "src/A.csproj", "<Project />" ]

                let run args =
                    use out = new StringWriter()
                    use err = new StringWriter()

                    let code =
                        Cli.runIn host repo.Root CancellationToken.None out err (Array.ofList args)

                    code, out.ToString(), err.ToString()

                let project = [ "--project"; "src/A.fsproj"; "--dry-run" ]

                for args, reason in
                    [
                        [ "--dry-run" ], "--project is needed"
                        [ "--project"; "src/B.fsproj"; "--dry-run" ], "--project: there is no 'src/B.fsproj'"
                        [ "--project"; "src/A.csproj"; "--dry-run" ], "is no F# project"
                        [ "--project"; "../A.fsproj"; "--dry-run" ], "is not in the repository"
                        project @ [ "--mutators"; "compare,nothing" ],
                        "there is no 'nothing'; the mutators are bool, not"
                        project @ [ "--mutators"; "," ], "--mutators needs at least one"
                        project @ [ "--exclude"; "/src" ], "--exclude: '/src' must be relative"
                        project @ [ "--tests"; "src/B.fsproj" ], "--tests: there is no 'src/B.fsproj'"
                        project @ [ "--runner"; "xunit" ], "--runner: there is no 'xunit'; use auto, exe or dotnet-test"
                        project @ [ "--concurrency"; "0" ], "--concurrency must be from 1 to 64"
                        project @ [ "--timeout-factor"; "0.5" ], "--timeout-factor must be from 1 to 1000"
                        project @ [ "--timeout-factor"; "NaN" ], "--timeout-factor must be from 1 to 1000"
                        project @ [ "--threshold"; "101" ], "--threshold must be from 0 to 100"
                        project @ [ "--threshold"; "70" ], "--threshold has no meaning with --dry-run"
                        project @ [ "--output"; ".git/x" ], "--output .git/x is in the directory of git"
                        project, "no directory"
                    ] do
                    let code, out, err = run args
                    Expect.equal (code, out) (2, "") reason
                    Expect.stringContains err reason "why"

                use out = new StringWriter()
                use err = new StringWriter()

                // Said before the copy is made.
                let host: Cli.Host = { Directory = Ok repo.Root }

                let code =
                    Cli.runIn host repo.Root CancellationToken.None out err [| "--project"; "src/A.fsproj" |]

                Expect.equal code 2 "nothing to do"
                Expect.stringContains (err.ToString()) "--tests is needed, or --dry-run" "why"
        ]
