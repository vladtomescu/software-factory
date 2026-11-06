'use strict';

// The job view. A card's link sets the page address to #job/<id>, and this file shows that job in place of the board.
// All text from a job's files goes in as text, never as markup, because agents and ticket authors wrote it.
(() => {
  const POLL_MILLISECONDS = 3000;
  const HASH_PREFIX = '#job/';
  const TICKET_FILE = 'ticket.md';
  const ROUND_FILE = /^round-(\d+)\/(.+)$/;
  const REVIEW_FILE = /^review-(.+)\.md$/;
  const RESULT_WORD = /^[`*\s]*(READY|QUESTION|BLOCKED|passed|gaps_found|runtime-unverified|COMMAND:.*)[`*\s]*$/;
  const CRITERION = /^\s*\d+[.)]\s+(.*)$/;
  const CRITERION_STATUS = /^(.*):\s*[`*]*(proven|failed|unverified)[`*.]*\s*$/i;
  const NONE_WRITTEN = /^none\.?$/i;
  const DELIVERY_FIELDS = ['commitMessage', 'changeTitle', 'changeDescription'];
  const LONG_DIFF_LINES = 2000;

  const { element, post, clientWords, capitalize, isWebAddress } = window.board;

  const drafts = new Map();
  const openState = new Map();
  const fileTexts = new Map();

  let viewedJobId = null;
  let lastSignature = null;
  let lastData = null;
  let viewError = null;
  let loadNumber = 0;
  let pollTimer = null;
  let view = null;

  function names() {
    return window.board.state.displayNames;
  }

  function jobPath(jobId, rest = '') {
    return `/api/jobs/${encodeURIComponent(jobId)}${rest}`;
  }

  function filePath(jobId, name) {
    return jobPath(jobId, `/files/${name.split('/').map(encodeURIComponent).join('/')}`);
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
        const status = CRITERION_STATUS.exec(numbered[1]);
        items.push({ text: status ? status[1].trim() : numbered[1].trim(), status: status ? status[2].toLowerCase() : null, evidence: [] });
      } else if (items.length > 0 && line.trim()) {
        items.at(-1).evidence.push(line.trim().replace(/^[-*]\s+/, ''));
      }
    }
    return items;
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

  // Building blocks

  function section(title, ...children) {
    const node = element('section', 'job-section');
    node.append(element('h3', 'job-section-head', title), ...children);
    return node;
  }

  function note(text) {
    return element('p', 'job-note', text);
  }

  function textBlock(text) {
    return element('div', 'job-text', text);
  }

  function badge(text, kind) {
    return element('span', `job-badge job-badge-${kind}`, text);
  }

  function collapsible(key, summaryNodes, bodyNode, openByDefault) {
    const details = element('details', 'job-details');
    details.open = openState.get(key) ?? openByDefault;
    details.addEventListener('toggle', () => openState.set(key, details.open));
    const summary = element('summary');
    summary.dataset.key = key;
    summary.append(...summaryNodes);
    details.append(summary, bodyNode);
    return details;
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
    const label = element('label', 'job-label', labelText);
    label.htmlFor = key;
    const box = element('textarea', 'job-input');
    box.id = key;
    box.rows = 4;
    box.dataset.key = key;
    box.value = drafts.get(key) ?? '';
    box.addEventListener('input', () => drafts.set(key, box.value));
    return { label, box, key };
  }

  function externalLink(address, text) {
    const link = element('a', 'job-link', text);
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
      const list = element('ul', 'job-list');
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
      await post(jobPath(jobId, `/${route}`), { text: box.box.value });
      drafts.delete(box.key);
    }));
  }

  async function runAction(jobId, action, stop) {
    const reply = await post(jobPath(jobId, `/action/${encodeURIComponent(action.name)}${stop ? '/stop' : ''}`));
    if (reply.outcome !== 'Success') {
      throw new Error(reply.error || `The script of "${action.label}" ended with ${reply.outcome}.`);
    }
  }

  function jobActionBlock(jobId, action) {
    const block = element('div', 'job-action');
    if (!action.isRunning) {
      block.append(button(action.label, `${jobId}:action:${action.name}`, 'button', node => act(node, () => runAction(jobId, action, false))));
      return block;
    }
    block.append(element('p', 'job-action-state', action.isStarting ? `${action.label}: starting` : `${action.label}: running`));
    if (action.output !== null && action.output !== undefined) block.append(outputValue(action.output));
    block.append(button('Stop', `${jobId}:action:${action.name}:stop`, 'button job-button-quiet', node => act(node, () => runAction(jobId, action, true))));
    return block;
  }

  function changeLink(job) {
    const label = `Open ${names().change}`;
    return isWebAddress(job.changeUrl) ? externalLink(job.changeUrl, label) : element('p', 'job-text', job.changeUrl);
  }

  // What waits on the reader

  function decisionAtYou(detail, delivery) {
    const job = detail.job;
    const nodes = [];
    if (job.changeUrl) nodes.push(changeLink(job));

    const approve = button('Approve', `${job.id}:approve`, 'button', node => act(node, () => post(jobPath(job.id, '/approve'))));
    approve.disabled = !delivery;
    nodes.push(approve, note(delivery
      ? `Approve makes one commit, one push and one ${names().change}, with the text on this page.`
      : 'Approve stays off, because the job has no complete delivery text.'));

    const feedback = textBox(job.id, 'feedback', 'Feedback for the builder');
    nodes.push(feedback.label, feedback.box, sendButton('Send feedback', job.id, feedback, 'feedback'), note('Feedback returns the job to Build with a fresh round budget.'));

    nodes.push(button('Reject', `${job.id}:reject`, 'button job-button-danger', node => {
      if (window.confirm('Reject this job? This removes its worktree and ends the job.')) {
        act(node, () => post(jobPath(job.id, '/reject')));
      }
    }), note('Reject removes the worktree and ends the job. Nothing goes out.'));
    return nodes;
  }

  function decisionWhenParked(job) {
    switch (job.parkedFor) {
      case 'Question': {
        const answer = textBox(job.id, 'answer', 'Your answer');
        return [note('The job waits for your answer.'), textBlock(job.reason ?? ''), answer.label, answer.box, sendButton('Send answer', job.id, answer, 'answer')];
      }
      case 'Command': {
        const result = textBox(job.id, 'answer', 'The result of the command');
        return [note('The job waits for you to run this command yourself.'), element('code', 'job-command', job.reason ?? ''), result.label, result.box, sendButton('Send result', job.id, result, 'answer')];
      }
      case 'Blocker':
        return [note('The job waits on a blocker. It starts by itself when the blocker is done.'), textBlock(clientWords(job.reason ?? ''))];
      default:
        return [note('The job is paused. The engine tries again by itself.'), textBlock(clientWords(job.reason ?? ''))];
    }
  }

  function decisionAtDeliver(job) {
    const nodes = [];
    if (job.isDeliveryPending) nodes.push(note('The engine delivers this job now.'));
    if (job.changeUrl) nodes.push(changeLink(job));
    if (job.changeNextStep) nodes.push(element('p', 'job-label', 'Next step'), element('code', 'job-command', job.changeNextStep));
    if (job.targetMoved) {
      nodes.push(element('p', 'job-alert', 'The target branch moved.'));
      if (!job.isDeliveryPending) {
        nodes.push(button('Resync', `${job.id}:resync`, 'button', node => act(node, () => post(jobPath(job.id, '/resync')))), note('Resync brings in the target branch, runs the gate again and pushes.'));
      }
    }
    return nodes;
  }

  function decisionNodes(detail, delivery) {
    const job = detail.job;
    if (job.isRejected) {
      return [note('You rejected this job.'), button('Retry', `${job.id}:retry`, 'button', node => act(node, () => post(jobPath(job.id, '/retry'))))];
    }
    if (job.parkedFor) return decisionWhenParked(job);
    switch (job.station) {
      case 'You': return decisionAtYou(detail, delivery);
      case 'Deliver': return decisionAtDeliver(job);
      case 'Merged': return [note(`The ${names().change} is merged.`), ...(job.changeUrl ? [changeLink(job)] : [])];
      default: return [note('Nothing waits on you. The engine works on this job.')];
    }
  }

  function decisionPanel(detail, delivery) {
    const job = detail.job;
    const atYou = job.station === 'You' && !job.parkedFor && !job.isRejected;
    const panel = element('aside', `job-decision${atYou ? ' job-decision-you' : ''}`);
    panel.append(element('h3', 'job-section-head', atYou ? 'Your decision' : 'State'));
    if (job.reason && !job.parkedFor) panel.append(element('p', 'job-alert', clientWords(job.reason)));
    panel.append(...decisionNodes(detail, delivery));
    if (detail.actions.length > 0) panel.append(...detail.actions.map(action => jobActionBlock(job.id, action)));
    [job.problem, job.fault].filter(Boolean).forEach(text => panel.append(element('p', 'job-alert', clientWords(text))));
    if (viewError) {
      const line = element('p', 'job-alert', viewError);
      line.setAttribute('role', 'alert');
      panel.append(line);
    }
    return panel;
  }

  // What the reader reads

  function summarySection(texts) {
    const text = texts.get('summary.md');
    const summary = sectionOf(text, 'Summary');
    const assumptions = sectionOf(text, 'Assumptions');
    const nodes = [summary ? textBlock(summary) : note('The job has no summary yet.')];
    if (isWrittenOut(assumptions)) nodes.push(element('p', 'job-label', 'Assumptions'), textBlock(assumptions));
    return section('Summary', ...nodes);
  }

  function statusKind(status) {
    if (status === 'proven') return 'good';
    return status === 'failed' ? 'bad' : 'warn';
  }

  function criteriaSection(verifyText, summaryText, criteria) {
    const nodes = [];
    const verdict = lastLine(verifyText);
    if (verifyText && ['passed', 'gaps_found', 'runtime-unverified'].includes(verdict)) {
      nodes.push(badge(`Verifier: ${verdict}`, statusKind(verdict === 'passed' ? 'proven' : verdict === 'gaps_found' ? 'failed' : 'unverified')));
    }
    if (criteria.length === 0) {
      const raw = sectionOf(verifyText, 'Criteria') ?? sectionOf(summaryText, 'Criteria');
      nodes.push(raw ? textBlock(raw) : note('The job has no tested criteria yet.'));
      return section('Criteria and evidence', ...nodes);
    }
    const list = element('ol', 'job-criteria');
    criteria.forEach(item => {
      const row = element('li');
      row.append(badge(item.status ?? 'no status', item.status ? statusKind(item.status) : 'warn'), element('span', 'job-criterion', item.text));
      if (item.evidence.length > 0) row.append(textBlock(item.evidence.join('\n')));
      list.append(row);
    });
    nodes.push(list);
    const gaps = sectionOf(verifyText, 'Gaps');
    if (isWrittenOut(gaps)) nodes.push(element('p', 'job-label', 'Gaps'), textBlock(gaps));
    return section('Criteria and evidence', ...nodes);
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

  function unverifiedSection(items) {
    if (items.length === 0) return section('Runtime-unverified', note('The list is empty.'));
    const list = element('ul', 'job-list job-unverified');
    items.forEach(item => list.append(element('li', 'job-text', item)));
    return section('Runtime-unverified', list);
  }

  function reviewsSection(jobId, files, round, texts) {
    const reviews = round === null ? [] : roundFiles(files, round).map(file => ({ ...file, review: REVIEW_FILE.exec(file.base) })).filter(file => file.review);
    if (reviews.length === 0) return section('Reviews', note('The latest round has no review.'));
    return section('Reviews', ...reviews.map(file => {
      const text = texts.get(file.name) ?? '';
      const verdict = firstLine(text);
      const kind = verdict === 'VERDICT: PASS' ? 'good' : verdict === 'VERDICT: CHANGES' ? 'bad' : 'warn';
      const word = verdict === 'VERDICT: PASS' ? 'Passes' : verdict === 'VERDICT: CHANGES' ? 'Asks for fixes' : 'No verdict';
      return collapsible(`${jobId}:review:${file.name}`, [element('span', 'job-file-name', file.review[1]), badge(word, kind)], textBlock(textAfterFirstLine(text)), kind !== 'good');
    }));
  }

  function deliverySection(delivery) {
    if (!delivery) return section('Commit and text', note('The job has no delivery text yet.'));
    const { change } = names();
    const field = (label, text) => [element('p', 'job-label', label), element('div', 'job-exact', text)];
    return section(
      `Commit and ${change} text`,
      ...field('Commit message', delivery.commitMessage),
      ...field(`${capitalize(change)} title`, delivery.changeTitle),
      ...field(`${capitalize(change)} description`, delivery.changeDescription));
  }

  function deniedSection(job, texts) {
    const runs = parseDeniedRuns(texts.get('runs.jsonl'));
    if (runs.length === 0 && job.deniedCommands.length === 0) return section('Denied commands', note('No run was denied a command.'));
    if (runs.length === 0) runs.push({ agent: 'A run', round: job.round, commands: job.deniedCommands });
    const list = element('ul', 'job-list');
    runs.forEach(run => {
      const row = element('li');
      row.append(element('span', 'job-label', `Round ${run.round}, ${run.agent}`));
      run.commands.forEach(command => row.append(element('code', 'job-command', command)));
      list.append(row);
    });
    return section('Denied commands', list);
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

  function diffSection(jobId, diff) {
    if (diff.problem) return section('Diff', note(clientWords(diff.problem)));
    if (!diff.text) return section('Diff', note('The job changes nothing yet.'));
    const files = splitDiff(diff.text);
    const lineCount = files.reduce((total, file) => total + file.lines.length, 0);
    const nodes = files.map(file => collapsible(
      `${jobId}:diff:${file.head}`,
      [element('span', 'job-file-name', diffFileName(file.head)), element('span', 'job-file-size', diffCounts(file.lines))],
      diffBody(file.lines),
      lineCount <= LONG_DIFF_LINES));
    if (diff.isTruncated) nodes.unshift(element('p', 'job-alert', 'This diff is too long for the board, so it ends early. Read the rest in the worktree.'));
    return section('Diff', ...nodes);
  }

  function filesSection(jobId, files, texts) {
    return section('Job files', ...files.map(file => {
      const text = texts.get(file.name) ?? '';
      const fileSummary = sectionOf(text, 'Summary');
      const label = file.name === TICKET_FILE ? `${capitalize(names().ticket)} text` : file.name;
      const head = [element('span', 'job-file-name', label), element('span', 'job-file-size', `${file.size} bytes`)];
      if (fileSummary) head.push(element('span', 'job-file-summary', fileSummary));
      return collapsible(`${jobId}:file:${file.name}`, head, element('pre', 'job-file-text', text), false);
    }));
  }

  // The page

  function jobHeader(job) {
    const header = element('header', 'job-header');
    const back = element('a', 'job-back', 'Back to the board');
    back.href = '#';
    const facts = element('p', 'job-facts');
    const ticketLabel = `${capitalize(names().ticket)} ${job.ticketId}`;
    facts.append(isWebAddress(job.ticketUrl) ? externalLink(job.ticketUrl, ticketLabel) : element('span', '', ticketLabel));
    facts.append(element('span', '', `At ${job.station}`));
    if (job.round > 0) facts.append(element('span', '', `Round ${job.round} of ${window.board.state.rounds}`));
    facts.append(element('span', '', `Touches ${job.runCount}`));
    header.append(back, element('h2', 'job-title', job.title), facts);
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
    const round = latestRound(detail.files);
    const verifyText = round === null ? null : texts.get(`round-${round}/verify.md`) ?? null;
    const summaryText = texts.get('summary.md') ?? null;
    const criteria = parseCriteria(sectionOf(verifyText, 'Criteria') ?? sectionOf(summaryText, 'Criteria'));
    const delivery = parseDelivery(texts.get('delivery.json'));

    const reading = element('div', 'job-reading');
    reading.append(
      summarySection(texts),
      criteriaSection(verifyText, summaryText, criteria),
      unverifiedSection(unverifiedItems(job, verifyText, summaryText, criteria)),
      reviewsSection(job.id, detail.files, round, texts),
      deliverySection(delivery),
      deniedSection(job, texts),
      diffSection(job.id, diff),
      filesSection(job.id, detail.files, texts));

    const layout = element('div', 'job-layout');
    layout.append(decisionPanel(detail, delivery), reading);
    view.replaceChildren(jobHeader(job), layout);
    restoreFocus(focus);
  }

  function renderMissing(message) {
    lastData = null;
    const back = element('a', 'job-back', 'Back to the board');
    back.href = '#';
    view.replaceChildren(back, note(message));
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
    const [texts, diff] = await Promise.all([readFileTexts(jobId, detail.files), readDiff(jobId)]);
    if (number !== loadNumber) return;
    lastSignature = text;
    render({ detail, texts, diff });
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
    viewedJobId = jobId;
    lastSignature = null;
    lastData = null;
    viewError = null;
    fileTexts.clear();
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
      .job-view { padding: 14px 20px 40px; border-top: 1px solid var(--steel); }
      .job-header { margin-bottom: 14px; }
      .job-back { color: var(--ink-soft); }
      .job-title { margin-top: 8px; font: 600 26px/1.15 var(--type-narrow); overflow-wrap: anywhere; }
      .job-facts { display: flex; flex-wrap: wrap; gap: 0 16px; margin-top: 4px; color: var(--ink-soft); }
      .job-layout { display: grid; grid-template-columns: minmax(0, 1fr) 360px; gap: 18px; align-items: start; }
      .job-reading { grid-column: 1; grid-row: 1; display: flex; flex-direction: column; gap: 14px; min-width: 0; }
      .job-decision {
        grid-column: 2; grid-row: 1; position: sticky; top: 12px; display: flex; flex-direction: column; gap: 8px;
        max-height: calc(100vh - 24px); overflow-y: auto; padding: 22px 14px 14px; border: 1px solid var(--steel);
        border-radius: 2px; background: var(--plate);
      }
      .job-decision .button { align-self: flex-start; }
      .job-decision-you {
        border-color: var(--ink); background-color: var(--safety-pale);
        background-image: repeating-linear-gradient(-45deg, var(--ink) 0 9px, var(--safety) 9px 18px);
        background-repeat: no-repeat; background-size: 100% 10px;
      }
      .job-section { padding: 10px 12px 12px; border: 1px solid var(--steel); border-radius: 2px; background: var(--plate); }
      .job-section-head { margin: 0 0 8px; font: 600 19px/1.15 var(--type-narrow); }
      .job-text, .job-exact, .job-output-text { white-space: pre-wrap; overflow-wrap: anywhere; }
      .job-exact { padding: 6px 8px; border-left: 3px solid var(--ink); background: var(--enamel); font: 13px/1.4 var(--type-command); }
      .job-label { display: block; margin: 8px 0 2px; font-weight: 600; }
      .job-note { margin: 0; color: var(--ink-soft); }
      .job-alert { margin: 0; color: var(--signal); font-weight: 600; overflow-wrap: anywhere; white-space: pre-wrap; }
      .job-command {
        display: block; margin: 2px 0; padding: 5px 7px; background: var(--ink); color: var(--plate);
        font: 13px/1.35 var(--type-command); white-space: pre-wrap; overflow-wrap: anywhere; user-select: all;
      }
      .job-link { font-weight: 600; overflow-wrap: anywhere; }
      .job-input {
        width: 100%; padding: 6px 8px; border: 1px solid var(--ink); border-radius: 2px; background: #fff;
        color: var(--ink); font: inherit; resize: vertical;
      }
      .job-button-quiet { background: var(--plate); color: var(--ink); }
      .job-button-quiet:hover { background: var(--enamel); }
      .job-button-danger { border-color: var(--signal); background: var(--plate); color: var(--signal); }
      .job-button-danger:hover { background: var(--signal); color: #fff; }
      .job-action { display: flex; flex-direction: column; gap: 6px; padding-top: 8px; border-top: 1px solid var(--steel); }
      .job-action-state { margin: 0; font-weight: 600; }
      .job-output { display: grid; grid-template-columns: auto minmax(0, 1fr); gap: 2px 10px; margin: 0; }
      .job-output dt { color: var(--ink-soft); }
      .job-list { margin: 0; padding-left: 18px; }
      .job-list li + li { margin-top: 6px; }
      .job-unverified li { font-weight: 600; }
      .job-criteria { display: flex; flex-direction: column; gap: 8px; margin: 8px 0 0; padding-left: 22px; }
      .job-criterion { margin-left: 8px; font-weight: 600; overflow-wrap: anywhere; }
      .job-criteria .job-text { margin-top: 3px; color: var(--ink-soft); }
      .job-badge { display: inline-block; padding: 0 6px; font-weight: 600; font-size: 13px; border: 1px solid currentColor; }
      .job-badge-good { color: var(--lamp); }
      .job-badge-bad { background: var(--signal); border-color: var(--signal); color: #fff; }
      .job-badge-warn { background: var(--safety); border-color: var(--ink); color: var(--ink); }
      .job-details { border-top: 1px solid var(--enamel); padding: 5px 0; }
      .job-details > summary { display: flex; flex-wrap: wrap; align-items: baseline; gap: 2px 10px; cursor: pointer; }
      .job-details > summary::before { content: "+"; width: 1ch; font-family: var(--type-command); }
      .job-details[open] > summary::before { content: "-"; }
      .job-file-name { font-weight: 600; overflow-wrap: anywhere; }
      .job-file-size { color: var(--ink-soft); font-variant-numeric: tabular-nums; }
      .job-file-summary { flex-basis: 100%; padding-left: 2ch; color: var(--ink-soft); white-space: pre-wrap; overflow-wrap: anywhere; }
      .job-file-text { margin: 6px 0 2px; padding: 6px 8px; background: var(--enamel); font: 13px/1.4 var(--type-command); white-space: pre-wrap; overflow-wrap: anywhere; }
      .job-diff { margin-top: 4px; font: 13px/1.35 var(--type-command); }
      .job-diff-line { display: block; min-height: 1.35em; padding: 0 6px; white-space: pre-wrap; overflow-wrap: anywhere; }
      .job-diff-add { background: #d8efdf; }
      .job-diff-del { background: #f6d9d5; }
      .job-diff-hunk { background: var(--enamel); color: var(--ink-soft); }
      .job-diff-meta { color: var(--ink-soft); }
      @media (max-width: 900px) {
        .job-layout { display: flex; flex-direction: column; }
        .job-decision { position: static; max-height: none; width: 100%; }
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
  document.addEventListener('board:state', () => {
    if (viewedJobId !== null) load().catch(() => {});
  });
  onAddressChange();
})();
