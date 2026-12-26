# GATE051 — Source file that no analyzer looks at

Severity: error

## What it detects

An F# file (`.fs`) in the repository that the step `fsharp-analyzers` did not look at. Files below a project that `exclude` of the step leaves out do not count, and neither do files that a glob there matches. An old finding is a new one when the content of the file changes.

## Why it matters

A project can have a file under a condition that is true for the build and false for a tool, such as one on `DesignTimeBuild`. Its code would be compiled, and get past the analyzers without a word. Most often the file is only missing in the project, and then nothing compiles it.

## How to fix it

Add the file to a project of the solution (`<Compile Include="..." />`) without a condition, or delete it when nothing needs it. When it has to depend on a target framework or a configuration, use `#if` in the file for that.

A file also counts as not looked at when it has a comment that turns off `FCC100`, the result that names the file, or when its name has the character U+FFFD. Remove the comment, or give the file another name.

## What not to do

Do not add it to `exclude` in `gate.json` yourself. Only a person can accept that code is not looked at ([GATE003](GATE003.md)).
