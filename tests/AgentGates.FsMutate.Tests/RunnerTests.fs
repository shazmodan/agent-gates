module AgentGates.FsMutate.Tests.RunnerTests

open System
open System.IO
open Expecto
open AgentGates.Core
open AgentGates.FsMutate
open AgentGates.TestSupport.FixtureRepo

let private withDirectory (work: string -> unit) =
    let directory = Paths.canonicalRoot (tempDirectory "fsmutate-runner")

    try
        work directory
    finally
        deleteTreeWithRetry directory

let private project assembly : Projects.TestProject =
    {
        Path = "T.fsproj"
        TargetFramework = "net10.0"
        Assembly = assembly
        IsExpectoProgram = true
    }

[<Tests>]
let tests =
    testList
        "Runner"
        [
            testCase "the way to run tests"
            <| fun () ->
                let expecto = project ""

                let other =
                    { expecto with
                        IsExpectoProgram = false
                    }

                Expect.equal
                    [
                        for kind in [ Runner.Auto; Runner.Exe; Runner.DotnetTest ] ->
                            Runner.isProgram kind expecto, Runner.isProgram kind other
                    ]
                    [ true, false; true, true; false, false ]
                    "auto looks at the project"

            testCase "what the tests reach is read from the files of all their programs"
            <| fun () ->
                withDirectory (fun directory ->
                    let write name (text: string) =
                        File.WriteAllText(Path.Combine(directory, name), text)

                    Expect.equal (Runner.readReached directory "a") (Ok Set.empty) "none"
                    write "a.1" "1\n2\n"
                    write "a.2" "2\nx\n\n3\n"
                    write "a.3" ""
                    write "b.1" "9\n"
                    Expect.equal (Runner.readReached directory "a") (Ok(set [ 1; 2; 3 ])) "only those with the name")

            testCase "files that would take too long are refused"
            <| fun () ->
                withDirectory (fun directory ->
                    use large = File.Create(Path.Combine(directory, "a.1"))
                    large.SetLength(17L * 1024L * 1024L)
                    large.Close()
                    Expect.isError (Runner.readReached directory "a") "too large"

                    for name in [ "c.1"; "c.2" ] do
                        use half = File.Create(Path.Combine(directory, name))
                        half.SetLength(9L * 1024L * 1024L)

                    Expect.isError (Runner.readReached directory "c") "too large together"

                    if not (OperatingSystem.IsWindows()) then
                        File.CreateSymbolicLink(Path.Combine(directory, "b.1"), "/dev/zero") |> ignore
                        Expect.isError (Runner.readReached directory "b") "a link"

                    Expect.isError (Runner.readReached (Path.Combine(directory, "gone")) "a") "no directory")

            testCase "tests run only where the build made a file in the copy"
            <| fun () ->
                withDirectory (fun directory ->
                    let copy = Path.Combine(directory, "copy")
                    let inside = Path.Combine(copy, "bin", "T.dll")
                    let outside = Path.Combine(directory, "T.dll")
                    Directory.CreateDirectory(Path.GetDirectoryName inside) |> ignore

                    for file in [ inside; outside ] do
                        File.WriteAllText(file, "")

                    let check assembly =
                        Projects.checkAssembly copy (project assembly)

                    Expect.isOk (check inside) "in the copy"

                    for assembly in
                        [
                            ""
                            "bin/T.dll"
                            "T.dll"
                            outside
                            copy + "/../T.dll"
                            Path.Combine(copy, "bin")
                            inside + "x"
                        ] do
                        Expect.isError (check assembly) $"'{assembly}'"

                    let link = Path.Combine(copy, "link")
                    createDirectoryLink link directory
                    Expect.isError (check (Path.Combine(link, "T.dll"))) "through a link"
                    deleteLink link)
        ]
