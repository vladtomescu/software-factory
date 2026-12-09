# 0005. Ignored file and process errors

Governs: `src/Factory.Engine/Board/BoardApi.cs`, `src/Factory.Engine/Board/JobFactsReader.cs`, `src/Factory.Engine/Board/PanelService.cs`, `src/Factory.Engine/Orchestration/FactoryHost.cs`, `src/Factory.Engine/Processes/ChildProcess.cs`, `src/Factory.Engine/Runs/AntigravityRunner.cs`, `src/Factory.Engine/Runs/ClaudeRunner.cs`

## Context

The engine reads and writes files that other runs write at the same time.
The engine also kills child processes and reads their pipes.
Some of these steps fail in ways that do no harm.
The code catches these exceptions and does nothing with them.

## Decision

The engine ignores each of the following errors, for the reason given.
`BoardApi` ignores an `IOException` while it reads a panel file.
The run moves its file in at that moment, and the next poll reads it.
`JobFactsReader` skips a JSON line that does not parse.
A crash can cut a line short, and such a line counts as nothing.
`PanelService.StartMissing` ignores an `InvalidOperationException` from `StartRun`.
A run that is going already makes the file.
`PanelService.ReadRecord` returns no record when the record file is unreadable.
That only hides the last run, and the next run writes a new record.
`PanelService.WriteRecord` deletes its staging file when the write fails.
The board still shows the record from memory until the engine restarts.
`PanelService.DeleteQuietly` ignores a failed delete.
The next run replaces a staging file left behind.
`FactoryHost.GuardAsync` ignores the cancellation when the engine stops.
The job then stays at its station.
`ChildProcess.Kill` ignores the errors of `Process.Kill`.
The process is gone or Windows refuses, and the wait after the kill stays bounded either way.
`ChildProcess` ignores an `IOException` or `ObjectDisposedException` while it copies a pipe.
The run returned and closed the pipe while the read still waited.
`AntigravityRunner.DeleteStartFolderAsync` tries a failed delete of the start folder again.
It then reports the folder and never fails the run.
Each run starts in a new folder, so a folder left in the temp folder shapes no later run.
`ClaudeRunner.DeleteQuietly` ignores a failed delete of the prompt file.
A prompt file left behind in the job folder does no harm.

## Consequences

These errors never stop a job or a panel.
A file or folder can stay behind after such an error.
A new empty catch block needs its reason in this record.
