/// Finds packages with known vulnerabilities, and tells which of them the change brought.
module AgentGates.Gate.NugetAuditStep

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Xml.Linq
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Core.Process
open AgentGates.Gate.Config
open AgentGates.Gate.Step

/// Largest output that is kept, in bytes.
let private maxOutput = 50 * 1024 * 1024

/// Largest project file that is read, in bytes.
let private maxProject = 10L * 1024L * 1024L

/// Says in a finding whether the change brought it. Only the findings of this step are asked for it.
let private newProperty = "audit.new"

/// A package of a project with an advisory.
type Vulnerable =
    {
        /// As `dotnet` names it: a full path.
        Project: string
        Id: string
        Version: string
        /// It comes with another package.
        IsTransitive: bool
        Severity: string
        Url: string
    }

/// What `dotnet list package --vulnerable --format json` says.
type Report =
    {
        Packages: Vulnerable list
        Errors: string list
        Warnings: string list
        /// How many projects it looked at.
        Projects: int
    }

/// Reads the output. Several frameworks of a project can have the same package: it counts once.
let readReport (json: string) : Result<Report, string> =
    let text (name: string) (element: JsonElement) =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.String -> value.GetString()
        | _ -> ""

    let items (name: string) (element: JsonElement) =
        match element.TryGetProperty name with
        | true, value -> value.EnumerateArray() |> List.ofSeq
        | _ -> []

    try
        use document = JsonDocument.Parse json
        let root = document.RootElement
        let projects = items "projects" root

        let problems isError =
            items "problems" root
            |> List.filter (fun p -> (text "level" p = "warning") <> isError)
            |> List.map (text "text")

        Ok
            {
                Packages =
                    [
                        for project in projects do
                            for framework in items "frameworks" project do
                                for kind, isTransitive in [ "topLevelPackages", false; "transitivePackages", true ] do
                                    for package in items kind framework do
                                        for advisory in items "vulnerabilities" package do
                                            {
                                                Project = text "path" project
                                                Id = text "id" package
                                                Version = text "resolvedVersion" package
                                                IsTransitive = isTransitive
                                                Severity = text "severity" advisory
                                                Url = text "advisoryurl" advisory
                                            }
                    ]
                    |> List.distinct
                Errors = problems true
                Warnings = problems false
                Projects = projects.Length
            }
    with
    | :? JsonException
    | :? InvalidOperationException as ex -> Error $"could not read the output of dotnet list package: {ex.Message}"

/// What a project file says about packages.
type ProjectFile =
    {
        /// Packages in lower case: without a version for a use of the package, and with one for each version that is
        /// there. It can be an expression, such as `$(X)`.
        Packages: (string * string option) list
        /// The other values, by their name in lower case.
        Values: (string * string) list
    }

let private packageElements =
    set [ "packagereference"; "packageversion"; "globalpackagereference" ]

