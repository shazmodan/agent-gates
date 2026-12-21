# GATE001 — Build failed without a diagnostic

Severity: failed step

## What it detects

The build failed, and its log has no error that a file can be blamed for. A failed restore is a common reason. It is the reason of a failed step and not a finding.

## Why it matters

Nothing after the build can be trusted.

## How to fix it

Read the output in the report, and run `dotnet build` to see all of it.

## What not to do

Do not remove the step from `gate.json`.
