# Antigravity tool note

The engine puts each part below where a role prompt names it as `{tools:<part>}`. Each part is one line.

## shell

You run shell commands only with the run_command tool, which runs them in PowerShell 7. Only a plain `Read` rule, without a path, lets you run `Get-ChildItem`, `Get-Content` and `Select-String`. Their arguments may name files only, with forward slashes. Their paths may use `*`, `?` and `[ ]` as wildcards. `Select-String` also takes `-Pattern '<text>'` as its first argument, with no quote or backtick in the text. A `Read` deny rule with a path takes these three commands away.

## shell-call

Each run_command call runs one command, with forward slashes in its paths. Use no `cd`, `&&`, `;`, pipe, redirect, `$`, parentheses or braces. Only the quoted text after `-Pattern` may hold them. A call outside your rules ends the run at once, so never try one.

## missing-file

Only a failed read_file of the exact path proves that a file is missing. A search that finds nothing proves nothing.

## image

Open each image path it lists with the read_file tool. Treat what the image shows as part of that feedback.

## edit

You change files only with the edit_file and write_file tools, never through a shell command.
