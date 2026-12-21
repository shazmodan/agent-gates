# GATE041 — Audit of packages not complete

Severity: warning

## What it detects

A warning of `dotnet list package`, for example that a package source has no data about vulnerabilities.

## Why it matters

No finding does not mean that there is no vulnerability.

## How to fix it

Read the message. Usually a source in `nuget.config` has no such data, which `auditSources` can give.

## What not to do

Do not take it for a clean result.
