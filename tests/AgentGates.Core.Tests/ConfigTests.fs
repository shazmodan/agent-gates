module AgentGates.Core.Tests.ConfigTests

open System
open System.IO
open Expecto
open AgentGates.Core
open AgentGates.TestSupport.FixtureRepo

[<Tests>]
let tests =
    testList
        "Config"
        [
            testCase "values and places"
            <| fun () ->
                let read =
                    Config.read "{ \"a\": [ \"x\", \"y\" ], \"n\": 3 }" (fun reader root ->
                        let top = reader.Object "" [ "a"; "n" ] root
                        let items = reader.Items "a" top["a"]

                        items |> List.map (fun (place, item) -> place, reader.Text place item),
                        reader.Count "n" top["n"])

                Expect.equal read (Ok([ "a[0]", "x"; "a[1]", "y" ], 3)) "values"

            testCase "all errors are in the message"
            <| fun () ->
                let read =
                    Config.read "{ \"b\": 1, \"c\": 2 }" (fun reader root -> reader.Object "" [ "a" ] root)

                let message = Expect.wantError read "not allowed"
                Expect.stringContains message "'b'" "first"
                Expect.stringContains message "'c'" "second"

            testCase "comments, trailing commas and very deep documents are not JSON"
            <| fun () ->
                for text in [ "{} // x"; "[1,]"; String('[', 100_000) ] do
                    Expect.isError (Config.read text (fun _ _ -> ())) (text.Substring(0, min 10 text.Length))

            testCase "many errors do not make a long message"
            <| fun () ->
                let text = "{" + String.Join(",", [ for i in 1..50_000 -> $"\"p{i}\":1" ]) + "}"

                let message =
                    Expect.wantError (Config.read text (fun reader root -> reader.Object "" [] root)) "unknown"

                Expect.isLessThan message.Length 5_000 "length"
                let long = "{\"" + String('p', 100_000) + "\":1}"

                let message =
                    Expect.wantError (Config.read long (fun reader root -> reader.Object "" [] root)) "unknown"

                Expect.isLessThan message.Length 500 "a long name"

            testCase "text that is not Unicode is an error, not an exception"
            <| fun () ->
                let read =
                    Config.read "{ \"a\": \"\\ud800\" }" (fun reader root -> reader.Text "a" (root.GetProperty "a"))

                Expect.isError read "value"

            testCase "too many items are an error"
            <| fun () ->
                let array n =
                    "[" + String.Join(",", Array.create n "1") + "]"

                let items text =
                    Config.read text (fun reader root -> reader.Items "a" root |> List.length)

                Expect.equal (items (array Config.maxItems)) (Ok Config.maxItems) "at the limit"
                Expect.isError (items (array (Config.maxItems + 1))) "above it"

            testCase "globs that can match something"
            <| fun () ->
                for glob in [ "tests/**"; "**/*.Tests/**"; "src/A.cs"; "a b/*.x" ] do
                    Expect.isOk (Globs.validate glob) glob

                for glob in
                    [
                        ""
                        " "
                        "/a"
                        "C:/a"
                        "a\\b"
                        "../a"
                        "a/../b"
                        "./a"
                        "a\nb"
                        String('a', 2_000)
                    ] do
                    Expect.isError (Globs.validate glob) glob

            testCase "paths are found in a repository"
            <| fun () ->
                let root = Paths.canonicalRoot (tempDirectory "agent-gates-find")

                try
                    let find (path: string) =
                        Paths.findInRepository root path |> Option.map _.Value

                    Expect.equal (find (Path.Combine(root, "a", "b.json"))) (Some "a/b.json") "below"
                    Expect.equal (find (Path.Combine(root, "x", "..", "b.json"))) (Some "b.json") "with .."
                    Expect.equal (find (Path.Combine(root, "..", "b.json"))) None "above"
                    Expect.equal (find (root + "2/b.json")) None "a directory with the same start"
                finally
                    deleteTree root
        ]
