module AgentGates.Gate.Tests.Main

open Expecto

[<EntryPoint>]
let main argv =
    AgentGates.TestSupport.FixtureRepo.allowBlockingTests ()
    runTestsInAssemblyWithCLIArgs [] argv
