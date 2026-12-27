#!/usr/bin/env node
// Runs Web/whisperSubs.js the way Jellyfin loads it: from <head>, before <body> exists and before
// anyone is signed in (issue #259). check-web-js.mjs only parses the file, so it cannot see a script
// that throws on its first line of real work.
//
// Run: node scripts/test-web-client.mjs

import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createContext, runInContext } from 'node:vm';

const source = readFileSync(new URL('../Web/whisperSubs.js', import.meta.url), 'utf8');

/** Enough of an element for the script to build its button on: children are found by class name. */
function element() {
  const el = {
    className: '', style: {}, children: [], listeners: {}, isConnected: true,
    text: '',
    get textContent() { return el.text; },
    set textContent(value) { el.text = value; el.children.length = 0; },
    setAttribute() {},
    remove() { el.isConnected = false; el.parentNode.children.splice(el.parentNode.children.indexOf(el), 1); },
    addEventListener(type, fn) { el.listeners[type] = fn; },
    appendChild(child) { child.parentNode?.children.splice(child.parentNode.children.indexOf(child), 1); child.parentNode = el; el.children.push(child); },
    insertAdjacentElement(where, other) { (where === 'afterbegin' ? el : el.parentNode).appendChild(other); },
    querySelector(selector) {
      if (selector === '.detailButton-icon-text') return (el.label ??= element());
      return el.children.find(c => c.className.split(' ').includes(selector.slice(1))) ?? null;
    },
  };
  return el;
}

/** Loads the script into a page with no body, no ApiClient and nobody signed in. */
function loadPage() {
  const page = { timers: [], observed: [], requests: [], toasts: [], row: element(), content: element(), itemType: 'Movie', adminAnswer: null, requestStatus: null, jobs: [], user: null, failCapabilities: false };
  const observers = [];
  const kept = []; // every page opened so far: Jellyfin leaves them in the document, hidden
  const window = {
    innerWidth: 1920,
    location: { hash: '#/details?id=item1' },
    addEventListener(type, fn) { if (type === 'resize') page.resized = fn; },
  };
  const document = {
    body: null,
    addEventListener(type, fn) { if (type === 'visibilitychange') page.shown = fn; },
    createElement: element,
    querySelectorAll: selectors => kept.flatMap(p => [...p.row.children, ...p.content.children])
      .filter(el => selectors.split(', ').some(s => el.className.split(' ').includes(s.slice(1)))),
    querySelector: () => ({ querySelector: selector => {
      if (selector === '.detailPagePrimaryContent') return page.content;
      if (selector === '.whisperSubsJobStatus') return page.content.querySelector(selector);
      if (selector === '.whisperSubsTranslateStatus') return page.content.querySelector(selector);
      return selector === '.btnWhisperSubsTranslate' ? page.list() : page.row;
    } }),
  };
  const context = createContext({
    window, document, URLSearchParams,
    console: { log() {}, debug() {} },
    setTimeout: (fn, delay) => page.timers.push({ fn, delay }),
    clearTimeout: id => { page.timers[id - 1] = null; },
    MutationObserver: class {
      constructor(callback) { this.callback = callback; }
      observe(target) {
        assert.ok(target, 'observed a null body');
        page.observed.push(target);
        observers.push(this);
      }
      disconnect() {}
    },
  });

  /** Runs every timer due within ms, and lets the promises they start settle. */
  page.tick = async (ms = 500) => {
    const due = page.timers.map((t, i) => t && t.delay <= ms ? i : -1).filter(i => i >= 0);
    for (const i of due) { const { fn } = page.timers[i]; page.timers[i] = null; fn(); }
    for (let i = 0; i < 20; i++) await null;
  };
  page.addBody = () => { document.body = element(); };
  page.addApiClient = () => {
    window.ApiClient = context.ApiClient = {
      getCurrentUserId: () => page.user?.Id ?? null,
      getCurrentUser: async () => { if (page.failUser) throw { status: 500 }; const user = page.user; await page.adminAnswer; return user; },
      getItem: async () => ({ Type: page.itemType }),
      getUrl: path => path,
      ajax: async ({ url }) => {
        page.requests.push(url);
        if (url.endsWith('Capabilities')) {
          if (page.failCapabilities) throw { status: 401 };
          return { enabled: true };
        }
        if (url.endsWith('TranslationTargets')) return [{ code: 'fr', name: 'French' }];
        if (url.endsWith('GenerateAll')) {
          if (page.refusal) throw { status: 409, json: async () => ({ error: page.refusal }) };
          return { queued: 1 };
        }
        if (url.endsWith('/Translate')) return { queued: 1 };
        if (url.endsWith('/Jobs')) {
          if (page.failJobs) throw { status: 500 };
          return { jobs: page.jobs };
        }
        if (url.endsWith('/Request') && page.slowRequest) await page.slowRequest;
        if (url.endsWith('/Request')) return { state: 'Pending', itemCount: 2 };
        if (url.endsWith('/RequestStatus')) return page.requestStatus;
        return null;
      },
    };
    window.Dashboard = context.Dashboard = { alert: message => page.toasts.push(message) };
  };
  page.signIn = (id, admin) => { page.user = { Id: id, Policy: { IsAdministrator: admin } }; };
  /** Jellyfin renders an item page: new button row, then a DOM mutation. */
  page.openItem = async (width = 1920, id = 'item1') => {
    window.innerWidth = width;
    window.location.hash = '#/details?id=' + id;
    kept.push({ id, row: page.row = element(), content: page.content = element() });
    for (const o of observers) o.callback([]);
    await page.tick();
  };
  /** Jellyfin shows an item page it kept. */
  page.goBack = async id => {
    window.location.hash = '#/details?id=' + id;
    Object.assign(page, kept.find(p => p.id === id));
    for (const o of observers) o.callback([]);
    await page.tick();
  };
  page.resize = width => { window.innerWidth = width; page.resized(); };
  page.button = () => page.row.querySelector('.btnWhisperSubsDetail');
  /** The status lines under the title, as a person reads them. */
  page.lines = () => (page.content.querySelector('.whisperSubsJobStatus')?.children ?? [])
    .map(line => line.children.map(part => part.textContent).join(''));
  page.press = async () => { page.button().listeners.click({ preventDefault() {} }); await page.tick(); };
  page.list = () => page.row.querySelector('.btnWhisperSubsTranslate') ?? page.content.querySelector('.btnWhisperSubsTranslate');

  runInContext(source, context, { filename: 'Web/whisperSubs.js' });
  return page;
}

