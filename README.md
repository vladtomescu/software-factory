# Software Factory

A local engine that turns tickets into reviewed code changes with headless Claude runs. One instance serves one client. The client folder holds every tracker, code host and project detail.

## What the engine does

- It reads tickets through the client's scripts and queues each one as a job.
- Each job moves through stations: spec, build, gate (client checks), verify, review, summary, deliver.
- Agents run headless under role prompts. Each role has a model, a time limit and an allow-list.
- A job may loop for up to the configured number of rounds. After that it comes to a person.
- A summary writer that fails after a passed review runs once more. It costs no round, and a second failure sends the job to a person with the reason.
- A verifier or reviewer that fails or writes no verdict runs once more. Only a second failure costs a round. A review that asks for changes starts no second run.
- The engine checks `verify.md` against the spec. It needs an entry for each acceptance criterion, and a verdict that fits each status. A mismatch counts as no verdict.
- A person approves on the board. One approval allows one commit, one push and one change.
- Each passed gate stores a fingerprint of the worktree in `job.json`. A file that changes after the gate fails the verifier's or the reviewers' round. At Post such a change refuses the first Post and names the paths. A second Post delivers them. Taking a fingerprint writes loose objects into the repo's object store.
- With `baselineGate` on, the engine runs the client's checks once on each fresh worktree, before the spec. A failure parks the job, and the builder learns which checks failed before any change.
- With `specApproval` set, a ready spec of a listed risk waits for a person before the build. The answer `approve` starts the build. Any other answer corrects the spec.
- The board shows state, diffs, questions and panels. A person merges only through the Merge button or by hand.
- The builder answers each feedback under `## Answers` in `build.md`. The board shows each feedback with its answer at the top of the job page.
- The engine holds no tracker code and no code host code. Client scripts do all of that.

## Run it

```powershell
dotnet run --project src/Factory.Engine -- --client <client folder>
```

- The board listens on the `port` of `client.json`, on `127.0.0.1`.
- `POST /api/stop` stops the engine.
- `--no-panel-start` stops panel runs from starting by themselves.
- `--claude <path>`, `--codex <path>` and `--opencode <path>` give the path of a runner's program. The defaults are `claude`, `codex` and `opencode`.
- The engine needs .NET 10 and `pwsh` 7. It also needs the CLI of the client's runner with a stored login.
- The default OpenCode path does not start, because the engine adds only `.exe` and the npm shim is a `.cmd` file. Pass `--opencode %APPDATA%\npm\node_modules\@opencode\cli\bin\opencode.exe`. Codex needs `--codex` only when its default fails.

## Add a client

A client is one folder:

```
<client>\
  client.json
  scripts\   six required scripts, plus optional ones
  agents\    optional addition per role, same file name as the common prompt in agents\
  jobs\      one folder per job; add it to .gitignore
```

### client.json

Required fields. The engine refuses to start and names a missing field.

- `rootFolder`: the folder all paths must stay inside. A relative value resolves against the client folder.
- `port`, `concurrency`, `rounds`.
- `timeLimits`: minutes per role.
- `models`: a model name per role, or `{ "low", "medium", "high" }` per job risk.
- `allowLists`: the tool rules per role. `{jobFolder}` and `{worktree}` expand per job.
- `protectedPaths`: patterns a builder may not change. On a job at You, "Allow these paths" lets that job's exact changed paths pass the gate. `job.json` keeps them in `AllowedProtectedPaths`, and Feedback and Retry clear them.
- `repoTargets`: the target branch for repos that differ from the default.
- `displayNames.ticket` and `displayNames.change`: the words the board shows.

The roles are `spec-writer`, `builder`, `verifier`, `reviewer-code`, `reviewer-security`, `summary-writer` and `findings-writer`.

Optional fields:

