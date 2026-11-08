'use strict';

// The panel page. A link in the top row sets the page address to #panel/<name>, and this file shows that panel in place of the board.
// The text of a panel's file goes in as text nodes, never as markup, because an agent wrote it. Headings, lists and code blocks get plain formatting built from elements.
(() => {
  const POLL_MILLISECONDS = 3000;
  const HASH_PREFIX = '#panel/';
  const HEADING = /^(#{1,6})\s+(.*)$/;
  const LIST_ITEM = /^(\s*)(?:[-*]|(\d+)[.)])\s+(.*)$/;
  const FENCE = /^\s*```/;

  const { element, post } = window.board;

  let view = null;
  let panelName = null;
  let pollTimer = null;
  let loadNumber = 0;
  let lastSignature = null;
  let actionError = null;

  function hashPanelName() {
    if (!location.hash.startsWith(HASH_PREFIX)) return null;
    try {
      return decodeURIComponent(location.hash.slice(HASH_PREFIX.length)) || null;
    } catch {
      return null;
    }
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

  /** Turns the file's lines into elements. Every piece of text goes in through textContent. Each top heading opens its own section. */
  function formatText(text) {
    const root = element('div', 'panel-text');
    const lines = text.replace(/\r\n?/g, '\n').split('\n');
    const topLevel = sectionLevel(lines);
    let target = root;
    let paragraph = [];
    // The lists still open, from the outermost to the innermost. An item's indentation picks its list, so a sub-item never ends the list above it.
    let lists = [];
    let code = null;

    const closeParagraph = () => {
      if (paragraph.length > 0) target.append(element('p', '', paragraph.join(' ')));
      paragraph = [];
    };
    const closeLists = () => { lists = []; };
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
      open.item = element('li', '', itemText);
      open.node.append(open.item);
    };

    for (const line of lines) {
      if (code) {
        if (FENCE.test(line)) {
          target.append(code);
          code = null;
        } else {
          code.textContent += (code.textContent ? '\n' : '') + line;
        }
        continue;
      }
      if (FENCE.test(line)) {
        closeParagraph();
        closeLists();
        code = element('pre', 'panel-code');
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
        target.append(element(`h${Math.min(heading[1].length + 1, 4)}`, 'panel-heading', heading[2]));
      } else if (item) {
        addItem(item[1].replace(/\t/g, '    ').length, item[2] === undefined ? 'ul' : 'ol', Number(item[2]), item[3]);
      } else if (line.trim() === '') {
        closeParagraph();
      } else {
        closeLists();
        paragraph.push(line.trim());
      }
    }
    if (code) target.append(code);
    closeParagraph();
    return root;
  }

  function fileFact(data) {
    if (!data.fileDate) return 'No file yet.';
    return data.isToday ? `File of ${data.fileDate}, today.` : `File of ${data.fileDate}. No file for today yet.`;
  }

  /** One line about the last finished run. A failed run's reason shows in the alert above it. */
  function lastRunFact(run) {
    const result = run.result !== 'Succeeded'
      ? 'failed and wrote no file'
      : run.wroteFile ? 'wrote the file' : 'wrote no file';
    const parts = [`Last run ${new Date(run.finishedAt).toLocaleString()}: ${result}.`];
    if (run.result === 'Succeeded' && run.reason) parts.push(run.reason);
    parts.push(`Denied calls: ${run.deniedCalls}.`);
    if (run.durationMilliseconds > 0) parts.push(`Took ${Math.round(run.durationMilliseconds / 1000)} s, $${run.estimatedCostUsd.toFixed(2)} at list price.`);
    return parts.join(' ');
  }

  async function runAgain(button) {
    actionError = null;
    button.disabled = true;
    try {
      await post(`/api/panels/${encodeURIComponent(panelName)}/run`);
    } catch (error) {
      actionError = error.message;
    }
    await load();
  }

  function renderMissing(message) {
    const back = element('a', 'job-link', 'Back to the board');
    back.href = '#';
    view.replaceChildren(element('p', 'panel-alert', message), back);
  }

  function render(data) {
    const run = element('button', 'button panel-run', 'Run again');
    run.type = 'button';
    run.disabled = data.isRunning;
    run.addEventListener('click', () => runAgain(run));

    const facts = element('p', 'panel-facts');
    facts.append(element('span', '', fileFact(data)));
    if (data.isRunning) facts.append(element('span', 'panel-running', 'Running now'));

    const head = element('div', 'panel-head');
    head.append(element('h2', 'panel-title', data.title), facts, run);

    const nodes = [head];
    const problem = actionError ?? data.problem;
    if (problem) nodes.push(element('p', 'panel-alert', problem));
    if (data.lastRun) nodes.push(element('p', 'panel-note panel-record', lastRunFact(data.lastRun)));
    if (data.problem && data.fileDate) nodes.push(element('p', 'panel-note', `The text below is the last good file, of ${data.fileDate}.`));
    nodes.push(data.text === null || data.text === undefined
      ? element('p', 'panel-note', data.isRunning ? 'The first run is still writing the file.' : 'The panel has no file yet. Use Run again to make one.')
      : formatText(data.text));
    view.replaceChildren(...nodes);
  }

  async function load() {
    const number = ++loadNumber;
    const name = panelName;
    if (name === null) return;
    const response = await fetch(`/api/panels/${encodeURIComponent(name)}`, { cache: 'no-store' });
    if (number !== loadNumber || name !== panelName) return;
    if (response.status === 404) {
      lastSignature = null;
      renderMissing(`The board has no panel named ${name}.`);
      return;
    }
    if (!response.ok) throw new Error(`Status ${response.status}`);
    const text = await response.text();
    const signature = text + (actionError ?? '');
    if (signature === lastSignature) return;
    lastSignature = signature;
    render(JSON.parse(text));
  }

  async function poll() {
    try {
      await load();
    } catch {
      // The board's own poll shows the banner when the engine is gone, and the page keeps the last known state.
    }
    if (panelName !== null) pollTimer = setTimeout(poll, POLL_MILLISECONDS);
  }

  /** job.js runs first on every address change and shows or hides the board and the job view. A panel address then hides the board here. */
  function onAddressChange() {
    clearTimeout(pollTimer);
    loadNumber++;
    panelName = hashPanelName();
    lastSignature = null;
    actionError = null;
    view.hidden = panelName === null;
    view.replaceChildren();
    if (panelName !== null) {
      document.body.classList.add('in-job');
      document.querySelector('main').hidden = true;
      window.scrollTo(0, 0);
      poll();
    }
  }

  function addStyles() {
    const style = document.createElement('style');
    style.textContent = `
      .panel-view { padding: 0 20px 48px; }
      .panel-head { display: flex; flex-wrap: wrap; align-items: center; gap: 10px 24px; max-width: 900px; margin-bottom: 26px; }
      .panel-view .panel-title { flex: 1 1 100%; font: 600 36px/1.14 var(--display); overflow-wrap: anywhere; text-wrap: balance; }
      .panel-facts { display: flex; flex-wrap: wrap; gap: 2px 18px; color: var(--dust); font-size: 15px; }
      .panel-running { color: var(--accent); font-weight: 600; }
      .panel-alert { max-width: 74ch; margin-bottom: 14px; padding: 10px 14px; border-left: 4px solid var(--alarm); border-radius: 4px; background: var(--alarm-floor); color: var(--alarm); font-weight: 600; overflow-wrap: anywhere; white-space: pre-wrap; }
      .panel-view .panel-note { max-width: 74ch; margin-bottom: 14px; color: var(--dust); overflow-wrap: anywhere; }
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
      .panel-heading { font: 600 22px/1.25 var(--display); overflow-wrap: anywhere; }
      h2.panel-heading { font-size: 26px; }
      .panel-section > .panel-heading:first-child { font-size: 22px; }
      .panel-code { margin-bottom: 0; padding: 8px 10px; border-radius: 6px; background: var(--night); font: 13px/1.5 var(--code); white-space: pre-wrap; overflow-wrap: anywhere; }

      @media (max-width: 900px) {
        .panel-view { padding: 0 16px 40px; }
        .panel-view .panel-title { font-size: 28px; line-height: 1.16; }
      }
    `;
    document.head.append(style);
  }

  addStyles();
  view = element('section', 'panel-view');
  view.id = 'panel-view';
  view.hidden = true;
  document.querySelector('main').after(view);
  window.addEventListener('hashchange', onAddressChange);
  onAddressChange();
})();
