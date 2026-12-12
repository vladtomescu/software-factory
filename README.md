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
- `--claude <path>`, `--codex <path>`, `--opencode <path>` and `--antigravity <path>` give the path of a runner's program. The defaults are `claude`, `codex`, `opencode` and `agy`.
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
- `runner`: the CLI that runs the agents: `claude` (the default), `codex`, `opencode` or `antigravity`. Any other value stops the engine at load.
- `stepUp`: `{ "from", "to" }`, the builder's two model names. After two failed rounds the builder moves from `from` to `to`. The default is `sonnet` to `opus`, so a Codex, OpenCode or Antigravity client names its own models.
- `prices`: a model name to `{ "input", "cachedInput", "output" }`, in USD per million tokens. The engine uses it only for a reply that holds tokens and no cost. Codex gives no cost, so a Codex client needs it. Antigravity gives no cost either, so an Antigravity client needs it too. OpenCode and Claude give a cost.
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

Antigravity starts in a folder of the engine's own, so it never loads the worktree's rules file either. The Antigravity runner appends the rules text to the role prompt, like the Claude runner.

Codex and OpenCode load `AGENTS.md` from the worktree themselves. So the hard limits of the verifier, reviewer and summary writer prompts add a guard. A rules file that the job changed is part of the change, and it gives no rule.

### What each runner refuses

- Claude: a `Write(path)` deny rule, at load and before each start. Claude never matches it, so use `Edit(path)`. The runner turns a `Write` allow rule into an `Edit` rule. It takes MCP and settings files.
- Codex:
  - `Read`, `Write` or `Edit` deny rules, any `Bash(...)` or `PowerShell(...)` deny rule and a deny rule on `mcp__codex_apps*`. The engine refuses them at load and before each start.
  - A role MCP file and a settings file. The engine refuses them at run start.
  - `Bash(...)` allow rules are not enforced. Codex has no command allow-list. A run is limited on writes only: its sandbox keeps writes inside the worktree and the job folder.
  - Codex runs each command in PowerShell 7 and loads the user's PowerShell profile. The profile's output lands in every command output.
  - PowerShell shows no output and no exit code for a `.sh` file. So a role's commands must be commands that PowerShell 7 can run.
  - The child runs with the stored Codex login. The engine removes the `CODEX*` and `OPENAI*` variables and every API key variable.
- OpenCode:
  - `PowerShell` rules, unknown tools, tools with an argument other than a path or `Bash`, `~` paths, a settings file and a model with no provider. The engine refuses them at run start, not at load. It checks deny rules at load and at run start.
  - `Bash(x)` allows exactly `x`. `Bash(x:*)` and `Bash(x*)` allow every command that starts with `x`.
  - OpenCode's shell runs a `.sh` file. The agent sees its output and its exit code.
  - The run never gets `--auto`, so a call outside the rules is refused. The engine removes every API key variable, so it uses the stored OpenCode login or a free `opencode/*` model.
- Antigravity:
  - The runner works on Windows only. It has not been tried on Linux or macOS, where agy matches commands differently.
  - The engine refuses a `PowerShell`, `Glob`, `Grep`, `WebFetch`, `WebSearch` or `Skill` rule. It checks allow and deny rules at load and before each start.
  - It also refuses an MCP rule with arguments and a `~` path. It refuses a network path that starts with `//` and a path with `..`. It refuses a drive letter with no `/` after the colon. It refuses any other colon in a path.
  - A `Read`, `Write` or `Edit` allow rule names a file or a folder tree with a trailing `/**`. A wildcard in a file name is refused.
  - A `*` or `?` in a folder segment of an allow rule expands at run start. It matches the folders that exist then.
  - A deny path takes no wildcard except a trailing `/**`, because a folder made during the run would escape it.
  - The engine refuses a role settings file and an MCP server with the SSE transport at run start.
  - agy loads hooks only together with the user's personal rules, skills and global hooks. The run's agent file shuts all of them out, so no hook can run.
  - agy loads the user's global MCP servers next to the role's servers. So a global server refuses the start of a run with an MCP file.
  - Plugins can add MCP servers that the engine cannot list. Their tools still need an allow rule, so no call gets looser.
  - Antigravity starts in a new folder of the engine's own. It holds the agent file, the settings file and the MCP file.
  - The engine deletes that start folder when the run ends.
  - The engine writes nothing into the worktree and nothing into the `~/.gemini` folder. Every run denies writes to its start folder.
  - Before each run, the engine runs the free `/permissions` check of agy with the run's settings file. It uses no tokens.
  - The check must show every rule of the run and no other allow rule. The engine refuses the start when a scope other than `global` holds an allow rule.
  - It refuses the start when `global` holds an allow rule the run did not write. It also refuses it when `global` lacks a rule the run wrote.
  - agy repeats each rule as written. So the check cannot prove that agy understood a rule.
  - The run never gets `--dangerously-skip-permissions`, `--mode`, `--sandbox` or `toolPermission: always-proceed`. It uses the `request-review` tool permission.
  - A call outside the rules ends the run at once. The tool note tells the agent so.
  - A `Write` or `Edit` rule also allows reading that path. agy cannot split the two.
  - agy strips drive letters before it matches a path. So a rule on `C:/x` also covers `D:/x`.
  - A path in a rule is a real path. The engine turns a `subst` drive such as `W:` into its target folder.
  - agy runs each command in PowerShell 7 and loads the user's PowerShell profile. The profile's output lands in every command output.
  - So a `Bash` rule must name a command that PowerShell 7 can run. PowerShell shows no output and no exit code for a `.sh` file.
  - A `Bash(x)` allow rule allows exactly `x`. A `*` or a trailing `:*` allows arguments without chain, pipe, redirect, substitution or line break characters.
  - A `*` in a `Bash` deny rule matches any arguments, so the deny covers every form of the command.
  - A plain `Read` rule, without a path, also allows `Get-ChildItem`, `Get-Content` and `Select-String`. agy has no list or search tool.
  - These three commands take file arguments only, with forward slashes. A provider drive such as `Env:` or `HKLM:` and a network path do not match.
  - `Select-String` also takes `-Pattern '<text>'` as its first argument. The text holds any character except a quote, a backtick and a line break.
  - A `Read` deny rule with a path removes those three commands, because agy cannot tie a command to a path.
  - The engine removes every API key variable. It also removes each variable that starts with `AGY`, `ANTIGRAVITY`, `GOOGLE_GEMINI` or `GOOGLE_CLOUD`.
  - So agy uses its stored login.
  - A signed-out agy opens a sign-in page in the browser. So the check may start no process, and no page opens.
  - The signed-out check ends after 60 seconds. The job then waits for a login. Sign in with `agy login`.
  - So give each antigravity role a time limit of two minutes or more. A limit of one minute ends the check first, and the job fails.
  - Start the engine from a local session. Over SSH, agy ignores the stored login.
  - agy keeps every conversation on disk in `~/.gemini/antigravity-cli/`. Many runs fill that folder, so run `agy conversations clean` now and then.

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
Copy-Item SoftwareFactory.slnx, nuget.config, comment-baseline.json, src, tests, clients, agents, scripts -Destination $work -Recurse -Force
dotnet test "$work/SoftwareFactory.slnx" --artifacts-path "$work/artifacts"
```

Add `--filter "Category!=Slow"` to that command for the fast set. Delete your folder when the run ends. A client may keep its own script tests; see that client's folder.

## License

The MIT license covers this project. See [LICENSE](LICENSE).
