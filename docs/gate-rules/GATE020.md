# GATE020 — Test failed

Severity: error

## What it detects

A test that failed, with the place in the repository when its stack trace has one. A failed test always counts, also when it failed before the change.

## Why it matters

Tests must pass.

## How to fix it

Fix the code, or the test when it is wrong. Do not skip or remove it.

## What not to do

Do not weaken what the test expects to make it pass.
