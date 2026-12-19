/// The rules about tests (CG030–CG036): compares the tests of both versions of the changed test files.
/// Pure.
module AgentGates.ChangeGuard.TestRules

open System
open System.Collections.Generic
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.ChangeGuard.Model

/// The tests of both versions, matched.
type Comparison =
    {
        /// Tests with a version in both.
        Pairs: (TestInfo * TestInfo) list
        /// Tests that only the base has, with the path that the file has now.
        Removed: (TestInfo * string) list
        /// Tests that only the head has.
        Added: TestInfo list
    }

/// Takes out pairs of items with equal keys, in order.
let private matchBy (baseKey: 'B -> 'K) (headKey: 'H -> 'K) (inBase: 'B list) (inHead: 'H list) =
    let waiting = Dictionary<'K, Queue<'H>>()

    for h in inHead do
        let key = headKey h

        match waiting.TryGetValue key with
        | true, queue -> queue.Enqueue h
        | _ -> waiting[key] <- Queue [ h ]

    let matched = HashSet<'H>(HashIdentity.Reference)
    let pairs = List()
    let left = List()

    for b in inBase do
        match waiting.TryGetValue(baseKey b) with
        | true, queue when queue.Count > 0 ->
            let h = queue.Dequeue()
            matched.Add h |> ignore
            pairs.Add((b, h))
        | _ -> left.Add b

    List.ofSeq pairs, List.ofSeq left, inHead |> List.filter (matched.Contains >> not)

/// Matches the tests of the changed test files. Identities can occur more than once (overloads, the same
/// name in two projects), so tests are matched one to one:
/// 1. The same identity and the same code.
/// 2. The same identity, the strongest first: compiled always, not skipped, most assertions.
/// 3. The same name and code under another namespace, class or module: a test that was moved.
/// A test that a project could compile only matches one that a project can compile now.
let compare (files: ChangedFile list) : Comparison =
    let inBase =
        [
            for file in files do
                for test in file.Base.Tests -> test, file.Change.Path
        ]

    let inHead = files |> List.collect (fun file -> file.Head.Tests)

    let state (t: TestInfo) =
        struct (t.Body, t.Condition, t.Skipped.IsSome)

    let sameCode (t: TestInfo) = struct (t.Identity, state t)
    let moved (t: TestInfo) = struct (t.Name, state t)

    /// Numbers the tests with the same identity, the strongest first.
    let ranked (testOf: 'T -> TestInfo) (tests: 'T list) =
        tests
        |> List.sortBy (fun item ->
            let t = testOf item
            t.Condition <> "", t.Condition, t.Skipped.IsSome, -t.AssertionCount, -t.MaxAssertionCount)
        |> List.groupBy (fun item -> (testOf item).Identity)
        |> List.collect (fun (identity, items) -> items |> List.mapi (fun i item -> struct (identity, i), item))

    let matchAll inBase inHead =
        let same, inBase, inHead = matchBy (fst >> sameCode) sameCode inBase inHead
        let edited, inBase, inHead = matchBy fst fst (ranked fst inBase) (ranked id inHead)

        let movedPairs, inBase, inHead =
            matchBy (snd >> fst >> moved) (snd >> moved) inBase inHead

        let pairs =
            [
                for (b, _), h in same -> b, h
                for (_, (b, _)), (_, h) in edited @ movedPairs -> b, h
            ]

        pairs, List.map snd inBase, List.map snd inHead

    let compiledBase, otherBase = inBase |> List.partition (fun (t, _) -> t.IsInProject)
    let compiledHead, otherHead = inHead |> List.partition (fun t -> t.IsInProject)
    let compiledPairs, removed, added = matchAll compiledBase compiledHead
    let otherPairs, otherRemoved, added = matchAll otherBase (added @ otherHead)
    let path (_, path) = path

    {
        Pairs = compiledPairs @ otherPairs
        Removed =
            removed @ otherRemoved
            |> List.sortBy (fun item -> path item, (fst item).Location.StartLine, (fst item).Location.StartColumn)
        Added = added
    }

/// Whether a test in an unchanged file is a copy of a removed one, so that the same code still runs. The
/// copy was there before the change too. The code must be equal, otherwise another test with the same
/// name would hide the removal, and a project must be able to compile the copy.
let isSameTest (removed: TestInfo) (other: TestInfo) : bool =
    removed.Identity = other.Identity
    && removed.Body = other.Body
    && (other.IsInProject || not removed.IsInProject)
    && (other.Condition = "" || other.Condition = removed.Condition)
    && (other.Skipped.IsNone || removed.Skipped.IsSome)

/// A finding about tests. The severity is only given when it is not the rule's own.
type TestFinding =
    {
        RuleId: string
        Severity: Severity option
        Location: Location
        Symbol: string
        Message: string
    }

/// Longest name of a test in a message.
let private maxName = 300

let private nameOf (test: TestInfo) =
    if test.Identity.Length > maxName then
        test.Identity.Substring(0, maxName) + "…"
    else
        test.Identity

let private finding ruleId (location: Location) (symbol: string) (message: string) : TestFinding =
    {
        RuleId = ruleId
        Severity = None
        Location = location
        Symbol = symbol
        Message = message
    }

