/// Hardened git runner. Repository-local config, attributes and hooks can make ordinary git
/// commands run arbitrary programs; every call here neutralizes those routes (00 §12.2).
module AgentGates.Core.Git

open System
open System.IO
open AgentGates.Core.Paths

/// Why a git operation failed.
type GitError =
    | InvalidRef of ref: string
    | InvalidPath of PathError
    | UnsafeConfig of reason: string
    | GitFailed of command: string * exitCode: int * stderr: string
    | GitProcess of Process.ProcessError

/// A human-readable description of a git error.
let describe (error: GitError) : string =
    match error with
    | InvalidRef r -> $"invalid git ref: '{Text.sanitizeForTerminal r}'"
    | InvalidPath e -> Paths.describe e
    | UnsafeConfig reason -> $"refusing to run git: {Text.sanitizeForTerminal reason}"
    | GitFailed(c, code, err) -> $"git {c} failed with exit code {code}: {Text.sanitizeForTerminal (err.Trim())}"
    | GitProcess e -> Process.describe e

/// An opened repository: its canonical root and the extra arguments that neutralize its filter drivers.
type Repo =
    {
        Root: string
        HardeningArgs: string list
    }

/// Validates a user-supplied ref (branch, tag, SHA, `HEAD~1`, `origin/main`). Rejects option-like
/// refs, '..' ranges, whitespace and control characters.
let validateRef (ref: string) : Result<string, GitError> =
    if String.IsNullOrEmpty ref || ref.Length > 255 then
        Error(InvalidRef ref)
    elif ref.StartsWith "-" then
        Error(InvalidRef ref)
    elif ref.Contains ".." then
        Error(InvalidRef ref)
    elif ref.Contains ':' then
        Error(InvalidRef ref)
    elif ref |> Seq.exists (fun c -> Char.IsWhiteSpace c || Char.IsControl c) then
        Error(InvalidRef ref)
    else
        Ok ref

/// A full SHA-1 (40) or SHA-256 (64) object name.
let private isSha (s: string) =
    (s.Length = 40 || s.Length = 64) && s |> Seq.forall Uri.IsHexDigit

/// Arguments placed before every git subcommand.
let private baseArgs () =
    // A fresh, never-created directory: no hooks can exist there (ADR-004).
    let noHooks =
        Path.Combine(Path.GetTempPath(), "agent-gates-no-hooks-" + Guid.NewGuid().ToString("N"))

    [
        "--literal-pathspecs"
        "-c"
        "core.fsmonitor=false"
        // A repository can make git compare less than it does by default, so that it misses a change.
        "-c"
        "core.checkStat=default"
        "-c"
        "core.trustctime=true"
        "-c"
        $"core.hooksPath={noHooks}"
        "-c"
        "protocol.allow=never"
        "-c"
        "core.sshCommand=false"
        "-c"
        "diff.external="
        "-c"
        "log.showSignature=false"
        "-c"
        "diff.ignoreSubmodules=all"
        "-c"
        "core.quotePath=true"
        // The output format must not depend on user or repository config (Diff.parse reads it).
        "-c"
        "diff.noprefix=false"
        "-c"
        "diff.mnemonicPrefix=false"
        "-c"
        "diff.relative=false"
        "-c"
        "color.ui=false"
    ]

let private environment: Process.EnvironmentSpec =
    {
        // Minimal environment: CI secrets never reach git. Global git config (under HOME) belongs
        // to the machine's owner and is trusted; system config is skipped.
        Base = Process.Minimal
        // Inherited GIT_* variables (GIT_DIR, GIT_EXTERNAL_DIFF, GIT_CONFIG_PARAMETERS, …) could
        // redirect or extend what git runs.
        RemovePrefixes = [ "GIT_" ]
        Set =
            [
                "GIT_CONFIG_NOSYSTEM", "1"
                "GIT_TERMINAL_PROMPT", "0"
                "GIT_OPTIONAL_LOCKS", "0"
                "GIT_NO_LAZY_FETCH", "1"
            ]
    }

/// Subcommands that can run external diff programs or textconv filters by default.
let private diffingCommands =
    set [ "diff"; "log"; "show"; "whatchanged"; "format-patch"; "blame"; "annotate" ]

/// Inserts `--no-ext-diff --no-textconv` right after any diffing subcommand, whoever built the arguments.
let private withDiffHardening (args: string list) =
    match args with
    | command :: rest when diffingCommands.Contains command ->
        let flags =
            if command = "blame" || command = "annotate" then
                [ "--no-textconv" ]
            else
                [ "--no-ext-diff"; "--no-textconv" ]

        command :: flags @ (rest |> List.filter (fun a -> not (List.contains a flags)))
    | _ -> args

