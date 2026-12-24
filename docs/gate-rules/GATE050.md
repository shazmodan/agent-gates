# GATE050 — Project that no analyzer looks at

Severity: error

## What it detects

An F# project in the repository that the step `fsharp-analyzers` does not look at: the solution does not name it, and no glob in `exclude` of the step matches it.

## Why it matters

A project that another one refers to is built, also when the solution does not name it. Its code would get past the analyzers without a word.

## How to fix it

Add the project to the solution (`dotnet sln add <project>`), or delete it when nothing needs it. When `solution` in `gate.json` is a project, ask the owner to name a solution there that has both.

## What not to do

Do not add it to `exclude` in `gate.json` yourself. Only a person can accept that code is not looked at ([GATE003](GATE003.md)).
