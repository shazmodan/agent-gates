# Configuration of change-guard

`.changeguard.json` at the top of the repository. Without it, the defaults apply. `--config <path>` names another file.

```json
{
  "$schema": "https://raw.githubusercontent.com/shazmodan/agent-gates/main/schemas/changeguard.schema.json",
  "testProjects": ["tests/**", "**/*Tests.csproj"],
  "rules": {
    "CG022": "off",
    "CG023": { "severity": "warning", "paths": ["src/Domain/**"] }
  },
  "allow": [
    { "rule": "CG010", "path": "src/Interop/Native.cs", "reason": "P/Invoke out-params are definitely assigned" }
  ],
  "assertionPatterns": { "add": ["Snapshot.Match*"], "remove": [] },
  "diff": { "maxFiles": 25, "maxChangedLines": 800 }
}
```

| Property | Meaning |
|---|---|
| `testProjects` | Globs for test files. They **replace** the default. A glob that ends in `proj` names project files: everything in and below their directories counts. |
| `rules` | For each rule `error`, `warning`, `note` or `off`, or an object with a `severity` and the `paths` for which it applies. All findings of the rule get this severity, also those that are a warning or a note by default. A finding without a file, such as CG051, is in no path. |
| `allow` | Exceptions: a rule, a path or glob, and the reason. All three are needed. The findings are left out of the report, and the summary says how many there are. |
| `assertionPatterns` | Calls that count as assertions, added to the default or removed from it. `*` stands for any text. |
| `diff` | The size above which CG051 reports a change. |

The file is read strictly. An unknown or repeated property, a rule that does not exist, a missing reason, a comment, or a glob that cannot match anything (`../x`, `/x`, `a\b`) is a tool error (exit code 2): a setting with a typing error must not be silently without effect. The schema is in [schemas/changeguard.schema.json](../schemas/changeguard.schema.json).

## What guards the file

- Every change of it is an error ([CG090](rules/CG090.md)), whatever it says. The same holds for a file of the repository that `--config` names. CG090 cannot be switched off, changed or excepted in the file; only `--accept-config-change` turns it off, which is for a person who looked at the change.
- The file is read from the version that is checked: the working tree, or the commit of `--head`. A change has an effect at once, but the run fails because of CG090.
- A file that git ignores, that has another case in git, or that is a symbolic link is a tool error. Git would not show that it changed.
- CG000 says that something was not checked. It cannot be switched off, only excepted for a path in `allow`.
- There are no comments that switch a rule off in source code: whoever writes the code would also write the comment.

An exception covers all findings of its rule in that file, also later ones. Keep the path narrow.
