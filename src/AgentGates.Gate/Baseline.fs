/// Runs steps on the base of the change, to tell old findings from new ones, and remembers what they found
/// (ADR-020).
module AgentGates.Gate.Baseline

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Gate.Config
open AgentGates.Gate.Step

/// What a step found on the base, or why that is not known.
type StepBaseline = Result<Finding list, string>

/// Whether a step also runs on the base. Tests never do.
let hasBaseline (step: Step) : bool =
    match step.Work with
    | Builtin Build
    | Builtin Builtin.Format
    | Builtin NugetAudit
    | Builtin FloorplanDiff
    | Builtin(FSharpAnalyzers _) -> true
    | Builtin Test
    | Builtin DiffCoverage
    | Builtin ChangeGuard -> false
    | Command command -> command.Baseline

/// How long the result of a step is kept.
let private maxAge = TimeSpan.FromDays 30.0

/// The directory of this tool for the user. Not the one for temporary files: on many systems every user can write
/// there, and programs such as MSBuild read files from the directories above the one that they work in.
let defaultDirectory () : Result<string, string> =
    let parent =
        if OperatingSystem.IsWindows() then
            Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData
        else
            let chosen = Environment.GetEnvironmentVariable "XDG_CACHE_HOME"

            if not (String.IsNullOrEmpty chosen) && Path.IsPathFullyQualified chosen then
                chosen
            else
                match Environment.GetEnvironmentVariable "HOME" with
                | null
                | "" -> ""
                | home -> Path.Combine(home, ".cache")

    if Path.IsPathFullyQualified parent then
        Ok(Path.Combine(parent, "agent-gates"))
    else
        Error "the user has no directory for the results of the base; use --no-baseline"

let private hash (parts: string list) : string =
    // With the lengths, so that no other parts give the same text.
    let text =
        parts |> List.map (fun part -> $"{part.Length}:{part}") |> String.concat "|"

    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes text)).ToLowerInvariant()

let private createPrivate (directory: string) =
    if OperatingSystem.IsWindows() then
        Directory.CreateDirectory directory |> ignore
    else
        Directory.CreateDirectory(
            directory,
            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
        )
        |> ignore

/// Why a directory of this tool must not be used, if so. Another user could have put results or links there.
let private refusal (directory: string) : string option =
    let info = DirectoryInfo directory

    if not (isNull info.LinkTarget) then
        Some $"{directory} is a link"
    elif
        not (OperatingSystem.IsWindows())
        && info.UnixFileMode &&& (UnixFileMode.GroupWrite ||| UnixFileMode.OtherWrite)
           <> UnixFileMode.None
    then
        Some $"other users can write to {directory}"
    else
        None

/// What a run needs.
type Setting =
    {
        /// The directory of this tool for the user.
        Directory: string
        Repo: Git.Repo
        BaseSha: string
        /// The text of the configuration file.
        ConfigText: string
        /// Does not use what earlier runs remembered.
        Refresh: bool
        /// Runs a step in another working tree.
        RunStep: Git.Repo -> Step -> Async<StepResult>
        /// Gets the text of the models that steps made of the base, by the id of the step. In memory, so that no other
        /// run can change or remove what this one uses.
        Models: Dictionary<string, string>
    }

/// What tells programs apart that a step uses. Those of the repository belong to its commit.
let private describePrograms (root: string) (steps: Step list) : Async<string list> =
    async {
        let! sdks = Process.run (Process.spec "dotnet" [ "--list-sdks" ] root)

        let describe (name: string) =
            match Process.resolveExecutable (Environment.GetEnvironmentVariable "PATH") name with
            | None -> name
            | Some path ->
                let file = FileInfo path
                $"{path}|{file.Length}|{file.LastWriteTimeUtc.Ticks}"

        // Those in the repository are the ones of the change, and a package can be built again with the same version.
        let! analyzers =
            steps
            |> List.choose (fun step ->
                match step.Work with
                | Builtin(FSharpAnalyzers analyzers) ->
                    Some(FSharpAnalyzersStep.describeAnalyzers root analyzers.Paths)
                | Builtin _
                | Command _ -> None)
            |> Async.Sequential

        return
            (match sdks with
             | Ok result -> result.StdOut
             | Error e -> Process.describe e)
            :: [
                for step in steps do
                    match step.Work with
                    | Command command -> describe command.Executable
                    | Builtin _ -> ()

                yield! analyzers
            ]
    }

/// The file with the results of each step. Everything that can change them is part of its name.
let private cacheFiles (setting: Setting) (steps: Step list) : Async<Result<(Step * string) list, string>> =
    async {
        let! identity = Git.identity setting.Repo
        let! programs = describePrograms (Git.repoRoot setting.Repo) steps

        return
            identity
            |> Result.mapError Git.describe
            |> Result.map (fun identity ->
                // Advisories are published at any time.
                let today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)

                let shared =
                    [
                        yield! identity
                        // Messages can have it in them.
                        Git.repoRoot setting.Repo
                        setting.BaseSha
                        setting.ConfigText
                        AgentGates.Core.Version.informationalVersion typeof<Setting>.Assembly
                        Environment.OSVersion.ToString()
                        yield! programs
                    ]

                steps
                |> List.map (fun step ->
                    let parts =
                        if step.Work = Builtin NugetAudit then
                            today :: step.Id :: shared
                        else
                            step.Id :: shared

                    step, Path.Combine(setting.Directory, "baselines", hash parts + ".sarif")))
    }

