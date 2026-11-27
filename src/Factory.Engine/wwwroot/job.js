'use strict';

// The job view. A card's link sets the page address to #job/<id>, and this file shows that job in place of the board.
// All text from a job's files goes in as text, never as markup, because agents and ticket authors wrote it.
(() => {
  const POLL_MILLISECONDS = 3000;
  const HASH_PREFIX = '#job/';
  const TICKET_FILE = 'ticket.md';
  const COPY_CONFIRM_MILLISECONDS = 2000;
  const SVG_NAMESPACE = 'http://www.w3.org/2000/svg';
  const SUMMARY_FILE = 'summary.md';
  const FEEDBACK_FILE = 'feedback.md';
  const BUILD_FILE = 'build.md';
  const FEEDBACK_IMAGES_FOLDER = 'feedback-images';
  const FEEDBACK_HEADING = /^## Feedback at (.+)$/;
  const ANSWER_HEADING = /^### Feedback at (.+)$/;
  const ROUND_FILE = /^round-(\d+)\/(.+)$/;
  const REVIEW_FILE = /^review-(.+)\.md$/;
  const IMAGE_FILE = /\.(png|jpe?g|gif|webp)$/i;
  const RESULT_WORD = /^[`*\s]*(READY|QUESTION|BLOCKED|ENVIRONMENT|passed|gaps_found|runtime-unverified|COMMAND:.*)[`*\s]*$/;
  const CRITERION = /^\s*(\d+)[.)]\s+(.*)$/;
  const CRITERION_STATUS = /^(.*):\s*[`*]*(proven|failed|unverified)[`*.]*(?:\s*\((.*)\))?\s*$/i;
  const LIST_LINE = /^\s*[-*]\s+(.*)$/;
  const QUOTE_PREFIX = /^> ?/;
  const WEB_SCHEME = /^https?:\/\//;
  const NONE_WRITTEN = /^none\.?$/i;
  const DELIVERY_FIELDS = ['commitMessage', 'changeTitle', 'changeDescription'];
  const LONG_DIFF_LINES = 2000;
  const OPEN_STATE_STORE = 'factory-board-open-parts';

  // The engine's limits. The engine closes a body too large for these, so the page refuses such a paste itself.
  const MAX_IMAGES = 10;
  const MAX_IMAGE_BYTES = 10 * 1024 * 1024;

  const { element, post, clientWords, capitalize, isWebAddress, waitsOnReader, waitsForMerge, isWorking, stationLabel, jobNumbers } = window.board;

  const drafts = new Map();
  const imageDrafts = new Map();
  const openState = readOpenState();
  const fileTexts = new Map();
  const cardProofs = new Map();

  let viewedJobId = null;
  let lastSignature = null;
  let lastData = null;
  let viewError = null;
  let loadNumber = 0;
  let diffNumber = 0;
  let pollTimer = null;
  let view = null;
  let diffHolder = null;

  function names() {
    return window.board.state.displayNames;
  }

  function jobPath(jobId, rest = '') {
    return `/api/jobs/${encodeURIComponent(jobId)}${rest}`;
  }

  function filePath(jobId, name) {
    return jobPath(jobId, `/files/${name.split('/').map(encodeURIComponent).join('/')}`);
  }

  // Which parts stay open. The browser may refuse its storage, and the parts then keep their state only until the page reloads.

  function readOpenState() {
    try {
      return new Map(JSON.parse(localStorage.getItem(OPEN_STATE_STORE)) ?? []);
    } catch {
      return new Map();
    }
  }

  function rememberOpenState(key, isOpen) {
    openState.set(key, isOpen);
    try {
      localStorage.setItem(OPEN_STATE_STORE, JSON.stringify([...openState]));
    } catch {
      // The choice still holds in memory.
    }
  }

  // Reading the job's files

  async function readFileTexts(jobId, files) {
    const texts = new Map();
    await Promise.all(files.map(async file => {
      const key = `${jobId}/${file.name}/${file.size}/${file.writtenAt}`;
      if (!fileTexts.has(key)) {
        const response = await fetch(filePath(jobId, file.name), { cache: 'no-store' });
        if (!response.ok) return;
        fileTexts.set(key, await response.text());
      }
      texts.set(file.name, fileTexts.get(key));
    }));
    return texts;
  }

  async function readDiff(jobId) {
    const response = await fetch(jobPath(jobId, '/diff'), { cache: 'no-store' });
    const reply = await response.json().catch(() => null);
    return response.ok ? reply : { problem: reply?.error ?? `The engine answered with status ${response.status}.` };
  }

  /** The newest round folder. An older budget's rounds sit below a feedback or retry folder, so this rule never finds them. */
  function latestRound(files) {
    const rounds = files.map(file => ROUND_FILE.exec(file.name)).filter(Boolean).map(match => Number(match[1]));
    return rounds.length === 0 ? null : Math.max(...rounds);
  }

  function roundFiles(files, round) {
    return files
      .map(file => ({ file, match: ROUND_FILE.exec(file.name) }))
      .filter(entry => entry.match && Number(entry.match[1]) === round)
      .map(entry => ({ name: entry.file.name, base: entry.match[2] }));
  }

  function verifyFileName(round) {
    return round === null ? null : `round-${round}/verify.md`;
  }

  // Reading the agents' text

  function withoutResultWord(lines) {
    const kept = [...lines];
    while (kept.length > 0 && kept.at(-1).trim() === '') kept.pop();
    if (kept.length > 0 && RESULT_WORD.test(kept.at(-1))) kept.pop();
    return kept;
  }

  /** The text under a "## heading", or null when the file has no such heading. */
  function sectionOf(text, heading) {
    if (!text) return null;
    const lines = text.replace(/\r\n/g, '\n').split('\n');
    const start = lines.findIndex(line => line.trim().toLowerCase() === `## ${heading.toLowerCase()}`);
    if (start < 0) return null;
    const next = lines.findIndex((line, index) => index > start && line.startsWith('## '));
    return withoutResultWord(lines.slice(start + 1, next < 0 ? lines.length : next)).join('\n').trim();
  }

  function isWrittenOut(text) {
    return Boolean(text) && !NONE_WRITTEN.test(text.trim());
  }

  function parseCriteria(text) {
    const items = [];
    for (const line of (text ?? '').split('\n')) {
      const numbered = CRITERION.exec(line);
      if (numbered) {
        const status = CRITERION_STATUS.exec(numbered[2]);
        items.push({
          number: numbered[1],
          text: status ? status[1].trim() : numbered[2].trim(),
          status: status ? status[2].toLowerCase() : null,
          evidence: status?.[3] ? [capitalize(status[3].trim())] : [],
        });
      } else if (items.length > 0 && line.trim()) {
        items.at(-1).evidence.push(line.trim().replace(/^[-*]\s+/, ''));
      }
    }
    return items;
  }

  function criteriaOf(verifyText, summaryText) {
    return parseCriteria(sectionOf(verifyText, 'Criteria') ?? sectionOf(summaryText, 'Criteria'));
  }

  function lastLine(text) {
    return (text ?? '').split('\n').map(line => line.replace(/[`*\s]/g, '')).filter(Boolean).at(-1) ?? null;
  }

  function firstLine(text) {
    return (text ?? '').split('\n').map(line => line.replace(/[`*]/g, '').trim()).find(Boolean) ?? '';
  }

  function textAfterFirstLine(text) {
    const lines = text.replace(/\r\n/g, '\n').split('\n');
    const first = lines.findIndex(line => line.trim());
    return lines.slice(first + 1).join('\n').trim();
  }

  function parseDelivery(text) {
    try {
      const delivery = JSON.parse(text ?? 'null');
      return DELIVERY_FIELDS.every(field => typeof delivery?.[field] === 'string' && delivery[field].trim()) ? delivery : null;
    } catch {
      return null;
    }
  }

  function parseDeniedRuns(text) {
    const runs = [];
    for (const line of (text ?? '').split('\n')) {
      if (!line.trim()) continue;
      try {
        const run = JSON.parse(line);
        const commands = [...new Set((run.deniedCalls ?? []).map(call => call.command))];
        if (commands.length > 0) runs.push({ agent: run.agent, round: run.round, commands });
      } catch {
        // A line the engine is writing at this moment. The next read has it whole.
      }
    }
    return runs;
  }

  // What has proof

  function countProof(criteria) {
    const proven = criteria.filter(item => item.status === 'proven').length;
    const failed = criteria.filter(item => item.status === 'failed').length;
    return { total: criteria.length, proven, failed, unverified: criteria.length - proven - failed };
  }

  function criteriaWord(count) {
    return count === 1 ? 'criterion' : 'criteria';
  }

  function proofText(criteria, saysNoneFailed) {
    const { total, proven, failed, unverified } = countProof(criteria);
    const parts = [`${proven} of ${total} ${criteriaWord(total)} proven`];
    if (unverified > 0) parts.push(`${unverified} unverified`);
    if (failed > 0) parts.push(`${failed} failed`);
    else if (saysNoneFailed) parts.push('none failed');
    return parts.join(', ');
  }

  function proofNodes(criteria, saysNoneFailed = false) {
    const cells = element('div', 'proof-cells');
    cells.style.gridTemplateColumns = `repeat(${criteria.length}, 1fr)`;
    cells.setAttribute('role', 'img');
    cells.setAttribute('aria-label', proofText(criteria, saysNoneFailed));
    criteria.forEach(item => cells.append(element('i', item.status === 'proven' || item.status === 'failed' ? item.status : '')));
    return [cells, element('p', 'proof-line', proofText(criteria, saysNoneFailed))];
  }

  function proofNote(criteria) {
    const { total, failed, unverified } = countProof(criteria);
    if (failed > 0) return `${failed} of ${total} ${criteriaWord(total)} failed. Read the evidence before you decide.`;
    if (unverified > 0) return `${unverified} of ${total} ${criteriaWord(total)} ${unverified === 1 ? 'has' : 'have'} no proof. Check them before you post.`;
    return total > 0 ? `All ${total} ${criteriaWord(total)} have proof.` : null;
  }

  async function readCardProof(job) {
    const response = await fetch(jobPath(job.id), { cache: 'no-store' });
    if (!response.ok) throw new Error(`The engine answered with status ${response.status}.`);
    const { files } = await response.json();
    const verifyName = verifyFileName(latestRound(files));
    const texts = await readFileTexts(job.id, files.filter(file => file.name === verifyName || file.name === SUMMARY_FILE));
    return criteriaOf(texts.get(verifyName) ?? null, texts.get(SUMMARY_FILE) ?? null);
  }

  /** The board has no criteria in its state, so this fills each job's slot on its card. A job's text changes only with a new run. */
  async function fillCardProofs(state) {
    await Promise.all(state.jobs.filter(job => job.station === 'You' && !job.parkedFor && !job.isRejected && !job.isKeptLocal).map(async job => {
      const key = `${job.id}/${job.round}/${job.runCount}`;
      if (!cardProofs.has(key)) cardProofs.set(key, await readCardProof(job));
      const criteria = cardProofs.get(key);
      const slot = document.querySelector(`[data-proof-job="${CSS.escape(job.id)}"]`);
      if (slot && criteria.length > 0) slot.replaceChildren(element('p', 'proof-line', proofText(criteria, false)));
    }));
  }

  // Building blocks

  function note(text) {
    return element('p', 'job-note', text);
  }

  function copyIcon() {
    const icon = document.createElementNS(SVG_NAMESPACE, 'svg');
    icon.setAttribute('viewBox', '0 0 16 16');
    icon.setAttribute('aria-hidden', 'true');
    const front = document.createElementNS(SVG_NAMESPACE, 'rect');
    Object.entries({ x: 5.5, y: 5.5, width: 8.5, height: 8.5, rx: 1.5 }).forEach(([name, value]) => front.setAttribute(name, value));
    const back = document.createElementNS(SVG_NAMESPACE, 'path');
    back.setAttribute('d', 'M3.5 10.5H3A1.5 1.5 0 0 1 1.5 9V3A1.5 1.5 0 0 1 3 1.5h6A1.5 1.5 0 0 1 10.5 3v.5');
    icon.append(front, back);
    return icon;
  }

  /** The fallback when the browser refuses the clipboard call. */
  function copyThroughHiddenBox(text) {
    const box = element('textarea', 'copy-box');
    box.value = text;
    box.readOnly = true;
    document.body.append(box);
    box.select();
    try {
      return document.execCommand('copy');
    } catch {
      return false;
    } finally {
      box.remove();
    }
  }

  async function copyText(text) {
    try {
      await navigator.clipboard.writeText(text);
      return true;
    } catch {
      return copyThroughHiddenBox(text);
    }
  }

  /** Marks the block's text for Ctrl+C when both copy ways fail. */
  function selectContents(node) {
    const range = document.createRange();
    range.selectNodeContents(node);
    const selection = window.getSelection();
    selection.removeAllRanges();
    selection.addRange(range);
  }

  /** A command in its own block. The button copies exactly the text the block shows. */
  function codeBlock(text, key) {
    const code = element('pre', 'code-block-text', text);
    const label = element('span', 'code-block-label');
    const copy = element('button', 'code-block-copy');
    copy.type = 'button';
    copy.dataset.key = key;
    copy.setAttribute('aria-label', 'Copy command');
    copy.title = 'Copy command';
    copy.append(copyIcon(), label);
    let resetTimer = null;
    copy.addEventListener('click', async () => {
      const copied = await copyText(text);
      copy.focus();
      if (!copied) selectContents(code);
      label.textContent = copied ? 'Copied' : 'Press Ctrl+C';
      clearTimeout(resetTimer);
      resetTimer = setTimeout(() => { label.textContent = ''; }, COPY_CONFIRM_MILLISECONDS);
    });
    const block = element('div', 'code-block');
    block.append(code, copy);
    return block;
  }

  /** The quote mark still open after a line, or null. A squash message spans lines, so a line inside it never counts as a comment. */
  function openQuoteAfter(line, openQuote) {
    let quote = openQuote;
    for (const character of line) {
      if (quote === null && (character === "'" || character === '"')) quote = character;
      else if (character === quote) quote = null;
    }
    return quote;
  }

  /** Splits a next step into its comment lines and the command. A comment holding the change's address goes, because the link above shows it. */
  function splitNextStep(text, changeUrl) {
    const notes = [];
    const commandLines = [];
    let quote = null;
    for (const line of text.replace(/\r\n?/g, '\n').split('\n')) {
      if (quote === null && line.trimStart().startsWith('#')) {
        if (!changeUrl || !line.includes(changeUrl)) notes.push(line.replace(/^\s*#\s?/, ''));
      } else {
        commandLines.push(line);
        quote = openQuoteAfter(line, quote);
      }
    }
    return { notes, command: commandLines.join('\n').trim() };
  }

  function hint(text, kind) {
    return element('span', kind ? `hint hint-${kind}` : 'hint', text);
  }

  /** Text nodes, with `quoted` parts in the code face. A long part stands on its own line, because it is a command to copy. */
  function inlineNodes(text) {
    return window.boardText.inlineNodes(text);
  }

  function proseBlock(text) {
    const block = element('div', 'prose');
    let list = null;
    for (const line of text.replace(/\r\n/g, '\n').split('\n')) {
      const listLine = LIST_LINE.exec(line);
      if (listLine) {
        if (!list) {
          list = element('ul', 'dashes');
          block.append(list);
        }
        const row = element('li');
        row.append(...inlineNodes(listLine[1]));
        list.append(row);
      } else {
        list = null;
        if (line.trim()) {
          const paragraph = element('p');
          paragraph.append(...inlineNodes(line.trim()));
          block.append(paragraph);
        }
      }
    }
    return block;
  }

  /** A collapsible part. A body given as a function runs on the first open, so a closed part costs nothing. */
  function collapsible(key, summaryNodes, body, openByDefault, className = 'job-details') {
    const details = element('details', className);
    const summary = element('summary');
    summary.dataset.key = key;
    summary.append(...summaryNodes);
    details.append(summary);
    let isBuilt = false;
    const buildWhenOpen = () => {
      if (isBuilt || !details.open) return;
      isBuilt = true;
      details.append(typeof body === 'function' ? body() : body);
    };
    details.open = openState.get(key) ?? openByDefault;
    buildWhenOpen();
    details.addEventListener('toggle', () => {
      buildWhenOpen();
      if (details.open !== (openState.get(key) ?? openByDefault)) rememberOpenState(key, details.open);
    });
    return details;
  }

  /** One accordion part of the job view. */
  function part(jobId, title, hintNode, buildNodes, { open = false } = {}) {
    const head = [element('h3', 'part-name', title)];
    if (hintNode) head.push(hintNode);
    const buildBody = () => {
      const body = element('div', 'part-body');
      body.append(...buildNodes());
      return body;
    };
    return collapsible(`${jobId}:part:${title}`, head, buildBody, open, 'part');
  }

  function button(text, key, className, onClick) {
    const node = element('button', className ?? 'button', text);
    node.type = 'button';
    node.dataset.key = key;
    node.addEventListener('click', () => onClick(node));
    return node;
  }

  function textBox(jobId, kind, labelText) {
    const key = `${jobId}:${kind}`;
    const label = element('label', 'field-label', labelText);
    label.htmlFor = key;
    const box = element('textarea', 'job-input');
    box.id = key;
    box.rows = 3;
    box.dataset.key = key;
    box.value = drafts.get(key) ?? '';
    box.addEventListener('input', () => drafts.set(key, box.value));
    return { label, box, key };
  }

  function readAsDataUrl(file) {
    return new Promise((resolve, reject) => {
      const reader = new FileReader();
      reader.onload = () => resolve(reader.result);
      reader.onerror = () => reject(reader.error);
      reader.readAsDataURL(file);
    });
  }

  /** A pasted text goes in by itself. A pasted image waits as a preview with the draft, until the send or its remove control. */
  async function addPastedImages(key, event) {
    const files = [...event.clipboardData.files].filter(file => file.type.startsWith('image/'));
    if (files.length === 0) return;
    viewError = null;
    const count = (imageDrafts.get(key)?.length ?? 0) + files.length;
    if (count > MAX_IMAGES || files.some(file => file.size > MAX_IMAGE_BYTES)) {
      throw new Error(`Feedback takes at most ${MAX_IMAGES} images of ${MAX_IMAGE_BYTES / (1024 * 1024)} MB each, so this paste stays out.`);
    }
    const images = await Promise.all(files.map(readAsDataUrl));
    imageDrafts.set(key, [...(imageDrafts.get(key) ?? []), ...images]);
    if (lastData) render(lastData);
  }

  function removeImage(key, index) {
    const images = (imageDrafts.get(key) ?? []).filter((_, position) => position !== index);
    if (images.length === 0) imageDrafts.delete(key);
    else imageDrafts.set(key, images);
    if (lastData) render(lastData);
  }

  /** Base64 text is four thirds the size of its content. */
  function imageSize(image) {
    return `${Math.ceil((image.length - image.indexOf(',') - 1) * 3 / 4 / 1024)} KB`;
  }

  function imagePreviews(key) {
    const previews = element('div', 'job-images');
    (imageDrafts.get(key) ?? []).forEach((image, index) => {
      const preview = element('figure', 'pasted');
      const picture = element('img');
      picture.src = image;
      picture.alt = `Pasted image ${index + 1}`;
      const caption = element('figcaption', 'pasted-name', `Pasted image ${index + 1}`);
      caption.append(element('span', '', imageSize(image)));
      const remove = button('Remove', `${key}:image:${index}:remove`, 'remove', () => removeImage(key, index));
      remove.setAttribute('aria-label', `Remove pasted image ${index + 1}`);
      preview.append(picture, caption, remove);
      previews.append(preview);
    });
    return previews;
  }

  function externalLink(address, text, className = 'job-link') {
    const link = element('a', className, text);
    link.href = address;
    link.target = '_blank';
    link.rel = 'noopener noreferrer';
    return link;
  }

  /** Shows what a client's script printed. The engine does not know its shape, so any JSON value works. */
  function outputValue(value) {
    if (value === null || value === undefined) return element('span');
    if (typeof value === 'string') return isWebAddress(value) ? externalLink(value, value) : element('span', 'job-output-text', value);
    if (Array.isArray(value)) {
      const list = element('ul', 'job-output-list');
      value.forEach(item => {
        const row = element('li');
        row.append(outputValue(item));
        list.append(row);
      });
      return list;
    }
    if (typeof value === 'object') {
      const list = element('dl', 'job-output');
      Object.entries(value).forEach(([name, item]) => {
        const row = element('dd');
        row.append(outputValue(item));
        list.append(element('dt', '', name), row);
      });
      return list;
    }
    return element('span', 'job-output-text', String(value));
  }

  // Actions

  async function act(node, action) {
    viewError = null;
    node.disabled = true;
    try {
      await action();
      lastSignature = null;
      await load();
      await window.board.refresh();
    } catch (error) {
      viewError = error.message;
      if (lastData) render(lastData);
    } finally {
      node.disabled = false;
    }
  }

  function sendButton(text, jobId, box, route) {
    return button(text, `${jobId}:${route}:send`, 'button', node => act(node, async () => {
      const images = imageDrafts.get(box.key);
      const body = images ? { text: box.box.value, images: images.map(image => image.slice(image.indexOf(',') + 1)) } : { text: box.box.value };
      await post(jobPath(jobId, `/${route}`), body);
      drafts.delete(box.key);
      imageDrafts.delete(box.key);
    }));
  }

  async function runAction(jobId, action, stop) {
    const reply = await post(jobPath(jobId, `/action/${encodeURIComponent(action.name)}${stop ? '/stop' : ''}`));
    if (reply.outcome !== 'Success') {
      throw new Error(reply.error || `The script of "${action.label}" ended with ${reply.outcome}.`);
    }
  }

  function addressLink(label, address) {
    const link = externalLink(address, '', 'sign-in');
    link.append(element('strong', '', label), element('code', '', address.replace(WEB_SCHEME, '')));
    return link;
  }

  function pageRow(page) {
    const row = element('li');
    if (typeof page?.route !== 'string') {
      row.append(outputValue(page));
      return row;
    }
    row.append(isWebAddress(page.url) ? externalLink(page.url, page.route, 'page-route') : element('span', 'page-route', page.route));
    if (page.look) row.append(element('p', '', String(page.look)));
    return row;
  }

  /** A check script may print open{label, url}, signIn, warning, note and pages[{route, url, look}]. Those come first, in that order, and every other field waits in a small closed part. Output of any other shape shows as it came. */
  function checkOutput(jobId, action) {
    const output = action.output;
    if (output === null || output === undefined) return [];
    if (typeof output !== 'object' || Array.isArray(output)) return [outputValue(output)];

    const nodes = [];
    const rest = { ...output };
    if (isWebAddress(output.open?.url)) {
      nodes.push(addressLink(String(output.open.label || 'Open'), output.open.url));
      delete rest.open;
    }
    if (isWebAddress(output.signIn)) {
      nodes.push(addressLink('Sign in', output.signIn));
      delete rest.signIn;
    }
    if (typeof output.warning === 'string' && output.warning) {
      nodes.push(element('p', 'real-data', output.warning));
      delete rest.warning;
    }
    if (typeof output.note === 'string' && output.note) {
      nodes.push(element('p', 'check-note', output.note));
      delete rest.note;
    }
    if (Array.isArray(output.pages)) {
      const pages = element('ul', 'pages');
      pages.append(...output.pages.map(pageRow));
      nodes.push(pages);
      delete rest.pages;
    }
    if (nodes.length === 0) return [outputValue(output)];
    if (Object.keys(rest).length > 0) {
      const summaryText = element('span', '', 'Logs and addresses');
      nodes.push(collapsible(`${jobId}:action:${action.name}:more`, [summaryText], () => outputValue(rest), false, 'small-part'));
    }
    return nodes;
  }

  function jobActionBlock(jobId, action) {
    const block = element('section', 'panel-part');
    block.setAttribute('aria-label', action.label);
    const row = element('div', 'open-row');
    block.append(row);
    if (!action.isRunning) {
      row.append(button(action.label, `${jobId}:action:${action.name}`, 'button open-button', node => act(node, () => runAction(jobId, action, false))));
      return block;
    }
    row.append(
      element('p', action.isStarting ? 'run-state starting' : 'run-state running', action.isStarting ? `${action.label}: starting` : `${action.label}: running`),
      button('Stop', `${jobId}:action:${action.name}:stop`, 'button job-button-quiet', node => act(node, () => runAction(jobId, action, true))));
    block.append(...checkOutput(jobId, action));
    return block;
  }

  /** Merge, Post and Feedback wait while a job action starts, because its start script still works in the worktree. */
  function isTestingStarting(actions) {
    return actions.some(action => action.isStarting);
  }

  function startingNote() {
    return note('Wait until testing has started.');
  }

  function changeLink(job) {
    const label = `Open ${names().change}`;
    return isWebAddress(job.changeUrl) ? externalLink(job.changeUrl, label, 'button open-button change-link') : element('p', 'job-text', job.changeUrl);
  }

  // What waits on the reader

  /** At Deliver the same part reads "Send back", because the change already went out and stays open. */
  function feedbackPart(job, { label = 'Feedback', sendLabel = 'Send feedback', explanation = 'Feedback returns the job to Build with a fresh round budget.', isStarting = false } = {}) {
    const feedback = textBox(job.id, 'feedback', label);
    feedback.box.placeholder = 'Paste a PNG or JPEG image here to send it along. The text is then optional.';
    feedback.box.addEventListener('paste', event => addPastedImages(feedback.key, event).catch(error => {
      viewError = error.message;
      if (lastData) render(lastData);
    }));
    const frame = element('div', 'feedback');
    frame.append(feedback.box, imagePreviews(feedback.key));
    const sendRow = element('div', 'send-row');
    const send = sendButton(sendLabel, job.id, feedback, 'feedback');
    send.disabled = isStarting;
    sendRow.append(send, element('p', '', explanation));
    const block = element('section', 'panel-part');
    block.append(feedback.label, frame, sendRow);
    return block;
  }

  /** Post stays off while the diff changes a protected path he has not allowed, because the gate would fail it. */
  function postButton(job, delivery, isStarting, hasProtectedChanges) {
    const postNode = button('Post', `${job.id}:post`, 'button primary-decision', node => act(node, () => post(jobPath(job.id, '/post'))));
    postNode.disabled = !delivery || isStarting || hasProtectedChanges;
    return postNode;
  }

  /** The protected paths the diff changes and that wait for his allowance, and the ones he allowed. The gate lets an allowed path pass for this job only. */
  function protectedBlock(detail) {
    const job = detail.job;
    const waiting = detail.protectedChanges;
    const allowed = job.allowedProtectedPaths;
    if (waiting.length === 0 && allowed.length === 0) return null;
    const block = element('section', 'panel-part');
    if (waiting.length > 0) {
      block.append(element('p', '', 'The branch changes protected paths. The gate fails it until you allow them for this job.'));
      waiting.forEach(path => block.append(element('code', 'command', path)));
      const allow = button('Allow these paths', `${job.id}:allow-protected`, 'button quiet-decision', node => {
        if (window.confirm(`Allow this job to change ${waiting.join(', ')}? The gate then lets these paths pass for this job.`)) {
          act(node, () => post(jobPath(job.id, '/allow-protected')));
        }
      });
      block.append(allow);
    }
    if (allowed.length > 0) {
      block.append(element('p', '', 'You allowed this job to change these protected paths. Feedback and Retry clear the allowance.'));
      allowed.forEach(path => block.append(element('code', 'command', path)));
    }
    return block;
  }

  function rejectButton(job, isStarting) {
    const reject = button('Reject', `${job.id}:reject`, 'button reject', node => {
      if (window.confirm('Reject this job? This removes its worktree and ends the job.')) {
        act(node, () => post(jobPath(job.id, '/reject')));
      }
    });
    reject.disabled = isStarting;
    return reject;
  }

  function postText(delivery) {
    return delivery
      ? `Post makes one commit, one push and one ${names().change}, with the text on this page.`
      : 'Post stays off, because the job has no complete delivery text.';
  }

  /** Post, Keep local and Reject stay in reach while the panel scrolls. */
  function decideBlock(job, delivery, isStarting, hasProtectedChanges) {
    const keepLocal = button('Keep local', `${job.id}:keep-local`, 'button quiet-decision', node => act(node, () => post(jobPath(job.id, '/keep-local'))));
    keepLocal.disabled = isStarting;
    const row = element('div', 'decide-row');
    row.append(postButton(job, delivery, isStarting, hasProtectedChanges), keepLocal, rejectButton(job, isStarting));
    const block = element('div', 'decide');
    block.append(row, element('p', '', `${postText(delivery)} Keep local moves the finished job to "Finished, not posted" on this machine. Reject removes the worktree and ends the job. Nothing goes out.`));
    return block;
  }

  /** A job kept local keeps its worktree, branch and proofs, and nothing reached the code host. Post sends it in one click; Back to review returns it to your decision. */
  function keptLocalBlock(job, delivery, isStarting, hasProtectedChanges) {
    const back = button('Back to review', `${job.id}:back-to-review`, 'button quiet-decision', node => act(node, () => post(jobPath(job.id, '/back-to-review'))));
    const row = element('div', 'decide-row');
    row.append(postButton(job, delivery, isStarting, hasProtectedChanges), back, rejectButton(job, isStarting));
    const block = element('div', 'decide');
    block.append(row, element('p', '', `The job is finished and kept on this machine. ${postText(delivery)} The sync and the gate run again first. Back to review brings back Feedback.`));
    return block;
  }

  function decisionAtYou(detail, delivery) {
    const job = detail.job;
    const nodes = [];
    if (job.changeUrl) nodes.push(changeLink(job));
    nodes.push(...detail.actions.map(action => jobActionBlock(job.id, action)));
    const isStarting = isTestingStarting(detail.actions);
    if (isStarting) nodes.push(startingNote());
    const protectedNode = protectedBlock(detail);
    if (protectedNode) nodes.push(protectedNode);
    const hasProtectedChanges = detail.protectedChanges.length > 0;
    if (job.isKeptLocal) return [...nodes, keptLocalBlock(job, delivery, isStarting, hasProtectedChanges)];
    nodes.push(feedbackPart(job, { isStarting }), decideBlock(job, delivery, isStarting, hasProtectedChanges));
    return nodes;
  }

  /** What he fixes first, and Try again now. The engine does not retry a parked job while one of its actions runs, so the text must not promise a retry then, and the button stays off. */
  function tryAgainNodes(job, actions) {
    const running = actions.filter(action => action.isRunning).map(action => `"${action.label}"`);
    const minutes = window.board.state.pausedRetryMinutes;
    const fixFirst = job.parkedFor === 'Environment'
      ? 'Fix the cause shown above, for example start Docker, then try again.'
      : job.isLoginFailure ? 'Sign in again, then try again.' : 'Try again once the usage limit has lifted.';
    const retry = running.length === 0
      ? `The engine also tries again by itself every ${minutes} ${minutes === 1 ? 'minute' : 'minutes'}.`
      : `The retry waits until ${running.join(' and ')} stops, then comes at the next interval.`;
    const tryAgain = button('Try again now', `${job.id}:try-again`, 'button', node => act(node, () => post(jobPath(job.id, '/try-again'))));
    tryAgain.disabled = running.length > 0;
    return [note(`The job is paused. ${fixFirst} ${retry}`), tryAgain];
  }

  function decisionWhenParked(job, actions) {
    switch (job.parkedFor) {
      case 'Question': {
        const answer = textBox(job.id, 'answer', 'Your answer');
        let blockNumber = 0;
        const question = window.boardText.formatText(job.reason ?? '', code => codeBlock(code, `${job.id}:question-copy:${blockNumber++}`));
        return [note('The job waits for your answer.'), question, answer.label, answer.box, sendButton('Send answer', job.id, answer, 'answer')];
      }
      case 'Command': {
        const result = textBox(job.id, 'answer', 'The result of the command');
        return [note('The job waits for you to run this command yourself.'), codeBlock(job.reason ?? '', `${job.id}:copy`), result.label, result.box, sendButton('Send result', job.id, result, 'answer')];
      }
      case 'Blocker':
        return [note('The job waits on a blocker. It starts by itself when the blocker is done.'), reasonLine(job, 'job-text')];
      default:
        return [element('div', 'job-text', clientWords(job.reason ?? '')), ...tryAgainNodes(job, actions)];
    }
  }

  function nextStepNodes(job, isStarting) {
    const { notes, command } = splitNextStep(job.changeNextStep, job.changeUrl);
    const nodes = [element('p', 'sub', 'Next step')];
    if (notes.length > 0) nodes.push(element('p', 'step-note', notes.join('\n')));
    if (command && waitsForMerge(job) && window.board.state.canMerge) nodes.push(...mergeNodes(job, isStarting));
    if (command) nodes.push(codeBlock(command, `${job.id}:copy`));
    return nodes;
  }

  /** His Merge click runs the command below through the client's merge script. A refusal shows in the box. A merge that went through marks the job, and the page then waits for the code host. */
  function mergeNodes(job, isStarting) {
    const { change } = names();
    const merge = button('Merge', `${job.id}:merge`, 'button primary-decision', node => {
      if (window.confirm(`Merge this ${change} now? The engine runs the command below, for this one ${change}.`)) {
        act(node, () => post(jobPath(job.id, '/merge')));
      }
    });
    merge.disabled = isStarting;
    const row = element('div', 'decide-row');
    row.append(merge);
    return [row, note('Merge runs this command for you. You can also copy it and run it yourself.')];
  }

  /** Once no delivery runs, he can test the change and send the job back. The engine offers the actions only then, and a running one shows always. After his merge went through, the page only waits for the code host. */
  function decisionAtDeliver(detail) {
    const job = detail.job;
    if (job.mergeSentAt) return [note('Merged. Waiting for the code host to confirm.'), ...(job.changeUrl ? [changeLink(job)] : [])];
    const nodes = [];
    const isStarting = isTestingStarting(detail.actions);
    if (job.isDeliveryPending) nodes.push(note('The engine posts this job now.'));
    if (job.changeUrl) nodes.push(changeLink(job));
    if (job.changeNextStep) nodes.push(...nextStepNodes(job, isStarting));
    if (job.targetMoved) {
      nodes.push(element('p', 'job-alert', 'The target branch moved.'));
      if (!job.isDeliveryPending) {
        nodes.push(button('Resync', `${job.id}:resync`, 'button', node => act(node, () => post(jobPath(job.id, '/resync')))), note('Resync brings in the target branch, runs the gate again and pushes.'));
      }
    }
    if (job.branchMoved) {
      nodes.push(element('p', 'job-alert', 'The job branch moved outside the factory.'));
      if (!job.isDeliveryPending) {
        nodes.push(button('Take branch head', `${job.id}:take-branch-head`, 'button', node => act(node, () => post(jobPath(job.id, '/take-branch-head')))), note('Take branch head brings the new commits into the job and returns it to You for review. Post then sends them out.'));
      }
    }
    nodes.push(...detail.actions.map(action => jobActionBlock(job.id, action)));
    if (isStarting) nodes.push(startingNote());
    if (!job.isDeliveryPending) {
      nodes.push(feedbackPart(job, { label: 'Send back', sendLabel: 'Send back', explanation: `Send back returns the job to Build with a fresh round budget. The ${names().change} stays open, and your next Post updates it.`, isStarting }));
    }
    return nodes;
  }

  function decisionElsewhere(detail) {
    const job = detail.job;
    if (job.isRejected) {
      return [note('You rejected this job.'), button('Retry', `${job.id}:retry`, 'button', node => act(node, () => post(jobPath(job.id, '/retry'))))];
    }
    if (job.parkedFor) return [...decisionWhenParked(job, detail.actions), ...detail.actions.map(action => jobActionBlock(job.id, action))];
    switch (job.station) {
      case 'Deliver': return decisionAtDeliver(detail);
      case 'Merged': return [note(job.isReleased ? `The ${names().change} is merged and released.` : `The ${names().change} is merged. It waits for a release.`), ...(job.changeUrl ? [changeLink(job)] : [])];
      default: return [note('Nothing waits on you. The engine works on this job.')];
    }
  }

  function panelAlerts(job) {
    const alerts = [];
    if (job.reason && !job.parkedFor) alerts.push(element('p', 'job-alert', clientWords(job.reason)));
    [job.problem, job.fault].filter(Boolean).forEach(text => alerts.push(element('p', 'job-alert', clientWords(text))));
    if (viewError) {
      const line = element('p', 'job-alert', viewError);
      line.setAttribute('role', 'alert');
      alerts.push(line);
    }
    return alerts;
  }

  function decisionPanel(detail, delivery, criteria) {
    const job = detail.job;
    const atYou = job.station === 'You' && !job.parkedFor && !job.isRejected;
    const title = atYou ? (job.isKeptLocal ? 'Finished, not posted' : 'Your decision') : 'State';
    const panel = element('aside', waitsOnReader(job) ? 'panel panel-waits' : 'panel');
    panel.setAttribute('aria-label', title);
    panel.append(element('h3', 'panel-title', title));
    const proof = atYou ? proofNote(criteria) : null;
    if (proof) panel.append(element('p', 'panel-note', proof));
    panel.append(...panelAlerts(job), ...(atYou ? decisionAtYou(detail, delivery) : decisionElsewhere(detail)));
    return panel;
  }

  // What the reader reads

  /** The ticket text without the quote marks the engine added and without the first line, which the page title already shows. */
  function ticketPlainText(job, text) {
    const lines = text.replace(/\r\n/g, '\n').split('\n').map(line => line.replace(QUOTE_PREFIX, ''));
    if (lines[0]?.startsWith(`${job.ticketId}: `)) lines.shift();
    while (lines.length > 0 && !lines[0].trim()) lines.shift();
    return lines.join('\n').trimEnd();
  }

  function ticketSection(job, texts) {
    const text = texts.get(TICKET_FILE);
    let blockNumber = 0;
    const formatted = () => (blockNumber = 0, window.boardText.formatText(ticketPlainText(job, text), code => codeBlock(code, `${job.id}:ticket-copy:${blockNumber++}`)));
    return part(job.id, capitalize(names().ticket), null, () => [text ? formatted() : note(`The job has no ${names().ticket} text yet.`)], { open: true });
  }

  /** One entry per "## Feedback at" heading of the feedback file, in file order. The engine lists the images last, below an "Images:" line. */
  function parseFeedback(text) {
    if (!text) return [];
    const entries = [];
    for (const line of text.replace(/\r\n/g, '\n').split('\n')) {
      const heading = FEEDBACK_HEADING.exec(line);
      if (heading) entries.push({ at: heading[1].trim(), lines: [] });
      else entries.at(-1)?.lines.push(line);
    }
    return entries.map(({ at, lines }) => {
      while (lines.length > 0 && !lines.at(-1).trim()) lines.pop();
      let start = lines.length;
      while (start > 0 && lines[start - 1].startsWith('- ')) start--;
      const hasImages = start > 0 && start < lines.length && lines[start - 1] === 'Images:';
      return {
        at,
        text: (hasImages ? lines.slice(0, start - 1) : lines).join('\n').trim(),
        images: hasImages ? lines.slice(start).map(line => line.slice(2).trim()) : [],
      };
    });
  }

  /** The builder's answers under "## Answers" in the build file, by the timestamp of the feedback each one answers. */
  function parseAnswers(text) {
    const answers = new Map();
    let lines = null;
    for (const line of (sectionOf(text, 'Answers') ?? '').split('\n')) {
      const heading = ANSWER_HEADING.exec(line);
      if (heading) answers.set(heading[1].trim(), lines = []);
      else lines?.push(line);
    }
    return new Map([...answers].map(([at, answer]) => [at, answer.join('\n').trim()]));
  }

  /** The feedback file names each image by its full path. The board lists it below the feedback images folder. */
  function feedbackImage(jobId, files, path) {
    const name = `${FEEDBACK_IMAGES_FOLDER}/${path.split(/[\\/]/).at(-1)}`;
    if (!files.some(file => file.name === name)) return note(`The image ${path} is no longer in the job folder.`);
    const image = element('img', 'job-file-image');
    image.src = filePath(jobId, name);
    image.alt = 'An image you sent with the feedback';
    image.loading = 'lazy';
    return image;
  }

  /** His feedback, the newest first, each with the builder's answer. A job with no feedback gets no such part. */
  function answersSection(jobId, files, texts) {
    const feedback = parseFeedback(texts.get(FEEDBACK_FILE));
    if (feedback.length === 0) return [];
    const answers = parseAnswers(texts.get(BUILD_FILE));
    const unanswered = feedback.filter(entry => !answers.get(entry.at)).length;
    const status = unanswered === 0 ? null : hint(unanswered === feedback.length ? 'No answer yet' : `${unanswered} without an answer`);
    return [part(jobId, 'Answers to your feedback', status, () => feedback.toReversed().flatMap(entry => {
      const nodes = [element('p', 'sub', `Your feedback at ${entry.at}`)];
      if (entry.text) nodes.push(proseBlock(entry.text));
      nodes.push(...entry.images.map(path => feedbackImage(jobId, files, path)));
      const answer = answers.get(entry.at);
      nodes.push(element('p', 'sub', 'Answer'), answer ? proseBlock(answer) : note('No answer yet.'));
      return nodes;
    }), { open: true })];
  }

  function summarySection(jobId, texts) {
    const text = texts.get(SUMMARY_FILE);
    const summary = sectionOf(text, 'Summary');
    const assumptions = sectionOf(text, 'Assumptions');
    return part(jobId, 'Summary', null, () => {
      const nodes = [summary ? proseBlock(summary) : note('The job has no summary yet.')];
      if (isWrittenOut(assumptions)) nodes.push(element('p', 'sub', 'Assumptions'), proseBlock(assumptions));
      return nodes;
    }, { open: true });
  }

  function verdictHint(verifyText) {
    const verdict = lastLine(verifyText);
    if (!verifyText || !['passed', 'gaps_found', 'runtime-unverified'].includes(verdict)) return null;
    return hint(`Verifier: ${verdict}`, verdict === 'passed' ? 'proof' : verdict === 'gaps_found' ? 'alarm' : 'calm');
  }

  function criterionRow(item) {
    const row = element('li');
    const words = element('div');
    const name = element('p', 'criterion');
    name.append(...inlineNodes(`${item.number}. ${item.text}`));
    words.append(name);
    item.evidence.forEach(line => {
      const evidence = element('p', 'evidence');
      evidence.append(...inlineNodes(line));
      words.append(evidence);
    });
    row.append(element('span', `status status-${item.status ?? 'unverified'}`, item.status ?? 'no status'), words);
    return row;
  }

  function criteriaSection(jobId, verifyText, summaryText, criteria) {
    return part(jobId, 'Criteria and evidence', verdictHint(verifyText), () => {
      if (criteria.length === 0) {
        const raw = sectionOf(verifyText, 'Criteria') ?? sectionOf(summaryText, 'Criteria');
        return [raw ? proseBlock(raw) : note('The job has no tested criteria yet.')];
      }
      const list = element('ol', 'criteria');
      list.append(...criteria.map(criterionRow));
      const nodes = [list];
      const gaps = sectionOf(verifyText, 'Gaps');
      if (isWrittenOut(gaps)) nodes.push(element('p', 'sub', 'Gaps'), proseBlock(gaps));
      return nodes;
    }, { open: true });
  }

  /** The first pass ends at his first Feedback. The current pass is the last one. */
  function passLabel(index, count) {
    if (count === 1) return 'Current pass';
    if (index === count - 1) return `After feedback ${index} (now)`;
    return index === 0 ? 'First pass' : `After feedback ${index}`;
  }

  /** The engine names the reason of a failed step or of changes asked. A verify that passed with unverified criteria counts them in its own file. */
  function stepReason(step, texts) {
    if (step.state !== 'Partly') return step.reason;
    const { unverified } = countProof(parseCriteria(sectionOf(texts.get(step.file) ?? null, 'Criteria')));
    return unverified > 0 ? `${unverified} ${criteriaWord(unverified)} unverified` : 'runtime-unverified';
  }

  function roundsSection(job, texts) {
    const passes = job.passes;
    const current = passes.at(-1);
    const roundHint = job.round > 0 ? hint(`Round ${job.round} of ${window.board.state.rounds}`) : null;
    return part(job.id, 'Rounds', roundHint, () => {
      if (passes.every(pass => pass.rounds.length === 0)) return [note('The job has no rounds yet.')];
      const grid = element('div', 'rounds-grid');
      passes.forEach((pass, index) => {
        const rounds = pass.rounds.length > 0 ? window.board.roundRows(pass.rounds, step => stepReason(step, texts)) : note(pass === current ? 'No round has started yet.' : 'No rounds.');
        grid.append(element('p', 'pass-label', passLabel(index, passes.length)), rounds);
      });
      return [grid];
    }, { open: true });
  }

  function unverifiedItems(job, verifyText, summaryText, criteria) {
    const written = sectionOf(verifyText, 'Runtime-unverified') ?? sectionOf(summaryText, 'Runtime-unverified');
    if (isWrittenOut(written)) {
      const items = [];
      written.split('\n').filter(line => line.trim()).forEach(line => {
        if (/^\s/.test(line) && items.length > 0) items[items.length - 1] += `\n${line.trim()}`;
        else items.push(line.trim().replace(/^(?:[-*]|\d+[.)])\s+/, ''));
      });
      return items;
    }
    const fromCriteria = criteria.filter(item => item.status === 'unverified').map(item => item.text);
    if (fromCriteria.length > 0) return fromCriteria;
    return !verifyText && ['You', 'Deliver'].includes(job.station) ? ['The verifier wrote no result for the latest round, so this job has no runtime proof.'] : [];
  }

  function unverifiedHint(items, criteria) {
    const { unverified } = countProof(criteria);
    if (unverified > 0) return hint(`${unverified} ${criteriaWord(unverified)}`, 'calm');
    if (items.length === 0) return hint('None');
    return hint(items.length === 1 ? '1 item' : `${items.length} items`, 'calm');
  }

  function unverifiedSection(jobId, items, criteria) {
    return part(jobId, 'Runtime-unverified', unverifiedHint(items, criteria), () => {
      if (items.length === 0) return [note('The list is empty.')];
      const list = element('ul', 'dashes');
      items.forEach(item => {
        const row = element('li', 'job-text');
        row.append(...inlineNodes(item));
        list.append(row);
      });
      return [list];
    }, { open: true });
  }

  function reviewVerdict(text) {
    const verdict = firstLine(text);
    if (verdict === 'VERDICT: PASS') return { word: 'passes', kind: 'proof' };
    return verdict === 'VERDICT: CHANGES' ? { word: 'asks for fixes', kind: 'alarm' } : { word: 'has no verdict', kind: 'calm' };
  }

  function reviewsHint(reviews) {
    if (reviews.length === 0) return hint('None');
    const kinds = reviews.map(review => review.verdict.kind);
    const kind = ['alarm', 'calm'].find(candidate => kinds.includes(candidate)) ?? 'proof';
    return hint(reviews.map(review => `${capitalize(review.review[1])} review ${review.verdict.word}`).join(', '), kind);
  }

  function reviewsSection(jobId, files, round, texts) {
    const reviews = round === null ? [] : roundFiles(files, round)
      .map(file => ({ ...file, review: REVIEW_FILE.exec(file.base) }))
      .filter(file => file.review)
      .map(file => ({ ...file, verdict: reviewVerdict(texts.get(file.name) ?? '') }));
    return part(jobId, 'Reviews', reviewsHint(reviews), () => {
      if (reviews.length === 0) return [note('The latest round has no review.')];
      return reviews.map(file => collapsible(
        `${jobId}:review:${file.name}`,
        [element('span', 'job-file-name', file.review[1]), hint(capitalize(file.verdict.word), file.verdict.kind)],
        () => proseBlock(textAfterFirstLine(texts.get(file.name) ?? '')),
        file.verdict.kind !== 'proof'));
    });
  }

  function deliverySection(jobId, delivery) {
    const { change } = names();
    const field = (label, text) => [element('p', 'sub', label), element('p', 'exact', text)];
    return part(jobId, 'Commit and text', hint(delivery ? 'Ready for Post' : 'Not written yet', delivery ? 'proof' : null), () => {
      if (!delivery) return [note('The job has no delivery text yet.')];
      return [
        ...field('Commit message', delivery.commitMessage),
        ...field(`${capitalize(change)} title`, delivery.changeTitle),
        ...field(`${capitalize(change)} description`, delivery.changeDescription),
      ];
    });
  }

  function deniedSection(job, texts) {
    const runs = parseDeniedRuns(texts.get('runs.jsonl'));
    if (runs.length === 0 && job.deniedCommands.length > 0) runs.push({ agent: 'A run', round: job.round, commands: job.deniedCommands });
    const count = runs.reduce((total, run) => total + run.commands.length, 0);
    const label = count === 0 ? 'None' : count === 1 ? '1 command' : `${count} commands`;
    return part(job.id, 'Denied commands', hint(label, count > 0 ? 'calm' : null), () => {
      if (runs.length === 0) return [note('No run was denied a command.')];
      const list = element('ul', 'denied');
      runs.forEach(run => {
        const row = element('li');
        row.append(element('p', 'sub', `Round ${run.round}, ${run.agent}`));
        run.commands.forEach(command => row.append(element('code', 'command', command)));
        list.append(row);
      });
      return [list];
    });
  }

  function splitDiff(text) {
    const files = [];
    for (const line of text.replace(/\r\n/g, '\n').replace(/\n$/, '').split('\n')) {
      if (line.startsWith('diff --git ') || files.length === 0) files.push({ head: line, lines: [] });
      files.at(-1).lines.push(line);
    }
    return files;
  }

  function diffFileName(head) {
    const match = /^diff --git "?a\/.+? "?b\/(.+?)"?$/.exec(head);
    return match ? match[1] : head;
  }

  function diffBody(lines) {
    const body = element('div', 'job-diff');
    let inHunk = false;
    for (const line of lines) {
      if (line.startsWith('@@')) inHunk = true;
      let kind = 'meta';
      if (line.startsWith('@@')) kind = 'hunk';
      else if (inHunk && line.startsWith('+')) kind = 'add';
      else if (inHunk && line.startsWith('-')) kind = 'del';
      else if (inHunk) kind = 'same';
      body.append(element('span', `job-diff-line job-diff-${kind}`, line));
    }
    return body;
  }

  function diffCounts(lines) {
    const hunkStart = lines.findIndex(line => line.startsWith('@@'));
    const content = hunkStart < 0 ? [] : lines.slice(hunkStart);
    return `+${content.filter(line => line.startsWith('+')).length} -${content.filter(line => line.startsWith('-')).length}`;
  }

  function diffHint(diff) {
    if (!diff) return null;
    if (diff.problem) return hint('No diff');
    if (!diff.text) return hint('No changes');
    const count = diff.text.match(/^diff --git /gm)?.length ?? 1;
    return hint(count === 1 ? '1 file changed' : `${count} files changed`);
  }

  /** The diff comes from its own request, after the page, and its lines become nodes only when the part opens. */
  function diffSection(jobId, diff) {
    return part(jobId, 'Diff', diffHint(diff), () => {
      if (!diff) return [note('The board reads the diff.')];
      if (diff.problem) return [note(clientWords(diff.problem))];
      if (!diff.text) return [note('The job changes nothing yet.')];
      const files = splitDiff(diff.text);
      const lineCount = files.reduce((total, file) => total + file.lines.length, 0);
      const nodes = files.map(file => collapsible(
        `${jobId}:diff:${file.head}`,
        [element('span', 'job-file-name', diffFileName(file.head)), element('span', 'job-file-size', diffCounts(file.lines))],
        () => diffBody(file.lines),
        lineCount <= LONG_DIFF_LINES));
      if (diff.isTruncated) nodes.unshift(element('p', 'job-alert', 'This diff is too long for the board, so it ends early. Read the rest in the worktree.'));
      return nodes;
    });
  }

  /** An image file shows as the image. Its address changes with the file, so the browser never shows an old copy. */
  function imageFileBlock(jobId, file) {
    const head = [element('span', 'job-file-name', file.name), element('span', 'job-file-size', `${file.size} bytes`)];
    return collapsible(`${jobId}:file:${file.name}`, head, () => {
      const image = element('img', 'job-file-image');
      image.src = `${filePath(jobId, file.name)}?v=${encodeURIComponent(file.writtenAt)}`;
      image.alt = file.name;
      image.loading = 'lazy';
      return image;
    }, false);
  }

  function filesSection(jobId, files, texts) {
    return part(jobId, 'Job files', hint(files.length === 1 ? '1 file' : `${files.length} files`), () => files.map(file => {
      if (IMAGE_FILE.test(file.name)) return imageFileBlock(jobId, file);
      const text = texts.get(file.name) ?? '';
      const fileSummary = sectionOf(text, 'Summary');
      const label = file.name === TICKET_FILE ? `${capitalize(names().ticket)} text` : file.name;
      const head = [element('span', 'job-file-name', label), element('span', 'job-file-size', `${file.size} bytes`)];
      if (fileSummary) head.push(element('span', 'job-file-summary', fileSummary));
      return collapsible(`${jobId}:file:${file.name}`, head, () => element('pre', 'job-file-text', text), false);
    }));
  }

  // The page

  function jobHeader(job, criteria) {
    const header = element('header', 'job-head');
    const facts = element('p', 'job-facts');
    const ticketLabel = `${capitalize(names().ticket)} ${job.ticketId}`;
    facts.append(element('span', waitsOnReader(job) ? 'here-fact' : isWorking(job) ? 'working-label' : '', `At ${stationLabel(job.station)}`));
    facts.append(isWebAddress(job.ticketUrl) ? externalLink(job.ticketUrl, ticketLabel) : element('span', '', ticketLabel));
    if (job.round > 0) facts.append(element('span', '', `Round ${job.round} of ${window.board.state.rounds}`));
    facts.append(element('span', '', `Touches ${job.runCount}`));
    header.append(element('h2', 'job-title', job.title), facts, jobNumbers(job, 'job-numbers'));
    if (criteria.length > 0) {
      const proof = element('div', 'job-proof');
      proof.append(...proofNodes(criteria, true));
      header.append(proof);
    }
    return header;
  }

  function captureFocus() {
    const active = document.activeElement;
    return active?.dataset?.key ? { key: active.dataset.key, start: active.selectionStart, end: active.selectionEnd } : null;
  }

  function restoreFocus(focus) {
    if (!focus) return;
    const node = view.querySelector(`[data-key="${CSS.escape(focus.key)}"]`);
    if (!node) return;
    node.focus();
    if (typeof focus.start === 'number' && node.setSelectionRange) node.setSelectionRange(focus.start, focus.end);
  }

  function render(data) {
    lastData = data;
    const { detail, texts, diff } = data;
    const job = detail.job;
    const focus = captureFocus();
    const panelScroll = view.querySelector('.panel')?.scrollTop ?? 0;
    const round = latestRound(detail.files);
    const verifyText = texts.get(verifyFileName(round)) ?? null;
    const summaryText = texts.get(SUMMARY_FILE) ?? null;
    const criteria = criteriaOf(verifyText, summaryText);
    const delivery = parseDelivery(texts.get('delivery.json'));

    diffHolder = element('div');
    diffHolder.append(diffSection(job.id, diff));
    const reading = element('div', 'reading');
    reading.append(
      ...answersSection(job.id, detail.files, texts),
      ticketSection(job, texts),
      summarySection(job.id, texts),
      criteriaSection(job.id, verifyText, summaryText, criteria),
      roundsSection(job, texts),
      unverifiedSection(job.id, unverifiedItems(job, verifyText, summaryText, criteria), criteria),
      deliverySection(job.id, delivery),
      reviewsSection(job.id, detail.files, round, texts),
      diffHolder,
      deniedSection(job, texts),
      filesSection(job.id, detail.files, texts));

    const layout = element('div', 'job-layout');
    const panel = decisionPanel(detail, delivery, criteria);
    layout.append(panel, reading);
    view.replaceChildren(jobHeader(job, criteria), layout);
    panel.scrollTop = panelScroll;
    restoreFocus(focus);
  }

  function renderMissing(message) {
    lastData = null;
    view.replaceChildren(note(message));
  }

  /** Runs beside the page's own load, so a slow or long diff never holds the page back. */
  async function refreshDiff(jobId) {
    const number = ++diffNumber;
    const diff = await readDiff(jobId).catch(() => null);
    if (number !== diffNumber || !diff || !lastData || lastData.detail.job.id !== jobId) return;
    const earlier = lastData.diff;
    lastData.diff = diff;
    if (earlier?.text === diff.text && earlier?.problem === diff.problem && earlier?.isTruncated === diff.isTruncated) return;
    const focus = captureFocus();
    diffHolder.replaceChildren(diffSection(jobId, diff));
    restoreFocus(focus);
  }

  async function load() {
    const number = ++loadNumber;
    const jobId = viewedJobId;
    if (jobId === null || !window.board.state) return;
    const response = await fetch(jobPath(jobId), { cache: 'no-store' });
    if (response.status === 404) {
      if (number === loadNumber) renderMissing(`The board has no job ${jobId}.`);
      return;
    }
    if (!response.ok) throw new Error(`The engine answered with status ${response.status}.`);
    const text = await response.text();
    if (text === lastSignature) return;
    const detail = JSON.parse(text);
    const texts = await readFileTexts(jobId, detail.files.filter(file => !IMAGE_FILE.test(file.name)));
    if (number !== loadNumber) return;
    lastSignature = text;
    render({ detail, texts, diff: lastData?.diff ?? null });
    refreshDiff(jobId);
  }

  async function poll() {
    try {
      await load();
    } catch {
      // The board's own poll shows the banner when the engine is gone, and the page keeps the last known state.
    }
    if (viewedJobId !== null) pollTimer = setTimeout(poll, POLL_MILLISECONDS);
  }

  function hashJobId() {
    if (!location.hash.startsWith(HASH_PREFIX)) return null;
    try {
      return decodeURIComponent(location.hash.slice(HASH_PREFIX.length)) || null;
    } catch {
      return null;
    }
  }

  function onAddressChange() {
    const jobId = hashJobId();
    clearTimeout(pollTimer);
    loadNumber++;
    diffNumber++;
    viewedJobId = jobId;
    lastSignature = null;
    lastData = null;
    viewError = null;
    fileTexts.clear();
    document.body.classList.toggle('in-job', jobId !== null);
    document.querySelector('main').hidden = jobId !== null;
    view.hidden = jobId === null;
    view.replaceChildren();
    if (jobId !== null) {
      window.scrollTo(0, 0);
      poll();
    }
  }

  function addStyles() {
    const style = document.createElement('style');
    style.textContent = `
      .job-view { padding: 0 20px 48px; }
      .job-head { margin-bottom: 30px; }
      .job-title { font: 600 36px/1.14 var(--display); overflow-wrap: anywhere; text-wrap: balance; }
      .job-facts { display: flex; flex-wrap: wrap; gap: 2px 18px; margin-top: 10px; color: var(--dust); font-size: 15px; }
      .job-facts .here-fact { color: var(--accent); font-weight: 600; }
      .job-proof { display: flex; flex-direction: column; gap: 7px; max-width: 560px; margin-top: 18px; }
      .job-layout { display: grid; grid-template-columns: minmax(0, 1fr) 500px; gap: 44px; align-items: start; }
      .reading { grid-column: 1; grid-row: 1; min-width: 0; border-bottom: 1px solid var(--line); }

      /* Accordion: text on the floor itself, so the panel is the only raised thing. */
      .part { border-top: 1px solid var(--line); }
      .part > summary {
        position: relative; display: flex; flex-wrap: wrap; align-items: baseline; gap: 2px 14px;
        padding: 13px 28px 13px 0; list-style: none; cursor: pointer;
      }
      .part > summary::-webkit-details-marker { display: none; }
      /* The arrow points down when closed and up when open. */
      .part > summary::after {
        content: ""; position: absolute; top: 21px; right: 6px; width: 9px; height: 9px;
        border-right: 2px solid var(--dust); border-bottom: 2px solid var(--dust); transform: rotate(45deg);
      }
      .part[open] > summary::after { top: 25px; transform: rotate(-135deg); }
      .part-name { font: 600 20px/1.25 var(--display); }
      .part-body { padding: 0 0 24px; }
      .part-body > * + * { margin-top: 12px; }
      .hint { color: var(--dust); font-size: 14px; }
      .hint-calm { color: var(--calm); font-weight: 600; }
      .hint-proof { color: var(--proof); font-weight: 600; }
      .hint-alarm { color: var(--alarm); font-weight: 600; }

      .part-body > .sub, .panel > .sub, .denied .sub { margin-top: 18px; font-weight: 600; }
      .part-body > .sub:first-child, .denied .sub { margin-top: 0; }
      .prose > * + * { margin-top: 12px; }
      .prose p, .prose li { overflow-wrap: anywhere; }
      .dashes li { position: relative; padding-left: 16px; }
      .dashes li + li { margin-top: 8px; }
      .dashes li::before {
        content: ""; position: absolute; left: 0; top: .72em; width: 7px; height: 2px; background: var(--dust);
      }
      .job-text { white-space: pre-wrap; overflow-wrap: anywhere; }
      .job-note { color: var(--dust); }
      .job-alert { color: var(--alarm); font-weight: 600; overflow-wrap: anywhere; white-space: pre-wrap; }
      .job-link { font-weight: 600; overflow-wrap: anywhere; }

      .rounds-grid { display: grid; grid-template-columns: 150px minmax(0, 1fr); gap: 12px 12px; align-items: start; }
      .pass-label { font-size: 14px; line-height: 20px; color: var(--dust); }
      .rounds-grid > .job-note { margin-top: 0; font-size: 14px; line-height: 20px; }

      .criteria li {
        display: grid; grid-template-columns: 84px minmax(0, 1fr); gap: 0 10px; padding: 9px 0;
        border-top: 1px solid var(--raised);
      }
      .criteria li:first-child { border-top: 0; padding-top: 0; }
      .status { font-size: 14px; font-weight: 600; line-height: 1.7; }
      .status-proven { color: var(--proof); }
      .status-unverified { color: var(--calm); }
      .status-failed { color: var(--alarm); }
      .criterion { font-weight: 600; overflow-wrap: anywhere; }
      .evidence { color: var(--dust); font-size: 15px; overflow-wrap: anywhere; }

      .command {
        display: block; margin-top: 8px; padding: 8px 10px; border-radius: 6px; background: var(--floor);
        font: 13px/1.5 var(--code); white-space: pre-wrap; overflow-wrap: anywhere;
      }
      .panel .command { background: var(--night); }

      /* A command with a copy button at its top right. It wraps, so it never scrolls the page sideways. */
      .code-block { position: relative; border: 1px solid var(--line); border-radius: 8px; background: var(--night); }
      .code-block-text {
        margin: 0; padding: 12px 46px 12px 14px;
        font: 13px/1.6 var(--code); white-space: pre-wrap; overflow-wrap: anywhere;
      }
      .code-block-copy {
        position: absolute; top: 6px; right: 6px; display: inline-flex; align-items: center; justify-content: center; gap: 6px;
        min-width: 32px; min-height: 32px; padding: 0 7px; border: 0; border-radius: 6px;
        background: var(--night); color: var(--muted); font-size: 13px; cursor: pointer;
      }
      .code-block-copy:hover { background: var(--raised); color: var(--chalk); }
      .code-block-copy svg { width: 16px; height: 16px; fill: none; stroke: currentColor; stroke-width: 1.3; }
      .code-block-label:empty { display: none; }
      .copy-box { position: fixed; top: 0; left: 0; width: 1px; height: 1px; opacity: 0; }
      .step-note { color: var(--dust); font-size: 14px; line-height: 1.45; white-space: pre-wrap; overflow-wrap: anywhere; }
      .exact {
        padding: 10px 12px; border-radius: 6px; background: var(--floor); font-size: 15px;
        white-space: pre-line; overflow-wrap: anywhere;
      }
      .denied li + li { margin-top: 12px; }

      .job-details { border-top: 1px solid var(--raised); padding: 7px 0; }
      .part-body > .job-details:first-child { border-top: 0; }
      .job-details > summary { display: flex; flex-wrap: wrap; align-items: baseline; gap: 2px 10px; cursor: pointer; }
      .job-details > summary::before { content: "+"; width: 1ch; color: var(--dust); font-family: var(--code); }
      .job-details[open] > summary::before { content: "-"; }
      .job-details > .prose { margin-top: 8px; }
      .job-file-name { font-weight: 600; overflow-wrap: anywhere; }
      .job-file-size { color: var(--dust); font-size: 14px; font-variant-numeric: tabular-nums; }
      .job-file-summary { flex-basis: 100%; padding-left: 2ch; color: var(--dust); font-size: 14px; white-space: pre-wrap; overflow-wrap: anywhere; }
      .job-file-text {
        margin: 6px 0 2px; padding: 8px 10px; border-radius: 6px; background: var(--floor);
        font: 13px/1.5 var(--code); white-space: pre-wrap; overflow-wrap: anywhere;
      }
      .job-file-image { display: block; max-width: 100%; height: auto; margin: 6px 0 2px; border: 1px solid var(--line); border-radius: 6px; }
      .job-diff { margin-top: 6px; border-radius: 6px; overflow: hidden; font: 13px/1.5 var(--code); }
      .job-diff-line { display: block; min-height: 1.5em; padding: 0 8px; white-space: pre-wrap; overflow-wrap: anywhere; }
      .job-diff-add { background: var(--diff-add); color: var(--diff-add-text); }
      .job-diff-del { background: var(--diff-del); color: var(--diff-del-text); }
      .job-diff-same { background: var(--floor); color: var(--dust); }
      .job-diff-hunk { background: var(--raised); color: var(--dust); }
      .job-diff-meta { background: var(--raised); font-weight: 600; }

      /* The decision panel. Its bottom padding moves to its last part, because the Post row must reach the bottom edge to stick there. */
      .panel {
        grid-column: 2; grid-row: 1; position: sticky; top: 14px; max-height: calc(100vh - 28px); overflow-y: auto;
        padding: 18px 18px 0; border: 1px solid var(--line); border-radius: 14px; background: var(--floor);
      }
      .panel > * + * { margin-top: 12px; }
      .panel > :last-child:not(.decide) { margin-bottom: 18px; }
      .panel-waits { border-color: var(--accent-line); }
      .panel-title { font: 600 24px/1.2 var(--display); }
      .panel-waits .panel-title { color: var(--accent); }
      .panel > .panel-note { margin-top: 3px; font-size: 15px; }
      .panel > .panel-part { margin-top: 20px; }
      .open-row { display: flex; flex-wrap: wrap; align-items: center; gap: 6px 12px; }
      .open-button { border-color: var(--accent-line); color: var(--accent); }
      .change-link { display: flex; width: fit-content; }
      .run-state { flex: 1 1 auto; font-weight: 600; font-size: 15px; }
      /* A starting check pulses gently, and a running one is green with a small dot. */
      .run-state.starting { animation: run-starting 2s ease-in-out infinite; }
      @keyframes run-starting { 50% { opacity: .45; } }
      .run-state.running { color: var(--proof); }
      .run-state.running::before {
        content: ""; display: inline-block; width: 8px; height: 8px; margin-right: 8px;
        border-radius: 50%; background: var(--proof); vertical-align: 1px;
      }
      @media (prefers-reduced-motion: reduce) {
        .run-state.starting { animation: none; }
      }
      .job-button-quiet { min-height: 34px; padding: 0 12px; border-color: var(--line); font-size: 14px; }

      .sign-in {
        display: block; margin-top: 12px; padding: 13px 16px 12px; border: 1px solid var(--accent-line);
        border-radius: 10px; background: var(--night); text-decoration: none;
      }
      .sign-in:hover { background: var(--raised); }
      .sign-in strong { display: block; color: var(--accent); font: 600 22px/1.2 var(--display); }
      .sign-in code { display: block; margin-top: 3px; font-size: 13px; }
      .real-data {
        display: flex; gap: 9px; align-items: flex-start; margin-top: 10px; padding: 8px 12px; border-radius: 8px;
        background: var(--alarm-floor); color: var(--alarm); font-weight: 600; font-size: 15px; line-height: 1.35;
        overflow-wrap: anywhere;
      }
      .real-data::before {
        content: "!"; flex: none; width: 19px; height: 17px; margin-top: 1px; background: var(--alarm);
        clip-path: polygon(50% 0, 100% 100%, 0 100%); color: var(--alarm-floor);
        font: 700 12px/20px var(--text); text-align: center;
      }
      .check-note { margin-top: 10px; color: var(--dust); font-size: 15px; line-height: 1.35; overflow-wrap: anywhere; }
      .pages { margin-top: 12px; }
      .pages li { padding: 9px 0; border-top: 1px solid var(--line); }
      .page-route { display: block; color: var(--chalk); font: 600 13px/1.45 var(--code); overflow-wrap: anywhere; }
      .pages p { margin-top: 2px; color: var(--dust); font-size: 14px; line-height: 1.4; overflow-wrap: anywhere; }
      .small-part { border-top: 1px solid var(--line); font-size: 14px; }
      .small-part > summary { padding: 9px 0; color: var(--dust); cursor: pointer; }
      .small-part > .job-output { padding-bottom: 12px; }
      .job-output { display: grid; grid-template-columns: auto minmax(0, 1fr); gap: 3px 12px; }
      .job-output dt { color: var(--dust); }
      .job-output dd, .job-output-text, .job-output-list li { min-width: 0; overflow-wrap: anywhere; }

      .field-label { display: block; margin-bottom: 6px; font: 600 18px/1.25 var(--display); }
      .job-input {
        display: block; width: 100%; min-height: 74px; padding: 10px 12px; border: 1px solid var(--line);
        border-radius: 10px; background: var(--night); line-height: 1.4; resize: vertical;
      }
      .job-input::placeholder { color: var(--dust); opacity: 1; }
      .feedback { border: 1px solid var(--line); border-radius: 10px; background: var(--night); }
      .feedback:focus-within { border-color: var(--dust); }
      .feedback .job-input { height: 290px; border: 0; background: transparent; }
      .feedback .job-input:focus-visible { outline: 0; }
      .job-images:empty { display: none; }
      .pasted {
        display: flex; align-items: center; gap: 12px; margin: 0 10px 10px; padding: 8px;
        border-radius: 8px; background: var(--floor);
      }
      .pasted img { flex: none; display: block; width: 72px; height: 50px; object-fit: cover; border-radius: 4px; }
      .pasted-name { min-width: 0; font-size: 14px; line-height: 1.35; overflow-wrap: anywhere; }
      .pasted-name span { display: block; color: var(--dust); }
      .remove {
        flex: none; margin-left: auto; min-height: 36px; padding: 0 10px; border: 1px solid var(--line);
        border-radius: 6px; background: transparent; font-size: 14px; cursor: pointer;
      }
      .remove:hover { border-color: var(--alarm); color: var(--alarm); }
      .send-row { display: flex; flex-wrap: wrap; align-items: center; gap: 6px 12px; margin-top: 10px; }
      .send-row p { flex: 1 1 170px; color: var(--dust); font-size: 14px; line-height: 1.35; }
      .panel > .decide {
        position: sticky; bottom: 0; z-index: 2; margin: 20px -18px 0; padding: 12px 18px 14px;
        border-top: 1px solid var(--line); border-radius: 0 0 13px 13px; background: var(--raised);
      }
      .decide-row { display: flex; gap: 10px; }
      .decide-row > .button { flex: 1 1 0; min-width: 0; }
      .primary-decision {
        flex: 1 1 auto; min-height: 48px; border-color: var(--chalk); background: var(--chalk); color: var(--night);
        font: 600 19px/1 var(--display);
      }
      .primary-decision:hover { border-color: var(--dust); background: var(--dust); }
      .primary-decision:disabled:hover { background: var(--chalk); }
      .quiet-decision { min-height: 48px; border-color: var(--line); color: var(--dust); }
      .quiet-decision:hover { border-color: var(--dust); color: var(--chalk); }
      .reject { min-height: 48px; border-color: var(--alarm); color: var(--alarm); }
      .reject:hover { background: var(--alarm-floor); }
      .decide p { margin-top: 8px; color: var(--dust); font-size: 13px; line-height: 1.35; }

      @media (max-width: 900px) {
        .job-view { padding: 0 16px 40px; }
        .job-head { margin-bottom: 20px; }
        .job-title { font-size: 28px; line-height: 1.16; }
        .job-layout { display: flex; flex-direction: column; gap: 28px; }
        .reading { width: 100%; }
        .panel { position: static; width: 100%; max-height: none; overflow: visible; padding: 16px 16px 0; }
        .panel > :last-child:not(.decide) { margin-bottom: 16px; }
        .panel > .decide { margin: 20px -16px 0; padding: 12px 16px 14px; }
        .feedback .job-input { height: 160px; }
        .pages li { padding: 8px 0; }
        .code-block-text { padding: 10px 44px 10px 12px; }
      }
    `;
    document.head.append(style);
  }

  addStyles();
  view = element('section', 'job-view');
  view.id = 'job-view';
  view.hidden = true;
  document.querySelector('main').after(view);
  window.addEventListener('hashchange', onAddressChange);
  document.addEventListener('board:state', event => {
    fillCardProofs(event.detail).catch(() => {});
    if (viewedJobId !== null) load().catch(() => {});
  });
  if (window.board.state) fillCardProofs(window.board.state).catch(() => {});
  onAddressChange();
})();
