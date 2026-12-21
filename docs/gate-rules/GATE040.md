# GATE040 — Package with a known vulnerability

Severity: error for high and critical, warning for others

## What it detects

A package with a published advisory, from `dotnet list package --vulnerable --include-transitive`. The gate also looks at the base. A package is new when fewer projects had it there in this version, whatever the change did to get it. Without the base, every one counts as new.

## Why it matters

The weakness is known to everybody, also to attackers.

## How to fix it

Use a version without the advisory; its page names one. For a package that comes with another one, update that one, or refer to a fixed version directly.

## What not to do

Do not suppress the advisory with `NuGetAuditSuppress`.
