'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');
const { buildWechatBanban } = require('./build-wechat-banban.cjs');
const teacher = path.join(__dirname, '..', 'miniprogram', 'teacher');
let candidate, createClient, model;
const candidateFile = file => path.join(candidate, file);
let scratch;
test.before(() => {
  scratch = fs.mkdtempSync(path.join(fs.realpathSync(os.tmpdir()), 'iceclass-wechat-banban-'));
  candidate = buildWechatBanban('wx0000000000000001', 'https://iceclass-preview.example.invalid', scratch);
  ({ createClient } = require(candidateFile('lib/api')));
  model = require(candidateFile('lib/banban-data'));
});
test.after(() => {
  if (scratch) fs.rmSync(scratch, { recursive: true });
});

const user = (schoolCode, csrfToken) => ({ id: 'teacher', csrfToken,
  school: { code: schoolCode, name: schoolCode === 'mas22' ? '马鞍山市第二十二中学' : '含山县第三中学' } });
const receipt = (overrides = {}) => ({
  id: 'op-1', kind: 'platform', action: 'school.switch', title: '切换学校', target: '含山县第三中学',
  impact: '切换学校后继续处理。', parameters: { schoolCode: 'mashs3', continueTask: '创建汽修一班' },
  school: { schoolCode: 'mas22', name: '马鞍山市第二十二中学' },
  status: 'awaiting_confirmation', expiresAt: 60000, ...overrides
});
const tap = values => ({ currentTarget: { dataset: values } });

test('the candidate can use an independent AppID and origin without enabling dialogue in the personal build', () => {
  const personal = require(path.join(teacher, 'project.config.json'));
  assert.throws(() => buildWechatBanban(personal.appid, 'https://iceclass-preview.example.invalid'), /AppID/);
  assert.throws(() => buildWechatBanban('wx0000000000000001', 'https://iceclass.icecreamchat.top'), /隔离/);
  assert.throws(() => buildWechatBanban('wx0000000000000001', 'http://localhost'), /HTTPS/);
  assert.equal(require(path.join(teacher, 'app.json')).pages.includes('pages/banban/index'), false);
  assert.equal(require(candidateFile('app.json')).pages.includes('pages/banban/index'), true);
  assert.equal(require(candidateFile('project.config.json')).setting.urlCheck, true);
});

test('the candidate routes login to the selected school and rotates the write proof after switching', async () => {
  const calls = [];
  const api = createClient({
    request(options) {
      calls.push(options);
      queueMicrotask(() => {
        const route = new URL(options.url).pathname;
        const data = route === '/api/auth/login' ? { user: user('mas22', 'old') }
          : route === '/api/session' ? { authenticated: true, user: user('mashs3', 'new') } : {};
        options.success({ statusCode: 200, data, cookies: ['iceclass_session=fixture; Max-Age=3600'] });
      });
    },
    setStorageSync() {}, removeStorageSync() {}
  });
  await api.login('ICe', 'test password', () => true, 'mas22');
  assert.equal(calls[0].data.schoolCode, 'mas22');
  api.selectClass('old-class');
  await api.restoreSession();
  assert.equal(api.getClassId(), '');
  await api.request('/api/classes', { method: 'POST', data: { name: '汽修一班' } });
  assert.equal(calls[2].header['X-CSRF-Token'], 'new');
  assert.equal(calls[2].header.Cookie, 'iceclass_session=fixture');
});

test('the built candidate sends a dotted second-school cookie and recovers a stale school without replaying a write', async () => {
  const calls = [];
  let active = user('mashs3', 'new');
  const api = createClient({
    request(options) {
      calls.push(options);
      queueMicrotask(() => {
        const route = new URL(options.url).pathname;
        const scoped = options.header['X-ICeClass-School'];
        if (scoped && scoped !== active.school.code) {
          options.success({ statusCode: 409, data: { code: 'school_changed' } });
          return;
        }
        const data = route === '/api/auth/login' ? { user: active }
          : route === '/api/session' ? { authenticated: true, user: active } : {};
        options.success({ statusCode: 200, data, header: { 'Set-Cookie': 'iceclass_session=mashs3.fixture; Max-Age=3600' } });
      });
    },
    setStorageSync() {}, removeStorageSync() {}
  });
  await api.login('teacher', 'password', () => true, 'mashs3');
  await api.request('/api/classes');
  assert.equal(calls.at(-1).header.Cookie, 'iceclass_session=mashs3.fixture');
  assert.equal(calls.at(-1).header['X-ICeClass-School'], 'mashs3');
  api.selectClass('old-class');
  active = user('mas22', 'rotated');
  await assert.rejects(api.request('/api/classes', { method: 'POST', data: { name: '过期草稿' } }), { code: 'school_changed' });
  await api.restoreSession();
  assert.equal(api.getClassId(), '');
  assert.equal(calls.at(-1).header['X-ICeClass-School'], undefined);
  assert.equal(calls.filter(call => call.method === 'POST' && call.url.endsWith('/api/classes')).length, 1);
});

test('chunked Chinese replies are decoded and an incomplete reply remains ambiguous', async () => {
  const events = [];
  let complete = true;
  const runtime = {
    request(options) {
      assert.equal(options.enableChunked, true);
      assert.equal(options.header.Accept, 'application/x-ndjson');
      return { onChunkReceived(cb) {
        const content = Buffer.from(JSON.stringify({ type: 'delta', text: '汽修班' }) + '\n' +
          (complete ? JSON.stringify({ type: 'done' }) + '\n' : ''), 'utf8');
        const index = content.indexOf(Buffer.from('汽')) + 1;
        cb({ data: content.subarray(0, index) });
        cb({ data: content.subarray(index) });
        options.success({ statusCode: 200, data: '' });
      } };
    }
  };
  const client = createClient(runtime);
  const ask = () => client.request('/api/banban/chat/stream', { method: 'POST', auth: false, onEvent: e => events.push(e) });
  await ask();
  assert.deepEqual(events, [{ type: 'delta', text: '汽修班' }, { type: 'done' }]);
  complete = false;
  await assert.rejects(ask, error => error.ambiguous === true);
});

