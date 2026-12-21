# GATE010 — File not formatted

Severity: error

## What it detects

A file that `dotnet format` or Fantomas would change.

## Why it matters

Differences in layout hide the ones that matter in a review.

## How to fix it

Run `dotnet format` for C# and `dotnet fantomas .` for F#.

## What not to do

Do not add the file to `.fantomasignore`, and do not change `.editorconfig` for it.
