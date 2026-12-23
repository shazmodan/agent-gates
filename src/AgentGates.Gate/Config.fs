/// The configuration file, `gate.json`. Pure.
module AgentGates.Gate.Config

open System
open System.Text.Json
open AgentGates.Core
open AgentGates.Core.Findings

/// When a step runs.
type Mode =
    | Fast
    | Full

/// What the step for analyzers of F# uses.
type Analyzers =
    {
        /// Directories with analyzers, from the top of the repository or with `{nuget}`.
        Paths: string list
        /// Globs of projects that are not looked at, such as those with tests. Nothing else leaves out a project: what
        /// it says about itself is part of the change.
        Exclude: string list
    }

/// What fsmutate or Stryker changes, and the tests that should notice. Paths from the top of the repository.
type Mutation = { Project: string; Tests: string list }

/// The highest values of a function that are fine.
type Limits =
    {
        /// Cognitive complexity.
        Complexity: int
        /// Statements that branch or repeat, in each other.
        Nesting: int
        Parameters: int
        /// Lines with code.
        Length: int
    }

/// What is measured in C# code.
type Measures =
    {
        Limits: Limits
        /// Globs of files that are not measured, such as those with tests. Nothing else leaves out tests: what a
        /// project says about itself is part of the change.
        Exclude: string list
    }

/// The steps that the tool knows.
type Builtin =
    | Build
    | Format
    | Test
    | DiffCoverage
    | ChangeGuard
    | NugetAudit
    | FSharpAnalyzers of Analyzers
    | CSharpComplexity of Measures
    | SightlinesDiff
    | Fsmutate of Mutation
    | Stryker of Mutation

/// A program that the repository brings along.
type Command =
    {
        Executable: string
        /// The SARIF file that it writes, with `{out}`.
        Sarif: string option
        /// Whether it also runs on the base, to tell old findings from new ones.
        Baseline: bool
    }

/// What a step runs.
type Work =
    | Builtin of Builtin
    | Command of Command

/// A step of the gate.
type Step =
    {
        Id: string
        Work: Work
        /// Passed on as they are, except for `{out}` (see `expand`).
        Args: string list
        Modes: Set<Mode>
        DependsOn: string list
        Timeout: TimeSpan
        /// In percent: the least coverage of changed lines for `diff-coverage`, the least score for `fsmutate` and `stryker`.
        Threshold: int option
    }

/// What fails the gate.
type Policy =
    {
        /// `Error` or `Warning`.
        FailOn: Severity
        /// The least coverage of changed lines, in percent.
        DiffCoverage: int
        /// The least mutation score of changed lines, in percent.
        MutationScore: int
    }

/// The content of `gate.json`.
type GateConfig =
    {
        /// The solution or project to build; None when there is only one to find.
        Solution: string option
        /// The base of the change.
        Since: string
        Steps: Step list
        Policy: Policy
    }

/// The name of the file at the top of a repository.
let defaultName = "gate.json"

let private defaultTimeout = TimeSpan.FromSeconds 600.0

/// Longest time for a step, in seconds.
let private maxTimeout = 86_400

/// The limits for C# without any in the file. They were chosen with measurements of real code (ADR-036).
let private defaultLimits: Limits =
    {
        Complexity = 15
        Nesting = 3
        Parameters = 7
        Length = 60
    }

/// Largest limit, as for the analyzers for F#.
let private maxLimit = 100_000

/// The names of the steps that the tool knows.
let builtins: (string * Builtin) list =
    [
        "build", Build
        "format", Format
        "test", Test
        "diff-coverage", DiffCoverage
        "change-guard", ChangeGuard
        "nuget-audit", NugetAudit
        "sightlines-diff", SightlinesDiff
        "fsharp-analyzers", FSharpAnalyzers { Paths = []; Exclude = [] }
        "csharp-complexity", CSharpComplexity { Limits = defaultLimits; Exclude = [] }
        "fsmutate", Fsmutate { Project = ""; Tests = [] }
        "stryker", Stryker { Project = ""; Tests = [] }
    ]

