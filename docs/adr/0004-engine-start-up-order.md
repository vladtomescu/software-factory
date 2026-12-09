# 0004. Engine start-up order

Governs: `src/Factory.Engine/Program.cs`, `tests/Factory.Engine.Tests/BoardApiTests.cs`, `tests/Factory.Engine.Tests/RefreshTests.cs`

## Context

One engine instance serves one client.
A second instance of the same client must not touch a job.
The board files ship next to the program.
The engine can start from any current folder.

## Decision

The program sets `WebRootPath` to the `wwwroot` folder next to the program.
The content root stays the current folder.
The program registers `FactoryHost` and `PanelService` as plain singletons, not as hosted services.
The program takes the port first, with `app.StartAsync`.
A second instance of a client fails there, before it can touch a job.
The program then starts the factory loop itself.
Next, every panel without a file for today gets one run.
A test passes `--no-panel-start` to keep its panel runs its own.
`BuildRunner` ends with a default arm that throws `ClientConfigException`.
`ClientConfig.Runners` lists the runner names a client can use.
The default arm guards a name added there but not in `BuildRunner`.

## Consequences

The board loads from the program folder, wherever the engine starts.
A port conflict stops the engine before any job work.
Tests wait until `FactoryHost.ExecuteTask` exists before they stop the engine.
A stop before that point would miss the loop.
A test that checks the panel start waits after the factory returns.
The panel start is the program's next step after the factory loop starts.
`RefreshTests` create the jobs before the engine starts.
The first pass then reads them, and every later read comes from a Refresh.
`RefreshTests` wait until the reads of the first pass end before a test takes its baseline.
