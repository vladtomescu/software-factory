# 0002. Board page state and failure handling

Governs: `src/Factory.Engine/wwwroot/index.html`, `src/Factory.Engine/wwwroot/job.js`, `src/Factory.Engine/wwwroot/panel.js`, `src/Factory.Engine/Program.cs`

## Context

The board page stays open all day.
The browser may refuse its local storage.
The engine may stop or restart while the page is open.
The engine writes `runs.jsonl` while the page reads it.
The engine closes a feedback request whose body is too large.

## Decision

The engine serves the board files with `Cache-Control: no-cache`.
The browser therefore asks for a newer script after each engine restart.
The page keeps its choices in local storage when the browser allows it.
These choices are the open parts of the job view, the backlog tab and the project filter.
When the browser refuses the storage, the page keeps the choice in memory until it reloads.
The job view skips a `runs.jsonl` line that does not parse.
The engine is writing that line at that moment, and the next read gets it whole.
The job view and the panel page ignore a failed poll.
The board's own poll shows the banner when the engine is gone.
The page keeps the last known state meanwhile.
The job view copies the engine's feedback limits: 10 images and 10 MB per image.
The page refuses a paste above these limits itself.

## Consequences

A page left open runs the current script after an engine restart.
A browser without storage still works, but forgets its choices on reload.
One banner reports a lost engine, and no view shows its own error for it.
A change to `DeliveryService.MaxFeedbackImages` or `MaxFeedbackImageBytes` needs the same change in `job.js`.