/// Longest stderr kept in a GitFailed error.
let private maxErrorText = 4096

let private runFor (timeout: TimeSpan) (workDir: string) (extra: string list) (args: string list) =
    async {
        let spec =
            { Process.spec "git" (baseArgs () @ extra @ withDiffHardening args) workDir with
                Environment = environment
                Timeout = timeout
            }

        match! Process.run spec with
        | Error e -> return Error(GitProcess e)
        | Ok r when r.StdErr.Length > maxErrorText ->
            return
                Ok
                    { r with
                        StdErr = r.StdErr.Substring(0, maxErrorText) + "…"
                    }
        | Ok r -> return Ok r
    }

let private runIn (workDir: string) (extra: string list) (args: string list) =
    runFor (TimeSpan.FromSeconds 60.0) workDir extra args

let private commandName (args: string list) =
    args |> List.tryHead |> Option.defaultValue ""

/// Runs a hardened git command in the repository and returns stdout; a non-zero exit is an error.
let exec (repo: Repo) (args: string list) : Async<Result<string, GitError>> =
    async {
        match! runIn repo.Root repo.HardeningArgs args with
        | Error e -> return Error e
        | Ok r when r.ExitCode <> 0 -> return Error(GitFailed(commandName args, r.ExitCode, r.StdErr))
        | Ok r -> return Ok r.StdOut
    }

/// Runs a hardened git command in a directory that need not be a repository yet (e.g. `init`).
/// It does not neutralize filter drivers, so it is internal (tests use it to build fixtures);
/// tools use `exec` with an opened `Repo`.
let internal execIn (directory: string) (args: string list) : Async<Result<string, GitError>> =
    async {
        match! runIn directory [] args with
        | Error e -> return Error e
        | Ok r when r.ExitCode <> 0 -> return Error(GitFailed(commandName args, r.ExitCode, r.StdErr))
        | Ok r -> return Ok r.StdOut
    }

/// Driver names from `git config -z --get-regexp` output (records "key\nvalue\0"), so names
/// containing spaces are found too.
let private filterDriverNames (configOutput: string) =
    configOutput.Split('\000', StringSplitOptions.RemoveEmptyEntries)
    |> List.ofArray
    |> List.choose (fun record ->
        let key = record.Split('\n', 2)[0]

        if key.StartsWith "filter." && key.LastIndexOf '.' > "filter.".Length then
            Some(key.Substring("filter.".Length, key.LastIndexOf '.' - "filter.".Length))
        else
            None)
    |> List.distinct

/// The settings for line endings and long paths that Git for Windows has in its system configuration, which is
/// skipped otherwise. Without them every line of a file that was checked out with CRLF looks changed, and another
/// working tree would have other line endings. `configOutput` has those of the user and the repository, which win.
let private machineSettings (root: string) (configOutput: string) : Async<string list> =
    async {
        if not (OperatingSystem.IsWindows()) then
            return []
        else
            let read (output: string) =
                output.Split('\000', StringSplitOptions.RemoveEmptyEntries)
                |> List.ofArray
                |> List.choose (fun record ->
                    match record.Split('\n', 2) with
                    | [| key; value |] when key.StartsWith("core.", StringComparison.Ordinal) -> Some(key, value)
                    | _ -> None)

            let chosen = read configOutput |> List.map fst |> set

            match!
                runIn
                    root
                    []
                    [
                        "config"
                        "--system"
                        "-z"
                        "--get-regexp"
                        @"^core\.(autocrlf|eol|longpaths)$"
                    ]
            with
            | Ok found when found.ExitCode = 0 ->
                return
                    read found.StdOut
                    |> List.filter (fun (key, _) -> not (chosen.Contains key))
                    |> List.collect (fun (key, value) -> [ "-c"; $"{key}={value}" ])
            // There is none.
            | Ok _
            | Error _ -> return []
    }

