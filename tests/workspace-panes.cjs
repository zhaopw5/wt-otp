'use strict';

// Offline test of the shipped xterm renderer. No credentials or remote sessions.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const {pathToFileURL} = require('node:url');
const {chromium} = require('playwright-core');
const root = path.resolve(process.argv[2] || path.join(__dirname, '..'));

async function check(browser) {
  const page = await browser.newPage({viewport: {width: 1280, height: 760}, offline: true});
  page.setDefaultTimeout(6000);
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  page.on('request', r => { if (r.url().startsWith('http')) errors.push(r.url()); });
  await page.addInitScript(() => {
    window.sent = [];
    window.chrome ||= {};
    window.chrome.webview = {
      postMessage: m => sent.push(m),
      addEventListener: (_, fn) => window.incoming = m => fn({data: m})
    };
  });
  await page.goto(pathToFileURL(path.join(root, 'gui/Web/index.html')).href);
  const send = m => page.evaluate(value => incoming(value), m);
  const messages = type => page.evaluate(t => sent.filter(m => m.type === t), type);
  const click = selector => page.locator(selector).click();
  const pane = id => page.locator('.pane[data-id="' + id + '"]');
  const rect = id => pane(id).boundingBox();
  const flush = () => page.evaluate(() => new Promise(done =>
    requestAnimationFrame(() => requestAnimationFrame(() => done()))));
  const shot = async name => {
    if (process.env.PANE_SHOTS) await page.screenshot({path: path.join(process.env.PANE_SHOTS, name + '.png')});
  };
  const profiles = ['alpha', 'beta', 'gamma', 'codes'].map(name => ({
    name, account: 'demo', hasAuthenticator: name !== 'beta',
    period: name === 'beta' ? 0 : 30, canConnect: name !== 'codes'
  }));
  function translations(language) {
    const bundle = JSON.parse(fs.readFileSync(path.join(root, 'locale', language + '.json')));
    const labels = Object.fromEntries(Object.entries(bundle).filter(([k]) => k.startsWith('ui.'))
      .map(([k, v]) => [k.slice(3), v]));
    return {language, labels};
  }
  async function load(language, extra = {}) {
    await send({type: 'profiles', profiles, ...translations(language), version: '2026.12.30.2', merged: true, ...extra});
  }
  async function save() {
    const {language, type, ...settings} = (await messages('saveSettings')).at(-1);
    await send({type: 'settingsSaved', ...translations(language), settings});
    await flush();
    return settings;
  }
  const write = (id, value) => send({type: 'data', id, data: Buffer.from(value).toString('base64')});
  async function open(id, name, placement = {}) {
    await send({...placement, type: 'open', id, name});
    await send({type: 'running', id});
    await send({type: 'visible', id});
    await write(id, 'Welcome to ' + name + '\r\n\x1b[32mdemo@' + name + '\x1b[0m $ ');
    await flush();
  }
  async function drag(selector, x, y) {
    const box = await page.locator(selector).boundingBox();
    const cx = box.x + box.width / 2, cy = box.y + box.height / 2;
    await page.mouse.move(cx, cy);
    await page.mouse.down();
    await page.mouse.move(cx + x, cy + y, {steps: 16});
    await page.mouse.up();
    await flush();
  }

  await load('zh', {profiles: [], merged: false});
  assert(!await page.locator('#windowButtons').isVisible());
  await load('zh', {profiles: [], unreadable: 1});
  await click('#copyReport');
  assert.deepEqual((await messages('diagnostics')).at(-1), {type: 'diagnostics', id: ''});
  assert(await page.locator('#windowButtons').isVisible());
  await shot('empty-import');
  for (const action of ['minimize', 'maximize', 'close']) {
    await click('[data-window=' + action + ']');
    assert.deepEqual((await messages('window')).at(-1), {type: 'window', action});
  }
  await send({type: 'windowState', maximized: true});
  assert(await page.locator('.restoreIcon').isVisible());
  await send({type: 'windowState', maximized: false});
  assert(await page.locator('.maximizeIcon').isVisible());
  assert(await page.locator('#warning').isVisible());
  assert.match(await page.locator('[data-label=migrateText]').textContent(), /data\\profiles/);
  await click('#secondary');
  await click('[data-action=import]');
  assert.equal((await messages('import')).length, 2);
  await page.locator('#filter').fill('hidden');
  await load('zh', {select: 'beta'});
  assert.equal(await page.locator('#filter').inputValue(), '');
  assert.equal(await page.locator('#list .selected').textContent(), 'beta');
  assert(!await page.locator('#codeRow').isVisible());
  assert(await page.evaluate(() => {
    const brand = document.querySelector('.brand').getBoundingClientRect();
    const nav = document.querySelector('nav').getBoundingClientRect();
    return brand.y === nav.y && brand.height === nav.height;
  }));
  await shot('no-authenticator');
  assert(!await page.locator('#warning').isVisible());
  await load('zh', {select: 'alpha'});
  assert(await page.locator('#codeRow').isVisible());
  await open('a', 'alpha');
  await shot('first-tab');
  await click('#copyReport');
  assert.deepEqual((await messages('diagnostics')).at(-1), {type: 'diagnostics', id: 'a'});
  assert(await page.evaluate(() => {
    const nav = document.querySelector('nav'), bar = document.querySelector('.bar');
    return nav.offsetHeight <= 34 && bar.offsetHeight <= 28 &&
      [...document.querySelectorAll('nav button, .bar button')].every(el =>
        el.clientHeight >= 24 && el.scrollHeight <= el.clientHeight);
  }), 'compact headers must keep controls usable');
  await open('b', 'beta');
  await click('#tabs .tab:first-child button:first-child');
  await click('#splitX');
  await shot('pick');
  assert.equal(await page.locator('#picker [data-profile="codes"]').count(), 0);
  await click('#picker [data-tab=b]');
  await flush();
  assert.equal((await messages('connect')).length, 0);
  assert.equal((await pane('a').locator('.paneHead').boundingBox()).height, 24);
  const original = await rect('a');
  assert(Math.abs(original.width - (await rect('b')).width) <= 1);
  await drag('.divider.x', -82, 0);
  assert.equal((await rect('a')).width, original.width - 82);
  await click('#splitY');
  await click('#picker [data-profile=gamma]');
  const connection = (await messages('connect')).at(-1);
  assert.deepEqual(connection, {type: 'connect', anchor: 'b', placement: 'y', name: 'gamma'});
  await open('c', 'gamma', connection);
  const upper = await rect('b');
  await drag('.divider.y', 0, 54);
  assert.equal((await rect('b')).height, upper.height + 54);
  const saved = await Promise.all(['a','b','c'].map(rect));
  assert.equal(saved[1].x, saved[2].x);
  assert(saved[1].y < saved[2].y && saved[0].x < saved[1].x);
  await shot('nested');
  for (const id of ['a','b','c']) {
    await pane(id).locator('.surface').click();
    await page.keyboard.insertText('into-' + id);
    assert.deepEqual((await messages('input')).at(-1), {type: 'input', id, data: 'into-' + id});
  }
  await send({type: 'paste', id: 'a', data: 'late-paste'});
  assert.equal((await messages('input')).length, 3);
  const order = () => page.evaluate(() => [...tabs.keys()]);
  const headers = () => page.locator('#tabs .tab').evaluateAll(els => els.map(el => el.dataset.id));
  const handle = id => '#tabs [data-id="' + id + '"] button:first-child';
  await page.evaluate(() => window.originalTerms = [...tabs.values()].map(t => t.term));
  for (const expected of [['b', 'a', 'c'], ['a', 'b', 'c']]) {
    const from = await page.locator(handle('a')).boundingBox();
    const to = await page.locator(handle('b')).boundingBox();
    await drag(handle('a'), to.x + to.width / 2 - (from.x + from.width / 2), 0);
    assert.deepEqual(await headers(), expected);
    assert.equal(await page.evaluate(() => active), 'c');
  }
  await drag(handle('a'), 270, 0);
  assert.deepEqual(await order(), ['b', 'c', 'a']);
  assert.deepEqual(await headers(), await order());
  assert.equal(await page.evaluate(() => active), 'c');
  await page.keyboard.press('Control+Tab');
  assert.equal(await page.evaluate(() => active), 'a');
  await drag(handle('a'), -270, 0);
  assert.deepEqual(await order(), ['a', 'b', 'c']);
  assert.equal(await page.evaluate(() => active), 'a');
  await click(handle('c'));
  const cancelTarget = await page.locator(handle('c')).boundingBox();
  await page.mouse.down();
  await page.mouse.move(cancelTarget.x - 180, cancelTarget.y + 12, {steps: 8});
  await page.keyboard.press('Escape');
  await page.mouse.up();
  assert.deepEqual(await headers(), ['a', 'b', 'c']);
  assert.deepEqual(await Promise.all(['a','b','c'].map(rect)), saved);
  assert.equal((await messages('close')).length, 0);

  await click('#settingsButton');
  const themeIds = ['default', 'dark-plus', 'light-plus', 'one-dark', 'dracula', 'solarized-dark'];
  const themeInput = id => '#themes input[value="' + id + '"]';
  const openDialog = () => page.locator('#settings').isVisible();
  assert(await openDialog());
  await shot('settings-default');
  const oldResize = (await messages('resize')).length;
  for (const id of themeIds) {
    await click(themeInput(id));
    await flush();
    assert(await page.evaluate(id => document.documentElement.dataset.theme === id &&
      [...tabs.values()].every(t => t.term.options.theme.background === palettes[id].theme.background), id));
  }
  await page.locator('#fontSize').fill('32');
  await page.keyboard.press('Control+Tab');
  assert.equal(await page.evaluate(() => active), 'c');
  await page.keyboard.press('Escape');
  assert(!await openDialog());
  assert.equal(await page.evaluate(() => document.documentElement.dataset.theme), 'default');
  assert.equal((await messages('saveSettings')).length, 0);
  assert.equal((await messages('resize')).length, oldResize);
  await page.keyboard.press('Control+Comma');
  assert(await openDialog());
  await click(themeInput('dracula'));
  await page.locator('#fontSize').fill('33');
  await click('#saveSettings');
  assert.equal((await messages('saveSettings')).length, 0);
  await page.locator('#fontSize').fill('18');
  await page.locator('#cursorStyle').selectOption('block');
  await click('#cursorBlink');
  await page.locator('#interfaceLanguage').selectOption('en');
  await shot('settings-dark');
  await click('#saveSettings');
  await send({type: 'settingsFailed'});
  assert(await openDialog() && await page.locator('#settingsError').isVisible());
  await click('#saveSettings');
  const settings = await save();
  assert.deepEqual(settings, {theme: 'dracula', fontSize: 18, cursorStyle: 'block', cursorBlink: false});
  assert(!await openDialog());
  assert.equal(await page.locator('html').getAttribute('lang'), 'en');
  assert(await page.evaluate(() => [...tabs.values()].every((t, i) => t.term === originalTerms[i] &&
    t.term.options.fontSize === 18 && t.term.options.cursorStyle === 'block' && !t.term.options.cursorBlink &&
    t.term.buffer.active.getLine(0).translateToString().includes('Welcome'))));
  assert.deepEqual(await Promise.all(['a','b','c'].map(rect)), saved);
  assert.equal((await messages('input')).length, 3);
  assert.equal((await messages('connect')).length, 1);
  await shot('dracula');
  await click('#quickLanguage');
  assert.deepEqual(await save(), settings);
  await click('#settingsButton');
  await click('#defaults');
  await click('#cancelSettings');
  assert.equal(await page.evaluate(() => document.documentElement.dataset.theme), 'dracula');
  await click('#home');
  await shot('dark-desk');
  await click(handle('c'));
  await click('#settingsButton');
  await click('#defaults');
  await click('#saveSettings');
  assert.deepEqual(await save(), {theme: 'default', fontSize: 15, cursorStyle: 'bar', cursorBlink: true});
  await page.keyboard.press('F11');
  await flush();
  assert.equal((await rect('c')).width, 1280);
  assert.equal(await rect('a'), null);
  assert.equal((await messages('fullscreen')).at(-1).enabled, true);
  const start = (await messages('ack')).length;
  const before = (await messages('resize')).length;
  for (let i = 0; i < 32; i++) await write('a', 'background ' + i + '\r\n');
  await page.waitForFunction(n => sent.filter(m => m.type === 'ack').length >= n + 32, start);
  await page.setViewportSize({width: 1440, height: 900});
  await flush();
  assert((await messages('resize')).slice(before).every(m => m.id === 'c'));
  await shot('solo');
  await send({type: 'retrying', id: 'c', wait: 2040, next: 1, limit: 5});
  assert(await page.locator('#pending button').isVisible());
  assert((await page.locator('#pending').textContent()).includes('1/5'));
  await page.keyboard.insertText('stale');
  await send({type: 'paste', id: 'c', data: 'ignored'});
  assert.equal((await messages('input')).length, 3);
  await shot('recovery');
  await click('#pending button');
  assert.equal((await messages('cancelRetry')).at(-1).id, 'c');
  await send({type: 'restarting', id: 'c'});
  await send({type: 'running', id: 'c', generation: 1});
  await send({type: 'visible', id: 'c'});
  await send({type: 'paste', id: 'c', data: 'outdated'});
  await pane('c').locator('.surface').click();
  await page.keyboard.insertText('fresh');
  assert.equal((await messages('input')).length, 4);
  assert.deepEqual((await messages('input')).at(-1), {type: 'input', id: 'c', data: 'fresh', generation: 1});
  assert.equal(await page.locator('.xterm').count(), 3);
  assert.equal((await rect('c')).width, 1440);
  await page.keyboard.press('Control+Tab');
  await flush();
  assert.equal((await rect('a')).width, 1440);
  assert(await page.evaluate(() => tabs.get('a').term.buffer.active.getLine(32).translateToString().includes('background 31')));
  await page.keyboard.press('Escape');
  assert.equal((await messages('input')).at(-1).data, '\x1b');
  await click('#screenGroup');
  await flush();
  assert.equal(await page.locator('.divider').count(), 2);
  await shot('fullgroup');
  await page.keyboard.press('F11');
  await page.setViewportSize({width: 1280, height: 760});
  await flush();
  assert.deepEqual(await Promise.all(['a','b','c'].map(rect)), saved);
  assert.deepEqual((await messages('fullscreen')).map(m => m.enabled), [true, false]);
  await page.locator('#tabs .tab:nth-child(2) button:first-child').dblclick();
  await flush();
  assert.equal((await rect('b')).width, 1280);
  await click('#restore');
  await page.keyboard.press('Shift+F11');
  await flush();
  assert.equal(await page.locator('.divider').count(), 2);
  await page.keyboard.press('F11');
  await page.locator('.divider.x').dblclick();
  await flush();
  assert.equal((await rect('a')).width, original.width);
  await page.locator('.divider.x').press('ArrowRight');
  await flush();
  assert.equal((await rect('a')).width, original.width + 16);
  await click('#splitY');
  await page.keyboard.press('Escape');
  assert.equal(await page.locator('#picker').isVisible(), false);
  await load('en');
  await page.setViewportSize({width: 760, height: 480});
  await flush();
  await shot('small');
  assert(await page.evaluate(() => [...document.querySelectorAll('.bar,.paneHead')].every(el => el.scrollWidth <= el.clientWidth)));
  await drag('.divider.x', -800, 0);
  assert((await rect('a')).width >= 184);
  await click('#splitX');
  assert.equal(await page.locator('#picker').isVisible(), false);
  assert.equal((await messages('connect')).length, 1);
  await page.setViewportSize({width: 1280, height: 760});
  await pane('c').locator('.surface').click();
  await send({type: 'exit', id: 'c', code: 255, hint: 'Reset', report: 'safe'});
  await click('#diagnostics');
  assert.deepEqual((await messages('diagnostics')).at(-1), {type: 'diagnostics', id: 'c'});
  await click('#retry');
  const retry = (await messages('connect')).at(-1);
  assert.equal(retry.placement, 'replace');
  await open('d', 'gamma', retry);
  assert.equal(await rect('c'), null);
  assert.equal((await rect('d')).x, (await rect('b')).x);
  await pane('d').locator('.paneHead button:nth-child(2)').click();
  await flush();
  assert.equal(await rect('b'), null);
  assert.equal((await messages('close')).length, 0);
  await click('#tabs .tab:first-child button:first-child');
  await click('#disconnect');
  assert.equal((await messages('close')).at(-1).id, 'a');
  await send({type:'closed', id:'a'});
  await flush();
  assert.equal(await page.locator('.divider').count(), 0);
  assert.equal(await page.evaluate(() => active), 'b');
  assert.equal(await page.locator('.xterm').count(), 3);
  await click('#fullscreen');
  for (const id of ['b','c','d']) await send({type:'closed', id});
  assert.equal(await page.locator('.xterm').count(), 0);
  assert.equal((await messages('fullscreen')).at(-1).enabled, false);
  assert.equal(await page.locator('#desk').isVisible(), true);
  await load('en', {settings: {...settings, theme: 'light-plus'}});
  for (let i = 0; i < 6; i++) await open('long' + i, 'long-profile-name-' + i);
  assert(await page.evaluate(() => [...tabs.values()].every(t =>
    t.term.options.fontSize === 18 && t.term.options.theme.background === '#ffffff')));
  await page.setViewportSize({width: 760, height: 480});
  await flush();
  const strip = await page.locator('#tabs').boundingBox();
  assert((await page.locator('#dragRegion').boundingBox()).width >= 40);
  assert(await page.evaluate(() => ['nav', '.brand', '.logTools', '#copyReport'].every(selector => {
    const el = document.querySelector(selector);
    return el.scrollWidth <= el.clientWidth;
  })), 'window controls and diagnostics must fit in the narrow layout');
  const selected = await page.locator('#tabs .selected').boundingBox();
  assert(selected.x >= strip.x && selected.x + selected.width <= strip.x + strip.width + 1,
    'the selected tab must stay visible after the window shrinks');
  await click('#settingsButton');
  await shot('settings-small');
  assert(await page.evaluate(() => ['#settings', '.preferences', '.settingsActions', '.typeControls'].every(s => {
    const el = document.querySelector(s);
    return el.scrollWidth <= el.clientWidth + 1;
  })), 'settings content fits the narrow window');
  await click('#dismissSettings');
  await shot('light-plus');
  const scrollBefore = await page.locator('#tabs').evaluate(el => el.scrollLeft);
  await page.mouse.move(strip.x + 15, strip.y + 10);
  await page.mouse.wheel(0, -110);
  await page.waitForFunction(old => document.querySelector('#tabs').scrollLeft < old, scrollBefore);
  await page.locator('#tabs').evaluate(el => el.scrollLeft = el.scrollWidth);
  await page.mouse.move(selected.x + selected.width / 2, selected.y + 12);
  await page.mouse.down();
  await page.mouse.move(strip.x + 2, selected.y + 12, {steps: 6});
  await page.waitForFunction(() => document.querySelector('#tabs').scrollLeft === 0);
  await page.mouse.up();
  assert.deepEqual(await headers(), ['long5', 'long0', 'long1', 'long2', 'long3', 'long4']);
  await click('#tabs .selected button:last-child');
  assert.equal((await messages('close')).at(-1).id, 'long5');
  await send({type: 'closed', id: 'long5'});
  assert.equal(await page.evaluate(() => active), 'long0');
  await open('same', 'long-profile-name-0');
  await page.setViewportSize({width: 1900, height: 760});
  await flush();
  await drag(handle('same'), -1150, 0);
  assert.deepEqual(await headers(), ['same', 'long0', 'long1', 'long2', 'long3', 'long4']);
  assert.equal(await page.evaluate(() => active), 'same');
  assert.deepEqual(errors, []);
  console.log('PASS offline tabs, reorder, themes, settings, nested splits, resizing, input isolation, hidden output, full screen, retry, detach and cleanup');
}

(async () => {
  const browser = await chromium.launch({executablePath: process.env.CHROMIUM});
  try { await check(browser); }
  finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
