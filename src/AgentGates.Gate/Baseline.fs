/// Runs steps on the base of the change, to tell old findings from new ones, and remembers what they found
/// (ADR-020).
module AgentGates.Gate.Baseline

open System
open System.IO
open System.Security.Cryptography
open System.Text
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
    | Builtin Builtin.Format -> true
    | Builtin Test
    | Builtin DiffCoverage
    | Builtin ChangeGuard
    | Builtin NugetAudit -> false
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

        return
            (match sdks with
             | Ok result -> result.StdOut
             | Error e -> Process.describe e)
            :: [
                for step in steps do
                    match step.Work with
                    | Command command -> describe command.Executable
                    | Builtin _ -> ()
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
                let shared =
                    [
                        yield! identity
                        setting.BaseSha
                        setting.ConfigText
                        AgentGates.Core.Version.informationalVersion typeof<Setting>.Assembly
                        Environment.OSVersion.ToString()
                        yield! programs
                    ]

                steps
                |> List.map (fun step ->
                    step, Path.Combine(setting.Directory, "baselines", hash (step.Id :: shared) + ".sarif")))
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

    try
        createPrivate (Path.GetDirectoryName file)
        // Another run can read it at any time.
        let unfinished = $"{file}.{Guid.NewGuid():N}"
        File.WriteAllText(unfinished, Sarif.write runs)
        File.Move(unfinished, file, true)
    with
    | :? IOException
    | :? UnauthorizedAccessException -> ()

let private removeOld (directory: string) =
    try
        for file in DirectoryInfo(Path.Combine(directory, "baselines")).GetFiles() do
            if DateTime.UtcNow - file.LastWriteTimeUtc > maxAge then
                file.Delete()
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
                        if Directory.Exists path then
                            OutputDirectory.clear path
                            Directory.Delete path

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
            |> List.filter (fun path -> path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))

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
            createPrivate (Path.GetDirectoryName path)

            match! Git.addWorktree setting.Repo path setting.BaseSha with
            | Error e -> return Error $"cannot make a working tree of the base: {Git.describe e}"
            | Ok() ->
                match! Git.openRepo path with
                | Error e -> return Error(Git.describe e)
                | Ok tree ->
                    let! results = Runner.run (setting.RunStep tree) steps

                    let baselineOf (step: Step) : StepBaseline =
                        let result = results |> List.find (fun r -> r.Id = step.Id)

                        match result.Outcome with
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
        createPrivate setting.Directory
        removeOld setting.Directory
        do! removeLeftovers setting

        match! cacheFiles setting steps with
        | Error reason -> return Error reason
        | Ok files ->
            let remembered =
                if setting.Refresh then
                    []
                else
                    files
                    |> List.choose (fun (step, file) ->
                        tryRead file |> Option.map (fun findings -> step.Id, Ok findings))

            if remembered.Length = steps.Length then
                return Ok(Map.ofList remembered)
            else
                let! found = runOnBase setting steps

                return
                    found
                    |> Result.map (fun found ->
                        for (_, file), (_, baseline) in List.zip files found do
                            match baseline with
                            | Ok findings -> write file findings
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
                return! runOrRemember setting steps
            with
            | :? IOException
            | :? UnauthorizedAccessException as ex -> return Error $"cannot use {setting.Directory}: {ex.Message}"
    }