/// None when there is nothing that can be used.
let private tryRead (file: string) : Finding list option =
    try
        let info = FileInfo file

        if info.Exists && info.Length > 0L && info.Length <= SarifInput.maxSize then
            Sarif.read (File.ReadAllText file)
            |> Result.toOption
            |> Option.map (List.collect _.Findings)
        else
            None
    with
    | :? IOException
    | :? UnauthorizedAccessException -> None

/// Remembering is only for speed, so that it does not matter when it fails.
let private writeText (file: string) (text: string) =
    try
        // Larger ones would not be read.
        if int64 (Encoding.UTF8.GetByteCount text) <= SarifInput.maxSize then
            // Another run can read it at any time.
            let unfinished = $"{file}.{Guid.NewGuid():N}"

            try
                File.WriteAllText(unfinished, text)
                File.Move(unfinished, file, true)
            finally
                // Nothing when it was moved.
                File.Delete unfinished
    with
    | :? IOException
    | :? UnauthorizedAccessException -> ()

let private write (file: string) (findings: Finding list) =
    let runs: Sarif.Run list =
        findings
        |> List.groupBy _.Tool
        |> List.map (fun (tool, findings) ->
            {
                ToolName = tool
                ToolVersion = "unknown"
                InformationUri = None
                Rules = []
                Findings = findings
            })

    writeText file (Sarif.write runs)

/// The model that a step made of the base, next to what it found.
let private modelFile (file: string) =
    Path.ChangeExtension(file, ".model.json")

/// A remembered model. None when there is none that can be used.
let private tryReadModel (file: string) : string option =
    let isJson (text: string) =
        try
            use _ = JsonDocument.Parse text
            true
        with :? JsonException ->
            false

    try
        SarifInput.readOrdinary (modelFile file)
        |> Result.toOption
        |> Option.filter isJson
    with
    | :? IOException
    | :? UnauthorizedAccessException -> None

/// Most results that are kept.
let private maxFiles = 1000

/// Most bytes of them. Models of large solutions are large.
let private maxBytes = 2L * 1024L * 1024L * 1024L

let private removeOld (directory: string) =
    try
        DirectoryInfo(Path.Combine(directory, "baselines")).GetFiles()
        |> Array.sortByDescending _.LastWriteTimeUtc
        |> Array.fold
            (fun (count, bytes) file ->
                let count, bytes = count + 1, bytes + file.Length

                if
                    count > maxFiles
                    || bytes > maxBytes
                    || DateTime.UtcNow - file.LastWriteTimeUtc > maxAge
                then
                    file.Delete()

                count, bytes)
            (0, 0L)
        |> ignore
    with
    | :? IOException
    | :? UnauthorizedAccessException -> ()

/// Removes a working tree, also one that is not complete. Programs can use its files for a moment after they
/// ended; what is left then is removed by the next run.
let private removeWorktree (repo: Git.Repo) (path: string) : Async<unit> =
    async {
        let rec delete attempts =
            async {
                let isGone =
                    try
                        let info = DirectoryInfo path

                        // Only the link: what it leads to belongs to somebody else.
                        if not (isNull info.LinkTarget) then
                            if OperatingSystem.IsWindows() then
                                info.Delete()
                            else
                                File.Delete path
                        elif info.Exists then
                            OutputDirectory.clear path
                            info.Delete()

                        true
                    with
                    | :? IOException
                    | :? UnauthorizedAccessException -> false

                if not isGone && attempts > 1 then
                    do! Async.Sleep 500
                    return! delete (attempts - 1)
            }

        do! delete 10
        let! _ = Git.removeWorktree repo path
        return ()
    }

/// Working trees of this tool for a repository start with this path. Another working tree of the same repository
/// has another one, because a gate can be running there.
let private worktreePrefix (setting: Setting) =
    let name = (hash [ Git.repoRoot setting.Repo ]).Substring(0, 16)
    Path.Combine(Paths.canonicalRoot setting.Directory, "worktrees", name + "-")

/// Removes what a run left that was ended from outside. Only one gate runs in a working tree at a time.
let private removeLeftovers (setting: Setting) : Async<unit> =
    async {
        let prefix = worktreePrefix setting
        let! registered = Git.worktrees setting.Repo

        let registered =
            registered
            |> Result.defaultValue []
            |> List.map Path.GetFullPath
            |> List.filter (fun path ->
                path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                // Directly there, and not below a link.
                && path.IndexOf(Path.DirectorySeparatorChar, prefix.Length) < 0)

        let onDisk =
            let parent = Path.GetDirectoryName prefix

            if Directory.Exists parent then
                Directory.GetDirectories(parent, Path.GetFileName prefix + "*") |> List.ofArray
            else
                []

        for path in registered @ onDisk |> List.distinct do
            do! removeWorktree setting.Repo path
    }

