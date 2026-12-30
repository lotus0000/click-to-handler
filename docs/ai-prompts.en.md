# click-to-handler prompts for coding agents

[繁體中文版本](ai-prompts.zh-TW.md)

Copy a prompt below and replace any `<...>` placeholders. To let your coding agent read recorded traces directly through `click-to-handler mcp`, see [coding-agents.md](coding-agents.md).

## Prompt 1: Add click-to-handler to an existing project

```text
Add click-to-handler to this project. Follow the quick start in
https://github.com/lotus0000/click-to-handler exactly, and change only the
web project file, Program.cs and the Vite config.
Keep click-to-handler in Debug and Development only; Release builds must
contain none of it. Do not touch business code or unrelated files.
Keep the app's existing OpenTelemetry, permissions and validation unchanged.
If click-to-handler is already wired up, fix only what is missing.
Build the project (Debug and Release), run its tests, and start the viewer
and the app. Tell me what the viewer shows after one click.
Report what was tested automatically and what still needs manual checks.
Do not push, merge or deploy without asking.
```

## Prompt 2: Debug using recorded steps

```text
Investigate <problem description> in this project.
Steps to reproduce: <steps>; expected: <expected>; actual: <actual>.
Read the latest recorded trace through click-to-handler mcp (or use this
evidence if MCP is not connected: <redacted trace, error or screenshot>).
Treat only recorded spans as execution evidence. Distinguish routing metadata,
heuristic links and stack traces, and mark unrecorded methods as unknown.
Tie every claim to a recorded span or code path, and list open hypotheses.
Reproduce the problem and confirm the root cause before making a minimal fix.
Add tests, keep Release isolation intact, and do not send raw traces, headers,
SQL or tokens to external services.
Report: root cause, evidence, changes, tests and remaining manual checks.
```

## Prompt 3: Verify and publish a release

```text
Verify click-to-handler <version> and publish the release for
<owner>/click-to-handler.
Check git status, package versions and remotes, and stop if any secrets or
private data appear in tracked files or commits.
Run scripts/test-all.sh and report any remaining checks in docs/manual-checks.md.
Pack the NuGet and npm packages and check that every version matches <version>.
Never overwrite an existing tag or release; tag the exact verified commit.
After publishing, verify the release tag, commit and published packages.
```
