/// What the scanners of both languages share for finding tests: names, and combining what the parses
/// of one file saw.
module AgentGates.ChangeGuard.TestDiscovery

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open System.Security.Cryptography
open AgentGates.Core.Findings
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.Scanning

// ---- Names ----

let private testAttributes =
    set
        [
            "Fact"
            "Theory"
            "Test"
            "TestCase"
            "TestCaseSource"
            "TestMethod"
            "DataTestMethod"
            "SkippableFact"
            "SkippableTheory"
        ]

/// Attributes that skip a test, or every test in a type.
let private skipAttributes = set [ "Ignore"; "Explicit" ]

/// Named arguments of a test's attributes that skip it.
let private skipArguments = set [ "Skip"; "Ignore"; "IgnoreReason"; "Explicit" ]

/// Methods of `Assert` that end a test without a result. They are not assertions.
let private skipCalls =
    set [ "Skip"; "SkipWhen"; "SkipUnless"; "Ignore"; "Inconclusive" ]

let private withoutSuffix (name: string) =
    if name.EndsWith("Attribute", StringComparison.Ordinal) then
        name.Substring(0, name.Length - "Attribute".Length)
    else
        name

/// Whether an attribute with this last name makes a method a test. FsCheck's `[<Property>]` only has named
/// arguments; NUnit's `[Property("name", "value")]` describes a test.
let isTestAttribute (name: string) (hasPositionalArguments: bool) : bool =
    let name = withoutSuffix name

    testAttributes.Contains name
    || (name = "Property" && not hasPositionalArguments)

/// Whether an attribute with this last name skips what it is on.
let isSkipAttribute (name: string) : bool =
    skipAttributes.Contains(withoutSuffix name)

/// Whether this named argument of an attribute on a test skips it.
let isSkipArgument (name: string) : bool = skipArguments.Contains name

/// Whether a call skips the test: the type or module before the last dot, and the name.
let isSkipCall (qualifier: string) (name: string) : bool =
    (qualifier = "Assert" && skipCalls.Contains name)
    || (qualifier = "Skip" && (name = "If" || name = "IfNot"))

// ---- Building a test ----

/// A test while its code is being walked. `'Mark` is what a scanner keeps about skipping and focusing.
type TestBuilder<'Span, 'Mark> =
    {
        Identity: string
        Name: string
        /// The name in the source.
        Anchor: 'Span
        Body: 'Span
        /// The positions of the assertions: a parser may put the same code in the tree twice.
        Assertions: HashSet<struct (int * int)>
        mutable Skip: 'Mark option
        Focus: 'Mark option
    }

/// Hashes text that arrives in pieces.
type BodyHash() =
    let hash = IncrementalHash.CreateHash HashAlgorithmName.SHA256

    member _.Add(text: ReadOnlySpan<char>) =
        hash.AppendData(MemoryMarshal.AsBytes text)

    /// The hash so far; ends the object's life.
    member _.Finish() : string =
        let result = Convert.ToHexString(hash.GetHashAndReset()).Substring(0, 32)
        hash.Dispose()
        result

/// Longest symbol in a message.
let private maxSymbol = 200

let private markerFor rule title (location: Location) (owner: string) (symbol: string) (source: string) : Occurrence =
    {
        RuleId = rule
        Location = location
        // Not the code: a new reason for skipping the same test is not new. Without the namespace,
        // because a test can move.
        Snippet = owner
        EnclosingSymbol = symbol
        CountOnly = false
        Message =
            if symbol = "" then
                $"{title}: {source}"
            else
                $"{title}: {prefix maxSymbol symbol} ({source})"
    }

/// Something that skips the tests of `owner`. `source` is the code for the message.
let skipMarker = markerFor "CG031" "test skipped"

/// Something that focuses tests, so that others do not run.
let focusMarker = markerFor "CG032" "test focused, so others do not run"

// ---- Combining parses ----

/// How often an identity occurs in the parses so far.
[<Struct>]
type private Presence = { Parses: int; Least: int }

