/// What decides whether `dotnet test` compiles and runs the tests of a project: the packages, properties and
/// targets of the SDK and the test frameworks. Pure.
module AgentGates.ChangeGuard.TestRunners

open System
open System.Collections.Generic
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.MsBuildScan

/// A framework for tests, and the packages that find and run its tests.
type internal TestFramework =
    {
        Name: string
        /// Packages that tests need to compile. With none of them, there are no such tests.
        Library: string list
        /// Each is enough: one package of every list in it.
        Runners: string list list list
        /// Enough in a project that is an executable.
        Executable: string list list list
    }

let private testSdk = [ "microsoft.net.test.sdk" ]

let internal frameworks: TestFramework list =
    let xunit3 =
        [
            "xunit.v3"
            "xunit.v3.core"
            "xunit.v3.mtp-v1"
            "xunit.v3.mtp-v2"
            "xunit.v3.mtp-off"
            "xunit.v3.core.mtp-v1"
            "xunit.v3.core.mtp-v2"
            "xunit.v3.core.mtp-off"
        ]

    // The last ones bring xunit with them.
    let xunit =
        [
            "xunit"
            "xunit.core"
            "xunit.extensibility.execution"
            "fscheck.xunit"
            "xunit.skippablefact"
            "verify.xunit"
            "autofixture.xunit2"
        ]
        @ xunit3

    [
        {
            Name = "xunit"
            Library = xunit
            Runners = [ [ testSdk; [ "xunit.runner.visualstudio" ]; xunit ] ]
            Executable = [ [ xunit3 ] ]
        }
        {
            Name = "NUnit"
            Library = [ "nunit" ]
            Runners = [ [ testSdk; [ "nunit3testadapter" ]; [ "nunit" ] ] ]
            Executable = [ [ [ "nunit3testadapter" ]; [ "nunit" ] ] ]
        }
        {
            Name = "MSTest"
            Library = [ "mstest"; "mstest.testframework"; "sdk mstest.sdk" ]
            Runners =
                [
                    [ [ "mstest"; "sdk mstest.sdk" ] ]
                    [ testSdk; [ "mstest.testadapter" ]; [ "mstest.testframework" ] ]
                ]
            Executable = [ [ [ "mstest.testadapter" ]; [ "mstest.testframework" ] ] ]
        }
        {
            Name = "Expecto"
            Library = [ "expecto"; "yolodev.expecto.testsdk" ]
            Runners = [ [ testSdk; [ "yolodev.expecto.testsdk" ] ] ]
            Executable = [ [ [ "expecto" ] ] ]
        }
        {
            Name = "TUnit"
            Library = [ "tunit" ]
            Runners = [ [ [ "tunit" ] ] ]
            Executable = []
        }
    ]

/// SDKs that build and test a project in the ordinary way.
let internal knownSdks =
    set
        [
            "microsoft.net.sdk"
            "microsoft.net.sdk.web"
            "microsoft.net.sdk.razor"
            "microsoft.net.sdk.worker"
            "microsoft.net.sdk.windowsdesktop"
            "microsoft.net.sdk.blazorwebassembly"
            "mstest.sdk"
        ]

/// Properties of the SDK and the test platforms that decide what is compiled, imported and run. Those that
/// are interpreted are not here.
let private decisiveStarts =
    [
        "vstest"
        "testingplatform"
        "istestingplatform"
        "testplatform"
        "runsettings"
        "usemicrosofttestingplatform"
        "importdirectory"
        "directorybuild"
        "directorypackages"
        "custombefore"
        "customafter"
        "importbywildcard"
        "importproject"
        "importuser"
        "excluderestorepackageimports"
        "skipcompil"
        "skipcopybuild"
        "designtimebuild"
        "buildingproject"
        "startupobject"
        "runcommand"
        "runarguments"
        "runworkingdirectory"
        "initialtargets"
        "defaulttargets"
        "treataslocalproperty"
    ]