async function signedInPage(id, admin) {
  const page = loadPage();
  page.addBody();
  page.addApiClient();
  page.signIn(id, admin);
  await page.tick();
  return page;
}

const tests = {
  async 'waits for the body and for a signed-in user, then adds the controls'() {
    const page = loadPage();
    await page.tick();
    page.addBody();
    await page.tick();
    page.addApiClient();
    await page.tick();
    assert.deepEqual(page.requests, [], 'asked the server before anyone signed in');

    page.signIn('viewer', false);
    await page.tick();
    assert.equal(page.observed.length, 1);
    await page.openItem();
    assert.equal(page.button()?.label.textContent, 'Request Subs');
    assert.ok(page.list(), 'no "Translate into" list');
  },

  async 'a user who is already signed in still waits for the body'() {
    const page = loadPage();
    page.addApiClient();
    page.signIn('admin', true);
    await page.tick();
    page.addBody();
    await page.tick();
    await page.openItem();
    assert.equal(page.button()?.label.textContent, 'Subtitles');
  },

  async 'a second user on the same page gets their own controls'() {
    const page = await signedInPage('admin', true);
    await page.openItem();
    assert.equal(page.button()?.label.textContent, 'Subtitles');

    page.signIn('viewer', false);
    await page.openItem();
    assert.equal(page.button()?.label.textContent, 'Request Subs');
  },

  async 'an answer for the user who just signed out is dropped'() {
    const page = await signedInPage('viewer', false);
    let answer;
    page.adminAnswer = new Promise(resolve => { answer = resolve; });
    page.signIn('admin', true);
    await page.openItem();
    page.signIn('viewer', false);
    answer();
    await page.tick();
    assert.equal(page.button(), null, 'the viewer got the admin button');
  },

  async 'only item types the server accepts get controls'() {
    const page = await signedInPage('admin', true);
    for (const [type, button, list] of [['Series', true, true], ['Audio', true, false], ['Person', false, false], ['BoxSet', false, false], ['Program', false, false]]) {
      page.itemType = type;
      await page.openItem();
      assert.deepEqual([!!page.button(), !!page.list()], [button, list], type);
    }
  },

  async 'the message never sits in the title row, and in a narrow window neither does the list'() {
    const page = await signedInPage('admin', true);
    for (const [width, listInRow] of [[1920, true], [768, false]]) {
      await page.openItem(width);
      assert.equal(!!page.row.querySelector('.btnWhisperSubsTranslate'), listInRow, `${width} px`);
      assert.ok(page.list(), `no list at ${width} px`);
      assert.ok(page.content.querySelector('.whisperSubsTranslateStatus'), `no message area at ${width} px`);
      page.resize(1920 + 768 - width);
      assert.equal(!!page.row.querySelector('.btnWhisperSubsTranslate'), !listInRow, `resized from ${width} px`);
      assert.ok(page.list(), `list lost on resize from ${width} px`);
    }
  },

  async 'a failed capabilities lookup is asked again on the next item'() {
    const page = await signedInPage('viewer', false);
    page.failCapabilities = true;
    page.signIn('viewer2', false);
    await page.openItem();
    assert.equal(page.button(), null);

    page.failCapabilities = false;
    await page.openItem();
    assert.equal(page.button()?.label.textContent, 'Request Subs');
  },

  async 'pressing the button tells the person what happened'() {
    const page = await signedInPage('admin', true);
    await page.openItem();
    page.button().listeners.click({ preventDefault() {} });
    await page.tick();
    assert.deepEqual(page.toasts, ['WhisperSubs: Accepted for 1 title(s). Subtitles already made are kept.'], 'one message per press');
  },
};

