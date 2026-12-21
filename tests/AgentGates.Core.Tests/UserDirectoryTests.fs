module AgentGates.Core.Tests.UserDirectoryTests

open System
open System.IO
open Expecto
open AgentGates.Core
open AgentGates.TestSupport.FixtureRepo

let private withDirectory (work: string -> unit) =
    let directory = tempDirectory "agent-gates-user"

    try
        work directory
    finally
        deleteTreeWithRetry directory

[<Tests>]
let tests =
    testList
        "Directory of the user"
        [
            testCase "it is one of these tools, below that of the user"
            <| fun () ->
                let found = Expect.wantOk (UserDirectory.find ()) "there is one"
                Expect.isTrue (Path.IsPathFullyQualified found) found
                Expect.equal (Path.GetFileName found) "agent-gates" "its name"

                let parent =
                    if OperatingSystem.IsWindows() then
                        Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData
                    else
                        match Environment.GetEnvironmentVariable "XDG_CACHE_HOME" with
                        | chosen when not (String.IsNullOrEmpty chosen) && Path.IsPathFullyQualified chosen -> chosen
                        | _ -> Path.Combine(Environment.GetEnvironmentVariable "HOME", ".cache")

                Expect.equal (Path.GetDirectoryName found) parent "where the system keeps such things"

            testCase "directories are made for the user only, and can be there already"
            <| fun () ->
                withDirectory (fun directory ->
                    let paths = [ Path.Combine(directory, "a"); Path.Combine(directory, "a", "b") ]

                    for _ in 1..2 do
                        Expect.equal (UserDirectory.create paths) (Ok()) "made"

                    for path in paths do
                        Expect.isTrue (Directory.Exists path) path

                        if not (OperatingSystem.IsWindows()) then
                            Expect.equal
                                (File.GetUnixFileMode path)
                                (UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
                                "nobody else")

            testCase "a link is refused"
            <| fun () ->
                withDirectory (fun directory ->
                    let link = Path.Combine(directory, "link")
                    createDirectoryLink link (Directory.CreateDirectory(Path.Combine(directory, "real")).FullName)
                    Expect.equal (UserDirectory.create [ link ]) (Error $"{link} is a link") "why"
                    deleteLink link)

            testCase "one that other users can write to is refused"
            <| fun () ->
                if not (OperatingSystem.IsWindows()) then
                    withDirectory (fun directory ->
                        for mode in [ UnixFileMode.GroupWrite; UnixFileMode.OtherWrite ] do
                            File.SetUnixFileMode(directory, File.GetUnixFileMode directory ||| mode)

                            Expect.equal
                                (UserDirectory.create [ directory ])
                                (Error $"other users can write to {directory}")
                                "why"

                            File.SetUnixFileMode(directory, File.GetUnixFileMode directory &&& ~~~mode))
        ]
