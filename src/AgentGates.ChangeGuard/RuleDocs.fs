/// The documents of the rules, `docs/rules/*.md`, which are part of the tool.
module AgentGates.ChangeGuard.RuleDocs

open System
open System.IO
open System.Reflection

/// The document of a rule. The case of the ID does not matter.
let tryFind (id: string) : string option =
    Rules.all
    |> List.tryFind (fun rule -> rule.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
    |> Option.map (fun rule ->
        use stream =
            Assembly.GetExecutingAssembly().GetManifestResourceStream $"rules/{rule.Id}"

        use reader = new StreamReader(stream)
        reader.ReadToEnd().ReplaceLineEndings "\n")

/// The title of a rule: the first line of its document is `# ID — title`.
let title (id: string) : string =
    match tryFind id with
    | Some text -> (text.Split('\n')[0]).Split(" — ", 2) |> Array.last
    | None -> id

/// Where the document can be read.
let url (id: string) : string =
    $"https://github.com/shazmodan/agent-gates/blob/main/docs/rules/{id}.md"
