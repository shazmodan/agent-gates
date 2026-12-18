/// Version information shared by the agent-gates tools.
module AgentGates.Core.Version

open System.Reflection

/// The informational version of an assembly (set by MinVer), or "0.0.0" when it has none.
let informationalVersion (assembly: Assembly) : string =
    match assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>() with
    | null -> "0.0.0"
    | attribute -> attribute.InformationalVersion
