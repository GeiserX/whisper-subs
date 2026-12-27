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
    className: '', textContent: '', style: {}, children: [], listeners: {},
    setAttribute() {},
    addEventListener(type, fn) { el.listeners[type] = fn; },
    appendChild(child) { child.parentNode = el; el.children.push(child); },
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
  const page = { timers: [], observed: [], requests: [], toasts: [], row: element(), content: element(), itemType: 'Movie', adminAnswer: null, user: null, failCapabilities: false };
  const observers = [];
  const window = {
    innerWidth: 1920,
    location: { hash: '#/details?id=item1' },
    addEventListener() {},
  };
  const document = {
    body: null,
    addEventListener() {},
    createElement: element,
    querySelector: () => ({ querySelector: selector => {
      if (selector === '.detailPagePrimaryContent') return page.content;
      return selector === '.btnWhisperSubsTranslate' ? page.list() : page.row;
    } }),
  };
  const context = createContext({
    window, document, URLSearchParams,
    console: { log() {}, debug() {} },
    setTimeout: fn => page.timers.push(fn),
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

  /** Runs every timer that is due, and lets the promises they start settle. */
  page.tick = async () => {
    const due = page.timers.slice();
    page.timers.fill(null);
    for (const fn of due) fn?.();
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
        if (url.endsWith('/Request')) return { state: 'Pending', itemCount: 2 };
        return null;
      },
    };
    window.Dashboard = context.Dashboard = { alert: message => page.toasts.push(message) };
  };
  page.signIn = (id, admin) => { page.user = { Id: id, Policy: { IsAdministrator: admin } }; };
  /** Jellyfin renders an item page: new button row, then a DOM mutation. */
  page.openItem = async (width = 1920) => {
    window.innerWidth = width;
    page.row = element();
    page.content = element();
    for (const o of observers) o.callback([]);
    await page.tick();
  };
  page.button = () => page.row.querySelector('.btnWhisperSubsDetail');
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
    assert.equal(page.toasts.at(-1), 'WhisperSubs: Queued 1 item(s) for subtitle generation');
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
    assert.equal(page.toasts.at(-1).message, 'WhisperSubs: Nothing is set up');
  },

  async 'a request shows on the button at once and cannot be sent twice'() {
    const page = await signedInPage('viewer', false);
    await page.openItem();
    page.button().listeners.click({ preventDefault() {} });
    await page.tick();
    await page.tick();
    assert.equal(page.toasts.at(-1), 'WhisperSubs: Requested 2 titles — pending admin approval');
    assert.equal(page.button().label.textContent, 'Awaiting approval');
    assert.equal(page.button().disabled, true);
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
