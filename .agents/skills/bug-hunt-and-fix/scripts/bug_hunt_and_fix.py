"""Dynamic workflow script for parallel bug hunting, fixing, and PR conflict inspection."""

from pathlib import Path

SKILL_DIR = Path(__file__).resolve().parent.parent
AGENTS_DIR = SKILL_DIR / "agents"

DEFAULT_AREAS = [
    ".NET services, Gateway, AppHost & tests (src/, tests/, Shortener.AppHost/, Shortener.ServiceDefaults/)",
    "Rust services & Docker setup (rust-services/)",
    "Angular frontend client (url-shortener-client/)",
]


def load_prompt(filename: str) -> str:
    return (AGENTS_DIR / filename).read_text(encoding="utf-8")


async def run():
    areas = args.get("areas") or DEFAULT_AREAS
    max_issues = int(args.get("max_issues_per_area", 4))
    run_pr_review = bool(args.get("run_pr_review", True))

    hunter_instructions = load_prompt("bug-hunter.md")
    fixer_instructions = load_prompt("bug-fixer.md")
    reviewer_instructions = load_prompt("pr-reviewer.md")

    issue_schema = {
        "type": "array",
        "items": {
            "type": "object",
            "properties": {
                "number": {"type": "integer"},
                "title": {"type": "string"},
                "url": {"type": "string"},
                "severity": {"type": "string"},
            },
            "required": ["number", "title", "url"],
        },
    }

    fix_schema = {
        "type": "object",
        "properties": {
            "issue_number": {"type": "integer"},
            "pr_url": {"type": "string"},
            "branch": {"type": "string"},
            "summary": {"type": "string"},
        },
        "required": ["issue_number", "pr_url", "branch", "summary"],
    }

    phase("Bug Hunt")
    hunted_groups = await parallel(
        areas,
        lambda area: agent(
            prompt=(
                f"{hunter_instructions}\n\n"
                f"Assigned area: {area}\n"
                f"File up to {max_issues} verified GitHub issues (`gh issue create --label bug`) "
                "and return the list of created issues."
            ),
            schema=issue_schema,
            role=f"Bug Hunter ({area.split('(')[0].strip()})",
            workspace="inherit",
        ),
    )

    issues = [issue for group in hunted_groups for issue in group]
    log(f"Created {len(issues)} GitHub issue(s): {[i['number'] for i in issues]}")

    if not issues:
        return {"issues": [], "prs": [], "pr_review": "No new bugs filed."}

    phase("Parallel Bug Fix")
    fixes = await parallel(
        issues,
        lambda issue: agent(
            prompt=(
                f"{fixer_instructions}\n\n"
                f"Assigned GitHub Issue: #{issue['number']} - {issue['title']}\n"
                f"URL: {issue['url']}\n"
                f"Fix this issue on branch SP/bugfix/issue-{issue['number']}, run verification, "
                f"push, and open a PR with `Closes #{issue['number']}`."
            ),
            schema=fix_schema,
            role=f"Bug Fixer #{issue['number']}",
            workspace="branch",
        ),
    )

    for f in fixes:
        log(f"Issue #{f['issue_number']} -> PR {f['pr_url']} ({f['branch']})")

    pr_review = None
    if run_pr_review:
        phase("PR Conflict Inspection")
        pr_review = await agent(
            prompt=(
                f"{reviewer_instructions}\n\n"
                "Inspect all open PRs in the repository for direct conflicts against main, "
                "cross-PR conflicts, and CLAUDE.md compliance. Return the full report."
            ),
            schema={"type": "string"},
            role="PR Conflict Inspector",
            workspace="branch",
        )
        log(pr_review)

    return {"issues": issues, "prs": fixes, "pr_review": pr_review}


result = await run()
result