/// Stands for the directory where NuGet keeps the packages of the user, at the start of a path to analyzers.
let nugetPlaceholder = "{nuget}"

let private outPlaceholder = "{out}"

/// Puts the output directory of a step in an argument. `{out}` is the only text that is replaced: nothing
/// is read from the environment.
let expand (outputDirectory: string) (argument: string) : string =
    argument.Replace(outPlaceholder, outputDirectory)

/// The properties of each kind of object, which are also those of the schema.
module internal Properties =
    let top = [ "$schema"; "solution"; "since"; "steps"; "policy" ]

    let step =
        [
            "id"
            "builtin"
            "command"
            "args"
            "modes"
            "dependsOn"
            "timeoutSeconds"
            "threshold"
            "produces"
            "baseline"
            "analyzers"
            "limits"
            "exclude"
            "project"
            "tests"
        ]

    let policy = [ "failOn"; "newCode"; "legacy" ]
    let newCode = [ "diffCoverage"; "mutationScore" ]
    let limits = [ "complexity"; "nesting"; "parameters"; "length" ]

/// Names that are devices on Windows, also as directories. In lower case, without an extension.
let private isDeviceName (id: string) =
    List.contains id [ "con"; "prn"; "aux"; "nul"; "conin$"; "conout$" ]
    || (id.Length = 4
        && (id.StartsWith("com", StringComparison.Ordinal)
            || id.StartsWith("lpt", StringComparison.Ordinal))
        && (Char.IsAsciiDigit id[3] || "¹²³".Contains id[3]))

/// An ID is the name of a directory and is in every report.
let private readId (reader: Config.Reader) place element =
    let id = reader.Text place element

    let isPlain (c: char) =
        Char.IsAsciiLetterLower c || Char.IsAsciiDigit c || c = '-'

    if id <> "" then
        if id.Length > 50 || id[0] = '-' || not (Seq.forall isPlain id) then
            reader.Fail place $"'{id}' must be at most 50 lower case letters, digits and '-', and not start with '-'"
        elif isDeviceName id then
            reader.Fail place $"'{id}' is the name of a device on Windows"

    id

/// Any text, also an empty one, that a process can get as an argument.
let private readArgument (reader: Config.Reader) (place: string, element: JsonElement) =
    if element.ValueKind <> JsonValueKind.String then
        reader.Fail place "must be a string"
        ""
    else
        let text = element.GetString()

        if text.Contains '\000' then
            reader.Fail place "must not have a NUL character"

        text

let private readExecutable (reader: Config.Reader) place element =
    let text = reader.Text place element

    if text |> Seq.exists Char.IsControl then
        reader.Fail place "must not have control characters"

    text

/// The arguments that `gate.json` may give to a builtin. Most of their options decide what is checked, such
/// as `--accept-config-change` and `--since` of change-guard, so every one has to be listed here.
let private checkBuiltinArgs (reader: Config.Reader) place (builtin: Builtin) (args: string list) =
    let rec checkScopes args =
        match args with
        | [] -> ()
        | "--scope" :: glob :: rest ->
            match Globs.validate glob with
            | Ok() when not (glob.StartsWith '-') -> ()
            | Ok() -> reader.Fail place $"'{glob}' is not a glob"
            | Error reason -> reader.Fail place $"'{glob}' {reason}"

            checkScopes rest
        | other :: _ -> reader.Fail place $"'{other}' is not allowed here; change-guard takes only --scope <glob>"

    match builtin, args with
    | ChangeGuard, _ -> checkScopes args
    | _, [] -> ()
    | (Build | Format | Test | DiffCoverage | NugetAudit | FSharpAnalyzers _ | CSharpComplexity _ | SightlinesDiff | Fsmutate _ | Stryker _),
      _ :: _ -> reader.Fail place "this builtin takes no arguments"