Object.assign(tests, {
  async 'an admin whose role lookup fails is not offered the viewer button'() {
    const page = await signedInPage('viewer', false);
    page.signIn('admin', true);
    page.failUser = true;
    await page.openItem();
    assert.equal(page.button(), null);
    page.failUser = false;
    await page.openItem();
    assert.equal(page.button()?.label.textContent, 'Subtitles');
  },

  async 'the reason the server gives for refusing stays on screen'() {
    const page = await signedInPage('admin', true);
    page.refusal = 'Nothing is set up';
    await page.openItem();
    page.button().listeners.click({ preventDefault() {} });
    await page.tick();
    assert.deepEqual(page.toasts.map(t => t.message), ['WhisperSubs: Nothing is set up']);
  },

  async 'a request shows on the button at once and cannot be sent twice'() {
    const page = await signedInPage('viewer', false);
    await page.openItem();
    page.button().listeners.click({ preventDefault() {} });
    await page.tick();
    await page.tick(3000);
    assert.equal(page.toasts.at(-1), 'WhisperSubs: Requested 2 titles — pending admin approval');
    assert.equal(page.button().label.textContent, 'Awaiting approval');
    assert.equal(page.button().disabled, true);
  },

  async 'a declined request frees the button, a failed lookup does not'() {
    const page = await signedInPage('viewer', false);
    page.requestStatus = { enabled: true, state: 'Pending' };
    await page.openItem();
    assert.equal(page.button().label.textContent, 'Awaiting approval');
    page.requestStatus = null;
    await page.tick(15000);
    assert.equal(page.button().disabled, true, 'a failed lookup freed the button');
    page.requestStatus = { enabled: true, state: null };
    await page.tick(15000);
    assert.equal(page.button().label.textContent, 'Request Subs');
    assert.equal(page.button().disabled, false);
  },
});

/** One row of the admin's job status. */
const job = (state, more) => ({ target: null, waiting: 0, running: 0, made: 0, nothingNew: 0, failed: 0, retrying: false, progress: 0, reason: null, endedAt: null, ...state, ...more });
const today = new Date();
const at = today.toLocaleString([], { hour: '2-digit', minute: '2-digit' });

