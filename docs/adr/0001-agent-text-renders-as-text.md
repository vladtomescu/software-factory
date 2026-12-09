# 0001. Agent text renders as text, never as markup

Governs: `src/Factory.Engine/wwwroot/job.js`, `src/Factory.Engine/wwwroot/panel.js`, `src/Factory.Engine/wwwroot/text.js`

## Context

The board shows text that agents and ticket authors wrote.
The job view shows the files of a job.
A panel page shows the file that a panel run wrote.
`text.js` formats panel files and the questions that agents ask.
The engine does not control any of this text.

## Decision

The page puts every piece of agent or ticket text in through `textContent` or as text nodes.
The page never inserts such text as markup.
`text.js` builds headings, lists and code blocks from plain elements.
Inline code longer than 60 characters reads as a command.
`text.js` therefore gives such code its own block.
`text.js` keeps a stack of open lists, from the outermost to the innermost.
The indentation of an item picks its list.
A sub-item therefore never ends the list above it.

## Consequences

Text from an agent or a ticket cannot run script or change the page.
The page shows only plain formatting for that text.
A long command always sits in its own block.
