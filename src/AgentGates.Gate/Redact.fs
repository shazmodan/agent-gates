/// Keeps values of the environment out of reports: a program that fails may print them.
module AgentGates.Gate.Redact

open System
open System.Collections
open System.Text.RegularExpressions

let private mark = "***"

/// Names of variables that commonly have a secret.
let private secretName =
    Regex(
        "TOKEN|SECRET|PASSW|PASSPHRASE|CREDENTIAL|CONNECTION_?STRING|API_?KEY|(^|_)(KEY|AUTH|PAT)($|_)",
        RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant
    )

/// A shorter value, such as "true", is no secret, and is part of too many other texts.
let private minSecretLength = 8

/// Replaces the values of variables that have a secret, wherever they are, and those of all variables where
/// they are printed as NAME=value. Other values, such as the home directory, are part of ordinary paths.
let create (variables: (string * string) list) : string -> string =
    let variables = variables |> List.filter (fun (_, value) -> value <> "")

    let secrets =
        variables
        |> List.filter (fun (name, value) -> value.Length >= minSecretLength && secretName.IsMatch name)
        |> List.map snd
        |> List.sortByDescending _.Length

    let printed =
        variables
        |> List.map (fun (name, value) -> $"{name}={value}", $"{name}={mark}")
        |> List.sortByDescending (fun (text, _) -> text.Length)

    fun text ->
        let text =
            if text.Contains '=' then
                (text, printed)
                ||> List.fold (fun text (from, into) -> text.Replace(from, into, StringComparison.Ordinal))
            else
                text

        (text, secrets)
        ||> List.fold (fun text secret -> text.Replace(secret, mark, StringComparison.Ordinal))

/// For the environment of this process, which the programs of the steps get.
let forThisProcess () : string -> string =
    Environment.GetEnvironmentVariables()
    |> Seq.cast<DictionaryEntry>
    |> Seq.map (fun variable -> string variable.Key, string variable.Value)
    |> List.ofSeq
    |> create
