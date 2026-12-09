# 0007. Paths, git output and encodings

Governs: `src/Factory.Engine/Board/BoardApi.cs`, `src/Factory.Engine/Board/DiffReader.cs`, `src/Factory.Engine/Orchestration/WorktreeFingerprint.cs`, `src/Factory.Engine/Runs/RolePrompt.cs`, `src/Factory.Engine/Clients/ClientConfig.cs`, `src/Factory.Engine/Runs/OpenCodeRunner.cs`, `tests/Factory.Engine.Tests/ClientScriptsTests.cs`

## Context

The engine reads paths from routes, from git and from the client config.
Git output and .NET file reads differ in small ways.
Each runner maps the Claude permission rules to its own tool names.

## Decision

`BoardApi.TryResolveFile` decodes the route name once, with `Uri.UnescapeDataString`.
Kestrel keeps an encoded slash as it is.
The engine therefore checks the name once, in its final form.
`DiffReader` shows a new folder that is a repo of its own by its name.
Git gives no file diff for such a folder.
`WorktreeFingerprint` asks git for the index path with `rev-parse --git-path index`.
A job's worktree is a linked worktree, so its index lives in the git folder of the main repo.
`RolePrompt` reads a file at a commit with `ls-tree` and `cat-file`.
A `ls-tree` entry reads `<mode> <type> <object>\t<name>`.
No entry, or a folder of that name, means no file.
`RolePrompt` trims a byte order mark from the `cat-file` output.
`File.ReadAllText` drops a byte order mark, and git output keeps it.
The project paths in the client config ignore case, as the tracker's paths do.
`OpenCodeRunner` maps a plain Claude `Read` rule to `read`, `glob`, `grep` and `external_directory` on every path.
A plain Claude `Read` reads any path, also the job folder outside the worktree, and it searches.
The encoding contract test writes the byte `0xE9`.
That byte is "é" in a single-byte code page and invalid in UTF-8.

## Consequences

A route name with an encoded slash cannot escape the job folder.
The fingerprint works for linked worktrees.
A role prompt read from git matches a role prompt read from disk.
Two project paths that differ only in case count as the same project.