function pageFixture({ canResume = true, operation = receipt() } = {}) {
  let account = user('mas22', 'old'), pending = account, page;
  const calls = [];
  const ui = {
    requireLogin: () => true, relogin() {}, setDirty() {}, query: () => '', formatTime: String,
    confirm: async () => true, fail: (page, error) => page.setData({ error: error.message }),
    loadClasses: async page => page.setData({ classId: account.school.code + '-class' })
  };
  const api = {
    getUser: () => account,
    restoreSession: async () => account = pending,
    async request(route, options = {}) {
      calls.push({ route, data: options.data, school: account.school.code, csrf: account.csrfToken });
      if (route === '/api/banban/conversation') return { messages: [], id: account.school.code + '-existing' };
      if (route.startsWith('/api/banban/context')) return {};
      if (route === '/api/banban/operations') return { operations: account.school.code === 'mas22' ? [operation] : [] };
      if (route.endsWith('/private-result')) return { code: 'TESTCODE', expiresAt: 12000 };
      if (route.endsWith('/confirm')) {
        if (operation.action === 'school.switch') pending = user('mashs3', 'fresh');
        return { ...operation, status: 'succeeded', result: { school: { schoolCode: 'mashs3' }, continuationReady: true } };
      }
      if (route.endsWith('/school-continuation')) return { message: '创建汽修一班', canResume };
      if (route === '/api/banban/conversations') return { id: 'new-target-thread', messages: [] };
      if (route === '/api/banban/chat/stream') {
        options.onEvent({ type: 'done', message: { role: 'assistant', content: '已准备确认卡。' } });
        return;
      }
      if (route.endsWith('/op-1')) return operation;
      assert.fail(route);
    }
  };
  const filename = candidateFile('pages/banban/index.js');
  const modules = { '../../lib/api': api, '../../lib/ui': ui, '../../lib/device-privacy': { settle() {} },
    '../../lib/report-data': {}, '../../lib/banban-data': model };
  vm.runInNewContext(fs.readFileSync(filename, 'utf8'), {
    setTimeout, clearTimeout, require: name => modules[name],
    Page(definition) { page = { ...definition, data: structuredClone(definition.data) }; page.setData = patch => Object.assign(page.data, patch); }
  }, { filename });
  return { page, calls };
}

test('a confirmed cross-school task starts only in the target school with its new CSRF', async () => {
  const { page, calls } = pageFixture();
  await page.onShow();
  page.selectOperation(tap({ id: 'op-1' }));
  await page.commitOperation(tap({ id: 'op-1', decision: 'confirm' }));
  const confirm = calls.find(call => call.route.endsWith('/confirm'));
  assert.equal(confirm.school, 'mas22');
  const ask = calls.find(call => call.route.endsWith('/chat/stream'));
  assert.equal(ask.data.message, '创建汽修一班');
  assert.equal(ask.data.conversationId, 'new-target-thread');
  assert.equal(ask.data.scope.classId, 'mashs3-class');
  assert.equal(ask.school, 'mashs3');
  assert.equal(ask.csrf, 'fresh');
});

test('when the target school has no model, the approved task stays in the composer', async () => {
  const { page, calls } = pageFixture({ canResume: false });
  await page.onShow();
  page.selectOperation(tap({ id: 'op-1' }));
  await page.commitOperation(tap({ id: 'op-1', decision: 'confirm' }));
  assert.equal(page.data.schoolName, '含山县第三中学');
  assert.equal(page.data.input, '创建汽修一班');
  assert.match(page.data.error, /尚不可用/);
  assert.equal(calls.some(call => call.route.endsWith('/chat/stream')), false);
});

test('password stays in its protected confirmation and is cleared after use', async () => {
  const { page, calls } = pageFixture({ operation: receipt({
    action: 'user.password', needsPassword: true, parameters: {}, title: '重置教师密码'
  }) });
  await page.onShow();
  page.selectOperation(tap({ id: 'op-1' }));
  await page.commitOperation(tap({ id: 'op-1', decision: 'confirm' }));
  assert.match(page.data.operationWarning, /请输入密码/);
  page.operationPassword({ detail: { value: 'Isolated-only-password!' } });
  await page.commitOperation(tap({ id: 'op-1', decision: 'confirm' }));
  assert.equal(calls.filter(call => call.data?.password).length, 1);
  assert.equal(calls.find(call => call.data?.password).route, '/api/banban/operations/op-1/confirm');
  assert.equal(page.data.operationPassword, '');
});

test('only the expected same-operation private and download links can be opened', () => {
  const view = result => model.operationView(receipt({ status: 'succeeded', result }), String);
  assert.equal(view({ downloadUrl: '/api/banban/operations/op-1/download' }).canDownload, true);
  assert.equal(view({ downloadUrl: '/api/banban/operations/another/download' }).canDownload, false);
  assert.equal(view({ privateUrl: '/api/banban/operations/op-1/private-result' }).canReveal, true);
  assert.equal(view({ privateUrl: 'https://elsewhere.example/api/banban/operations/op-1/private-result' }).canReveal, false);
});
