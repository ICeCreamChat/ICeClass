const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { test } = require('node:test');

const root = path.resolve(__dirname, '..', 'web_controller', 'reading');

for (const mode of ['classic', 'rocket']) {
  test(`${mode}: statistics polling leaves unsaved target and threshold drafts intact`, () => {
    const script = fs.readFileSync(path.join(root, 'assets', 'v2.2.4', mode + '.js'), 'utf8');
    const monitor = script.match(/window\.ReadingMonitor = \{ getState\(\) \{[\s\S]*?\n  \} \};/);
    assert.ok(monitor, 'the activity exposes its real statistics adapter');
    const elements = Object.fromEntries(['target-num-display', 'vol-line', 'set-threshold-val', 'set-target-val']
      .map(id => [id, { textContent: '', style: {} }]));
    const context = vm.createContext({
      window: {}, document: { getElementById: id => elements[id] },
      config: { targetCount: 4, threshold: 30 },
      pulledCount: 1, readingLastCount: 1, readingRun: 'test-run',
      isMicrophoneActive: true, isManuallyPaused: false, isGameFinished: false,
      getVolume: () => 45, phase: 'running', settingsOpen: true, smoothVolume: 45
    });
    vm.runInContext(monitor[0], context);
    for (const target of [5, 6, 180, 1, 42]) {
      elements['set-target-val'].textContent = String(target);
      elements['set-threshold-val'].textContent = '48';
      for (let poll = 0; poll < 40; poll++) context.window.ReadingMonitor.getState();
      assert.equal(elements['set-target-val'].textContent, String(target));
      assert.equal(elements['set-threshold-val'].textContent, '48');
      assert.equal(elements['target-num-display'].textContent, 4, 'live target remains committed until save');
    }
    context.config.targetCount = 42;
    context.config.threshold = 48;
    const state = context.window.ReadingMonitor.getState();
    assert.equal(elements['target-num-display'].textContent, 42);
    assert.equal(elements['vol-line'].style.left, '48%');
    assert.equal(state.mode, mode);
    assert.equal(state.volume, 45);
  });
}

test('partial controls wait for delayed classes and retry only known failures', async () => {
  const js = fs.readFileSync(path.join(root, '..', 'reading-admin.js'), 'utf8');
  const fields = { controlClass: { value: 'all' }, controlMessage: {}, controlVolume: {}, controlRetry: {} };
  const calls = [], classes = ['A', 'B', 'C', 'D'].map(id => ({ id, name: id, enabled: 1 }));
  let release;
  const waiting = new Promise(resolve => { release = resolve; });
  const ctx = vm.createContext({
    $: id => fields[id], window: { ICeClass: { state: { classes, user: {} } } },
    controlBusy: false, boundClasses: new Set(classes.map(item => item.id)),
    updateControlActions() {}, async loadControls() {}, error: assert.fail,
    async api(url) {
      const id = url.split('/')[3];
      calls.push(id);
      if (id === 'A') await waiting;
      if (id === 'B') throw Object.assign(new Error(), { status: 409 });
      if (id === 'C') throw new Error('timeout');
      return { delivered: id === 'D' ? 0 : 1 };
    }
  });
  vm.runInContext(js.slice(js.indexOf('function resetControlRetry()'), js.indexOf('function syncClasses()')), ctx);
  const run = ctx.control('open_reading');
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(ctx.controlBusy, true);
  await ctx.control('open_reading');
  assert.deepEqual(calls, ['A', 'B', 'C', 'D']);
  release(); await run;
  assert.equal(ctx.controlBusy, false);
  assert.match(fields.controlMessage.textContent, /失败：B/);
  assert.match(fields.controlMessage.textContent, /待核对.*C/);
  assert.match(fields.controlMessage.textContent, /未投递：D/);
  assert.equal(fields.controlRetry.hidden, false);
  fields.controlRetry.onclick();
  await new Promise(resolve => setImmediate(resolve));
  assert.deepEqual(calls.slice(4), ['B', 'D']);
});

const pinScript = fs.readFileSync(path.join(root, 'panel-pins.js'), 'utf8');

function pinHarness(values = {}, storageUnavailable = false) {
  const storage = new Map(Object.entries(values));
  const context = vm.createContext({
    window: {}, localStorage: {
      getItem(key) { if (storageUnavailable) throw new Error('unavailable'); return storage.get(key) ?? null; },
      setItem(key, value) { if (storageUnavailable) throw new Error('unavailable'); storage.set(key, value); }
    }
  });
  vm.runInContext(pinScript, context);
  return { storage, create: context.window.createReadingPanelPins };
}

const modes = ['classic', 'carving', 'particle', 'rocket'];
test('all four modes stay pinned on first use, after v1 defaults, and if storage is unavailable', () => {
  for (const harness of [pinHarness(), pinHarness({ reading_panel_pins_v1: JSON.stringify(Object.fromEntries(modes.map(mode => [mode, false]))) }),
    pinHarness({ reading_panel_pins_v2: 'invalid JSON' }), pinHarness({}, true)]) {
    const pins = harness.create({ onToggle() {}, onHide() {} });
    for (const mode of modes) assert.equal(pins.isPinned(mode), true);
  }
});

test('explicit hide and unpin choices survive reopening without changing other modes', () => {
  const harness = pinHarness();
  const hidden = [], toggled = [];
  const pins = harness.create({ onHide: mode => hidden.push(mode), onToggle: (mode, pinned) => toggled.push([mode, pinned]) });
  const elements = [];
  const doc = { getElementById: () => true, createElement(tag) {
    const element = { tag, attributes: {}, children: [], handlers: {}, dataset: {}, classList: { add() {} },
      setAttribute(name, value) { this.attributes[name] = value; },
      addEventListener(name, callback) { this.handlers[name] = callback; },
      append(...children) { this.children.push(...children); }, blur() {}, remove() {} };
    elements.push(element); return element;
  } };
  const heading = { ownerDocument: doc, append() {} };
  pins.attach('rocket', heading);
  const pinButton = elements.find(element => element.dataset.pinMode === 'rocket');
  assert.equal(pinButton.attributes['aria-pressed'], 'true');
  pinButton.handlers.click();
  assert.equal(pinButton.attributes['aria-pressed'], 'false');
  assert.deepEqual(toggled, [['rocket', false]]);
  pins.hide('classic');
  assert.deepEqual(hidden, ['classic']);
  const reopened = harness.create({ onToggle() {}, onHide() {} });
  assert.equal(reopened.isPinned('classic'), false);
  assert.equal(reopened.isPinned('rocket'), false);
  assert.equal(reopened.isPinned('carving'), true);
  assert.equal(reopened.isPinned('particle'), true);
  pinButton.handlers.click();
  assert.equal(harness.create({ onToggle() {}, onHide() {} }).isPinned('rocket'), true);
});