/// Discovers the repository containing `startDirectory` and prepares hardened access to it.
/// Filter drivers configured for the repository (which git would run on working-tree files)
/// are overridden with empty commands for every later call.
let openRepo (startDirectory: string) : Async<Result<Repo, GitError>> =
    async {
        match! runIn startDirectory [] [ "rev-parse"; "--show-toplevel" ] with
        | Error e -> return Error e
        | Ok r when r.ExitCode <> 0 -> return Error(GitFailed("rev-parse", r.ExitCode, r.StdErr))
        | Ok r ->
            let root = Paths.canonicalRoot (r.StdOut.Trim())

            match!
                runIn
                    root
                    []
                    [
                        "config"
                        "-z"
                        "--get-regexp"
                        @"^(filter\.|core\.(autocrlf|eol|longpaths)$)"
                    ]
            with
            | Error e -> return Error e
            | Ok c when c.ExitCode <> 0 && c.ExitCode <> 1 -> return Error(GitFailed("config", c.ExitCode, c.StdErr))
            | Ok c ->
                let names = filterDriverNames c.StdOut

                match names |> List.tryFind (fun n -> n.Contains '=' || n.Contains '\n') with
                | Some n -> return Error(UnsafeConfig $"filter driver name cannot be neutralized: {n}")
                | None ->
                    let! ofMachine = machineSettings root c.StdOut

                    let hardening =
                        names
                        |> List.collect (fun n ->
                            [
                                "-c"
                                $"filter.{n}.clean="
                                "-c"
                                $"filter.{n}.smudge="
                                "-c"
                                $"filter.{n}.process="
                                "-c"
                                $"filter.{n}.required=false"
                            ])
                        |> List.append ofMachine

                    return
                        Ok
                            {
                                Root = root
                                HardeningArgs = hardening
                            }
    }

/// The repository root (canonical, absolute).
let repoRoot (repo: Repo) : string = repo.Root

/// Resolves a ref to a full commit SHA.
let resolveCommit (repo: Repo) (ref: string) : Async<Result<string, GitError>> =
    async {
        match validateRef ref with
        | Error e -> return Error e
        | Ok ref ->
            match! exec repo [ "rev-parse"; "--verify"; "--quiet"; "--end-of-options"; ref + "^{commit}" ] with
            | Error(GitFailed _) -> return Error(InvalidRef ref)
            | Error e -> return Error e
            | Ok sha -> return Ok(sha.Trim())
    }

/// The merge-base commit SHA of two refs.
let mergeBase (repo: Repo) (since: string) (head: string) : Async<Result<string, GitError>> =
    async {
        match! resolveCommit repo since with
        | Error e -> return Error e
        | Ok a ->
            match! resolveCommit repo head with
            | Error e -> return Error e
            | Ok b when a = b -> return Ok a
            | Ok b ->
                match! exec repo [ "merge-base"; a; b ] with
                | Error e -> return Error e
                | Ok sha -> return Ok(sha.Trim())
    }

/// A changed file as reported by `git diff --name-status`.
type NameStatus =
    {
        Status: char
        Path: RepoPath
        OldPath: RepoPath option
    }

let private diffArgs =
    [
        "diff"
        "--no-color"
        "--ignore-submodules=all"
        "--no-relative"
        "--src-prefix=a/"
        "--dst-prefix=b/"
        "--inter-hunk-context=0"
    ]

let private requireSha (sha: string) =
    if isSha sha then Ok sha else Error(InvalidRef sha)

let private headArgs (head: string option) =
    match head with
    | None -> Ok []
    | Some h -> requireSha h |> Result.map List.singleton

let private toRepoPaths (raw: string list) =
    let parsed = raw |> List.map Paths.ofGitPath

    match
        parsed
        |> List.tryPick (function
            | Error e -> Some e
            | Ok _ -> None)
    with
    | Some e -> Error(InvalidPath e)
    | None -> Ok(parsed |> List.choose Result.toOption)

/// Files changed between `baseSha` and `headSha` (or the working tree when None), with renames.
/// SHAs must be full commit SHAs (use `resolveCommit`/`mergeBase`).
let nameStatus (repo: Repo) (baseSha: string) (headSha: string option) : Async<Result<NameStatus list, GitError>> =
    async {
        match requireSha baseSha, headArgs headSha with
        | Error e, _
        | _, Error e -> return Error e
        | Ok b, Ok h ->
            match! exec repo (diffArgs @ [ "-M"; "--name-status"; "-z"; b ] @ h) with
            | Error e -> return Error e
            | Ok out ->
                let fields = out.Split('\000') |> List.ofArray

                let rec parse acc fields =
                    match fields with
                    | [] -> Ok(List.rev acc)
                    | [ "" ] -> Ok(List.rev acc)
                    | (status: string) :: oldPath :: newPath :: rest when status.StartsWith "R" || status.StartsWith "C" ->
                        match toRepoPaths [ oldPath; newPath ] with
                        | Ok [ o; n ] ->
                            parse
                                ({
                                    Status = status[0]
                                    Path = n
                                    OldPath = Some o
                                 }
                                 :: acc)
                                rest
                        | Ok _ -> Error(GitFailed("diff", 0, "unexpected rename record"))
                        | Error e -> Error e
                    | status :: path :: rest when status.Length > 0 ->
                        match Paths.ofGitPath path with
                        | Ok p ->
                            parse
                                ({
                                    Status = status[0]
                                    Path = p
                                    OldPath = None
                                 }
                                 :: acc)
                                rest
                        | Error e -> Error(InvalidPath e)
                    | other -> Error(GitFailed("diff", 0, $"unexpected name-status output: {List.truncate 3 other}"))

                return parse [] fields
    }