let private readFlag (reader: Config.Reader) place (element: JsonElement) =
    match element.ValueKind with
    | JsonValueKind.True -> true
    | JsonValueKind.False -> false
    | _ ->
        reader.Fail place "must be true or false"
        false

let private readWithin (reader: Config.Reader) least most place element =
    let value = reader.Count place element

    if value < least || value > most then
        reader.Fail place $"must be from {least} to {most}"

    value

let private readPercent reader place element = readWithin reader 0 100 place element

let private readMode (reader: Config.Reader) (place: string, element: JsonElement) =
    match reader.Text place element with
    | "fast" -> Some Fast
    | "full" -> Some Full
    | other ->
        reader.Fail place $"'{other}' is not a mode (fast or full)"
        None

/// A part of a path that means the same on every system, and only a name.
let private isPlainName (name: string) =
    let start = name.Split('.')[0]

    name <> ""
    && name.Trim('.') <> ""
    && not (name.EndsWith '.' || name.EndsWith ' ' || name.StartsWith ' ')
    && not (name |> Seq.exists (fun c -> Char.IsControl c || "\\:*?\"<>|{}".Contains c))
    && not (isDeviceName (start.Trim().ToLowerInvariant()))

/// The file that a command writes. It is in the output directory of the step, so that nothing else is taken
/// for a result.
let private readProduced (reader: Config.Reader) place element =
    let text = reader.Text place element
    let start = outPlaceholder + "/"

    let isInside =
        text.StartsWith(start, StringComparison.Ordinal)
        && text.Substring(start.Length).Split '/' |> Array.forall isPlainName

    if text <> "" && not isInside then
        reader.Fail place $"'{text}' must be a file in {start}, with names that every system accepts"

    text

/// A directory with analyzers. A full path would only be right on one computer.
let private readAnalyzers (reader: Config.Reader) (place: string, element: JsonElement) =
    let text = reader.Text place element
    let start = nugetPlaceholder + "/"

    let names =
        if text.StartsWith(start, StringComparison.Ordinal) then
            text.Substring start.Length
        else
            text

    if text <> "" && not (names.Split '/' |> Array.forall isPlainName) then
        reader.Fail
            place
            $"'{text}' must be a directory from the top of the repository, or in {start}, with names that every system accepts"

    text

/// A project of a language. It is an argument of a tool, which would take a `-` at the start for an option.
let private readProject (language: string, extension: string) (reader: Config.Reader) place element =
    let text = reader.Text place element

    match text, Paths.repoPath text with
    | "", _ -> ""
    | _, Error e ->
        reader.Fail place (Paths.describe e)
        text
    | _, Ok path ->
        if path.Value.StartsWith '-' then
            reader.Fail place "must not start with '-'"
        elif not (path.Value.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) then
            reader.Fail place $"'{text}' is not {language} project ({extension})"

        path.Value

let private readLimits (reader: Config.Reader) place element : Limits =
    let properties = reader.Object place Properties.limits element

    let limit name standard =
        match properties.TryFind name with
        | None -> standard
        | Some element ->
            match element.ValueKind = JsonValueKind.Number, element.TryGetInt32 with
            | true, read ->
                match read () with
                | true, value when value >= 0 && value <= maxLimit -> value
                | _ ->
                    reader.Fail $"{place}.{name}" $"must be a whole number from 0 to {maxLimit}"
                    standard
            | false, _ ->
                reader.Fail $"{place}.{name}" $"must be a whole number from 0 to {maxLimit}"
                standard

    {
        Complexity = limit "complexity" defaultLimits.Complexity
        Nesting = limit "nesting" defaultLimits.Nesting
        Parameters = limit "parameters" defaultLimits.Parameters
        Length = limit "length" defaultLimits.Length
    }

