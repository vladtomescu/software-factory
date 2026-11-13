# OpenCode tool note

The engine puts each part below where a role prompt names it as `{tools:<part>}`. Each part is one line.

## shell

You use the shell tool for shell commands. Your other tools are read, glob, grep, write and edit, as far as your rules allow them.

## shell-call

Each shell call runs one command, with forward slashes in its paths. Use no `cd`, `&&`, `;` or pipe, because the rules check a command from its start.

## missing-file

Only a failed read proves that a file is missing: a glob or grep that finds nothing proves nothing.

## image

Open each image path it lists with the read tool, and treat what the image shows as part of that feedback.

## edit

Read a file before you change it, and give the edit tool its old text exactly as the file holds it, including line endings.
