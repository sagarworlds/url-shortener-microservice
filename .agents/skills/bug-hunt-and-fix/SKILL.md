---
name: bug-hunt-and-fix
description: >-
  Orchestrates a parallel Bug Hunter, Bug Fixer, and PR Conflict Inspector
  pipeline using GitHub Issues and isolated branch worktrees. Use when the
  user asks to hunt for bugs across the codebase, file GitHub issues, fix
  issues in parallel via PRs, or inspect open PRs for merge conflicts.
---

# Parallel Bug Hunt, Fix & PR Conflict Pipeline

This skill coordinates three specialized agents around GitHub Issues (`gh`):

1. **Bug Hunter** ([agents/bug-hunter.md](./agents/bug-hunter.md)): Scans an assigned stack/module (`.NET`, `rust-services`, `url-shortener-client`), verifies concrete bugs, deduplicates against `gh issue list`, and files structured `bug` issues.
2. **Bug Fixer** ([agents/bug-fixer.md](./agents/bug-fixer.md)): Runs per issue in an isolated branch workspace (`SP/bugfix/issue-<N>`), implements a SOLID fix + regression tests, verifies builds/tests, pushes, and opens a PR with `Closes #<N>`.
3. **PR Conflict Inspector** ([agents/pr-reviewer.md](./agents/pr-reviewer.md)): Checks all open PRs for conflicts against `main`, pair-wise cross-PR merge conflicts (`git merge-tree`), and `CLAUDE.md` compliance, recommending merge order and conflict resolution.

## Streaming Subagent Mode (Recommended)

Use `define_subagent` with the prompts in `./agents/` and invoke one `bug-hunter` per codebase area in parallel:
- As soon as **any** `bug-hunter` finishes and reports issue numbers, immediately invoke `bug-fixer` subagents in parallel (`Workspace: "branch"`) for each issue while other hunters continue.
- Once PRs are open (or when any PR merges into `main`), invoke `pr-reviewer` (`Workspace: "branch"`) to detect direct conflicts, pair-wise cross-PR conflicts, and hidden duplicate symbols/tests.
- If `pr-reviewer` reports a conflict on an open PR, send the resolution details via `send_message` to that PR's `bug-fixer` subagent to rebase and push cleanly.

## Dynamic Workflow Mode (`run_workflow`)

For batch execution across configurable areas, run [scripts/bug_hunt_and_fix.py](./scripts/bug_hunt_and_fix.py) via `run_workflow`.

### Optional `Args`
- `areas`: List of codebase areas to scan (defaults to `[".NET (src/, tests/, Shortener.AppHost/)", "Rust (rust-services/)", "Angular Client (url-shortener-client/)"]`).
- `max_issues_per_area`: Integer cap per area (default `4`).
- `run_pr_review`: Boolean to run the PR Conflict Inspector after fixers complete (default `true`).

## Verification Guardrails

- Respect `CLAUDE.md` rules: branch names `SP/<type>/<short-description>`, Conventional Commits, **never** commit on `main`, and **never** add `Co-Authored-By:` or `Generated with Claude Code` trailers.
- Require `Closes #<N>` in every PR body and exact observed build/test commands (or explicit environment blocker notes) in PR descriptions.
