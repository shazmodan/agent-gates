# Calc

A small library for the tests of `fsmutate`, with the same tests as an Expecto program (`Calc.Tests`) and with xUnit (`Calc.XunitTests`). It is not part of the solution, and nothing of the repository around it applies to its projects.

Some behaviour is not tested on purpose. These mutants are expected, with the mutators that are on by default. There are 20: 13 killed, 4 survived, and one each with a timeout, no coverage and a compile error.

| Status | Where | Mutant |
|---|---|---|
| Survived | `Rules.discount` | `total >= 100` → `total > 100`: no test at the limit |
| Survived | `Rules.positives` | `n > 0` → `n >= 0`: no test with zero |
| Survived | `Rules.greet` | `"Hello "` → `""`: the test looks at the end only |
| Survived | `Rules.mayDelete` | `&&` → `\|\|`: no test with an administrator who is blocked |
| Timeout | `Loops.countTo` | `<` → `<=`: the loop never ends |
| NoCoverage | `Rules.double` | `*` → `/`: no test calls it |
| CompileError | `Rules.greet` | `+` → `-`: there is no `-` for strings |
| Killed | `Rules.isAdult` | `>=` → `>` |
| Killed | `Rules.discount` | `-` → `+` |
| Killed | `Rules.tryDivide` | `=` → `<>`, `Some(a / b)` → `None`, `/` → `*` |
| Killed | `Rules.describe` | `when n < 0` → `when true`, `<` → `<=`, and the three texts → `""` |
| Killed | `Rules.positives` | `List.filter f` → `List.filter (f >> not)` |
| Killed | `Rules.mayDelete` | `not isBlocked` → `isBlocked` |
| Killed | `Rules.isUnnamed` | `List.isEmpty names` → `not (List.isEmpty names)` |