/// The `--unified=0` diff between `baseSha` and `headSha` (or the working tree), limited to `paths`
/// when given. Parse it with `Diff.parse`.
let unifiedDiff
    (repo: Repo)
    (baseSha: string)
    (headSha: string option)
    (paths: RepoPath list)
    : Async<Result<string, GitError>> =
    async {
        match requireSha baseSha, headArgs headSha with
        | Error e, _
        | _, Error e -> return Error e
        | Ok b, Ok h ->
            let pathArgs =
                if List.isEmpty paths then
                    []
                else
                    "--" :: (paths |> List.map (fun p -> p.Value))

            return! exec repo (diffArgs @ [ "-M"; "--unified=0"; b ] @ h @ pathArgs)
    }

/// The content of `path` at commit `sha`, read as a raw blob (no filters, no textconv).
/// A UTF-8 byte-order mark is removed.
let showFile (repo: Repo) (sha: string) (path: RepoPath) : Async<Result<string, GitError>> =
    async {
        match requireSha sha with
        | Error e -> return Error e
        | Ok sha ->
            match! exec repo [ "cat-file"; "blob"; $"{sha}:{path.Value}" ] with
            | Ok text when text.Length > 0 && text[0] = '\uFEFF' -> return Ok(text.Substring 1)
            | other -> return other
    }

/// Untracked files that are not ignored (respects .gitignore). Git lists a nested repository as one
/// entry ending in '/'; it is a separate repository, so it is left out.
let untrackedFiles (repo: Repo) : Async<Result<RepoPath list, GitError>> =
    async {
        match! exec repo [ "ls-files"; "--others"; "--exclude-standard"; "-z" ] with
        | Error e -> return Error e
        | Ok out ->
            return
                out.Split('\000', StringSplitOptions.RemoveEmptyEntries)
                |> List.ofArray
                |> List.filter (fun path -> not (path.EndsWith '/'))
                |> toRepoPaths
    }

/// Whether `path` is tracked in the index.
let isTracked (repo: Repo) (path: RepoPath) : Async<Result<bool, GitError>> =
    async {
        match! exec repo [ "ls-files"; "-z"; "--"; path.Value ] with
        | Error e -> return Error e
        | Ok out -> return Ok(out.Length > 0)
    }