let private readStep (reader: Config.Reader) (place: string, element: JsonElement) : Step =
    let properties = reader.Object place Properties.step element
    let at name = $"{place}.{name}"

    // It was there until 0.2.0. Its default left out what a project called a test.
    if
        element.ValueKind = JsonValueKind.Object
        && fst (element.TryGetProperty "includeTests")
    then
        reader.Fail (at "includeTests") "was removed; 'exclude' has globs of the projects to leave out"

    let optional name read =
        properties.TryFind name |> Option.map (read (at name))

    let list name readItem =
        properties.TryFind name
        |> Option.map (reader.Items(at name) >> List.map readItem)

    let onlyFor kind names =
        for name in names do
            if properties.ContainsKey name then
                reader.Fail (at name) $"is only for {kind}"

    let work =
        match properties.TryFind "builtin", properties.TryFind "command" with
        | Some builtin, None ->
            onlyFor "a step with a command" [ "produces"; "baseline" ]
            let name = reader.Text (at "builtin") builtin

            match builtins |> List.tryFind (fun (known, _) -> known = name) with
            | Some(_, known) -> Builtin known
            // Versions up to 0.1.2 knew it. It is no other name for the step: the file with the rules has a new name
            // too, and those of the old one would be left out without a word (ADR-038).
            | None when name = "floorplan-diff" ->
                reader.Fail
                    (at "builtin")
                    "'floorplan-diff' is called 'sightlines-diff' now; install the tool Sightlines, and rename floorplan.json to sightlines.json"

                Builtin Build
            | None ->
                let known = builtins |> List.map fst |> String.concat ", "
                reader.Fail (at "builtin") $"there is no builtin '{name}' (known: {known})"
                Builtin Build
        | None, Some command ->
            let produces =
                optional "produces" (fun place element -> place, reader.Object place [ "sarif" ] element)

            Command
                {
                    Executable = readExecutable reader (at "command") command
                    Sarif =
                        match produces with
                        | None -> None
                        | Some(place, properties) ->
                            match properties.TryFind "sarif" with
                            | Some file -> Some(readProduced reader $"{place}.sarif" file)
                            | None ->
                                reader.Fail place "'sarif' is missing"
                                None
                    Baseline = optional "baseline" (readFlag reader) |> Option.defaultValue false
                }
        | _ ->
            if element.ValueKind = JsonValueKind.Object then
                reader.Fail place "must have either 'builtin' or 'command'"

            Builtin Build

    let isMutation =
        match work with
        | Builtin(Fsmutate _)
        | Builtin(Stryker _) -> true
        | Builtin _
        | Command _ -> false

    if work <> Builtin DiffCoverage && not isMutation then
        onlyFor "the builtins 'diff-coverage', 'fsmutate' and 'stryker'" [ "threshold" ]

    if not isMutation then
        onlyFor "the builtins 'fsmutate' and 'stryker'" [ "project"; "tests" ]

    let forAnalyzers () =
        onlyFor "the builtin 'fsharp-analyzers'" [ "analyzers" ]

    let forCSharp () =
        onlyFor "the builtin 'csharp-complexity'" [ "limits" ]

    let forBoth () =
        forAnalyzers ()
        forCSharp ()
        onlyFor "the builtins 'fsharp-analyzers' and 'csharp-complexity'" [ "exclude" ]

    let exclude () =
        list "exclude" (fun (place, item) -> reader.Glob place item)
        |> Option.defaultValue []

    let mutation language : Mutation =
        forBoth ()

        for name in [ "project"; "tests" ] do
            if not (properties.ContainsKey name) then
                reader.Fail place $"'{name}' is missing"

        {
            Project = optional "project" (readProject language reader) |> Option.defaultValue ""
            Tests =
                match list "tests" (fun (place, item) -> readProject language reader place item) with
                | Some [] ->
                    reader.Fail (at "tests") "must have a project"
                    []
                | tests -> Option.defaultValue [] tests
        }

    let work =
        match work with
        | Builtin(CSharpComplexity _) ->
            forAnalyzers ()

            Builtin(
                CSharpComplexity
                    {
                        Limits = optional "limits" (readLimits reader) |> Option.defaultValue defaultLimits
                        Exclude = exclude ()
                    }
            )
        | Builtin(FSharpAnalyzers _) ->
            forCSharp ()

            Builtin(
                FSharpAnalyzers
                    {
                        Paths = list "analyzers" (readAnalyzers reader) |> Option.defaultValue []
                        Exclude = exclude ()
                    }
            )
        | Builtin(Fsmutate _) -> Builtin(Fsmutate(mutation ("an F#", ".fsproj")))
        | Builtin(Stryker _) -> Builtin(Stryker(mutation ("a C#", ".csproj")))
        | Builtin _
        | Command _ ->
            forBoth ()
            work

    let args = list "args" (readArgument reader) |> Option.defaultValue []

    match work with
    | Builtin builtin when properties.ContainsKey "builtin" -> checkBuiltinArgs reader (at "args") builtin args
    | Builtin _
    | Command _ -> ()

    let modes =
        match list "modes" (readMode reader) with
        | None when isMutation -> set [ Full ]
        | None -> set [ Fast; Full ]
        | Some [] ->
            reader.Fail (at "modes") "must have fast, full or both"
            Set.empty
        | Some modes ->
            if isMutation && List.contains (Some Fast) modes then
                reader.Fail (at "modes") "mutation testing takes too long for the mode fast"

            modes |> List.choose id |> set

    {
        Id =
            match properties.TryFind "id" with
            | Some id -> readId reader (at "id") id
            | None ->
                if element.ValueKind = JsonValueKind.Object then
                    reader.Fail place "'id' is missing"

                ""
        Work = work
        Args = args
        Modes = modes
        DependsOn =
            list "dependsOn" (fun (place, item) -> reader.Text place item)
            |> Option.defaultValue []
        Timeout =
            optional "timeoutSeconds" (readWithin reader 1 maxTimeout)
            |> Option.map (float >> TimeSpan.FromSeconds)
            |> Option.defaultValue defaultTimeout
        Threshold = optional "threshold" (readPercent reader)
    }