- `boardTitle`: the page title and header. The default is "Factory board".
- `mergeScript`: path of the script behind the Merge button. Without it the board shows the command only.
- `releaseScript`: path of a read-only script that tells whether a merged job reached a release.
- `releasePollMinutes`: how often the engine runs `releaseScript`. The default is 30.
- `mcpConfigs`: a role to an MCP config file, relative to the client folder and inside `rootFolder`.
- `settingsFiles`: a role to a Claude settings file, with the same path rules.
- `panels`: board panels. Each has `name`, `title`, `collectScript`, `prompt` and `outputFile`. `outputFile` must hold `{date}`. Optional: `model` and `timeLimitMinutes`.
- `jobActions`: job buttons with `name`, `label`, `startScript` and `stopScript`. An optional `projects` list of ticket project paths limits a button to those projects' jobs.
- `denyRules`, `scriptTimeLimitMinutes`.
- `projectNames`: a display name per project path. A project missing from it shows the last segment of its path.
- `runner`: the CLI that runs the agents: `claude` (the default), `codex` or `opencode`. Any other value stops the engine at load.
- `stepUp`: `{ "from", "to" }`, the builder's two model names. After two failed rounds the builder moves from `from` to `to`. The default is `sonnet` to `opus`, so a Codex or OpenCode client names its own models.
- `prices`: a model name to `{ "input", "cachedInput", "output" }`, in USD per million tokens. The engine uses it only for a reply that holds tokens and no cost. Codex gives no cost, so a Codex client needs it. OpenCode and Claude give a cost.
- `securityPaths`: path patterns with the syntax of `protectedPaths`. The security reviewer runs when the spec flags security or the job's diff changes a matching path. It also runs when git cannot read the diff. A path hit writes `security-trigger.md` into the round folder, and the board reads it. The default is an empty list.
- `baselineGate`: `true` or `false`. The default is `false`. When it is `true`, the engine runs `checks.ps1` once on each job's fresh worktree, before the spec writer's first run. A pass counts for every later job on the same commit until the engine stops. A failure writes `baseline-gate.md` into the job folder and parks the job with a question. The answer starts the spec anyway. The spec writer reads the answer, and the builder reads that file. A script that cannot run parks the job as an environment failure, and Try again runs the checks again. After Retry the job needs a baseline again, and a cached pass counts.
- `specApproval`: a list of risks, each `low`, `medium` or `high`. The default is an empty list. Any other value stops the engine at load. A ready spec with a listed risk parks the job with a question before the build. An unreadable `RISK:` line counts as `high`. The answer `approve` starts the build from `spec.md` as it stands. The spec writer does not run again for it, unless `spec.md` is missing or no longer ends with `READY`. Any other answer goes to the spec writer as a correction. A new ready spec with a listed risk asks again. `job.json` keeps the approval in `SpecApproval`, so an engine restart keeps it.

## Runners

The rule format of `allowLists` stays the same on every runner: `Read`, `Write(path)`, `Edit(path)`, `Bash(command prefix)` and `mcp__server__tool`. Each runner translates the rules into its own format. A rule, a role file or a setting that a runner cannot enforce stops the start. A run is never looser than its rules.

### Tool notes

The common role prompts hold markers like `{tools:shell}`. The file `agents\tools-<runner>.md` fills each marker for that runner. A prompt with no marker needs no note file. Each note has five parts, under `## <name>`, one line each:

- `shell`: how the agent runs commands and where it may write.
- `shell-call`: how each command must look, so it shows on its own in the job log.
- `missing-file`: what proves that a file is missing.
- `image`: how the agent opens an image path from feedback.
- `edit`: how the agent changes files.

### Project rules

Claude starts in the client root, so it never loads the worktree's rules file by itself. The Claude runner appends the text of `AGENTS.md` at the repo root to the role prompt. It takes `CLAUDE.md` when `AGENTS.md` is missing or empty.

A job's run reads these files from the target branch, at the commit where the job's branch left it. So a job cannot rewrite the rules that judge it. A rules file that exists only on the job's branch gives no text. When git cannot read the target branch, the run does not start. Its result names the cause. A run without a target branch, such as a panel run, reads the files as they stand. A worktree folder that no longer exists gives no rules text.

Codex and OpenCode load `AGENTS.md` from the worktree themselves. So the hard limits of the verifier, reviewer and summary writer prompts add a guard. A rules file that the job changed is part of the change, and it gives no rule.

### What each runner refuses

- Claude: a `Write(path)` deny rule, at load and before each start. Claude never matches it, so use `Edit(path)`. The runner turns a `Write` allow rule into an `Edit` rule. It takes MCP and settings files.
- Codex:
  - `Read`, `Write` or `Edit` deny rules, any `Bash(...)` or `PowerShell(...)` deny rule and a deny rule on `mcp__codex_apps*`. The engine refuses them at load and before each start.
  - A role MCP file and a settings file. The engine refuses them at run start.
  - `Bash(...)` allow rules are not enforced. Codex has no command allow-list. A run is limited on writes only: its sandbox keeps writes inside the worktree and the job folder.
  - The child runs with the stored Codex login. The engine removes the `CODEX*` and `OPENAI*` variables and every API key variable.
- OpenCode:
  - `PowerShell` rules, unknown tools, tools with an argument other than a path or `Bash`, `~` paths, a settings file and a model with no provider. The engine refuses them at run start, not at load. Deny rules are checked at run start too.
  - `Bash(x)` allows exactly `x`. `Bash(x:*)` and `Bash(x*)` allow every command that starts with `x`.
  - The run never gets `--auto`, so a call outside the rules is refused. The engine removes every API key variable, so it uses the stored OpenCode login or a free `opencode/*` model.

### Script contract

