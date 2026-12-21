# GATE031 — Changed file without coverage data

Severity: note

## What it detects

A changed source file that is in no coverage report, so that its lines are not part of GATE030. Test projects are never in one.

## Why it matters

The coverage of the change can look better than it is.

## How to fix it

No test project with coverlet.collector runs the project of this file.

## What not to do

Do not take it for a sign that the file is covered.
