# Text-file test client

A client for tests of the engine. Tickets are Markdown files, the code host is a scratch git repo, and a change is a text file. It needs `pwsh` 7, `git` and `bash`.

## Layout

- `client.json`: the config. It uses `sonnet` for every role and short time limits.
- `scripts/`: the six client scripts, plus `common.ps1` with their shared helpers.
- `tickets/<id>.md`: one ticket. Line `# <title>` names it, `Start: auto|manual` sets the start mode and `Blocked by: <id>[, <id>]` lists blockers. The other lines are the text.
- `tickets/<id>.done`: marks a ticket as finished. `cleanup.ps1` writes it for a merged job. The folder ignores these files.
- `knowledge/findings.md`: the file the findings writer may change.

## Scratch repo

`prepare.ps1` creates `<job folder>/repo` (branch `main`, three seed files) and the worktree `<job folder>/worktree` (branch `job`). Both sit in the job folder, which the `jobs/` line of the common `.gitignore` covers, so the common repo never receives them. `tests/check.sh` requires each root `*.txt` file to be non-empty and to end with a newline. `tests/` is a protected path.

## Scripts

Every script takes `-JobFolder <path>`, prints JSON on stdout and writes errors on stderr. Exit 0 is success, 1 is a failure of the work, 2 is an environment failure.

| Script | Output |
|---|---|
| `tickets.ps1 [-Url <url>]` | array of `{id, url, title, text, startMode, blockersDone}`; with `-Url` one object, exit 1 when no open ticket has that URL |
| `prepare.ps1` | `{worktree, branch, target}`; a repeat run rebuilds the scratch repo |
| `checks.ps1` | `{result: pass or fail, output, protectedChanged}`; exit 1 on a failed check or a changed protected path |
| `deliver.ps1 -Step Sync` | `{step, commit, files, conflicts}`; amends the one commit from `delivery.json`, rebases onto `main`; exit 1 with `{conflicts}` on a conflict or when nothing changed. A conflict leaves the rebase open with its markers, and the next Sync finishes it once the builder removed them |
| `deliver.ps1 -Step Publish` | `{step, url, nextStep, commit}`; writes the change to `<job folder>/change.txt` |
| `change-state.ps1` | `{state: open, merged or closed, targetMoved}` |
| `cleanup.ps1` | `{removed, ticketDone}`; removes the worktree and the scratch repo |

## Doing the steps by hand

- Merge the change: `git -C <job folder>/repo merge --ff-only job`. `change-state.ps1` then reports `merged`.
- Close the change: write `closed` into `<job folder>/change-state.txt`. The file overrides the git check.
- Move the target branch: commit on `main` in `<job folder>/repo`. `change-state.ps1` then reports `targetMoved`, and `deliver.ps1 -Step Sync` rebases the job branch.