- The engine starts every script with `pwsh -NoProfile -File`.
- Each script starts with `#Requires -Version 7` and sets `[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)`.
- Each script takes `-JobFolder <path>`. `tickets.ps1` also takes an optional `-Url <url>`.
- A script prints JSON on stdout and writes errors on stderr.
- Exit 0 is success. Exit 1 is a failure of the work. Exit 2 is an environment failure.

Required scripts:

| Script | Job |
|---|---|
| `tickets.ps1` | List open tickets, or read the one at `-Url`. While a job waits at Queue, each poll writes its `ticket.md` again from the ticket text. |
| `prepare.ps1` | Create the worktree and branch. Print `{worktree, branch, target}`. |
| `checks.ps1` | Run the gate. Print `{result, output, protectedChanged}`. A path in the job's `AllowedProtectedPaths` does not count as a protected change. A project rule that a tool can check belongs here or in the project's analyzers, so the gate enforces it. The findings writer proposes such checks, and a person adds them. With `baselineGate` on, the script must pass on an unchanged worktree. |
| `deliver.ps1 -Step Sync` | Make or amend the one commit, then bring in the target branch. Exit 1 with the conflict list on a conflict. |
| `deliver.ps1 -Step Publish` | Push, then open or update the change. |
| `deliver.ps1 -Step Take` | Runs on "Take branch head": fetch the commits that came into the job branch from outside the factory. Exit 1 when the worktree has changes, on a conflict or when no such commit exists. The text-file client has no Take step. |
| `change-state.ps1` | Print `{state, targetMoved}`: open, merged or closed. |
| `cleanup.ps1` | Remove the worktree. A client that keeps its knowledge files in git also commits the ones that `findings.md` lists. |

Optional scripts: the merge script, the release script, the panel collect scripts and the job action scripts named in `client.json`. The merge script prints `{change, output}`. The release script prints `{released: true|false}`.

`clients/textfile` is a complete working client. Copy it as a starting point. Its README lists each script's exact output.

## Measure job time

Each job folder holds a `timeline.jsonl`, one JSON line per event:

- `state`: a save that moved the job. It holds `station`, `round`, `parkedFor`, `keptLocal`, `rejected`, `deliveryPending`, `mergeSent` and `released`. A save that changes none of them writes no line. A line from an older engine holds `onHold` in place of `keptLocal`.
- `action-started` and `action-stopped`: a job action's click and the removal of its marker. The `action` field holds the action's name.

`scripts/job-time.ps1` shows one row per job: its active hours next to the issue's estimate and the spec's estimate.

```powershell
./scripts/job-time.ps1 -JobsFolder <client>/jobs -EstimatesFile <client>/estimates.jsonl
```

- `AgentHours`: the union of the runs in `runs.jsonl`. A run's `at` is its end, so it spans `durationMilliseconds` before it.
- `TestingHours`: each job action's start to its stop. `TestingFlag` marks a pair longer than `-TestingFlagHours` (default 2) or a start without a stop, which counts nothing.
- `AnswerHours`: each stay parked for a question or a command, capped at `-QuestionCapMinutes` (default 30).
- `TotalHours` is their sum. Waiting time in the queue, at You, at Deliver or in other parks never counts.
- `IssueEstimate` comes from the last line of `estimates.jsonl` for the ticket. `SpecSize` and `SpecEstimate` come from the `SIZE:` and `HOURS:` lines of `spec.md`, which the spec writer writes when the client's spec-writer prompt asks for them.
- `Feedbacks` and `Retries` count the job's `feedback-<n>` and `retry-<n>` folders, one per Feedback and per Retry. `Rejected` is true for a rejected job. Together with `Rounds` they show how much rework a job needed.
- `-AsObject` returns the rows as objects. A job without `timeline.jsonl` still shows its agent hours and estimates.

## Run the tests

Run the fast set while you work. It leaves out the tests with the trait `Category=Slow`: each starts a real process (git, pwsh, the engine, the Claude stub) or a web host.

```powershell
dotnet test SoftwareFactory.slnx --filter "Category!=Slow"
```

Run the full suite once before each commit:

```powershell
dotnet test SoftwareFactory.slnx
```

Implement agents and task verify agents of a structured workflow run only the tests of the classes they changed. The wave verify agent runs the full suite once.

While a board runs from this folder, a test run would collide with its build output. Test from your own copy instead:

```powershell
$work = 'W:/Temp/<project>-<task>'
New-Item -ItemType Directory -Path $work -Force | Out-Null
Copy-Item SoftwareFactory.slnx, nuget.config, src, tests, clients, agents -Destination $work -Recurse -Force
dotnet test "$work/SoftwareFactory.slnx" --artifacts-path "$work/artifacts"
```

Add `--filter "Category!=Slow"` to that command for the fast set. Delete your folder when the run ends. A client may keep its own script tests; see that client's folder.

## License

The MIT license covers this project. See [LICENSE](LICENSE).
