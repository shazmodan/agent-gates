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
        /// The globs of `--scope`: where the change is expected. Empty when it was not given.
        Scope: string list
        /// Most changed files before CG051.
        MaxFiles: int
        /// Most added and removed lines before CG051.
        MaxChangedLines: int
        /// The path of the configuration file when it is a file of the repository with another name
        /// (`--config`); "" otherwise. A change of it is reported like one of `.changeguard.json`.
        ConfigPath: string
        /// A person confirmed that the configuration file changed (`--accept-config-change`).
        AcceptConfigChange: bool
    }

/// The settings of a repository without a configuration file (plan 01 §6.4, extended in ADR-012).
let defaults: Settings =
    {
        TestProjects =
            [
                "tests/**"
                "**/*.Tests/**"
                "**/*.Test/**"
                "**/*Tests.fsproj"
                "**/*Test.fsproj"
                "**/*Tests.csproj"
                "**/*Test.csproj"
                // In lower case "test" can be the end of another word (`isInWord`), but not here.
                for word in [ "unittest"; "integrationtest" ] do
                    for extension in [ "fsproj"; "csproj" ] do
                        $"**/*{word}.{extension}"
                        $"**/*{word}s.{extension}"
            ]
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
                "*.Verify(*)"
                "*.VerifyAll(*)"
                "*.VerifyNoOtherCalls(*)"
            ]
        Scope = []
        MaxFiles = 25
        MaxChangedLines = 800
        ConfigPath = ""
        AcceptConfigChange = false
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

/// Longest assertion pattern of a configuration, in characters.
let private maxPatternLength = 200

/// Whether assertion patterns can be used. The library refuses a set that needs too much memory.
let validatePatterns (patterns: string list) : Result<unit, string> =
    match patterns |> List.tryFind (fun p -> p.Length > maxPatternLength) with
    | Some _ -> Error $"has a pattern that is longer than {maxPatternLength} characters"
    | None ->
        try
            isAssertion patterns "Assert.Equal" |> ignore
            Ok()
        with :? NotSupportedException ->
            Error "has too many patterns, or too complex ones"

/// What a scanner needs to know about one version of a file.
type ScanOptions =
    {
        /// Whether the file belongs to a test project.
        IsTestFile: bool
        /// Whether there is a project for its language in or above its directory, so that it can be compiled.
        IsInProject: bool
        IsAssertion: string -> bool
    }

/// How to scan each file, by path, in both versions of the repository.
type VersionOptions =
    {
        Base: string -> ScanOptions
        Head: string -> ScanOptions
    }

let private hasExtension (path: string) (extension: string) =
    path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)

/// Whether a path, or a pattern, is for project files.
let isProjectFile (path: string) : bool = hasExtension path "proj"

/// A directory in a tree that is looked up by path, one name at a time.
type private Directory =
    {
        Children: Dictionary<string, Directory>
        mutable HasProject: bool
    }

let private emptyDirectory (names: StringComparer) =
    {
        Children = Dictionary names
        HasProject = false
    }

/// Whether a path is in or below the directory of one of the projects. `comparer` compares names.
let private belowProjects (comparer: StringComparer) (projects: string seq) : string -> bool =
    let root = emptyDirectory comparer

    for project in projects do
        let names = project.Split '/'
        let mutable directory = root

        for name in Seq.take (names.Length - 1) names do
            match directory.Children.TryGetValue name with
            | true, child -> directory <- child
            | _ ->
                let child = emptyDirectory comparer
                directory.Children[name] <- child
                directory <- child

        directory.HasProject <- true

    fun path ->
        let names = path.Split '/'

        let rec look (directory: Directory) i =
            directory.HasProject
            || (i < names.Length - 1
                && (match directory.Children.TryGetValue names[i] with
                    | true, child -> look child (i + 1)
                    | _ -> false))

        look root 0

/// Whether a source file has a project for its language in or above its directory. Files can also be
/// compiled from elsewhere (`Compile Include`), or be excluded: that is not looked at.
let private inProjectOf (files: string list) : string -> bool =
    let below (extensions: string list) =
        files
        |> Seq.filter (fun path -> List.exists (hasExtension path) extensions)
        // With case: on some systems these are different directories, and a project then compiles only one.
        |> belowProjects StringComparer.Ordinal

    let csharp = below [ ".csproj"; ".shproj" ]
    let fsharp = below [ ".fsproj"; ".shproj" ]
    fun path -> if hasExtension path ".cs" then csharp path else fsharp path

/// Whether a project's name only ends like a pattern because the pattern starts inside a word: `Contest`
/// ends in `Test`. The globs ignore case, so this looks at the case of the name: `*Test.csproj` needs a
/// capital there, or no letter before it. Only for patterns whose name is `*` and then a capital.
let private isInWord (pattern: string) (path: string) : bool =
    let name (path: string) =
        path.Substring(path.LastIndexOf '/' + 1)

    let pattern, project = name pattern, name path

    if pattern.Length < 2 || pattern[0] <> '*' || not (Char.IsUpper pattern[1]) then
        false
    else
        let start = project.Length - (pattern.Length - 1)

        pattern.IndexOf('*', 1) < 0
        && start > 0
        && Char.IsLetter project[start - 1]
        && not (Char.IsUpper project[start])

/// How to scan each file. `baseFiles` and `headFiles` are the files of the repository in both versions;
/// only project files matter. The files must be within the limits of `Globs`.
let prepare (settings: Settings) (baseFiles: string seq) (headFiles: string seq) : VersionOptions =
    let projectPatterns, filePatterns =
        List.partition isProjectFile settings.TestProjects

    let files = Globs.create filePatterns

    let isTestProject =
        let patterns = projectPatterns |> List.map (fun p -> p, Globs.create [ p ])

        fun path ->
            patterns
            |> List.exists (fun (pattern, globs) -> Globs.isMatch globs path && not (isInWord pattern path))

    let baseProjects = baseFiles |> Seq.filter isProjectFile |> List.ofSeq
    let headProjects = headFiles |> Seq.filter isProjectFile |> List.ofSeq

    // With the projects of both versions: renaming or deleting a project file must not turn its
    // directory into ordinary code.
    let isBelowTestProject =
        baseProjects @ headProjects
        |> Seq.distinct
        |> Seq.filter isTestProject
        |> belowProjects StringComparer.OrdinalIgnoreCase

    let isAssertion = isAssertion settings.AssertionPatterns

    let options projects =
        let isInProject = inProjectOf projects

        fun path ->
            {
                IsTestFile = Globs.isMatch files path || isBelowTestProject path
                IsInProject = isInProject path
                IsAssertion = isAssertion
            }

    {
        Base = options baseProjects
        Head = options headProjects
    }

/// How to scan a file in a repository without a configuration file, going by its path alone.
let defaultOptions: string -> ScanOptions = (prepare defaults [] []).Head