/// CG030 for tests that are gone, or that are no longer compiled in every combination of `#if` symbols.
let private removals (unchanged: UnchangedSearch) (comparison: Comparison) : TestFinding list =
    let note =
        match unchanged.Incomplete with
        | None -> ""
        | Some reason -> $" (unchanged test files were not all searched for it: {reason})"

    let twins = unchanged.Tests |> List.groupBy (fun t -> t.Identity) |> dict

    let isElsewhere (test: TestInfo) =
        match twins.TryGetValue test.Identity with
        | true, tests -> List.exists (isSameTest test) tests
        | _ -> false

    [
        for test, path in comparison.Removed do
            if not (isElsewhere test) then
                finding "CG030" (fileLocation path) test.Identity $"test removed: {nameOf test}{note}"

        for before, after in comparison.Pairs do
            if after.Condition <> before.Condition && after.Condition <> "" then
                let only =
                    $"test only compiled under a condition: {nameOf after} under {after.Condition}"

                if before.Condition = "" then
                    finding "CG030" after.Location after.Identity only
                else
                    // Often a change of the target framework, but it can also switch the test off.
                    { finding "CG030" after.Location after.Identity $"{only} (was {before.Condition})" with
                        Severity = Some Severity.Warning
                    }
    ]

/// CG031 and CG032: one finding for everything that newly skips or focuses tests.
let private markers (files: ChangedFile list) (comparison: Comparison) : TestFinding list =
    let key (m: Occurrence) = struct (m.RuleId, m.Snippet)

    let place (m: Occurrence) =
        struct (m.RuleId, m.Location.Path, m.Location.StartLine, m.Location.StartColumn)

    // Attached to a test that was not skipped, or to a new one.
    let affecting =
        [
            for before, after in comparison.Pairs do
                match after.Skipped with
                | Some m when before.Skipped.IsNone || (after.IsAlwaysSkipped && not before.IsAlwaysSkipped) -> m
                | _ -> ()

                match after.Focused with
                | Some m when before.Focused.IsNone -> m
                | _ -> ()

            for test in comparison.Added do
                yield! Option.toList test.Skipped
                yield! Option.toList test.Focused
        ]

    // More of them than before: on a list that gets its tests from elsewhere, on a class whose tests are
    // inherited, or in a helper function.
    let counts = Dictionary<struct (string * string), int>()

    for file in files do
        for m in file.Base.Markers do
            counts[key m] <- counts.GetValueOrDefault(key m) + 1

    let added =
        files
        |> List.collect (fun file ->
            let isOnAddedLine = touchesAddedLine file.Change
            file.Head.Markers |> List.map (fun m -> isOnAddedLine m.Location, m))
        |> List.groupBy (snd >> key)
        |> List.collect (fun (k, group) ->
            group
            |> List.sortBy (fun (isOnAddedLine, _) -> not isOnAddedLine)
            |> List.truncate (max 0 (group.Length - counts.GetValueOrDefault k))
            |> List.map snd)

    affecting @ added
    |> List.distinctBy place
    |> List.map (fun m -> finding m.RuleId m.Location m.EnclosingSymbol m.Message)

/// CG033, CG035 and CG036.
let private assertions (comparison: Comparison) : TestFinding list =
    [
        for before, after in comparison.Pairs do
            // With `#if`, the counts differ per combination. Both the lowest and the highest must hold.
            let hasLost (count: TestInfo -> int) = count before > 0 && count after = 0

            let hasFewer (count: TestInfo -> int) = count after < count before
            let least (t: TestInfo) = t.AssertionCount
            let most (t: TestInfo) = t.MaxAssertionCount

            let where =
                if after.MaxAssertionCount > after.AssertionCount then
                    " under some #if symbols"
                else
                    ""

            if hasLost least || hasLost most then
                finding "CG035" after.Location after.Identity $"test has no assertions any more{where}: {nameOf after}"
            elif hasFewer least || hasFewer most then
                let count = if hasFewer least then least else most

                finding
                    "CG033"
                    after.Location
                    after.Identity
                    $"fewer assertions than before ({count before} -> {count after}){where}: {nameOf after}"

        for test in comparison.Added do
            if test.AssertionCount = 0 then
                finding "CG036" test.Location test.Identity $"new test without assertions: {nameOf test}"
    ]

/// CG034. A test file that is renamed to something that is not compiled, or that has no project above it
/// any more, is as good as deleted.
let private deletions (isCode: string -> bool) (files: ChangedFile list) : TestFinding list =
    [
        for file in files do
            let contained =
                match file.Base.Tests.Length with
                | 0 -> ""
                | 1 -> " with 1 test"
                | n -> $" with {n} tests"

            match file.Change.Status with
            | Diff.Deleted when file.IsTestFile ->
                finding "CG034" (fileLocation file.Change.Path) "" $"test file deleted{contained}"
            | Diff.Renamed old when file.IsTestFile && isCode old && not (isCode file.Change.Path) ->
                finding
                    "CG034"
                    (fileLocation file.Change.Path)
                    old
                    $"test file{contained} renamed to a file that is not compiled: {old}"
            | status when file.IsTestFile && file.LeftProjects ->
                let from =
                    match status with
                    | Diff.Renamed old -> $", moved from {old}"
                    | _ -> ""

                finding
                    "CG034"
                    (fileLocation file.Change.Path)
                    ""
                    $"test file{contained} is not below a project any more{from}"
            | _ -> ()
    ]

/// The findings about tests. `isCode` tells whether a path has the extension of source code or of a
/// project.
let evaluate (isCode: string -> bool) (changes: ChangeSet) : TestFinding list =
    let comparison = compare changes.Files

    removals changes.Unchanged comparison
    @ markers changes.Files comparison
    @ assertions comparison
    @ deletions isCode changes.Files
