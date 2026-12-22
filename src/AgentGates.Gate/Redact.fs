/// Keeps values of the environment out of reports: a program that fails may print them.
module AgentGates.Gate.Redact

open System
open System.Collections
open System.Text.RegularExpressions
open AgentGates.Core

let private mark = "***"

/// Names of variables that commonly have a secret.
let private secretName =
    Regex(
        "TOKEN|SECRET|PASSW|PASSPHRASE|CREDENTIAL|CONNECTION_?STRING|API_?KEY|DATABASE_?URL|COOKIE|BEARER|PRIVATE"
        + "|SIGNATURE|(^|_)(KEY|AUTH|PAT|DSN)($|_)",
        RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant
    )

/// An address with a password in it, whatever the name of its variable is.
let private withPassword =
    Regex(@"://[^/\s@]*:[^/\s@]+@", RegexOptions.CultureInvariant)

/// The part of an address before the host. It can be a token without a password.
let private beforeHost = Regex(@"://[^/\s@]+@", RegexOptions.CultureInvariant)

/// A shorter value, such as "true", is no secret, and is part of too many other texts.
let private minSecretLength = 8

/// How a secret can be in a text: as it is, as it is printed, and line by line, because output is read in lines.
let private formsOf (secret: string) : string list =
    secret
    :: Text.sanitizeForTerminal secret
    :: (Text.splitLines secret |> List.map (Text.sanitizeForTerminal >> _.Trim()))

/// Replaces the values of variables that have a secret, wherever they are, and those of all variables where
/// they are printed as NAME=value. Other values, such as the home directory, are part of ordinary paths.
let create (variables: (string * string) list) : string -> string =
    let variables = variables |> List.filter (fun (_, value) -> value <> "")

    let secrets =
        variables
        |> List.filter (fun (name, value) -> secretName.IsMatch name || withPassword.IsMatch value)
        |> List.collect (snd >> formsOf)
        |> List.filter (fun form -> form.Length >= minSecretLength)
        |> List.distinct
        |> List.sortByDescending _.Length

    let printed =
        variables
        |> List.map (fun (name, value) -> $"{name}={value}", $"{name}={mark}")
        |> List.sortByDescending (fun (text, _) -> text.Length)

    let replace (text: string) =
        let text =
            if text.Contains '=' then
                (text, printed)
                ||> List.fold (fun text (from, into) -> text.Replace(from, into, StringComparison.Ordinal))
            else
                text

        let text =
            (text, secrets)
            ||> List.fold (fun text secret -> text.Replace(secret, mark, StringComparison.Ordinal))

        // The address of a file, such as NuGet.config, is not in the environment.
        if text.Contains '@' then
            beforeHost.Replace(text, $"://{mark}@")
        else
            text

    fun text ->
        let replaced = replace text
        // Printing removes characters, which can make a secret whole again.
        let shown = Text.sanitizeForTerminal replaced
        let shownReplaced = replace shown
        if shownReplaced = shown then replaced else shownReplaced

/// For the environment of this process, which the programs of the steps get.
let forThisProcess () : string -> string =
    Environment.GetEnvironmentVariables()
    |> Seq.cast<DictionaryEntry>
    |> Seq.map (fun variable -> string variable.Key, string variable.Value)
    |> List.ofSeq
    |> create