Object.assign(tests, {
  async 'the page follows a job from the press to the end, and then stops asking'() {
    const page = await signedInPage('admin', true);
    await page.openItem();
    assert.deepEqual(page.lines(), [], 'a title nobody asked for says nothing');
    page.jobs = [job({ waiting: 1 })];
    await page.press();
    assert.deepEqual(page.lines(), ['Subtitles: Waiting in the queue.']);
    page.jobs = [job({ running: 1 }, { progress: 45 })];
    await page.tick(5000);
    assert.deepEqual(page.lines(), ['Subtitles: Being made now. 45%']);
    page.jobs = [job({ made: 1 }, { endedAt: today.toISOString() })];
    await page.tick(5000);
    assert.deepEqual(page.lines(), [`Subtitles: Made at ${at}. Reload this page to choose it in the list.`]);
    const asked = page.requests.length;
    await page.tick(60000);
    assert.equal(page.requests.length, asked, 'still asking after the end');
  },

  async 'a second press that makes nothing says so'() {
    const page = await signedInPage('admin', true);
    page.jobs = [job({ made: 1 }, { endedAt: today.toISOString() })];
    await page.openItem();
    assert.deepEqual(page.lines(), [`Subtitles: Made at ${at}.`], 'nothing to reload: the page was opened after it');
    page.jobs = [job({ nothingNew: 1 }, { endedAt: today.toISOString() })];
    await page.press();
    assert.deepEqual(page.lines(), [`Subtitles: Checked at ${at}. There was nothing new to make.`]);
  },

  async 'an admin reads why a job failed, waits or is tried again'() {
    const page = await signedInPage('admin', true);
    for (const [row, text] of [
      [job({ failed: 1 }, { reason: 'Disk full', endedAt: today.toISOString() }), `Subtitles: Failed at ${at}. Disk full`],
      [job({ waiting: 1 }, { reason: 'whisper-cli cannot start' }), 'Subtitles: Waiting in the queue. whisper-cli cannot start'],
      [job({ waiting: 1 }, { retrying: true }), 'Subtitles: The last try failed. Waiting to try again.'],
      [job({ running: 1 }, { target: 'fr' }), 'French: Being made now.'],
    ]) {
      page.jobs = [row];
      await page.openItem();
      assert.deepEqual(page.lines(), [text]);
    }
  },

  async 'a season shows how many titles are in each state'() {
    const page = await signedInPage('admin', true);
    page.itemType = 'Season';
    page.jobs = [job({ running: 1, waiting: 6, made: 3, failed: 1 }, { progress: 45, reason: 'Disk full' })];
    await page.openItem();
    assert.deepEqual(page.lines(), ['Subtitles: 1 being made now, 6 waiting, 3 made, 1 failed. Disk full']);
  },

  async 'a failed lookup after a press is asked again'() {
    const page = await signedInPage('admin', true);
    await page.openItem();
    page.failJobs = true;
    await page.press();
    page.failJobs = false;
    page.jobs = [job({ running: 1 })];
    await page.tick(15000);
    assert.deepEqual(page.lines(), ['Subtitles: Being made now.']);
  },

  async 'a failed first lookup is asked again'() {
    const page = await signedInPage('admin', true);
    page.failJobs = true;
    await page.openItem();
    page.failJobs = false;
    page.jobs = [job({ running: 1 })];
    await page.tick(15000);
    assert.deepEqual(page.lines(), ['Subtitles: Being made now.']);
  },

  async 'the job line replaces the message of a new translation'() {
    const page = await signedInPage('admin', true);
    await page.openItem();
    const pick = async () => { page.list().value = 'fr'; page.list().listeners.change(); await page.tick(); };
    const message = () => page.content.querySelector('.whisperSubsTranslateStatus').textContent;
    page.failJobs = true;
    await pick();
    assert.match(message(), /Queued 1 title\(s\) for French/, 'no line to replace it');
    page.failJobs = false;
    page.jobs = [job({ waiting: 1 }, { target: 'fr' })];
    await pick();
    assert.equal(message(), '');
    assert.deepEqual(page.lines(), ['French: Waiting in the queue.']);
  },

  async 'a viewer reads what happened to the request, and never a reason'() {
    const page = await signedInPage('viewer', false);
    const request = (state, more) => ({ target: null, state, running: false, updatedAt: today.toISOString(), reason: 'secret', ...more });
    for (const [row, text] of [
      [request('Pending'), 'Subtitles: Waiting for an admin to approve your request.'],
      [request('Queued'), 'Subtitles: Approved, and waiting in the queue.'],
      [request('Queued', { running: true }), 'Subtitles: Being made now.'],
      [request('Completed'), `Subtitles: Your request was finished at ${at}.`],
      [request('Declined'), `Subtitles: An admin declined your request at ${at}.`],
      [request('Failed', { target: 'fr' }), `French: Your request failed at ${at}. Ask the admin of this server.`],
    ]) {
      page.requestStatus = { enabled: true, state: null, requests: [row] };
      await page.openItem();
      assert.deepEqual(page.lines(), [text]);
    }
    assert.ok(!page.requests.some(url => url.endsWith('/Jobs')), 'a viewer asked the admin endpoint');
  },

  async 'the lines of one user are not shown to the next'() {
    const page = await signedInPage('admin', true);
    page.jobs = [job({ running: 1 })];
    await page.openItem();
    page.signIn('viewer', false);
    page.jobs = [job({ failed: 1 }, { reason: 'secret', endedAt: today.toISOString() })];
    await page.tick(15000);
    assert.deepEqual(page.lines(), ['Subtitles: Being made now.'], 'asked as the wrong user');
    await page.openItem();
    assert.deepEqual(page.lines(), []);
  },

  async 'a page Jellyfin kept loses the controls and reasons of the last user'() {
    const page = await signedInPage('admin', true);
    page.jobs = [job({ failed: 1 }, { reason: 'secret', endedAt: today.toISOString() })];
    await page.openItem();
    assert.match(page.lines()[0], /secret/);
    page.signIn('viewer', false);
    await page.goBack('item1');
    assert.deepEqual(page.lines(), []);
    assert.equal(page.button().label.textContent, 'Request Subs');
  },

  async 'back on a page Jellyfin kept, a request still gets its answer'() {
    const page = await signedInPage('viewer', false);
    await page.openItem();
    await page.openItem(1920, 'item2');
    await page.goBack('item1');
    await page.press();
    page.requestStatus = { enabled: true, state: null, requests: [{ target: null, state: 'Declined', updatedAt: today.toISOString() }] };
    await page.tick(15000);
    assert.equal(page.button().disabled, false, 'the button stayed locked');
    assert.deepEqual(page.lines(), [`Subtitles: An admin declined your request at ${at}.`]);
  },

  async 'back on a page Jellyfin kept, the lines are asked again'() {
    const page = await signedInPage('admin', true);
    await page.openItem();
    await page.openItem(1920, 'item2');
    page.jobs = [job({ waiting: 1 })];
    await page.goBack('item1');
    assert.deepEqual(page.lines(), ['Subtitles: Waiting in the queue.']);
  },

  async 'back in the tab, the lines are asked again'() {
    const page = await signedInPage('admin', true);
    await page.openItem();
    page.jobs = [job({ waiting: 1 })];
    page.shown();
    await page.tick();
    assert.deepEqual(page.lines(), ['Subtitles: Waiting in the queue.']);
  },

  async 'an episode that leaves the request of its season does not go silent'() {
    const page = await signedInPage('viewer', false);
    page.requestStatus = { enabled: true, state: 'Queued', requests: [{ target: null, state: 'Queued', updatedAt: today.toISOString() }] };
    await page.openItem();
    assert.equal(page.button().label.textContent, 'Requested', 'the line says whether it waits or runs');
    page.requestStatus = { enabled: true, state: null, requests: [] };
    await page.tick(15000);
    assert.deepEqual(page.lines(), ['Subtitles: No longer waiting. Reload this page to see whether the subtitle was made.']);
  },

  async 'an answer that arrives during a press does not free the button'() {
    const page = await signedInPage('viewer', false);
    page.requestStatus = { enabled: true, state: null, requests: [{ target: 'fr', state: 'Pending', updatedAt: today.toISOString() }] };
    await page.openItem();
    let answer;
    page.slowRequest = new Promise(resolve => { answer = resolve; });
    await page.press();
    await page.tick(15000);
    assert.equal(page.button().disabled, true);
    answer();
    await page.tick();
  },

  async 'a finished request does not promise a new subtitle'() {
    const page = await signedInPage('viewer', false);
    const request = state => ({ enabled: true, state: null, requests: [{ target: null, state, updatedAt: today.toISOString() }] });
    page.requestStatus = request('Queued');
    await page.openItem();
    page.requestStatus = request('Completed');
    await page.tick(15000);
    assert.deepEqual(page.lines(), [`Subtitles: Your request was finished at ${at}. If the subtitle is not in the list, reload this page.`]);
  },

  async 'the message of a translation goes when its line comes later'() {
    const page = await signedInPage('admin', true);
    await page.openItem();
    page.failJobs = true;
    page.list().value = 'fr';
    page.list().listeners.change();
    await page.tick();
    const message = () => page.content.querySelector('.whisperSubsTranslateStatus').textContent;
    assert.match(message(), /Queued 1/);
    page.failJobs = false;
    page.jobs = [job({ failed: 1 }, { target: 'fr', endedAt: today.toISOString() })];
    await page.tick(15000);
    assert.equal(message(), '');
  },
});

let failures = 0;
for (const [name, run] of Object.entries(tests)) {
  try {
    await run();
    console.log(`✓ ${name}`);
  } catch (err) {
    failures++;
    console.error(`✗ ${name}\n  ${err.message}`);
  }
}
process.exit(failures ? 1 : 0);