/// The paths of all files in a commit, or of all tracked files when None. They are as git reports them:
/// check them before opening one.
let listFiles (repo: Repo) (headSha: string option) : Async<Result<string list, GitError>> =
    async {
        match headArgs headSha with
        | Error e -> return Error e
        | Ok head ->
            let args =
                match head with
                | [] -> [ "ls-files"; "-z" ]
                | sha -> [ "ls-tree"; "-r"; "-z"; "--name-only"; "--full-tree" ] @ sha

            let! listed = exec repo args

            return
                listed
                |> Result.map (fun out -> out.Split('\000', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray)
    }

/// Tracked files that git was told not to look at (`--skip-worktree`, `--assume-unchanged`): their changes
/// in the working tree are in no diff.
let hiddenFiles (repo: Repo) : Async<Result<string list, GitError>> =
    async {
        let! listed = exec repo [ "ls-files"; "-v"; "-z" ]

        return
            listed
            |> Result.map (fun out ->
                out.Split('\000', StringSplitOptions.RemoveEmptyEntries)
                |> Seq.filter (fun entry -> entry[0] = 'S' || Char.IsAsciiLetterLower entry[0])
                |> Seq.map _.Substring(2)
                |> List.ofSeq)
    }

/// Whether `path` is an ordinary file in a commit, not a symbolic link or a submodule. False when it is not
/// there.
let isOrdinaryFile (repo: Repo) (sha: string) (path: RepoPath) : Async<Result<bool, GitError>> =
    async {
        match requireSha sha with
        | Error e -> return Error e
        | Ok sha ->
            let! listed = exec repo [ "ls-tree"; "-z"; "--full-tree"; sha; "--"; path.Value ]
            return listed |> Result.map _.StartsWith("100", StringComparison.Ordinal)
    }

/// Runs `git grep` for texts, with more options for how they match.
let private search
    (matching: string list)
    (repo: Repo)
    (headSha: string option)
    (texts: string list)
    : Async<Result<string list, GitError>> =
    async {
        match headArgs headSha with
        | Error e -> return Error e
        | Ok head ->
            let options =
                [
                    "grep"
                    "--no-color"
                    "--no-textconv"
                    "--no-recurse-submodules"
                    "--files-with-matches"
                    "--text"
                    "--fixed-strings"
                    "-z"
                    yield! matching
                ]

            let patterns = texts |> List.collect (fun text -> [ "-e"; text ])

            match! runIn repo.Root repo.HardeningArgs (options @ patterns @ head @ [ "--" ]) with
            | Error e -> return Error e
            // Nothing found.
            | Ok r when r.ExitCode = 1 && r.StdErr = "" -> return Ok []
            | Ok r when r.ExitCode <> 0 -> return Error(GitFailed("grep", r.ExitCode, r.StdErr))
            | Ok r ->
                // In a commit, git puts its name before each path.
                let prefix = head |> List.map (fun sha -> sha + ":") |> String.concat ""

                return
                    r.StdOut.Split('\000', StringSplitOptions.RemoveEmptyEntries)
                    |> Seq.map (fun path -> path.Substring prefix.Length)
                    |> List.ofSeq
                    |> Ok
    }

/// The tracked files that contain one of the texts, or one of them as a whole word, in a commit or in the
/// working tree when None. Reads the files without filters and textconv. The paths are as git reports them.
let filesContaining (repo: Repo) (headSha: string option) (wholeWords: bool) (texts: string list) =
    search (if wholeWords then [ "--word-regexp" ] else []) repo headSha texts

/// Like `filesContaining`, whatever the case of the texts.
let filesContainingAnyCase (repo: Repo) (headSha: string option) (texts: string list) =
    search [ "--ignore-case" ] repo headSha texts

/// What tells a repository from others: its git directory, which its working trees share, and its remote.
let identity (repo: Repo) : Async<Result<string list, GitError>> =
    async {
        match! exec repo [ "rev-parse"; "--path-format=absolute"; "--git-common-dir" ] with
        | Error e -> return Error e
        | Ok directory ->
            match! exec repo [ "config"; "--get"; "remote.origin.url" ] with
            | Ok url -> return Ok [ directory.Trim(); url.Trim() ]
            // It has no remote.
            | Error(GitFailed(_, 1, _)) -> return Ok [ directory.Trim(); "" ]
            | Error e -> return Error e
    }

/// Checks out a commit in a new directory, without a branch. The path must be a full one.
let addWorktree (repo: Repo) (path: string) (sha: string) : Async<Result<unit, GitError>> =
    async {
        match requireSha sha with
        | Error e -> return Error e
        | Ok _ when not (Path.IsPathFullyQualified path) -> return Error(InvalidPath(InvalidCharacters path))
        | Ok sha ->
            let args = [ "worktree"; "add"; "--quiet"; "--detach"; path; sha ]

            match! runFor (TimeSpan.FromMinutes 10.0) repo.Root repo.HardeningArgs args with
            | Error e -> return Error e
            | Ok r when r.ExitCode <> 0 -> return Error(GitFailed("worktree", r.ExitCode, r.StdErr))
            | Ok _ -> return Ok()
    }

/// Forgets a working tree and removes what is left of it, also when it is locked or its directory is gone.
let removeWorktree (repo: Repo) (path: string) : Async<Result<unit, GitError>> =
    async {
        // Twice for one that is locked, as it is while git makes it.
        let! result = exec repo [ "worktree"; "remove"; "--force"; "--force"; path ]
        return result |> Result.map ignore
    }

/// The directories of all working trees, the main one too.
let worktrees (repo: Repo) : Async<Result<string list, GitError>> =
    async {
        let! listed = exec repo [ "worktree"; "list"; "--porcelain" ]

        return
            listed
            |> Result.map (fun out ->
                Text.splitLines out
                |> List.filter (fun line -> line.StartsWith("worktree ", StringComparison.Ordinal))
                |> List.map (fun line -> line.Substring "worktree ".Length))
    }
