# GATE003 — Files of the gate changed

Severity: error

## What it detects

A change of a file that decides what the gate runs: `gate.json`, the tool manifest, `nuget.config` and `global.json` at the top of the repository, and `Directory.Build.rsp`, `MSBuild.rsp`, `.fantomasignore`, `fcc.json`, `sightlines.json` and `floorplan.json` (its name up to version 0.1.2) in any directory, with the files that `catalogs` of a `sightlines.json` names. Also one of them that git ignores or does not know, or that is a link.

## Why it matters

A change could turn off the checks that would stop it.

## How to fix it

Undo it, or make it a change of its own. A person who looked at it can run the gate with --accept-gate-change.

## What not to do

An agent must not use `--accept-gate-change`: it says that a person looked at the change.
