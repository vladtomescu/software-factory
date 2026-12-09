# 0008. Text file client scripts

Governs: `clients/textfile/scripts/checks.ps1`, `clients/textfile/scripts/common.ps1`, `clients/textfile/scripts/deliver.ps1`, `clients/textfile/scripts/prepare.ps1`

## Context

The text file client runs each job in a scratch git repo.
The client scripts print JSON for the engine.
The builder agent works in the job worktree and can change its files.

## Decision

`prepare.ps1` creates the scratch repo and the worktree inside the job folder.
The `jobs/` entry in the root `.gitignore` covers that folder.
`prepare.ps1` deletes a repo or worktree it finds there and builds a new one.
A job reaches this script only before its spec starts, so such a repo holds no work.
`checks.ps1` runs the worktree copy of `tests/check.ps1`.
A change to `tests/check.ps1` is a protected path change, so the worktree copy is safe to run.
`Write-Json` in `common.ps1` passes the value with `-InputObject`.
Through the pipeline an empty list prints nothing, and a list of one item loses its brackets.
`-InputObject` keeps a list a list.
When the rebase in `deliver.ps1 -Step Sync` conflicts, the script leaves the rebase open with its markers.
The builder resolves the conflict.
The next Sync finishes that rebase.

## Consequences

A job always starts from a clean scratch repo.
A builder cannot weaken the check without a protected path change.
The engine always receives a JSON array where it expects one.
A conflict stays visible in the worktree until the builder resolves it.