/// Collects the tests of every parse of a file: one parse per combination of `#if` branches.
/// - A test is the same in two parses when identity and position are the same.
/// - It counts as compiled always when each combination has a test with its identity. If the branches
///   of an `#if` have one each, the one with the fewest assertions stands for both.
/// - Its assertion counts are the lowest and the highest; it is skipped when one parse skips it.
type TestCollector() =
    let tests = Dictionary<struct (string * int * int), TestInfo>()
    let order = List<struct (string * int * int)>()
    let parsesOf = Dictionary<struct (string * int * int), int>()
    let presence = Dictionary<string, Presence>()
    let markers = Dictionary<struct (string * int * int), Occurrence>()
    let mutable parses = 0
    let mutable hasUnchecked = false
    let comments = Dictionary<int, int>()

    let combine (a: TestInfo) (b: TestInfo) =
        { a with
            AssertionCount = min a.AssertionCount b.AssertionCount
            MaxAssertionCount = max a.MaxAssertionCount b.MaxAssertionCount
            Skipped = Option.orElse b.Skipped a.Skipped
            IsAlwaysSkipped = a.IsAlwaysSkipped && b.IsAlwaysSkipped
            Focused = Option.orElse b.Focused a.Focused
            Body =
                if a.Body = b.Body then
                    a.Body
                else
                    let hash = BodyHash()
                    hash.Add(a.Body.AsSpan())
                    hash.Add(b.Body.AsSpan())
                    hash.Finish()
        }

    /// Adds what one parse found.
    member _.Add(found: TestInfo list, marked: Occurrence list) =
        parses <- parses + 1
        let seen = HashSet<struct (string * int * int)>()
        let counts = Dictionary<string, int>()

        for test in found do
            let key = struct (test.Identity, test.Location.StartLine, test.Location.StartColumn)

            if seen.Add key then
                counts[test.Identity] <- counts.GetValueOrDefault test.Identity + 1
                parsesOf[key] <- parsesOf.GetValueOrDefault key + 1

                match tests.TryGetValue key with
                | true, earlier -> tests[key] <- combine earlier test
                | _ ->
                    tests[key] <- test
                    order.Add key

        for KeyValue(identity, count) in counts do
            presence[identity] <-
                match presence.TryGetValue identity with
                | true, p ->
                    {
                        Parses = p.Parses + 1
                        Least = min p.Least count
                    }
                | _ -> { Parses = 1; Least = count }

        for m in marked do
            markers.TryAdd(struct (m.RuleId, m.Location.StartLine, m.Location.StartColumn), m)
            |> ignore

    /// One parse found tests in a file that is not a test file.
    member _.AddUnchecked() = hasUnchecked <- true

    member _.HasUnchecked = hasUnchecked

    /// Adds the comments of one parse: where each starts and ends.
    member _.AddComments(found: struct (int * int) seq) =
        for struct (first, last) in found do
            comments[first] <- last

    /// The comments that some parse saw, in source order.
    member _.Comments: struct (int * int) array =
        [| for KeyValue(first, last) in comments -> struct (first, last) |]
        |> Array.sort

    member _.Markers: Occurrence list = List.ofSeq markers.Values

    /// The tests. `conditionAt` gives the conditions around a position.
    member _.Tests(conditionAt: Location -> string) : TestInfo list =
        let isInAll key = parsesOf[key] = parses

        let conditional =
            order
            |> Seq.filter (isInAll >> not)
            |> Seq.groupBy (fun (struct (identity, _, _)) -> identity)

        // Tests that are not in every parse, although their identity is.
        let alternatives = HashSet<struct (string * int * int)>()

        if conditional |> Seq.isEmpty |> not then
            let inAll =
                order
                |> Seq.filter isInAll
                |> Seq.countBy (fun (struct (identity, _, _)) -> identity)
                |> dict

            for identity, keys in conditional do
                let always =
                    match inAll.TryGetValue identity with
                    | true, count -> count
                    | _ -> 0

                let p = presence[identity]
                let expected = if p.Parses = parses then p.Least else 0

                keys
                |> Seq.sortBy (fun key -> tests[key].AssertionCount)
                |> Seq.truncate (max 0 (expected - always))
                |> Seq.iter (alternatives.Add >> ignore)

        [
            for key in order do
                let test = tests[key]

                if isInAll key || alternatives.Contains key then
                    test
                else
                    { test with
                        Condition =
                            match conditionAt test.Location with
                            // The test itself is outside of `#if`, but what makes it a test is not.
                            | "" -> "#if"
                            | condition -> condition
                    }
        ]
