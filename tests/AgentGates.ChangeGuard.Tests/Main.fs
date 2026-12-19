module AgentGates.ChangeGuard.Tests.Main

open Expecto

[<EntryPoint>]
let main argv =
    AgentGates.TestSupport.FixtureRepo.allowBlockingTests ()
    runTestsInAssemblyWithCLIArgs [] argv
