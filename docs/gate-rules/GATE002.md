# GATE002 — Tool not installed

Severity: failed step

## What it detects

A step needs a tool that `dotnet` does not find. It is the reason of a failed step and not a finding.

## Why it matters

A check that cannot run says nothing about the change.

## How to fix it

Run `dotnet tool restore` when the tool is in the manifest, or the command in the report to install it. `dotnet gate doctor` looks for all tools.

## What not to do

Do not remove the step from `gate.json`.
