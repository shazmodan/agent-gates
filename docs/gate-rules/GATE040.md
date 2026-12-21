# GATE040 — Package with a known vulnerability

Severity: error for high and critical, warning for others

## What it detects

A package with a published advisory, from `dotnet list package --vulnerable --include-transitive`. It is new when the change added the package or changed its version in a project file, `*.props` or `*.targets`, and old otherwise. A package that comes with others is new when the change touched any package that the project can use.

## Why it matters

The weakness is known to everybody, also to attackers.

## How to fix it

Use a version without the advisory; its page names one. For a package that comes with another one, update that one, or refer to a fixed version directly.

## What not to do

Do not suppress the advisory with `NuGetAuditSuppress`.
