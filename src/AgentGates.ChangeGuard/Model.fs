/// The data change-guard's rules work on.
module AgentGates.ChangeGuard.Model

open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.ChangeGuard.Settings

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

/// How likely it is that the tests in a file run, from the worst to the best.
type Home =
    /// No project compiles the file.
    | NoProject
    /// Only a project with `IsTestProject` false, which `dotnet test` skips.
    | SwitchedOff
    /// Only a project that is in no solution, while there are solutions.
    | NotInSolution
    | InProject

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
        /// Whether a project compiles and runs the file: otherwise the test does not run.
        Home: Home
        /// The project that compiles it, when it is known.
        Project: string
    }

/// The part of a comment that is on one line.
[<Struct>]
type CommentLine =
    {
        Line: int
        /// Where the comment, or its part on this line, starts.
        Column: int
        /// Without the comment signs.
        Text: string
        /// Whether nothing else is on the line.
        IsWholeLine: bool
        IsDocumentation: bool
    }

/// A property of a project file. `Order` is the position among everything kept of the file.
type MsBuildProperty =
    {
        /// In lower case, as MSBuild ignores case. Items of a type that no rule knows are kept as a
        /// property with the name of the type after `@`, because others can refer to them.
        Name: string
        Value: string
        /// The conditions on the property and around it; "" when there are none.
        Condition: string
        Location: Location
        Order: int
    }

/// An item of a project file. Attributes that are not there are "".
type MsBuildItem =
    {
        /// The item type in lower case, such as "compile".
        Kind: string
        Include: string
        Exclude: string
        Remove: string
        Update: string
        Version: string
        NoWarn: string
        /// Which parts of a package are used, as written.
        IncludeAssets: string
        ExcludeAssets: string
        /// Whether it gives defaults for all items of its type (`ItemDefinitionGroup`).
        IsDefinition: bool
        Condition: string
        Location: Location
        Order: int
    }

/// Another project file, or an SDK, that a project file imports.
type MsBuildImport =
    {
        /// "" when only an SDK is named.
        Project: string
        Sdk: string
        SdkVersion: string
        Condition: string
        Location: Location
        Order: int
    }

/// A target of a project file. All names are in lower case.
type MsBuildTarget =
    {
        Name: string
        /// The targets before or after which it runs.
        Hooks: string list
        /// The targets that it runs or calls.
        Calls: string list
        Tasks: string list
        /// The properties that it sets, and `@name` for items that it removes or changes but did not add.
        Changes: string list
        /// Everything in it.
        Text: string
        Condition: string
        Location: Location
        Order: int
    }

/// What a project file says. Nothing is evaluated.
type ProjectScan =
    {
        Properties: MsBuildProperty list
        Items: MsBuildItem list
        Imports: MsBuildImport list
        Targets: MsBuildTarget list
    }

/// A project in a solution.
type SolutionProject =
    {
        /// Repository-relative.
        Path: string
        /// The configurations in which the solution builds it, when it lists them.
        Built: string list
        /// The configurations in which the solution does not build it.
        NotBuilt: string list
    }

/// A setting in an `.editorconfig` or `.globalconfig`. Section and key are in lower case.
type ConfigEntry =
    {
        /// "" before the first section.
        Section: string
        Key: string
        Value: string
        Location: Location
    }

/// What a file that is not source code says.
type FileContents =
    | NoContents
    | MsBuild of ProjectScan
    /// The projects that a solution builds in some configuration.
    | Solution of SolutionProject list
    /// The options in a response file of MSBuild, one for each line.
    | Options of string list
    /// What `global.json` says about `dotnet test`, "" for nothing, and the versions of SDKs by name.
    | TestSettings of test: string * sdks: Map<string, string>
    /// The projects of a solution filter, as paths in the repository.
    | Filter of string list
    /// Settings for running tests, by their path in lower case.
    | RunSettings of Map<string, string>
    | EditorConfig of ConfigEntry list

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
        /// Those tests.
        UncheckedTests: TestInfo list
        /// The comments of source code, in source order.
        Comments: CommentLine array
        /// What a project file, solution or analyzer configuration says.
        Contents: FileContents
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
        UncheckedTests = []
        Comments = [||]
        Contents = NoContents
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
        /// Why the tests in the head version do not run, when those of the base version did.
        NotRun: string option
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

/// A test file that did not change itself, but that is not compiled or run as before.
type AffectedFile =
    {
        /// Both versions have the same tests, with another home.
        File: ChangedFile
        /// The project that compiled it.
        Project: string
        Reason: string
        /// False when the tests may still run, but nothing shows it.
        IsCertain: bool
    }

/// Something in a project file or solution that concerns tests, as a finding of CG034.
type ProjectNote =
    {
        Path: string
        Severity: Severity
        Message: string
    }

/// What the project files and solutions of both versions mean for tests.
type ProjectChanges =
    {
        Affected: AffectedFile list
        /// What to say when tests move from one project to another, given as a pair.
        Moves: Map<string * string, Severity * string>
        Notes: ProjectNote list
        /// Unchanged files that apply to changed project files, such as `Directory.Build.props`.
        Surrounding: (string * ProjectScan) list
        /// The `.editorconfig` files of the head.
        EditorConfigs: string list
    }

/// Everything that changed between the base commit and the head.
type ChangeSet =
    {
        BaseSha: string
        /// None means the working tree.
        HeadSha: string option
        Files: ChangedFile list
        Unchanged: UnchangedSearch
        Projects: ProjectChanges
        Settings: Settings
    }

/// A change without files.
let emptyChangeSet (settings: Settings) : ChangeSet =
    {
        BaseSha = ""
        HeadSha = None
        Files = []
        Unchanged = { Tests = []; Incomplete = None }
        Projects =
            {
                Affected = []
                Moves = Map.empty
                Notes = []
                Surrounding = []
                EditorConfigs = []
            }
        Settings = settings
    }
