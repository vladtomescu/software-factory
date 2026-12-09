# 0009. Job time measurement

Governs: `scripts/job-time.ps1`

## Context

`job-time.ps1` compares the active time of each factory job with its estimates.
A job spends time in agent runs, in tests by a person and in waiting.

## Decision

Active time is agent time plus testing time plus answer time.
Agent time comes from `runs.jsonl`.
Testing time and answer time come from `timeline.jsonl`.
Waiting time never counts.
The script merges the agent run intervals before it adds them.
The `review-code` and `review-security` runs may run at the same time.
The engine writes a run line when the run ends.
A run therefore spans its duration before its `at` time.
The script counts the numbered `feedback-` and `retry-` folders.
Each Feedback and each Retry moves the earlier rounds into such a folder.
The folders therefore count his corrections.
The `feedback-images` folder is not such a folder.

## Consequences

Two reviews that run at the same time count their overlap once.
The correction counts depend on the folder names that the engine uses.
