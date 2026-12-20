/// The configuration file, `.changeguard.json`.
module AgentGates.ChangeGuard.ConfigFile

open System
open System.IO
open System.Text.Json
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.ChangeGuard.Settings
open AgentGates.ChangeGuard.Policy

/// The name of the file at the top of a repository.
let defaultName = ".changeguard.json"

let private knownRules = Rules.all |> List.map _.Id |> set

let private readRuleId (reader: Config.Reader) place (id: string) =
    if not (knownRules.Contains id) then
        reader.Fail place $"there is no rule '{id}'"
    elif id = guardRule then
        reader.Fail place $"{id} guards this file and cannot be changed or excepted"

let private readSeverity (reader: Config.Reader) place (element: JsonElement) : Severity option =
    match reader.Text place element with
    | "off" -> None
    | "error" -> Some Severity.Error
    | "warning" -> Some Severity.Warning
    | "note" -> Some Severity.Note
    | other ->
        reader.Fail place $"'{other}' is not a severity (error, warning, note or off)"
        None

let private readRule (reader: Config.Reader) (id: string) (element: JsonElement) : RuleChange =
    let place = $"rules.{id}"
    readRuleId reader place id

    if id = notCheckedRule then
        reader.Fail place $"{id} says that a file was not checked; it can only be excepted for a path, in 'allow'"

    if element.ValueKind = JsonValueKind.Object then
        let properties = reader.Object place [ "severity"; "paths" ] element

        {
            Severity =
                match properties.TryFind "severity" with
                | Some severity -> readSeverity reader $"{place}.severity" severity
                | None ->
                    reader.Fail place "'severity' is missing"
                    None
            Paths =
                match properties.TryFind "paths" with
                | None -> []
                | Some paths ->
                    match reader.Items $"{place}.paths" paths with
                    | [] ->
                        reader.Fail $"{place}.paths" "must have a glob"
                        []
                    | items -> items |> List.map (fun (place, item) -> reader.Glob place item)
        }
    else
        {
            Severity = readSeverity reader place element
            Paths = []
        }

let private readException (reader: Config.Reader) (place: string, element: JsonElement) : Exception =
    let properties = reader.Object place [ "rule"; "path"; "reason" ] element

    let required name read =
        match properties.TryFind name with
        | Some value -> read $"{place}.{name}" value
        | None ->
            if element.ValueKind = JsonValueKind.Object then
                reader.Fail place $"'{name}' is missing"

            ""

    let rule = required "rule" reader.Text

    if rule <> "" then
        readRuleId reader $"{place}.rule" rule

    {
        Rule = rule
        Path = required "path" reader.Glob
        Reason = required "reason" reader.Text
    }

/// The properties at the top of the file.
let internal topProperties =
    [ "$schema"; "testProjects"; "rules"; "allow"; "assertionPatterns"; "diff" ]

/// Reads the text of a configuration file into settings, starting from those given.
let parse (settings: Settings) (text: string) : Result<Settings * Policy, string> =
    Config.read text (fun reader root ->
        let top = reader.Object "" topProperties root

        let section name allowed =
            match top.TryFind name with
            | Some element -> reader.Object name allowed element
            | None -> Map.empty

        let patterns = section "assertionPatterns" [ "add"; "remove" ]
        let diff = section "diff" [ "maxFiles"; "maxChangedLines" ]

        let patternList name =
            match patterns.TryFind name with
            | Some element ->
                reader.Items $"assertionPatterns.{name}" element
                |> List.map (fun (place, item) -> reader.Text place item)
            | None -> []

        let limit name standard =
            diff.TryFind name
            |> Option.map (reader.Count $"diff.{name}")
            |> Option.defaultValue standard

        let testProjects =
            match top.TryFind "testProjects" with
            | None -> settings.TestProjects
            | Some element ->
                match reader.Items "testProjects" element with
                | [] ->
                    if element.ValueKind = JsonValueKind.Array then
                        reader.Fail "testProjects" "must have a glob: without test projects, no test is checked"

                    []
                | items -> items |> List.map (fun (place, item) -> reader.Glob place item)

        let settings =
            { settings with
                TestProjects = testProjects
                MaxFiles = limit "maxFiles" settings.MaxFiles
                MaxChangedLines = limit "maxChangedLines" settings.MaxChangedLines
            }
            |> changeAssertionPatterns (patternList "add") (patternList "remove")

        let policy =
            {
                Rules =
                    match top.TryFind "rules" with
                    | Some element ->
                        reader.Entries "rules" element
                        |> List.map (fun (id, rule) -> id, readRule reader id rule)
                        |> Map.ofList
                    | None -> Map.empty
                Allow =
                    match top.TryFind "allow" with
                    | Some element -> reader.Items "allow" element |> List.map (readException reader)
                    | None -> []
            }

        settings, policy)