let private hasDecisiveName (name: string) =
    let startsWith (start: string) =
        name.StartsWith(start, StringComparison.Ordinal)

    let endsWith (ending: string) =
        name.EndsWith(ending, StringComparison.Ordinal)

    // Another task can have the name of one of the SDK, or run anything.
    startsWith "usingtask "
    || List.exists startsWith decisiveStarts
    || endsWith "dependson"
    || (startsWith "enable" && endsWith "runner")

/// Options of MSBuild that only concern its output or how much it does at once.
let private harmlessOptions =
    set
        [
            "m"
            "maxcpucount"
            "nologo"
            "v"
            "verbosity"
            "clp"
            "consoleloggerparameters"
            "ds"
            "detailedsummary"
            "bl"
            "binarylogger"
            "nr"
            "nodereuse"
            "tl"
            "terminallogger"
            "low"
            "lowpriority"
            "warnaserror"
            "err"
        ]

/// Decisive ones that only concern the output of a test run.
let private harmless =
    set
        [
            "vstestlogger"
            "vstestresultsdirectory"
            "vstestcollect"
            "vstestblame"
            "vstestverbosity"
            "vstestnologo"
            "vstestartifactsprocessingmode"
        ]

/// Whether a property decides which tests run, and is not known to be harmless.
let isDecisive (name: string) (value: string) : bool =
    hasDecisiveName name
    && not (harmless.Contains name)
    && not (
        value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)
        && (name = "testingplatformdotnettestsupport"
            || name = "usemicrosofttestingplatformrunner"
            || name.StartsWith("importdirectory", StringComparison.Ordinal)
            || name.StartsWith("enable", StringComparison.Ordinal))
    )

/// Whether taking a property away can keep tests from running.
let internal isNeeded (name: string) =
    hasDecisiveName name
    && (name.StartsWith("testingplatform", StringComparison.Ordinal)
        || name.StartsWith("istestingplatform", StringComparison.Ordinal)
        || name.StartsWith("usemicrosoft", StringComparison.Ordinal)
        || name.StartsWith("enable", StringComparison.Ordinal))

/// Properties that are interpreted, and that decide whether tests are compiled and run.
let internal interpreted =
    set
        [
            "istestproject"
            "enabledefaultitems"
            "enabledefaultcompileitems"
            "outputtype"
        ]

/// Whether MSBuild finds a file by its name and directory, so that it is known where it applies.
let isFoundByDirectory (path: string) : bool =
    match path.Substring(path.LastIndexOf '/' + 1).ToLowerInvariant() with
    | "directory.build.props"
    | "directory.build.targets"
    | "directory.packages.props" -> true
    | _ -> false

// ---- Packages of unknown set-ups ----

/// Parts of names of packages and projects that can bring a test runner.
let private testWords =
    [
        "test"
        "xunit"
        "nunit"
        "expecto"
        "fscheck"
        "specflow"
        "reqnroll"
        "machine.specifications"
        "fixie"
        "hedgehog"
    ]

/// Starts of the names of packages that tests use and that run nothing.
let private harmlessPackages =
    [
        "moq"
        "nsubstitute"
        "fakeiteasy"
        "fluentassertions"
        "awesomeassertions"
        "shouldly"
        "autofixture"
        "bogus"
        "coverlet."
        "fsharp.core"
        "microsoft.aspnetcore."
        "microsoft.codeanalysis"
        "microsoft.entityframeworkcore"
        "microsoft.extensions."
        "newtonsoft."
        "serilog"
        "system."
        "unquote"
    ]

/// Whether a package or project can bring a test runner, going by its name.
let internal bringsTests (name: string) : bool =
    not (name.EndsWith(".analyzers", StringComparison.Ordinal))
    && testWords
       |> List.exists (fun word -> name.Contains(word, StringComparison.Ordinal))

