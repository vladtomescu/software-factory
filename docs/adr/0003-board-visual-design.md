# 0003. Board visual design

Governs: `src/Factory.Engine/wwwroot/index.html`, `src/Factory.Engine/wwwroot/job.js`

## Context

The board page stays open all day.
The reader must see at once which jobs wait on him.
The cards hold links and buttons inside a card that opens the job.

## Decision

The page uses neutral dark greys.
The clay accent (`--accent`, `#d97757`) always means "this waits on you".
Quiet states use a thin outline and no fill.
This rule covers the paused queue tag, the project tag and the chosen backlog tab.
The chosen backlog tab carries a thin underline, never a fill.
A stretched `::after` layer on the card title link makes the whole card open the job.
Every other control on a card sits above that layer.
A merged job item has `position: relative`, because its card title link needs a positioned box for that layer.
The You station gets a thin frame while a job waits there.
Its 1px border plus 7px padding equal the 8px padding of the other stations.
The You station therefore keeps the same width.
Its top border lies on the rail.
On a narrow screen, what waits on the reader comes first.
Empty stations then shrink to one row.
In the job view, the accordion text lies on the floor itself.
The decision panel is then the only raised element.
A command block wraps its text, so it never scrolls the page sideways.
The decision panel moves its bottom padding to its last part.
The Post row must reach the bottom edge to stick there.

## Consequences

A new element that waits on the reader uses the clay accent.
A new quiet state uses an outline, not a fill.
A new control on a card must sit above the card link layer.
A change to the station padding needs the same change in the You station frame.
