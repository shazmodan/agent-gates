/// The search for the mutants that do not compile, with a build that is not one.
module AgentGates.FsMutate.Tests.BuildTests

open System.IO
open Expecto
open AgentGates
open AgentGates.Core.Findings
open AgentGates.FsMutate
open AgentGates.FsMutate.Model
open AgentGates.TestSupport.FixtureRepo

/// Letters that the mutants change to `X`, one on each line of A.fs.
let private text = String.concat "\n" (List.replicate 12 "a")

let private mutants: Mutant list =
    [
        for id in 0..11 ->
            {
                Id = id
                File = "A.fs"
                Span =
                    {
                        Line = id + 1
                        Column = 0
                        EndLine = id + 1
                        EndColumn = 1
                    }
                Mutator = "m"
                Symbol = ""
                Original = "a"
                Replacement = "X"
                Status = Pending
            }
    ]

let private error (file: string) line column : BuildLog.Diagnostic =
    {
        Severity = Severity.Error
        Code = "FS0001"
        File = file
        Line = line
        Column = column
        Project = ""
        Message = "wrong"
    }

/// Runs with a build that gets the number of the attempt, from 0 for the one without mutants, and the text of A.fs.
let private run mutants (build: string -> int -> string -> BuildLog.Diagnostic list) =
    let copy = AgentGates.Core.Paths.canonicalRoot (tempDirectory "fsmutate-build")

    try
        let project = Path.Combine(copy, "A.fsproj")
        let file = Path.Combine(copy, "A.fs")
        File.WriteAllText(project, "<Project><ItemGroup /></Project>")
        File.WriteAllText(file, text)
        let mutable attempts = 0

        let buildAll _ =
            async {
                let errors = build copy attempts (File.ReadAllText file)
                attempts <- attempts + 1
                return Ok errors
            }

        let result =
            Build.runWith buildAll copy project [ "T.fsproj" ] [ "A.fs", text ] mutants
            |> Async.RunSynchronously

        result, attempts
    finally
        deleteTreeWithRetry copy

let private statuses result =
    Expect.wantOk result "it built" |> List.map _.Status

[<Tests>]
let tests =
    testList
        "Build"
        [
            testCase "without errors there are two builds"
            <| fun () ->
                let result, attempts = run mutants (fun _ _ _ -> [])
                Expect.equal (statuses result, attempts) (List.replicate 12 Pending, 2) "all of them"

            testCase "after ten builds with errors the run ends"
            <| fun () ->
                // One more line each time.
                let result, attempts =
                    run mutants (fun _ attempt _ -> if attempt = 0 then [] else [ error "A.fs" attempt 1 ])

                Expect.equal attempts 11 "the one without mutants, and ten"

                Expect.equal
                    result
                    (Error "the project does not build with the mutants: A.fs:10:1: FS0001: wrong")
                    "the last error"

            testCase "an error on a line without mutants leaves out the file, and one in another file ends the run"
            <| fun () ->
                let result, _ =
                    run (mutants.Tail) (fun _ _ text -> if text.Contains "X" then [ error "A.fs" 1 1 ] else [])

                Expect.equal (statuses result) (List.replicate 11 CompileError) "all of them"

                let result, attempts =
                    run mutants (fun _ attempt _ -> if attempt = 0 then [] else [ error "B.fs" 1 1 ])

                Expect.equal attempts 2 "at once"
                Expect.wantError result "no result" |> ignore

            testCase "one inside of another gets another chance, but not after five builds"
            <| fun () ->
                // Two on the first line, both of the same letter: the second is in the first.
                let inner = { mutants.Head with Id = 12 }
                let mutants = mutants @ [ inner ]

                let errorsOnFirstLine (text: string) =
                    [
                        let line = text.Split('\n')[0]
                        let both = line.IndexOf "X"

                        if line.Contains "active 0 " then
                            error "A.fs" 1 (both + 1)
                            error "A.fs" 1 (line.LastIndexOf "X" + 1)
                    ]

                let result, attempts =
                    run mutants (fun _ attempt text -> if attempt = 0 then [] else errorsOnFirstLine text)

                Expect.equal attempts 4 "without mutants, with all, without both, and with the inner one"
                Expect.equal (List.head (statuses result), List.last (statuses result)) (CompileError, Pending) "tried"

                let result, attempts =
                    run mutants (fun _ attempt text ->
                        match attempt with
                        | 0 -> []
                        | 1 -> errorsOnFirstLine text
                        | attempt when attempt < 6 -> [ error "A.fs" attempt 1 ]
                        | _ -> [])

                Expect.equal attempts 7 "no other try"
                Expect.equal (List.last (statuses result)) CompileError "left out"

            testCase "nothing is written through a link that the build made"
            <| fun () ->
                let outside = tempDirectory "fsmutate-outside"

                try
                    let mutants = mutants |> List.map (fun m -> { m with File = "sub/A.fs" })

                    let copy = AgentGates.Core.Paths.canonicalRoot (tempDirectory "fsmutate-build")
                    let sub = Path.Combine(copy, "sub")
                    File.WriteAllText(Path.Combine(outside, "A.fs"), "mine")
                    File.WriteAllText(Path.Combine(copy, "A.fsproj"), "<Project />")

                    try
                        let buildAll _ =
                            async {
                                if not (Directory.Exists sub) then
                                    createDirectoryLink sub outside

                                return Ok []
                            }

                        let result =
                            Build.runWith
                                buildAll
                                copy
                                (Path.Combine(copy, "A.fsproj"))
                                [ "T.fsproj" ]
                                [ "sub/A.fs", text ]
                                mutants
                            |> Async.RunSynchronously

                        Expect.equal result (Error "A.fs in the copy became a link that leads out of it") "refused"
                        Expect.equal (File.ReadAllText(Path.Combine(outside, "A.fs"))) "mine" "as it was"
                    finally
                        deleteLink sub
                        deleteTreeWithRetry copy
                finally
                    deleteTreeWithRetry outside
        ]
