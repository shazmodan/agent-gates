module AgentGates.Gate.Tests.Main

open Expecto

[<EntryPoint>]
let main argv =
    match List.ofArray argv with
    | "helper" :: args -> Helper.main args
    | _ ->
        AgentGates.TestSupport.FixtureRepo.allowBlockingTests ()
        // The gates that the tests run would add their reports to the page of the workflow.
        System.Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", null)
        runTestsInAssemblyWithCLIArgs [] argv