/// Reads a project file. Conditions are not looked at: what is under one counts too.
let readProject (xml: string) : Result<ProjectFile, string> =
    XmlInput.load xml
    |> Result.map (fun document ->
        let elements = document.Descendants() |> List.ofSeq

        let nameOf (element: XElement) =
            element.Name.LocalName.ToLowerInvariant()

        let isPackage element =
            packageElements.Contains(nameOf element)

        let packagesOf (element: XElement) =
            // Both can also be elements in it.
            let values (wanted: string) =
                [
                    for attribute in element.Attributes() do
                        attribute.Name.LocalName, attribute.Value

                    for inner in element.Elements() do
                        inner.Name.LocalName, inner.Value
                ]
                |> List.filter (fun (name, _) -> name.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                |> List.map (fun (_, value) -> value.Trim())

            let versions = values "Version" @ values "VersionOverride"

            [
                // One element can name more than one.
                for names in values "Include" @ values "Update" do
                    for name in
                        names.Split(';', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries) do
                        // The version of a package is no use of it.
                        if nameOf element <> "packageversion" then
                            name.ToLowerInvariant(), None

                        for version in versions do
                            name.ToLowerInvariant(), Some version
            ]

        {
            Packages = elements |> List.filter isPackage |> List.collect packagesOf |> List.distinct
            Values =
                elements
                |> List.filter (fun element -> not element.HasElements && not (isPackage element))
                |> List.map (fun element -> nameOf element, element.Value.Trim())
                |> List.distinct
        })

/// A project file that the change touched, before and after it. None when there was or is none, and an error when
/// it cannot be read.
type ProjectChange =
    {
        Path: string
        Before: Result<ProjectFile, string> option
        After: Result<ProjectFile, string> option
    }

/// What the change did to packages.
type Introduced =
    {
        /// In lower case: the project file, or "" for every project, and the package.
        Packages: Set<string * string>
        /// Projects with a new package or version, or "" for all of them.
        Touched: Set<string>
        /// Nobody knows, so everything counts as new.
        IsUnknown: bool
    }

let private isProject (path: string) =
    path.EndsWith("proj", StringComparison.OrdinalIgnoreCase)

/// Compares the project files of the change. `now` has all project files as they are, for versions in properties.
let introduced (changes: ProjectChange list) (now: (string * ProjectFile) list) : Introduced =
    let read side =
        changes
        |> List.choose (fun change ->
            match side change with
            | Some(Ok file) -> Some(change.Path, file)
            | Some(Error _)
            | None -> None)

    let isUnknown =
        changes
        |> List.exists (fun change ->
            [ change.Before; change.After ]
            |> List.exists (fun side ->
                match side with
                | Some(Error _) -> true
                | _ -> false))

    // A version that moved to another file, such as `Directory.Packages.props`, is not new.
    let before = read _.Before
    let versionsBefore = before |> List.collect (fun (_, file) -> file.Packages) |> set

    let scopeOf (path: string) =
        if isProject path then path.ToLowerInvariant() else ""

    let namesBefore scope =
        before
        |> List.filter (fun (path, _) -> scopeOf path = scope || scopeOf path = "")
        |> List.collect (fun (_, file) -> file.Packages |> List.filter (snd >> _.IsNone) |> List.map fst)
        |> set

    let direct =
        read _.After
        |> List.collect (fun (path, file) ->
            let scope = scopeOf path
            let known = namesBefore scope

            file.Packages
            |> List.filter (fun (package, version) ->
                (version.IsNone && not (known.Contains package))
                || (version.IsSome && not (versionsBefore.Contains(package, version))))
            |> List.map (fun (package, _) -> scope, package))

    // A version that is taken away, so that another one is used.
    let removed =
        let after = read _.After |> List.collect (fun (_, file) -> file.Packages) |> set

        before
        |> List.collect (fun (path, file) ->
            file.Packages
            |> List.filter (fun (package, version) -> version.IsSome && not (after.Contains(package, version)))
            |> List.map (fun (package, _) -> scopeOf path, package))

    let changedValues =
        let values side =
            read side |> List.collect (fun (_, file) -> file.Values) |> set

        let before, after = values _.Before, values _.After

        Set.union (after - before) (before - after)
        |> Set.map (fun (name, _) -> $"$({name})")

    // A property can be in any file, so its packages count for every project.
    let throughValues =
        now
        |> List.collect (fun (_, file) ->
            file.Packages
            |> List.filter (fun (_, version) ->
                version
                |> Option.exists (fun version ->
                    changedValues
                    |> Set.exists (fun name -> version.Contains(name, StringComparison.OrdinalIgnoreCase))))
            |> List.map (fun (package, _) -> "", package))

    let packages = set (direct @ removed @ throughValues)

    {
        Packages = packages
        Touched = packages |> Set.map fst
        IsUnknown = isUnknown
    }

/// Whether the change brought a vulnerable package. Nothing says which package a transitive one comes with, so any
/// new one that the project can use is enough.
let isNew (introduced: Introduced) (project: string option) (package: Vulnerable) : bool =
    let scopes = "" :: (project |> Option.map _.ToLowerInvariant() |> Option.toList)

    introduced.IsUnknown
    || scopes
       |> List.exists (fun scope ->
           introduced.Packages.Contains(scope, package.Id.ToLowerInvariant())
           || (package.IsTransitive && introduced.Touched.Contains scope))

/// The class of a finding of this step.
let classOf (finding: Finding) : Classify.FindingClass =
    if finding.Properties.TryFind newProperty = Some "false" then
        Classify.Legacy
    else
        Classify.New

let private toFindings (root: string) (introduced: Introduced) (report: Report) : Finding list =
    let places = SarifInput.Places root

    let finding ruleId severity message : Finding =
        {
            Tool = "gate"
            RuleId = ruleId
            Severity = severity
            Message = message
            Location = None
            Fingerprint = fingerprint "gate" ruleId "" "" message
            Properties = Map.empty
        }

    [
        for package in report.Packages do
            let project = places.Find package.Project

            let severity =
                match package.Severity.ToLowerInvariant() with
                | "low"
                | "moderate" -> Severity.Warning
                // Also one that this version does not know.
                | _ -> Severity.Error

            let how =
                if package.IsTransitive then
                    ", which comes with another package,"
                else
                    ""

            let message =
                $"package {package.Id} {package.Version}{how} has a known vulnerability ({package.Severity.ToLowerInvariant()}): {package.Url}"

            { finding "GATE040" severity message with
                Location = project |> Option.map fileLocation
                Fingerprint = fingerprint "gate" "GATE040" (Option.defaultValue "" project) "" message
                Properties = Map [ newProperty, (if isNew introduced project package then "true" else "false") ]
            }

        for warning in report.Warnings |> List.distinct do
            finding "GATE041" Severity.Note warning
    ]

/// Whether a file can say which packages are used.
let private hasPackages (path: string) =
    [ ".csproj"; ".fsproj"; ".vbproj"; ".props"; ".targets" ]
    |> List.exists (fun e -> path.EndsWith(e, StringComparison.OrdinalIgnoreCase))

/// Reads the project files of the repository, before and after the change.
let private findIntroduced (repo: Git.Repo) (baseSha: string) : Async<Result<Introduced, string>> =
    async {
        let! changed = Git.nameStatus repo baseSha None
        let! untracked = Git.untrackedFiles repo
        let! tracked = Git.listFiles repo None

        match changed, untracked, tracked with
        | Error e, _, _
        | _, Error e, _
        | _, _, Error e -> return Error(Git.describe e)
        | Ok changed, Ok untracked, Ok tracked ->
            let untracked = untracked |> List.map _.Value

            let readNow (path: string) =
                let file = FileInfo(Path.Combine(Git.repoRoot repo, path))

                if not file.Exists then
                    None
                // A link can lead to a pipe, which would wait for ever, or out of the repository.
                elif not (isNull file.LinkTarget) || file.Length > maxProject then
                    Some(Error "it is a link or too large")
                elif file.Length = 0L then
                    Some(Error "it is empty")
                else
                    Some(readProject (File.ReadAllText file.FullName))

            let changes = List<ProjectChange>()

            for change in changed do
                let oldPath = change.OldPath |> Option.defaultValue change.Path

                if hasPackages change.Path.Value || hasPackages oldPath.Value then
                    let! before =
                        if change.Status = 'A' then
                            async.Return None
                        else
                            async {
                                let! text = Git.showFile repo baseSha oldPath

                                return text |> Result.mapError Git.describe |> Result.bind readProject |> Some
                            }

                    changes.Add
                        {
                            Path = change.Path.Value
                            Before = before
                            After =
                                if change.Status = 'D' then
                                    None
                                else
                                    readNow change.Path.Value
                        }

            for path in untracked |> List.filter hasPackages do
                changes.Add
                    {
                        Path = path
                        Before = None
                        After = readNow path
                    }

            if changes.Count = 0 then
                return
                    Ok
                        {
                            Packages = Set.empty
                            Touched = Set.empty
                            IsUnknown = false
                        }
            else
                let now =
                    tracked @ untracked
                    |> List.filter hasPackages
                    |> List.choose (fun path ->
                        match readNow path with
                        | Some(Ok file) -> Some(path, file)
                        | Some(Error _)
                        | None -> None)

                return Ok(introduced (List.ofSeq changes) now)
    }

/// The program and first arguments.
let installed: string * string list = "dotnet", []

/// Looks for vulnerable packages of the solution. It asks the package sources, so it needs the network.
let run
    (executable: string, firstArgs: string list)
    (repo: Git.Repo)
    (baseSha: string)
    (solution: string option)
    (step: Step)
    : Async<StepResult> =
    async {
        let root = Git.repoRoot repo
        let redact = Redact.forThisProcess ()

        let failed reason output =
            failed step.Id reason output |> redactResult redact

        let args =
            firstArgs
            @ [ "list" ]
            @ Option.toList solution
            @ [ "package"; "--vulnerable"; "--include-transitive"; "--format"; "json" ]

        // Before the program, which can run code of the repository.
        let! introduced =
            async {
                try
                    return! findIntroduced repo baseSha
                with
                | :? IOException
                | :? UnauthorizedAccessException as ex -> return Error ex.Message
            }

        match introduced with
        | Error reason -> return failed reason []
        | Ok introduced ->
            let! outcome =
                Process.run
                    { Process.spec executable args root with
                        Timeout = step.Timeout
                        MaxOutputBytes = maxOutput
                    }

            match outcome with
            | Error e -> return failed (Process.describe e) []
            | Ok result ->
                match readReport result.StdOut with
                | Ok report when not report.Errors.IsEmpty ->
                    return
                        failed
                            "dotnet list package could not look at every project"
                            (report.Errors |> List.truncate 20 |> List.map (redact >> shorten 300))
                | Ok _ when result.ExitCode <> 0 ->
                    return
                        failed $"dotnet list package ended with exit code {result.ExitCode}" (lastLines redact result)
                | Ok report when report.Projects = 0 -> return failed "dotnet list package found no project" []
                | Ok report ->
                    return
                        { failed "" [] with
                            Outcome = Finished
                            Findings = toFindings root introduced report
                            Rules = [ Hints.rule "GATE040"; Hints.rule "GATE041" ]
                            Duration = result.Duration
                        }
                        |> redactResult redact
                | Error reason -> return failed reason (lastLines redact result)
    }
