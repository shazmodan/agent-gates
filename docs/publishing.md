# Publishing

A version tag publishes one package to nuget.org, through [publish.yml](../.github/workflows/publish.yml). The start of the tag says which one:

| Tag | Package |
|---|---|
| `change-guard-v0.1.1` | `AgentGates.ChangeGuard` |
| `gate-v0.1.1` | `AgentGates.Gate` |
| `fsmutate-v0.1.1` | `AgentGates.FsMutate` |
| `core-v0.1.1` | `AgentGates.Core` |

The tools bring `AgentGates.Core` with them, so none of them needs that package on nuget.org.

[Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) is used, so no API key is stored. The publish job gets a short-lived GitHub OIDC token and exchanges it for a nuget.org key that is valid for one hour. It runs no code of the repository: earlier jobs build and test the package and hand it over. Before the login, the job compares the ID and the version in the package with the tag.

## Release

1. Choose a commit on `main` whose CI is green, and tag it:

   ```
   git tag -a gate-v0.1.1 -m "gate 0.1.1" <commit>
   git push origin gate-v0.1.1
   ```

   The version comes from the tag. Push the tags of several packages one after another: GitHub starts nothing when more than three are pushed at once.
2. The tests run again, on Windows and Linux, which takes about half an hour.
3. Look at the commit that the page of the run shows, not only at the tag, which can be moved after the run started. It has to be the commit on `main` that you chose. Then approve the run, within 30 days: after that GitHub ends the run and deletes the package.

After the package is pushed, the workflow makes a GitHub release with the package. A version on nuget.org can be unlisted but never replaced, so every release needs a new version. The `v0.1.0` tags are older than the workflow, and those versions are not on nuget.org.

If a test fails because the machine was slow, run the failed jobs again. If the package is gone, run all jobs again.

## One-time setup

1. On nuget.org, in the user menu under **Trusted Publishing**, add a policy: repository owner `shazmodan`, repository `agent-gates`, workflow file `publish.yml` (the file name only), environment `nuget`. Let it publish new packages and new versions, only for `AgentGates.*`. One policy is enough for all packages.
2. On GitHub, under **Settings → Environments**, create the environment `nuget`: allow only **tags** that match `change-guard-v*`, `gate-v*`, `fsmutate-v*` and `core-v*`, add a required reviewer, do not let administrators bypass the rules, and add a secret `NUGET_USER` with the nuget.org profile name (not the email address).
3. Under **Settings → Rules → Rulesets**, add a tag ruleset for the same four patterns that restricts creation, update and deletion to the owner.

The approval matters because nuget.org trusts whatever `publish.yml` the tagged commit has. Whoever can push a tag could tag a commit whose workflow skips the checks.
