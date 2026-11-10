'use strict';

// Shared formatting for agent-written text: panel files and the questions agents ask him.
// Every piece of text goes in through textContent, never as markup.
(() => {
  const HEADING = /^(#{1,6})\s+(.*)$/;
  const LIST_ITEM = /^(\s*)(?:[-*]|(\d+)[.)])\s+(.*)$/;
  const FENCE = /^\s*```/;

  const { element } = window.board;

  // Inline code longer than this reads as a command, so it gets its own block.
  const LONG_CODE_CHARACTERS = 60;

  function plainCode(code) {
    return element('pre', 'panel-code', code);
  }

  /** Text with `backtick` spans as code elements. A long span is a command and shows as a block. */
  function inlineNodes(text) {
    return text.split('`').map((part, index) => {
      if (index % 2 === 0 || !part) return document.createTextNode(part);
      return element('code', part.length > LONG_CODE_CHARACTERS ? 'command' : 'inline-code', part);
    });
  }

  /** A paragraph whose long code spans leave the paragraph as blocks from renderCode, so a command always sits in its own block. */
  function paragraphNodes(text, renderCode) {
    const nodes = [];
    let paragraph = element('p');
    const closeParagraph = () => {
      if (paragraph.textContent.trim()) nodes.push(paragraph);
      paragraph = element('p');
    };
    text.split('`').forEach((part, index) => {
      if (index % 2 === 1 && part.length > LONG_CODE_CHARACTERS) {
        closeParagraph();
        nodes.push(renderCode(part));
      } else {
        paragraph.append(...inlineNodes(index % 2 === 1 ? `\`${part}\`` : part));
      }
    });
    closeParagraph();
    return nodes;
  }

  /** The heading level that starts a section: the highest level used more than once. A lone heading above it is the file's title. */
  function sectionLevel(lines) {
    const counts = new Map();
    let inCode = false;
    for (const line of lines) {
      if (FENCE.test(line)) inCode = !inCode;
      const heading = inCode ? null : HEADING.exec(line);
      if (heading) counts.set(heading[1].length, (counts.get(heading[1].length) ?? 0) + 1);
    }
    const levels = [...counts.keys()].sort((first, second) => first - second);
    return levels.find(level => counts.get(level) > 1) ?? levels[0] ?? 0;
  }

  /** Turns the text's lines into elements. Each top heading opens its own section. A code fence becomes what renderCode returns for the code's text. */
  function formatText(text, renderCode = plainCode) {
    const root = element('div', 'panel-text');
    const lines = text.replace(/\r\n?/g, '\n').split('\n');
    const topLevel = sectionLevel(lines);
    let target = root;
    let paragraph = [];
    // The lists still open, from the outermost to the innermost. An item's indentation picks its list, so a sub-item never ends the list above it.
    let lists = [];
    let code = null;

    const closeParagraph = () => {
      if (paragraph.length > 0) target.append(...paragraphNodes(paragraph.join(' '), renderCode));
      paragraph = [];
    };
    const closeLists = () => { lists = []; };
    const closeCode = () => {
      target.append(renderCode(code.join('\n')));
      code = null;
    };
    const addItem = (indent, kind, number, itemText) => {
      closeParagraph();
      while (lists.length > 0 && lists.at(-1).indent > indent) lists.pop();
      if (lists.length > 0 && lists.at(-1).indent === indent && lists.at(-1).node.tagName.toLowerCase() !== kind) lists.pop();
      if (lists.length === 0 || lists.at(-1).indent < indent) {
        const node = element(kind);
        if (number > 1) node.start = number;
        (lists.length > 0 ? lists.at(-1).item : target).append(node);
        lists.push({ indent, node, item: null });
      }
      const open = lists.at(-1);
      open.item = element('li');
      open.item.append(...inlineNodes(itemText));
      open.node.append(open.item);
    };

    for (const line of lines) {
      if (code) {
        if (FENCE.test(line)) closeCode();
        else code.push(line);
        continue;
      }
      if (FENCE.test(line)) {
        closeParagraph();
        closeLists();
        code = [];
        continue;
      }
      const heading = HEADING.exec(line);
      const item = LIST_ITEM.exec(line);
      if (heading) {
        closeParagraph();
        closeLists();
        if (heading[1].length === topLevel) {
          target = element('section', 'panel-section');
          root.append(target);
        }
        const title = element(`h${Math.min(heading[1].length + 1, 4)}`, 'panel-heading');
        title.append(...inlineNodes(heading[2]));
        target.append(title);
      } else if (item) {
        addItem(item[1].replace(/\t/g, '    ').length, item[2] === undefined ? 'ul' : 'ol', Number(item[2]), item[3]);
      } else if (line.trim() === '') {
        closeParagraph();
      } else {
        closeLists();
        paragraph.push(line.trim());
      }
    }
    if (code) closeCode();
    closeParagraph();
    return root;
  }

  const style = document.createElement('style');
  style.textContent = `
      .panel-text > * + *, .panel-section > * + * { margin-top: 12px; }
      .panel-text > * + .panel-section { margin-top: 16px; }
      .panel-section { padding: 16px 18px 18px; border: 1px solid var(--line); border-radius: 10px; background: var(--floor); }
      .panel-text p, .panel-text li { overflow-wrap: anywhere; }
      .panel-text ul, .panel-text ol { padding-left: 22px; }
      .panel-text ul { list-style: disc; }
      .panel-text ol { list-style: decimal; }
      .panel-text li + li { margin-top: 6px; }
      .panel-text li > ul, .panel-text li > ol { margin-top: 6px; }
      .panel-text ul ul { list-style: circle; }
      .panel-heading { margin: 0; font: 600 22px/1.25 var(--display); overflow-wrap: anywhere; }
      h2.panel-heading { font-size: 26px; }
      .panel-section > .panel-heading:first-child { font-size: 18px; }
      .inline-code { padding: 1px 5px; border: 1px solid var(--line); border-radius: 4px; background: var(--night); }
      .panel-code { margin-bottom: 0; padding: 8px 10px; border-radius: 6px; background: var(--night); font: 13px/1.5 var(--code); white-space: pre-wrap; overflow-wrap: anywhere; }
  `;
  document.head.append(style);

  window.boardText = { formatText, inlineNodes };
})();