/// A chain of steps that depend on each other in a circle, when there is one.
let private findCycle (steps: Step list) : string list option =
    let byId = steps |> List.map (fun s -> s.Id, s.DependsOn) |> Map.ofList

    // Every step is followed once. `path` has the steps that lead to this one, the nearest first.
    let rec follow (doneWith: Set<string>) (path: string list) (id: string) : Result<Set<string>, string list> =
        if doneWith.Contains id then
            Ok doneWith
        elif List.contains id path then
            let circle = path |> List.takeWhile ((<>) id)
            Error(id :: List.rev (id :: circle))
        else
            (Ok doneWith, byId.TryFind id |> Option.defaultValue [])
            ||> List.fold (fun state next -> state |> Result.bind (fun seen -> follow seen (id :: path) next))
            |> Result.map (Set.add id)

    let result =
        (Ok Set.empty, steps)
        ||> List.fold (fun state step -> state |> Result.bind (fun seen -> follow seen [] step.Id))

    match result with
    | Ok _ -> None
    | Error circle -> Some circle

/// What is wrong between the steps, when each of them is right.
let private checkSteps (reader: Config.Reader) (steps: Step list) =
    for id, count in steps |> List.countBy _.Id do
        if count > 1 && id <> "" then
            reader.Fail "steps" $"the id '{id}' is there {count} times"

    let byId = steps |> List.map (fun s -> s.Id, s) |> Map.ofList

    for step in steps do
        for dependency in step.DependsOn do
            match byId.TryFind dependency with
            | None -> reader.Fail "steps" $"'{step.Id}' depends on '{dependency}', which does not exist"
            | Some other ->
                for mode in step.Modes - other.Modes do
                    let mode = (string mode).ToLowerInvariant()

                    reader.Fail
                        "steps"
                        $"'{step.Id}' runs in mode {mode}, but '{dependency}', on which it depends, does not"

    match findCycle steps with
    | Some circle ->
        let circle = String.Join(" -> ", circle)
        reader.Fail "steps" $"steps depend on each other in a circle: {circle}"
    | None -> ()

