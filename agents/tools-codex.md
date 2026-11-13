# Codex tool note

The engine puts each part below where a role prompt names it as `{tools:<part>}`. Each part is one line.

## shell

You run shell commands only with the shell tool, which runs them in PowerShell 7; its sandbox lets you write only inside the worktree and the job folder. A `Read` rule in your allow list lets you read with the shell (`Get-Content`, `Get-ChildItem`, `Select-String`), and the `Bash(...)` rules list your other commands.

## shell-call

Each shell call runs one command, with forward slashes in its paths. Use no `cd`, `&&`, `;` or pipe, so each command shows on its own in the job's log.

## missing-file

Only a failed read of the exact path, for example `Get-Content -LiteralPath <path>`, proves that a file is missing: a search that finds nothing proves nothing.

## image

Open each image path it lists with the view_image tool, and treat what the image shows as part of that feedback.

## edit

You change files only with the apply_patch tool, never through a shell command, and one hunk can span several lines.
