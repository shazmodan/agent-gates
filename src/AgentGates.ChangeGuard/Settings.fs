/// What the rules can be told: which files hold tests, and which calls are assertions. The
/// configuration file (M6) fills in the same values.
module AgentGates.ChangeGuard.Settings

open System
open System.Collections.Generic
open System.Text.RegularExpressions
open AgentGates.Core

/// The settings of a run.
type Settings =
    {
        /// Globs for test files. A pattern that ends in `proj` names project files: every file in or
        /// below the directory of such a project is a test file.
        TestProjects: string list
        /// Patterns for the text of a call without its arguments, such as `Assert.Equal` or
        /// `x.Should().Be`; see `isAssertion`.
        AssertionPatterns: string list
    }

/// The settings of a repository without a configuration file (plan 01 §6.4).
let defaults: Settings =
    {
        TestProjects = [ "tests/**"; "**/*.Tests/**"; "**/*.Test/**"; "**/*Tests.fsproj" ]
        AssertionPatterns =
            [
                "Assert.*"
                "*.Should()*"
                "*.ShouldBe*"
                "*.Should*"
                "Expect.*"
                "test <@*"
                "check <@*"
                "should"
                "Verify(*)"
                "Verifier.Verify*"
            ]
    }

/// Removes assertion patterns, then adds others.
let changeAssertionPatterns (add: string list) (remove: string list) (settings: Settings) : Settings =
    { settings with
        AssertionPatterns =
            (settings.AssertionPatterns
             |> List.filter (fun p -> not (List.contains p remove)))
            @ add
            |> List.distinct
    }

/// Whether a call is an assertion. `*` stands for any text, and `(*)` at the end for the arguments,
/// which are not part of a call's text. A pattern that starts with the name of a type or module
/// (`Assert.*`) also matches when that name is qualified (`Xunit.Assert.Equal`). A call with a
/// quotation as its argument reads as `test <@ @>`.
let isAssertion (patterns: string list) : string -> bool =
    let toRegex (pattern: string) =
        let pattern =
            if pattern.EndsWith("(*)", StringComparison.Ordinal) then
                pattern.Substring(0, pattern.Length - 3)
            else
                pattern

        let qualifier =
            if not (pattern.StartsWith '*') && pattern.Contains '.' then
                @"(?:.*\.)?"
            else
                ""

        qualifier + Regex.Escape(pattern).Replace(@"\*", ".*")

    match patterns with
    | [] -> fun _ -> false
    | _ ->
        let alternatives = patterns |> List.map toRegex |> String.concat "|"

        let regex =
            Regex(
                $@"\A(?:{alternatives})\z",
                RegexOptions.NonBacktracking
                ||| RegexOptions.CultureInvariant
                ||| RegexOptions.Singleline
            )

        regex.IsMatch

/// What a scanner needs to know about one file.
type ScanOptions =
    {
        /// Whether the file belongs to a test project.
        IsTestFile: bool
        IsAssertion: string -> bool
    }

let private isProjectFile (path: string) =
    path.EndsWith("proj", StringComparison.OrdinalIgnoreCase)

/// Whether finding the test files takes a list of the files in the repository.
let needsProjectFiles (settings: Settings) : bool =
    List.exists isProjectFile settings.TestProjects

/// The directory part of a path, "" at the top.
let private directoryOf (path: string) =
    path.Substring(0, max 0 (path.LastIndexOf '/'))

/// How to scan each file. `repositoryFiles` are the paths in which project files are looked for.
let prepare (settings: Settings) (repositoryFiles: string seq) : string -> ScanOptions =
    let projectPatterns, filePatterns =
        List.partition isProjectFile settings.TestProjects

    let files = Globs.create filePatterns
    let projects = Globs.create projectPatterns

    let directories =
        HashSet(
            repositoryFiles
            |> Seq.filter (fun path -> isProjectFile path && Globs.isMatch projects path)
            |> Seq.map directoryOf,
            StringComparer.OrdinalIgnoreCase
        )

    let rec isBelowProject path =
        let directory = directoryOf path
        directories.Contains directory || (directory <> "" && isBelowProject directory)

    let isAssertion = isAssertion settings.AssertionPatterns

    fun path ->
        {
            IsTestFile = Globs.isMatch files path || (directories.Count > 0 && isBelowProject path)
            IsAssertion = isAssertion
        }

/// How to scan a file in a repository without a configuration file, going by its path alone.
let defaultOptions: string -> ScanOptions = prepare defaults []