/// The text of a file of the repository: None when the version does not have it.
let private readFromRepository (repo: Git.Repo) (head: string option) (path: Paths.RepoPath) =
    async {
        let git result = result |> Result.mapError Git.describe

        match head with
        | Some sha ->
            match! Git.listFiles repo (Some sha) with
            | Error e -> return Error(Git.describe e)
            | Ok files when not (List.contains path.Value files) -> return Ok None
            | Ok _ ->
                let! text = Git.showFile repo sha path
                return text |> git |> Result.map Some
        | None ->
            let! tracked = Git.listFiles repo None
            let! untracked = Git.untrackedFiles repo

            match tracked, untracked, Paths.resolveWithin repo.Root path with
            | Error e, _, _
            | _, Error e, _ -> return Error(Git.describe e)
            | _, _, Error e -> return Error(Paths.describe e)
            | Ok tracked, Ok untracked, Ok full ->
                let info = FileInfo full

                if not (isNull info.LinkTarget) then
                    return Error "is a symbolic link"
                elif not info.Exists then
                    return Ok None
                elif
                    not (
                        List.contains path.Value tracked
                        || untracked |> List.exists (fun p -> p.Value = path.Value)
                    )
                then
                    return
                        Error
                            "is a file that git ignores, or has another case in git, so nobody would see that it changed"
                elif info.Length > int64 Config.maxLength * 4L then
                    return Error "is too large"
                else
                    return Ok(Some(File.ReadAllText full))
    }

/// Finds and reads the configuration for the version that is checked: a commit, or the working tree when
/// `head` is None. `config` is the value of `--config`. A change of the file has an effect at once; that
/// is safe, because it always gives an error (CG090). What git does not see is refused for that reason.
let load
    (settings: Settings)
    (repo: Git.Repo)
    (head: string option)
    (config: string option)
    : Async<Result<Settings * Policy, string>> =
    async {
        let named (path: string) result =
            result |> Result.mapError (fun reason -> $"{path}: {reason}")

        let inRepository (path: Paths.RepoPath) isRequired settings =
            async {
                let! text = readFromRepository repo head path

                return
                    match text with
                    | Error reason -> Error reason
                    | Ok None when isRequired -> Error "there is no such file"
                    | Ok None -> Ok(settings, Policy.none)
                    | Ok(Some text) -> parse settings text
                    |> named path.Value
            }

        match config with
        | None ->
            match Paths.repoPath defaultName with
            | Ok path -> return! inRepository path false settings
            | Error e -> return Error(Paths.describe e)
        | Some file ->
            try
                let full = Path.GetFullPath file

                match Paths.findInRepository repo.Root full with
                | Some path ->
                    return!
                        inRepository
                            path
                            true
                            { settings with
                                ConfigPath = path.Value
                            }
                | None when not (File.Exists full) -> return Error "there is no such file" |> named file
                | None when FileInfo(full).Length > int64 Config.maxLength * 4L ->
                    return Error "is too large" |> named file
                | None -> return parse settings (File.ReadAllText full) |> named file
            with
            | :? IOException
            | :? UnauthorizedAccessException
            | :? ArgumentException
            | :? NotSupportedException as ex -> return Error ex.Message |> named file
    }
