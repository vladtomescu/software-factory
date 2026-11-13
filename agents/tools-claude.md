# Claude tool note

The engine puts each part below where a role prompt names it as `{tools:<part>}`. Each part is one line.

## shell

You use only the Bash tool for shell commands. You never use the PowerShell tool, because its allow rules match only exact commands.

## shell-call

Each Bash call runs one command, with forward slashes in its paths. Use no `cd`, `&&`, `;` or pipe, because the allow-list checks a command from its start.

## missing-file

Only a failed Read proves that a file is missing: a search that finds nothing proves nothing.

## image

Open each image path it lists with the Read tool, and treat what the image shows as part of that feedback.

## edit

The Edit tool keeps each file's line endings, also CRLF, and its `old_string` can span several lines.