/// What `dotnet build` accepts.
let private buildable = [ ".sln"; ".slnx"; ".slnf"; ".csproj"; ".fsproj" ]

/// The path in the form that the rest of the tool uses.
let private readSolution (reader: Config.Reader) place element =
    let text = reader.Text place element

    let isBuildable (path: string) =
        buildable
        |> List.exists (fun e -> path.EndsWith(e, StringComparison.OrdinalIgnoreCase))

    match text, Paths.repoPath text with
    | "", _ -> ""
    | _, Error e ->
        reader.Fail place (Paths.describe e)
        text
    | _, Ok path ->
        if path.Value.StartsWith '-' || path.Value.StartsWith '@' then
            // It is an argument of dotnet, which would take it for an option, or for a file with arguments.
            reader.Fail place "must not start with '-' or '@'"
        elif not (isBuildable path.Value) then
            let known = String.Join(", ", buildable)
            reader.Fail place $"'{text}' is not a solution or project ({known})"

        path.Value

let private readSince (reader: Config.Reader) place element =
    let text = reader.Text place element

    if text <> "" then
        match Git.validateRef text with
        | Ok _ -> ()
        | Error e -> reader.Fail place (Git.describe e)

    text

/// The policy of a repository that does not set one.
let defaultPolicy: Policy =
    {
        FailOn = Severity.Error
        DiffCoverage = 80
        MutationScore = 70
    }

let private readPolicy (reader: Config.Reader) place element : Policy =
    let properties = reader.Object place Properties.policy element

    let newCode =
        match properties.TryFind "newCode" with
        | Some element -> reader.Object $"{place}.newCode" Properties.newCode element
        | None -> Map.empty

    let percent name standard =
        newCode.TryFind name
        |> Option.map (readPercent reader $"{place}.newCode.{name}")
        |> Option.defaultValue standard

    match properties.TryFind "legacy" with
    | None -> ()
    | Some element ->
        if reader.Text $"{place}.legacy" element <> "count-only" then
            reader.Fail $"{place}.legacy" "must be 'count-only'"

    {
        FailOn =
            match properties.TryFind "failOn" with
            | None -> defaultPolicy.FailOn
            | Some element ->
                match reader.Text $"{place}.failOn" element with
                | "error" -> Severity.Error
                | "warning" -> Severity.Warning
                | other ->
                    reader.Fail $"{place}.failOn" $"'{other}' is neither error nor warning"
                    defaultPolicy.FailOn
        DiffCoverage = percent "diffCoverage" defaultPolicy.DiffCoverage
        MutationScore = percent "mutationScore" defaultPolicy.MutationScore
    }

/// Reads the text of `gate.json`. The message can contain text of the file: sanitize it before showing it.
let parse (text: string) : Result<GateConfig, string> =
    Config.read text (fun reader root ->
        let top = reader.Object "" Properties.top root

        let optional name read =
            top.TryFind name |> Option.map (read name)

        let steps =
            match top.TryFind "steps" with
            | Some element ->
                match reader.Items "steps" element with
                | [] ->
                    if element.ValueKind = JsonValueKind.Array then
                        reader.Fail "steps" "must have a step: a gate without steps checks nothing"

                    []
                | items -> items |> List.map (readStep reader)
            | None ->
                if root.ValueKind = JsonValueKind.Object then
                    reader.Fail "" "'steps' is missing"

                []

        checkSteps reader steps
        optional "$schema" reader.Text |> ignore

        {
            Solution = optional "solution" (readSolution reader)
            Since = optional "since" (readSince reader) |> Option.defaultValue "main"
            Steps = steps
            Policy = optional "policy" (readPolicy reader) |> Option.defaultValue defaultPolicy
        })
