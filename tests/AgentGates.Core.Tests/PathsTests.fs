module AgentGates.Core.Tests.PathsTests

open System
open System.IO
open Expecto
open AgentGates.Core
open AgentGates.Core.Paths
open AgentGates.TestSupport.FixtureRepo

let private isError result =
    match result with
    | Error _ -> true
    | Ok _ -> false

[<Tests>]
let tests =
    testList
        "Paths"
        [
            testCase "repoPath normalizes separators and '.' segments"
            <| fun () ->
                match repoPath @"src\.\Auth/Token.cs" with
                | Ok p -> Expect.equal p.Value "src/Auth/Token.cs" "normalized"
                | Error e -> failtestf "unexpected %A" e

            testCase "repoPath rejects '..' segments"
            <| fun () ->
                Expect.equal (repoPath "../outside.txt") (Error(Traversal "../outside.txt")) "leading .."
                Expect.equal (repoPath "src/../../x") (Error(Traversal "src/../../x")) "inner .."

            testCase "repoPath rejects absolute paths"
            <| fun () ->
                let absolute =
                    if OperatingSystem.IsWindows() then
                        [ "/etc/passwd"; @"C:\Windows\win.ini"; @"\\server\share\x"; "C:x" ]
                    else
                        [ "/etc/passwd" ]

                for p in absolute do
                    Expect.equal (repoPath p) (Error(AbsolutePath p)) p

            testCase "repoPath rejects empty paths and control characters"
            <| fun () ->
                Expect.equal (repoPath "") (Error EmptyPath) "empty"
                Expect.isTrue (isError (repoPath "a\u0000b")) "NUL"
                Expect.isTrue (isError (repoPath "a\nb")) "newline"

            testCase "resolveWithin rejects an absolute path outside the root"
            <| fun () ->
                let root = tempDirectory "agent-gates-paths"

                try
                    let outside = Path.Combine(Path.GetTempPath(), "elsewhere.txt")
                    Expect.isTrue (isError (toRepoPath root outside)) "absolute path outside root"
                finally
                    deleteTree root

            testCase "resolveWithin rejects a link that points outside the root"
            <| fun () ->
                let root = canonicalRoot (tempDirectory "agent-gates-paths")
                let outside = tempDirectory "agent-gates-outside"

                try
                    File.WriteAllText(Path.Combine(outside, "secret.txt"), "x")
                    createDirectoryLink (Path.Combine(root, "link")) outside

                    let p =
                        match repoPath "link/secret.txt" with
                        | Ok p -> p
                        | Error e -> failtestf "%A" e

                    match resolveWithin root p with
                    | Error(SymlinkEscape("link/secret.txt", _)) -> ()
                    | other -> failtestf "expected SymlinkEscape, got %A" other
                finally
                    // Remove the link itself first so the target is never traversed.
                    deleteLink (Path.Combine(root, "link"))
                    deleteTree root
                    deleteTree outside

            testCase "resolveWithin rejects a link whose target passes through another link that leaves the root"
            <| fun () ->
                let root = canonicalRoot (tempDirectory "agent-gates-paths")
                let outside = tempDirectory "agent-gates-outside"

                try
                    Directory.CreateDirectory(Path.Combine(outside, "deeper")) |> ignore
                    File.WriteAllText(Path.Combine(outside, "deeper", "secret.txt"), "x")
                    Directory.CreateDirectory(Path.Combine(root, "sub")) |> ignore
                    // sub/escape -> outside; evil -> <root>/sub/escape/deeper (looks inside the root).
                    createDirectoryLink (Path.Combine(root, "sub", "escape")) outside
                    createDirectoryLink (Path.Combine(root, "evil")) (Path.Combine(root, "sub", "escape", "deeper"))

                    let p =
                        match repoPath "evil/secret.txt" with
                        | Ok p -> p
                        | Error e -> failtestf "%A" e

                    match resolveWithin root p with
                    | Error(SymlinkEscape("evil/secret.txt", _)) -> ()
                    | other -> failtestf "expected SymlinkEscape, got %A" other
                finally
                    deleteLink (Path.Combine(root, "evil"))
                    deleteLink (Path.Combine(root, "sub", "escape"))
                    deleteTree root
                    deleteTree outside

            testCase "resolveWithin applies '..' in a link target to the real directory, not lexically"
            <| fun () ->
                let root = canonicalRoot (tempDirectory "agent-gates-paths")
                let outsideParent = tempDirectory "agent-gates-outside"

                try
                    let outside = Path.Combine(outsideParent, "dir")
                    Directory.CreateDirectory(outside) |> ignore
                    Directory.CreateDirectory(Path.Combine(outsideParent, "secret")) |> ignore
                    Directory.CreateDirectory(Path.Combine(root, "sub", "secret")) |> ignore
                    // sub/escape -> <outsideParent>/dir; evil -> sub/escape/../secret.
                    // Lexically that is <root>/sub/secret (inside); really <outsideParent>/secret.
                    createDirectoryLink (Path.Combine(root, "sub", "escape")) outside
                    let evil = Path.Combine(root, "evil")

                    let isSymlink =
                        try
                            Directory.CreateSymbolicLink(evil, Path.Combine("sub", "escape", "..", "secret"))
                            |> ignore

                            true
                        with
                        | :? UnauthorizedAccessException
                        | :? IOException when OperatingSystem.IsWindows() ->
                            // No symlink privilege: a junction is the only link available, and
                            // mklink stores its target normalized, so the attack shape cannot exist.
                            createDirectoryLink
                                evil
                                (Path.Combine(root, "sub", "escape")
                                 + string Path.DirectorySeparatorChar
                                 + ".."
                                 + string Path.DirectorySeparatorChar
                                 + "secret")

                            false

                    let p =
                        match repoPath "evil" with
                        | Ok p -> p
                        | Error e -> failtestf "%A" e

                    if isSymlink then
                        // A '..' after a link is resolved physically (POSIX) or, on Windows, more
                        // strictly than the OS does; either way the escape must be reported.
                        match resolveWithin root p with
                        | Error(SymlinkEscape("evil", _)) -> ()
                        | other -> failtestf "expected SymlinkEscape, got %A" other
                    else
                        let stored = DirectoryInfo(evil).LinkTarget
                        Expect.isFalse (stored.Contains "..") $"junction target is stored normalized: {stored}"
                        Expect.isOk (resolveWithin root p) "the junction really points inside the root"
                finally
                    deleteLink (Path.Combine(root, "evil"))
                    deleteLink (Path.Combine(root, "sub", "escape"))
                    deleteTree root
                    deleteTree outsideParent

            testCase "a Finder finds what is in the repository, also by another name of it"
            <| fun () ->
                let root = canonicalRoot (tempDirectory "agent-gates-finder")
                let parent = canonicalRoot (tempDirectory "agent-gates-finder-link")
                let link = Path.Combine(parent, "link")

                try
                    createDirectoryLink link root
                    let finder = Finder(root, 1_000)
                    let find (path: string) = finder.Find path |> Option.map _.Value
                    Expect.equal (find "x/../b.cs") (Some "b.cs") "relative"
                    Expect.equal (find (Path.Combine(root, "a", "b.cs"))) (Some "a/b.cs") "below"
                    Expect.equal (find (Path.Combine(parent, "b.cs"))) None "outside"
                    Expect.equal (find (Path.Combine(link, "a", "b.cs"))) (Some "a/b.cs") "by the link"
                    Expect.equal (find root) None "the top itself"

                    // Far more directories than the limit allows to look at.
                    for i in 1..2_000 do
                        let path = Path.Combine(link, $"d{i}", "b.cs")
                        Expect.equal (find path) (Some $"d{i}/b.cs") "many directories"

                    Expect.isFalse finder.Exceeded "the other name is looked up once"
                finally
                    deleteLink link
                    deleteTree root
                    deleteTree parent

            testCase "a Finder finds files by two other names of the repository in turn"
            <| fun () ->
                let root = canonicalRoot (tempDirectory "agent-gates-finder")
                let parent = canonicalRoot (tempDirectory "agent-gates-finder-link")
                let links = [ "one"; "two" ] |> List.map (fun name -> Path.Combine(parent, name))

                try
                    links |> List.iter (fun link -> createDirectoryLink link root)
                    let finder = Finder(root, 1_000)

                    for file in [ "a.cs"; "b.cs" ] do
                        for link in links do
                            let found = finder.Find(Path.Combine(link, "src", file)) |> Option.map _.Value
                            Expect.equal found (Some $"src/{file}") link
                finally
                    links |> List.iter deleteLink
                    deleteTree root
                    deleteTree parent

            testCase "a Finder stops at its limit"
            <| fun () ->
                let root = canonicalRoot (tempDirectory "agent-gates-finder")

                try
                    let outside = Path.GetTempPath()
                    let finder = Finder(root, 100)
                    Expect.isNone (finder.Find(outside + String('a', maxFindLength))) "too long"
                    Expect.isFalse finder.Exceeded "which costs nothing"
                    Expect.isNone (finder.Find(outside + String.replicate 200 "a/" + "b.cs")) "too deep"
                    Expect.isTrue finder.Exceeded "one path can be too much"
                    Expect.isNone (finder.Find(Path.Combine(root, "b.cs"))) "nothing after that"
                finally
                    deleteTree root

            testCase "a backslash is a name character on Linux and macOS, a separator on Windows"
            <| fun () ->
                let root = canonicalRoot (tempDirectory "agent-gates-paths")
                let outside = tempDirectory "agent-gates-outside"

                try
                    File.WriteAllText(Path.Combine(outside, "passwd"), "x")

                    let p =
                        match ofGitPath @"a\../passwd" with
                        | Ok p -> p
                        | Error e -> failtestf "%A" e

                    if OperatingSystem.IsWindows() then
                        // No file can be named "a\.." on Windows: the OS reads <root>\passwd, and so
                        // does the resolver.
                        Expect.equal (resolveWithin root p) (Ok(Path.Combine(root, "passwd"))) "same path as the OS"
                    else
                        // A single component named "a\.." that is a link to a directory outside.
                        Directory.CreateSymbolicLink(Path.Combine(root, @"a\.."), outside) |> ignore

                        match resolveWithin root p with
                        | Error(SymlinkEscape _) -> ()
                        | other -> failtestf "expected SymlinkEscape, got %A" other
                finally
                    if not (OperatingSystem.IsWindows()) then
                        File.Delete(Path.Combine(root, @"a\.."))

                    deleteTree root
                    deleteTree outside

            testCase "on Windows a link target rooted at the drive (\\x) resolves from the drive root"
            <| fun () ->
                if not (OperatingSystem.IsWindows()) then
                    skiptest "drive-relative link targets exist only on Windows"

                let root = canonicalRoot (tempDirectory "agent-gates-paths")
                let outside = tempDirectory "agent-gates-outside"
                let link = Path.Combine(root, "l")

                try
                    File.WriteAllText(Path.Combine(outside, "passwd"), "x")
                    // "\Users\...\agent-gates-outside-…": rooted, but without a drive.
                    let driveRelative = outside.Substring(Path.GetPathRoot(outside).Length - 1)

                    try
                        Directory.CreateSymbolicLink(link, driveRelative) |> ignore
                    with
                    | :? UnauthorizedAccessException
                    | :? IOException -> skiptest "no privilege to create symbolic links"

                    let p =
                        match repoPath "l/passwd" with
                        | Ok p -> p
                        | Error e -> failtestf "%A" e

                    match resolveWithin root p with
                    | Error(SymlinkEscape _) -> ()
                    | other -> failtestf "expected SymlinkEscape, got %A" other
                finally
                    if not (isNull (FileInfo(link).LinkTarget)) then
                        deleteLink link

                    deleteTree root
                    deleteTree outside

            testCase "on Windows a link target relative to a drive's current directory (C:x) is rejected"
            <| fun () ->
                if not (OperatingSystem.IsWindows()) then
                    skiptest "drive-relative link targets exist only on Windows"

                let root = canonicalRoot (tempDirectory "agent-gates-paths")
                let link = Path.Combine(root, "l")

                try
                    try
                        Directory.CreateSymbolicLink(link, root.Substring(0, 2) + "x") |> ignore
                    with
                    | :? UnauthorizedAccessException
                    | :? IOException -> skiptest "no privilege to create symbolic links"

                    let p =
                        match repoPath "l/passwd" with
                        | Ok p -> p
                        | Error e -> failtestf "%A" e

                    match resolveWithin root p with
                    | Error(SymlinkEscape _) -> ()
                    | other -> failtestf "expected SymlinkEscape, got %A" other
                finally
                    if not (isNull (FileInfo(link).LinkTarget)) then
                        deleteLink link

                    deleteTree root

            testCase "resolveWithin rejects a dangling link that points outside the root"
            <| fun () ->
                let root = canonicalRoot (tempDirectory "agent-gates-paths")

                let missing =
                    Path.Combine(Path.GetTempPath(), "agent-gates-missing-" + Guid.NewGuid().ToString("N"))

                try
                    createDirectoryLink (Path.Combine(root, "dangling")) missing

                    let p =
                        match repoPath "dangling/x.txt" with
                        | Ok p -> p
                        | Error e -> failtestf "%A" e

                    match resolveWithin root p with
                    | Error(SymlinkEscape("dangling/x.txt", _)) -> ()
                    | other -> failtestf "expected SymlinkEscape, got %A" other
                finally
                    deleteLink (Path.Combine(root, "dangling"))
                    deleteTree root

            testCase "ofGitPath keeps backslashes, colons and control characters as name characters"
            <| fun () ->
                for name in [ @"dir/a\b.txt"; "a:b.txt"; "new\nline.txt" ] do
                    match ofGitPath name with
                    | Ok p -> Expect.equal p.Value name "unchanged"
                    | Error e -> failtestf "%s: %A" name e

                Expect.isTrue (isError (ofGitPath "../x")) "traversal"
                Expect.isTrue (isError (ofGitPath "/x")) "absolute"

            testCase "resolveWithin accepts a link that stays inside the root"
            <| fun () ->
                let root = canonicalRoot (tempDirectory "agent-gates-paths")

                try
                    Directory.CreateDirectory(Path.Combine(root, "real")) |> ignore
                    File.WriteAllText(Path.Combine(root, "real", "a.txt"), "x")
                    createDirectoryLink (Path.Combine(root, "inner")) (Path.Combine(root, "real"))

                    let p =
                        match repoPath "inner/a.txt" with
                        | Ok p -> p
                        | Error e -> failtestf "%A" e

                    Expect.isOk (resolveWithin root p) "link inside the root is fine"
                finally
                    deleteLink (Path.Combine(root, "inner"))
                    deleteTree root

            testCase "toRepoPath converts an inside path"
            <| fun () ->
                let root = canonicalRoot (tempDirectory "agent-gates-paths")

                try
                    match toRepoPath root (Path.Combine(root, "src", "a.fs")) with
                    | Ok p -> Expect.equal p.Value "src/a.fs" "relative with /"
                    | Error e -> failtestf "%A" e
                finally
                    deleteTree root
        ]
