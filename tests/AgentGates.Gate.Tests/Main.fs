module AgentGates.Gate.Tests.Main

open Expecto

[<EntryPoint>]
let main argv =
    match List.ofArray argv with
    | "helper" :: args -> Helper.main args
    | _ ->
        AgentGates.TestSupport.FixtureRepo.allowBlockingTests ()
        runTestsInAssemblyWithCLIArgs [] argv
