module AgentGates.Gate.Tests.ClassifyTests

open Expecto
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Gate.Classify

let private at path line : Finding =
    {
        Tool = "t"
        RuleId = "R1"
        Severity = Severity.Error
        Message = "m"
        Location =
            Some
                { fileLocation path with
                    StartLine = line
                    EndLine = line + 5
                }
        Fingerprint = "f"
        Properties = Map.empty
    }

let private change path status lines : Diff.FileChange =
    {
        Path = path
        Status = status
        AddedLines = set lines
        RemovedLines = Set.empty
        IsBinary = false
    }

let private changesIn ignoreCase =
    changesOf
        ignoreCase
        [
            change "old.cs" Diff.Modified [ 3; 4 ]
            change "renamed.cs" (Diff.Renamed "before.cs") [ 7 ]
            change "new.cs" Diff.Added [ 1; 2 ]
            change "gone.cs" Diff.Deleted []
        ]
        [ "untracked.cs" ]

[<Tests>]
let tests =
    testList
        "Classification by lines"
        [
            for name, finding, expected in
                [
                    "an added line", at "old.cs" 3, New
                    "a line before an added one", at "old.cs" 2, Legacy
                    "a line after an added one", at "old.cs" 5, Legacy
                    "an added line of a renamed file", at "renamed.cs" 7, New
                    "another line of a renamed file", at "renamed.cs" 8, Legacy
                    "any line of a new file", at "new.cs" 99, New
                    "any line of an untracked file", at "untracked.cs" 99, New
                    "a changed file as a whole", at "old.cs" 0, New
                    "a file that did not change", at "other.cs" 3, Legacy
                    "a file that did not change, as a whole", at "other.cs" 0, Legacy
                    "no place", { at "old.cs" 3 with Location = None }, Legacy
                ] do
                testCase name
                <| fun () -> Expect.equal (byLines (changesIn false) finding) expected name

            testCase "the case of a name matters only where it matters for files"
            <| fun () ->
                Expect.equal (byLines (changesIn true) (at "OLD.cs" 3)) New "one file"
                Expect.equal (byLines (changesIn true) (at "OLD.cs" 5)) Legacy "another line"
                Expect.equal (byLines (changesIn false) (at "OLD.cs" 3)) Legacy "two files"

            testCase "names that differ in case only share their lines where it does not matter"
            <| fun () ->
                let changes =
                    changesOf true [ change "a.cs" Diff.Modified [ 1 ]; change "A.cs" Diff.Modified [ 2 ] ] []

                Expect.equal (byLines changes (at "a.cs" 1)) New "the first"
                Expect.equal (byLines changes (at "a.cs" 2)) New "the second"

            testCase "a changed file without lines, because git takes it for binary, is new as a whole"
            <| fun () ->
                let binary =
                    { change "a.cs" Diff.Modified [] with
                        IsBinary = true
                    }

                let changes = changesOf false [ binary ] []
                Expect.equal (addedLines changes "a.cs") (Some All) "all of it"

            testCase "new errors and warnings are regressions, notes and old findings are not"
            <| fun () ->
                let regression findingClass severity =
                    isRegression findingClass { at "a" 1 with Severity = severity }

                Expect.isTrue (regression New Severity.Error) "new error"
                Expect.isTrue (regression New Severity.Warning) "new warning"
                Expect.isFalse (regression New Severity.Note) "new note"
                Expect.isFalse (regression Legacy Severity.Error) "old error"
        ]
