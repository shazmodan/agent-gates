# Decisions

## ADR-003 — Expecto 10.2.3 instead of Expecto 11 (2026-12-17)
Context: the only VSTest adapter for Expecto, YoloDev.Expecto.TestSdk, supports Expecto `>= 10.2.3` (0.16.1); its 1.0.0 release requires Expecto `< 10`. Expecto 11.1.1 therefore cannot run under `dotnet test`.
Decision: pin Expecto 10.2.3 and YoloDev.Expecto.TestSdk 0.16.1. Consequences: revisit when the adapter supports Expecto 11. Deviation from plan: no (the plan names no version).

## ADR-002 — FSharp.Core and FCS pinned to the versions in SDK 10.0.4xx (2026-12-17)
Context: SDK 10.0.405 ships the F# compiler as FCS 43.13.405 with FSharp.Core 10.1.405. The newest packages on NuGet (FCS 43.14.102, FSharp.Core 11.0.102) belong to the next compiler.
Decision: `global.json` asks for 10.0.400 (latestFeature); FSharp.Core is pinned to 10.1.405 and referenced explicitly (implicit reference disabled); FCS will be pinned to 43.13.405 (which requires exactly that FSharp.Core). CI installs `10.0.4xx`. Consequences: compiler and FSharp.Core never drift apart; upgrading is one coordinated change. Deviation from plan: no.

## ADR-001 — Branch names `feature/m<N>-<name>` (2026-12-17)
Context: 00 §4 names milestone branches `m<N>-<short-name>`; the human's standing instructions require `feature/<summary>` (or `fix/<summary>`) with at most five lowercase, hyphen-separated words.
Decision: use `feature/m<N>-<short-name>`, e.g. `feature/m0-scaffolding`; review fix branches are not used (fixes land on the milestone branch). Consequences: branch names satisfy both rules. Deviation from plan: yes (00 §4 step 2).
