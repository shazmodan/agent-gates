## Gate failed

Mode fast, base 4f2a91c; no baseline: only findings on changed lines count as new.

| Regressions | Legacy | Notes | Fixed |
|---:|---:|---:|---:|
| 3 | 2 | 1 | 0 |

### Regressions

- **error A1** src/A.cs: about the file
  - Fix: Move the type to the domain layer. xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx…
- **error A1** src/Å.cs, line 12: a "quoted" &#60;new&#62; error next
  - Fix: Move the type to the domain layer. xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx…
- and 1 more

1 of the legacy findings name a place that is not in the repository.

### Steps

| Step | Time | Result |
|---|---:|---|
| arch | 1.2 s | done |
| licenses | 12.5 s | **failed**: 'x' ended with exit code 3 |
| later | 0.0 s | skipped: 'licenses' failed |