/// Messages can have full paths, which are other ones in another working tree.
let private moveMessages (from: string) (target: string) (finding: Finding) : Finding =
    { finding with
        Message = finding.Message.Replace(from, target).Replace(from.Replace('\\', '/'), target.Replace('\\', '/'))
    }

/// Runs the steps on the base, in a working tree that is removed again, also when the run is cancelled.
let private runOnBase (setting: Setting) (steps: Step list) : Async<Result<(Step * StepBaseline) list, string>> =
    async {
        let path = worktreePrefix setting + Guid.NewGuid().ToString("N").Substring(0, 8)

        try
            match! Git.addWorktree setting.Repo path setting.BaseSha with
            | Error e -> return Error $"cannot make a working tree of the base: {Git.describe e}"
            | Ok() ->
                match! Git.openRepo path with
                | Error e -> return Error(Git.describe e)
                | Ok tree ->
                    let! results = Runner.run (setting.RunStep tree) steps

                    let baselineOf (step: Step) : StepBaseline =
                        let result = results |> List.find (fun r -> r.Id = step.Id)

                        // Before the working tree is removed.
                        let model =
                            if step.Work = Builtin FloorplanDiff && result.Outcome = Finished then
                                SarifInput.readText (Git.repoRoot tree) step.Id FloorplanStep.modelPath
                                |> Result.map (fun text -> setting.Models[step.Id] <- text)
                                |> Result.mapError (fun reason -> $"its model cannot be read: {reason}")
                            else
                                Ok()

                        match result.Outcome with
                        | Finished when model.IsError -> model |> Result.map (fun () -> [])
                        | Finished ->
                            result.Findings
                            |> List.map (moveMessages (Git.repoRoot tree) (Git.repoRoot setting.Repo))
                            |> Ok
                        | Failed(reason, _)
                        | Skipped reason -> Error reason

                    return Ok(steps |> List.map (fun step -> step, baselineOf step))
        finally
            // Not with the token of the run: it is also done when that was cancelled.
            Async.RunSynchronously(removeWorktree setting.Repo path, cancellationToken = CancellationToken.None)
    }

let private runOrRemember (setting: Setting) (steps: Step list) : Async<Result<Map<string, StepBaseline>, string>> =
    async {
        removeOld setting.Directory
        do! removeLeftovers setting

        match! cacheFiles setting steps with
        | Error reason -> return Error reason
        | Ok files ->
            let tryRemember (step: Step, file: string) =
                let findings = tryRead file

                if step.Work = Builtin FloorplanDiff then
                    Option.map2 (fun findings model -> step, findings, Some model) findings (tryReadModel file)
                else
                    findings |> Option.map (fun findings -> step, findings, None)

            let remembered =
                if setting.Refresh then
                    []
                else
                    files |> List.choose tryRemember

            if remembered.Length = steps.Length then
                for step, _, model in remembered do
                    model |> Option.iter (fun model -> setting.Models[step.Id] <- model)

                return
                    Ok(
                        remembered
                        |> List.map (fun (step, findings, _) -> step.Id, Ok findings)
                        |> Map.ofList
                    )
            else
                let! found = runOnBase setting steps

                return
                    found
                    |> Result.map (fun found ->
                        for (step, file), (_, baseline) in List.zip files found do
                            match baseline with
                            | Ok findings ->
                                write file findings

                                match setting.Models.TryGetValue step.Id with
                                | true, model -> writeText (modelFile file) model
                                | false, _ -> ()
                            // It can have another reason than the base, so it is tried again.
                            | Error _ -> ()

                        found |> List.map (fun (step, baseline) -> step.Id, baseline) |> Map.ofList)
    }

/// What the steps with a baseline find on the base, by their id. Remembered results are used when there are some
/// for all of them, because steps can need each other. An error when the base cannot be looked at.
let run (setting: Setting) (steps: Step list) : Async<Result<Map<string, StepBaseline>, string>> =
    async {
        match steps |> List.filter hasBaseline with
        | [] -> return Ok Map.empty
        | steps ->
            try
                // The one of the tool can be a link that the user made; the others are only made here.
                let top = Paths.canonicalRoot setting.Directory

                let directories =
                    [ top; Path.Combine(top, "baselines"); Path.Combine(top, "worktrees") ]

                directories |> List.iter createPrivate

                match directories |> List.tryPick refusal with
                | Some reason -> return Error reason
                | None -> return! runOrRemember { setting with Directory = top } steps
            with
            | :? IOException
            | :? UnauthorizedAccessException as ex -> return Error $"cannot use {setting.Directory}: {ex.Message}"
    }
