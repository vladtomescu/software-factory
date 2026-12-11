# Software Factory

Software Factory is a local engine that turns tickets into reviewed code changes with headless agent runs. One instance serves one client folder.

## Commands

- Run: `dotnet run --project src/Factory.Engine -- --client <client folder>`
- Test, fast set: `dotnet test SoftwareFactory.slnx --filter "Category!=Slow"`
- Test, full suite: `dotnet test SoftwareFactory.slnx`

## Testing rules

- Run the fast set while you work. Run the full suite once before each commit.
- Never run tests in this folder while a board runs from it. The test build collides with the board's build output.
- In that case, test from a copy in `W:\Temp\<project>-<task>\`. The README section "Run the tests" gives the commands.
- Implement agents and task verify agents of a structured workflow run only the tests of the classes they changed.
- Write no code comments. `CommentBaselineTests` fails when a file gains one. XML doc comments and JSDoc blocks do not count.
- Say the reason in the code, or record the decision in `docs/adr/`.

## Layout

- `src/Factory.Engine/`: the engine and the board.
- `tests/`: the tests and the Claude stub.
- `agents/`: the role prompts the engine gives to its headless agents. They are product files, not instructions for you.
- `clients/textfile/`: a complete working client, and the starting point for a new one.
- `scripts/`: the job-time report.
- `docs/adr/`: the decision records. Each record names the files it governs. Read the record of a file before you change that file.

`README.md` is the full reference.
