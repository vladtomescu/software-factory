# 0006. Station retries, parks and the security review

Governs: `src/Factory.Engine/Orchestration/StationRunner.cs`, `src/Factory.Engine/Orchestration/QueueService.cs`, `src/Factory.Engine/Orchestration/DeliveryService.cs`, `src/Factory.Engine/Board/RoundSteps.cs`

## Context

A job has a budget of build rounds.
The builder can fix problems in its own work only.
The verifier, the reviewers and the summary writer can fail for reasons the builder cannot fix.
A person can change the worktree while a job waits.
The engine retries an environment park by itself.

## Decision

When the spec is approved, the build starts from `spec.md` as it stands.
A second spec writer run could change the approved spec, so the engine runs none.
A failed baseline gate parks the job for a question, not for the environment.
The engine retries an environment park by itself, but this job must wait for an answer.
A verifier run that fails or writes no usable verdict runs once more before it costs a round.
A verify file whose entries do not match the spec or the verdict counts as a file with no verdict.
A reviewer run that fails or gives no verdict also runs once more.
The engine skips that second run when another review already asks for changes.
That review fails the round anyway.
The engine deletes the output file of the first run before the second run.
The board then shows the second run as running.
A reviewer without a verdict after these steps has run twice.
The summary writer gets one more run when it fails, and it never costs a round.
A worktree change between the gate and the end of the review stops the job.
The reason blames no reviewer, because a person can change the worktree while the job is parked at Review.
When one of several blockers finishes, the job parks again at once.
Its reason then names only the blockers that are still open.
After Take branch head, the engine stores the new worktree fingerprint.
He reviews the taken commits at You, so the fingerprint check must not refuse his next Post.
When git cannot take the fingerprint, the job stores none, and the Post gets no check.
A job without a spec gets the security review, so the decision fails closed.
`RoundSteps` decides the live round the same way as `StationRunner`.
The security trigger file covers a review that the changed paths ask for.

## Consequences

A problem outside the builder's reach does not spend a build round on the first try.
A second failure of the same agent fails the round, and the reason says it failed twice.
The board and the station runner agree on when the security review runs.
