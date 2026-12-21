/// Small programs for steps, which are the same on every system: this assembly, started with other arguments.
module AgentGates.Gate.Tests.Helper

open System
open System.Diagnostics
open System.IO
open System.Threading

let private assembly = Reflection.Assembly.GetExecutingAssembly().Location

/// The program and arguments that start a small program.
let command (args: string list) : string * string list = "dotnet", [ assembly; "helper" ] @ args

/// The small programs.
let main (args: string list) : int =
    match args with
    | [ "copy"; source; target; exitCode ] ->
        File.Copy(source, target)
        int exitCode
    | [ "print"; text; exitCode ] ->
        Console.Error.WriteLine text
        int exitCode
    // Stands in for `dotnet list package`, with the arguments that it gets.
    | "show" :: source :: exitCode :: "list" :: _ ->
        Console.Out.Write(
            File.ReadAllText(source).Replace("{root}", Directory.GetCurrentDirectory().Replace('\\', '/'))
        )

        int exitCode
    // Stands in for change-guard, with the arguments that it gets.
    | "guard" :: source :: exitCode :: rest ->
        let output = rest |> List.skipWhile ((<>) "--output")

        if source <> "" then
            File.Copy(source, output[1])

        int exitCode
    | [ "sleep" ] ->
        Thread.Sleep(TimeSpan.FromMinutes 2.0)
        0
    | [ "sleep-with-child"; file ] ->
        let psi = ProcessStartInfo("dotnet", UseShellExecute = false)
        [ assembly; "helper"; "sleep" ] |> List.iter psi.ArgumentList.Add
        use child = Process.Start psi
        File.WriteAllText(file, string child.Id)
        child.WaitForExit()
        0
    | _ ->
        Console.Error.WriteLine "unknown helper"
        3