/// Whether a package is known to run nothing.
let internal isHarmlessPackage (name: string) : bool =
    harmlessPackages
    |> List.exists (fun start -> name.StartsWith(start, StringComparison.Ordinal))

// ---- Targets ----

/// Targets of the SDK and the test packages. One with the same name replaces it.
let private sdkTargets =
    lazy
        (use stream =
            Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream "SdkTargets.txt"

         use reader = new IO.StreamReader(stream)

         reader.ReadToEnd().Split([| '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries)
         |> Array.filter (fun line -> line[0] <> '#')
         |> HashSet)

/// Tasks that only say or look up something, or fail.
let private harmlessTasks =
    set
        [
            "message"
            "warning"
            "error"
            "makedir"
            "readlinesfromfile"
            "findunderpath"
            "getfilehash"
            "getassemblyidentity"
            "converttoabsolutepath"
            "combinepath"
            "removeduplicates"
            "assigntargetpath"
            "xmlpeek"
        ]

/// Parts of the names of targets that do not run in a build or test.
let private otherWork = [ "publish"; "pack"; "nuspec"; "clean" ]

let private isOtherWork (target: string) =
    not (target.Contains "$(")
    && otherWork
       |> List.exists (fun word -> target.Contains(word, StringComparison.Ordinal))
    && not (target.Contains("resolvepackage", StringComparison.Ordinal))

/// Properties and items with which a target can change where the output goes or what runs. Those that are
/// interpreted wherever they are, also in targets, are not here.
let private isRelevantChange (name: string) =
    (name[0] = '@' && not (keptItems.Contains(name.Substring 1)))
    || [
        "target"
        "outdir"
        "outputpath"
        "outdirectory"
        "intermediate"
        "assemblyname"
        "testassembl"
        "compile"
        "skip"
       ]
       |> List.exists (fun start -> name.StartsWith(start, StringComparison.Ordinal))

/// Whether a target does something that can keep tests from being compiled or run.
let private isActing (target: MsBuildTarget) =
    target.Tasks |> List.exists (harmlessTasks.Contains >> not)
    || target.Changes |> List.exists isRelevantChange
    || target.Calls
       |> List.exists (fun name -> name.Contains("clean", StringComparison.Ordinal))

/// The targets that can keep tests from being compiled or run: those that replace one of the SDK, and
/// those that do something in a build or test. `called` are names in properties such as `BuildDependsOn`.
let actingTargets (targets: MsBuildTarget list) (called: string list) : MsBuildTarget list =
    let replaces (target: MsBuildTarget) =
        splitList target.Name |> List.exists sdkTargets.Value.Contains

    let byName = Dictionary<string, List<MsBuildTarget>>()

    for target in targets do
        match byName.TryGetValue target.Name with
        | true, known -> known.Add target
        | _ -> byName[target.Name] <- List [ target ]

    // Whatever runs in a build, and what that calls in turn.
    let running = HashSet<string>()
    let waiting = Queue<string>(called)

    for target in targets do
        if replaces target || target.Hooks |> List.exists (isOtherWork >> not) then
            waiting.Enqueue target.Name

    while waiting.Count > 0 do
        let name = waiting.Dequeue()

        if running.Add name then
            match byName.TryGetValue name with
            | true, known ->
                for target in known do
                    target.Calls |> List.iter waiting.Enqueue
            | _ -> ()

    targets
    |> List.filter (fun target -> replaces target || (running.Contains target.Name && isActing target))

// ---- Settings for running tests ----

/// Settings that only say how fast tests run, what is written down, and what is measured.
let private harmlessSettings =
    [
        "runconfiguration/maxcpucount"
        "runconfiguration/resultsdirectory"
        "runconfiguration/batchsize"
        "runconfiguration/disableparallelization"
        "runconfiguration/collectsourceinformation"
        "runconfiguration/testsessiontimeout"
        "datacollectionrunsettings/"
        "loggerrunsettings/"
        "nunit/numberoftestworkers"
        "nunit/verbosity"
        "nunit/internaltracelevel"
        "mstest/parallelize"
        "xunit/parallel"
        "xunit/maxparallelthreads"
        "xunit/diagnosticmessages"
        "xunit/internaldiagnosticmessages"
        "xunit/longrunningtestseconds"
        "xunit/methoddisplay"
        "$schema"
        "appdomain"
        "culture"
        "diagnosticmessages"
        "internaldiagnosticmessages"
        "longrunningtestseconds"
        "maxparallelthreads"
        "methoddisplay"
        "parallel"
        "preenumeratetheories"
        "printmax"
        "seed"
        "shadowcopy"
        "showliveoutput"
        "stoponfail"
        "mstest/parallelism/"
        "platformoptions/resultdirectory"
    ]

/// The settings that differ between two versions and that can change which tests run.
let changedSettings (before: FileContents) (after: FileContents) : string list =
    let settings contents =
        match contents with
        | RunSettings settings -> settings
        | _ -> Map.empty

    let before, after = settings before, settings after

    Seq.append before.Keys after.Keys
    |> Seq.distinct
    |> Seq.filter (fun key ->
        before.TryFind key <> after.TryFind key
        && not (
            harmlessSettings
            |> List.exists (fun start -> key.StartsWith(start, StringComparison.Ordinal))
        ))
    |> List.ofSeq

// ---- Files that apply to no project that is known ----

/// What in a file decides which tests are compiled and run, one text for each.
let private decisions (contents: FileContents) : string list =
    match contents with
    | MsBuild scan ->
        [
            for p in scan.Properties do
                if
                    interpreted.Contains p.Name
                    || p.Name.StartsWith("defaultitemexcludes", StringComparison.Ordinal)
                    || isDecisive p.Name p.Value
                then
                    $"{p.Name}={p.Value} if {p.Condition}"

            for i in scan.Items do
                if
                    i.Kind.StartsWith("compile", StringComparison.Ordinal)
                    && i.Exclude + i.Remove <> ""
                then
                    $"{i.Kind} {i.Exclude}|{i.Remove} if {i.Condition}"
                elif i.Kind = "packagereference" && i.Remove + i.ExcludeAssets <> "" then
                    $"{i.Kind} {i.Include}|{i.Update}|{i.Remove}|{i.ExcludeAssets} if {i.Condition}"

            let called =
                [
                    for p in scan.Properties do
                        if hasDecisiveName p.Name then
                            yield! splitList (p.Value.ToLowerInvariant())
                ]

            for t in actingTargets scan.Targets called do
                $"target {t.Name} {t.Hooks} {t.Text} if {t.Condition}"
        ]
    | Options lines ->
        [
            for line in lines do
                let line = line.TrimStart('-', '/')

                let name, value =
                    match line.IndexOf ':' with
                    | -1 -> line.ToLowerInvariant(), ""
                    | i -> line.Substring(0, i).ToLowerInvariant(), line.Substring(i + 1)

                match name with
                | "p"
                | "property" ->
                    for assignment in value.Split([| ';'; ',' |], StringSplitOptions.RemoveEmptyEntries) do
                        let name = assignment.Split('=')[0]
                        let name = name.Trim([| ' '; '"' |]).ToLowerInvariant()
                        let value = assignment.Substring(assignment.IndexOf '=' + 1)
                        let value = value.Trim([| ' '; '"' |])

                        if
                            interpreted.Contains name
                            || name.StartsWith("defaultitemexcludes", StringComparison.Ordinal)
                            || name = "defineconstants"
                            || isDecisive name value
                        then
                            line
                | name when harmlessOptions.Contains name -> ()
                // Such as another target, only a question, or a file with more options.
                | _ -> line
        ]
    | _ -> []

/// What a change of a file adds to what decides which tests are compiled and run.
let newDecisions (file: ChangedFile) : string list =
    decisions file.Head.Contents
    |> List.except (decisions file.Base.Contents)
    |> List.distinct
