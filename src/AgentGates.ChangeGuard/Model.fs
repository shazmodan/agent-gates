/// The data change-guard's rules work on.
module AgentGates.ChangeGuard.Model

open AgentGates.Core
open AgentGates.Core.Findings

/// One construct a rule looks for, found in one version of a file.
type Occurrence =
    {
        RuleId: string
        /// Where the construct is. `EndColumn` is exclusive, as in SARIF.
        Location: Location
        /// Normalized text of the construct. Occurrences with the same rule and snippet are
        /// interchangeable when counting, so formatting and comments are not part of it.
        Snippet: string
        /// For example "MyNs.TokenService.Validate"; empty at the top level.
        EnclosingSymbol: string
        /// Counts as existing when looking for new occurrences, but is never reported itself.
        CountOnly: bool
        Message: string
    }

/// A test found in one version of a test file. With `#if`, one value covers every combination of
/// branches that can be compiled (ADR-012).
type TestInfo =
    {
        /// What the rules match tests by: `Namespace.Class.Method`, or `Module."name"` for Expecto.
        /// Several tests can have the same one.
        Identity: string
        /// The last part of the identity, as written in the source.
        Name: string
        /// Where the name of the method or of the Expecto function is.
        Location: Location
        /// Assertions in the combination with the fewest.
        AssertionCount: int
        /// Assertions in the combination with the most.
        MaxAssertionCount: int
        /// What skips the test in some combination: on the test, or around it.
        Skipped: Occurrence option
        /// Whether it is skipped in every combination that contains it.
        IsAlwaysSkipped: bool
        /// What focuses the test, so that others do not run.
        Focused: Occurrence option
        /// "" when a test with this identity is compiled in every combination; otherwise the
        /// conditions around this one.
        Condition: string
        /// A hash of the code of the test, without comments and layout.
        Body: string
        /// Whether a project can compile the file: otherwise the test does not run.
        IsInProject: bool
    }

/// The result of scanning one version of a file.
type FileScan =
    {
        Occurrences: Occurrence list
        /// The tests, when the file is a test file.
        Tests: TestInfo list
        /// Everything in a test file that skips or focuses tests, also when the tests are not in the
        /// same file. The snippet names what it is attached to.
        Markers: Occurrence list
        /// Whether the file has tests although it is not a test file, so that nobody compares them.
        HasUncheckedTests: bool
        /// Why the file could not be scanned (completely), if so.
        Skipped: string option
        /// Why the file is not valid source code, if so. Unlike `Skipped`, this is harmless: the
        /// compiler rejects the file too, so nothing in it can take effect.
        Invalid: string option
        /// The parser was given up on and may still be using a thread.
        TimedOut: bool
    }

/// The scan of a file that does not exist, or that no scanner handles.
let emptyScan: FileScan =
    {
        Occurrences = []
        Tests = []
        Markers = []
        HasUncheckedTests = false
        Skipped = None
        Invalid = None
        TimedOut = false
    }

/// The scan of a file that could not be scanned completely.
let skipped (reason: string) : FileScan =
    { emptyScan with Skipped = Some reason }

/// Scans the text of the file at a repository-relative path.
type Scanner = string -> string -> FileScan

/// A changed file with the scans of both versions.
type ChangedFile =
    {
        Change: Diff.FileChange
        Base: FileScan
        Head: FileScan
        /// Whether the base version, or the only version, belongs to a test project.
        IsTestFile: bool
        /// Whether a project could compile the base version, and none can compile the head version.
        LeftProjects: bool
    }

/// Whether a location has a line that the change added.
let touchesAddedLine (change: Diff.FileChange) : Location -> bool =
    let added = Set.toArray change.AddedLines

    fun location ->
        // The first added line from the start on.
        let i =
            match System.Array.BinarySearch(added, location.StartLine) with
            | i when i >= 0 -> i
            | i -> ~~~i

        i < added.Length && added[i] <= location.EndLine

/// What looking for removed tests in unchanged test files found.
type UnchangedSearch =
    {
        /// Tests with the identity and the body of a removed one.
        Tests: TestInfo list
        /// Why not every file was searched, if so.
        Incomplete: string option
    }

/// Everything that changed between the base commit and the head.
type ChangeSet =
    {
        BaseSha: string
        /// None means the working tree.
        HeadSha: string option
        Files: ChangedFile list
        Unchanged: UnchangedSearch
    }
