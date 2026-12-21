# GATE030 — Changed lines without a test

Severity: error

## What it detects

Fewer of the added lines were run by tests than `threshold` of the step, or `policy.newCode.diffCoverage`, asks for. Only lines in the coverage reports count.

## Why it matters

Nobody knows whether code that no test runs works.

## How to fix it

Add tests that run these lines and check what they do. Do not lower the threshold.

## What not to do

Do not write tests that only run the code and check nothing.
