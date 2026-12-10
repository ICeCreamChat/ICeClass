'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const { createRequire } = require('node:module');
const vm = require('node:vm');
const { createClient } = require('../miniprogram/teacher/lib/api.js');

function fixture() {
  const storage = new Map();
  const calls = [];
  const runtime = {
    getStorageSync: key => storage.get(key),
    setStorageSync: (key, value) => storage.set(key, value),
    removeStorageSync: key => storage.delete(key),
    request: options => calls.push(options)
  };
  return { api: createClient(runtime), calls, storage, runtime };
}
function user(id = 'teacher-1', code = 'mas22', csrfToken = 'csrf-1') {
  return { id, username: id, displayName: '测试教师', role: 'teacher', csrfToken, permissions: {}, school: { code } };
}
async function signedIn(f, id) {
  const promise = f.api.login('teacher', 'never-store-this');
  f.calls.at(-1).success({ statusCode: 200, cookies: ['iceclass_session=session-token; Path=/; Max-Age=3600; Secure; HttpOnly'], data: { user: user(id) } });
  await promise;
}

test('sessions saved before active consent cannot be restored, but an accepted session can', async () => {
  const f = fixture();
  const key = 'iceclass.wechat.session.v1';
  f.storage.set(key, { cookie: 'iceclass_session=previous', user: user(), expiresAt: Date.now() + 30000 });
  const upgraded = createClient(f.runtime);
  assert.equal(await upgraded.restoreSession(), null);
  assert.equal(f.calls.length, 0);
  assert.equal(f.storage.has(key), false);

  await signedIn(f);
  const restarted = createClient(f.runtime);
  const restored = restarted.restoreSession();
  assert.equal(f.calls.at(-1).header.Cookie, 'iceclass_session=session-token');
  f.calls.at(-1).success({ statusCode: 200, data: { authenticated: true, user: user() } });
  assert.equal((await restored).id, user().id);
});

test('login retains only the school session cookie, never the password', async () => {
  const f = fixture();
  await signedIn(f);
  const request = f.api.request('/api/classes');
  assert.equal(f.calls.at(-1).url, 'https://iceclass.icecreamchat.top/api/classes');
  assert.equal(f.calls.at(-1).header.Cookie, 'iceclass_session=session-token');
  assert.ok(!JSON.stringify([...f.storage]).includes('never-store-this'));
  f.calls.at(-1).success({ statusCode: 200, data: { classes: [] } });
  assert.deepEqual(await request, { classes: [] });
});

test('writes include CSRF and reads do not need a CSRF header', async () => {
  const f = fixture(); await signedIn(f);
  const promise = f.api.request('/api/shouts', { method: 'POST', data: { text: '测试' } });
  assert.equal(f.calls.at(-1).header['X-CSRF-Token'], 'csrf-1');
  f.calls.at(-1).success({ statusCode: 202, data: { status: 'offline' } });
  assert.equal((await promise).status, 'offline');
});

test('cross-origin URLs and path traversal are rejected before a request', async () => {
  const f = fixture();
  for (const path of ['https://example.com/api/classes', '//example.com/api/classes', '/api/../auth', '/api/classes\r\nCookie: bad']) {
    await assert.rejects(f.api.request(path, { auth: false }));
  }
  assert.equal(f.calls.length, 0);
});

test('a successful JSON login without the actual session cookie is rejected', async () => {
  const f = fixture();
  const promise = f.api.login('teacher', 'pass');
  f.calls[0].success({ statusCode: 200, data: { user: user() } });
  await assert.rejects(promise, /会话/);
  assert.equal(f.api.getUser(), null);
});

test('Set-Cookie header fallback reads only the named cookie', async () => {
  const f = fixture(); const promise = f.api.login('teacher', 'pass');
  f.calls[0].success({ statusCode: 200, header: { 'Set-Cookie': 'iceclass_session=header-token; Path=/; Secure; Max-Age=60' }, data: { user: user() } });
  await promise;
  const next = f.api.request('/api/classes');
  assert.equal(f.calls.at(-1).header.Cookie, 'iceclass_session=header-token');
  f.calls.at(-1).success({ statusCode: 200, data: {} }); await next;
});

test('401 clears authentication and 403 leaves the current session intact', async () => {
  const f = fixture(); await signedIn(f);
  let promise = f.api.request('/api/classes');
  f.calls.at(-1).success({ statusCode: 403, data: { error: '没有此班级权限。' } });
  await assert.rejects(promise, { status: 403, message: '没有此班级权限。' });
  assert.ok(f.api.getUser());
  promise = f.api.request('/api/classes');
  f.calls.at(-1).success({ statusCode: 401, data: { error: '登录已过期。' } });
  await assert.rejects(promise, { status: 401 });
  assert.equal(f.api.getUser(), null);
});

test('write timeout is ambiguous and never triggers an automatic retry', async () => {
  const f = fixture(); await signedIn(f);
  const count = f.calls.length;
  const promise = f.api.request('/api/shouts', { method: 'POST', data: { text: '测试' } });
  f.calls.at(-1).fail({ errMsg: 'request:fail timeout' });
  await assert.rejects(promise, error => error.ambiguous === true && /核对/.test(error.message));
  assert.equal(f.calls.length, count + 1);
});

test('truncated successful writes and gateway failures require reconciliation without a retry', async () => {
  const f = fixture(); await signedIn(f);
  for (const response of [
    { statusCode: 200, data: '{"id":' },
    { statusCode: 200, data: 'null' },
    { statusCode: 200, data: [] },
    { statusCode: 502, data: '<html>Bad Gateway</html>' },
    { statusCode: 503, data: { error: 'upstream unavailable' } }
  ]) {
    const count = f.calls.length;
    const promise = f.api.request('/api/card-quiz/questions', { method: 'POST', data: {} });
    f.calls.at(-1).success(response);
    await assert.rejects(promise, error => error.ambiguous === true && error.status === response.statusCode && /核对/.test(error.message));
    assert.equal(f.calls.length, count + 1);
  }
  let transfer;
  f.runtime.uploadFile = value => { transfer = value; };
  const uploaded = f.api.upload('/api/shouts', 'local.wav', {});
  transfer.success({ statusCode: 200, data: '{"status":' });
  await assert.rejects(uploaded, error => error.ambiguous === true);
});

test('a non-JSON 401 still clears authentication and exposes re-login', async () => {
  const f = fixture(); await signedIn(f);
  const promise = f.api.request('/api/classes');
  f.calls.at(-1).success({ statusCode: 401, data: '<html>Sign in</html>' });
  await assert.rejects(promise, error => error.status === 401 && error.ambiguous === false);
  assert.equal(f.api.getUser(), null);
});

test('quiet-hours conflict preserves code and payload for explicit confirmation', async () => {
  const f = fixture(); await signedIn(f);
  const promise = f.api.request('/api/shouts', { method: 'POST', data: { text: '测试' } });
  f.calls.at(-1).success({ statusCode: 409, data: { error: '当前为禁言时段', code: 'quiet_confirmation_required', period: { name: '上课' } } });
  await assert.rejects(promise, error => error.code === 'quiet_confirmation_required' && error.data.period.name === '上课');
});

test('a stale response cannot clear a newer account session', async () => {
  const f = fixture(); await signedIn(f, 'old');
  const old = f.api.request('/api/classes'); const oldCall = f.calls.at(-1);
  const rejection = assert.rejects(old);
  await signedIn(f, 'new');
  oldCall.success({ statusCode: 401, data: {} });
  await rejection;
  assert.equal(f.api.getUser().id, 'new');
});

test('a stale successful read is rejected after account switching', async () => {
  const f = fixture(); await signedIn(f, 'old');
  const old = f.api.request('/api/classes'); const oldCall = f.calls.at(-1);
  const rejection = assert.rejects(old, error => error.code === 'session_changed');
  await signedIn(f, 'new');
  oldCall.success({ statusCode: 200, data: { classes: [{ id: 'old-class' }] } });
  await rejection;
});

test('logout calls the server with authentication before clearing local state', async () => {
  const f = fixture(); await signedIn(f); f.api.selectClass('class-1');
  const promise = f.api.logout();
  assert.equal(f.calls.at(-1).url.endsWith('/api/auth/logout'), true);
  assert.equal(f.calls.at(-1).method, 'POST');
  assert.equal(f.calls.at(-1).header['X-CSRF-Token'], 'csrf-1');
  f.calls.at(-1).success({ statusCode: 200, data: { ok: true } }); await promise;
  assert.equal(f.api.getUser(), null); assert.equal(f.api.getClassId(), '');
});

test('session restore rejects authenticated:false and clears stored state', async () => {
  const f = fixture(); await signedIn(f);
  const restored = createClient(f.runtime);
  const promise = restored.restoreSession();
  f.calls.at(-1).success({ statusCode: 200, data: { authenticated: false } });
  assert.equal(await promise, null); assert.equal(restored.getUser(), null);
});

test('expired saved cookies are not sent', async () => {
  const f = fixture(); await signedIn(f);
  for (const [key, value] of f.storage) if (value && value.cookie) f.storage.set(key, { ...value, expiresAt: 1 });
  const restored = createClient(f.runtime);
  assert.equal(restored.getUser(), null);
  assert.equal(await restored.restoreSession(), null);
});

test('late upload and download failures cannot affect a newly signed-in account', async () => {
  const f = fixture(); await signedIn(f, 'old');
  const transfers = [];
  f.runtime.uploadFile = value => transfers.push(value);
  f.runtime.downloadFile = value => transfers.push(value);
  const upload = f.api.upload('/api/shouts', 'local.wav', { classId: 'old-class' });
  const download = f.api.download('/api/classroom-voice/voice-1/audio');
  const assertions = [upload, download].map(promise => assert.rejects(promise, error => error.code === 'session_changed'));
  await signedIn(f, 'new');
  transfers.forEach(transfer => transfer.fail());
  await Promise.all(assertions);
  assert.equal(f.api.getUser().id, 'new');
});

test('login and logout continuations cannot overwrite a newer login attempt', async () => {
  const f = fixture();
  const first = f.api.login('old', 'not-stored');
  const firstRejected = assert.rejects(first, error => error.code === 'session_changed');
  f.calls.at(-1).success({ statusCode: 200, cookies: ['iceclass_session=old-token; Max-Age=3600'], data: { user: user('old') } });
  await signedIn(f, 'new');
  await firstRejected;
  assert.equal(f.api.getUser().id, 'new');

  const logout = f.api.logout();
  const logoutRejected = assert.rejects(logout, error => error.code === 'session_changed');
  f.calls.at(-1).success({ statusCode: 200, data: {} });
  await signedIn(f, 'newer');
  await logoutRejected;
  assert.equal(f.api.getUser().id, 'newer');
});

test('official login enables school selection and dotted cookies survive storage and all transports', async () => {
  const f = fixture();
  const pending = f.api.login('teacher', 'pass', () => true, 'maslg');
  f.calls.at(-1).success({ statusCode: 200, cookies: ['iceclass_session=maslg.session-token; Max-Age=3600'], data: { user: user('teacher-1', 'maslg') } });
  await pending;
  assert.equal(require('../miniprogram/teacher/lib/edition').selectSchool, true);
  const api = createClient(f.runtime);
  const restored = api.restoreSession();
  assert.equal(f.calls.at(-1).header.Cookie, 'iceclass_session=maslg.session-token');
  assert.equal(f.calls.at(-1).header['X-ICeClass-School'], undefined);
  f.calls.at(-1).success({ statusCode: 200, data: { authenticated: true, user: user('teacher-1', 'maslg') } });
  await restored;
  f.runtime.uploadFile = f.runtime.downloadFile = options => f.calls.push(options);
  for (const [send, result] of [
    [() => api.request('/api/classes'), { data: {} }],
    [() => api.upload('/api/shouts', 'local.wav', {}), { data: '{}' }],
    [() => api.download('/api/history/export'), { tempFilePath: 'local.xlsx' }]
  ]) {
    const response = send(), call = f.calls.at(-1);
    assert.equal(call.header['X-ICeClass-School'], 'maslg');
    assert.equal(call.header.Cookie, 'iceclass_session=maslg.session-token');
    call.success({ statusCode: 200, ...result });
    await response;
  }
});

test('dotted cookie validation rejects malformed delimiters, whitespace and injected values at login and restore', async () => {
  for (const value of ['.token', 'maslg.', 'maslg.extra.token', 'MASLG.token', 'a'.repeat(25) + '.token', 'maslg.to ken',
    'maslg.token\r\n', 'maslg.token\t', 'maslg.token%0A']) {
    const f = fixture();
    const pending = f.api.login('teacher', 'pass');
    f.calls[0].success({ statusCode: 200, header: { 'Set-Cookie': 'iceclass_session=' + value + '; Max-Age=3600' }, data: { user: user() } });
    await assert.rejects(pending, /会话/, JSON.stringify(value));
    f.storage.set('iceclass.wechat.session.v1', { cookie: 'iceclass_session=' + value, user: user(), expiresAt: Date.now() + 30000, agreementsVersion: 1 });
    assert.equal(createClient(f.runtime).getUser(), null, JSON.stringify(value));
  }
  const f = fixture();
  f.storage.set('iceclass.wechat.session.v1', { cookie: 'iceclass_session=token; other=token', user: user(), expiresAt: Date.now() + 30000, agreementsVersion: 1 });
  assert.equal(createClient(f.runtime).getUser(), null);
});

const changed = { statusCode: 409, data: { code: 'school_changed' } };
function finishRefresh(call, code = 'maslg') {
  assert.ok(call.url.endsWith('/api/session'));
  assert.equal(call.header['X-ICeClass-School'], undefined);
  assert.equal(call.header.Cookie, 'iceclass_session=session-token');
  call.success({ statusCode: 200, data: { authenticated: true, user: user('teacher-1', code, 'csrf-2') } });
}

test('school conflict fences simultaneous successes and coalesces refresh without replaying writes', async () => {
  const f = fixture(); await signedIn(f);
  f.api.selectClass('old-class');
  const read = f.api.request('/api/classes'), readCall = f.calls.at(-1);
  const write = f.api.request('/api/classes', { method: 'POST', data: { name: '旧学校草稿' } }), writeCall = f.calls.at(-1);
  const another = f.api.request('/api/history'), anotherCall = f.calls.at(-1);
  const checks = [assert.rejects(read, { code: 'session_changed' }), assert.rejects(write, { code: 'school_changed', status: 409 }),
    assert.rejects(another, { code: 'session_changed' })];
  readCall.success({ statusCode: 200, data: { classes: [{ id: 'old-class' }] } });
  writeCall.success(changed);
  anotherCall.success(changed);
  await Promise.all(checks);
  assert.equal(f.api.getClassId(), '');
  f.api.selectClass('stale-selection');
  assert.equal(f.api.getClassId(), '');
  const restoring = f.api.restoreSession();
  await assert.rejects(f.api.request('/api/classes', { method: 'POST', data: { name: '旧学校草稿' } }), { code: 'school_changed' });
  assert.equal(f.calls.filter(call => call.url.endsWith('/api/session')).length, 1);
  finishRefresh(f.calls.at(-1));
  assert.equal((await restoring).school.code, 'maslg');
  assert.equal(f.calls.filter(call => call.method === 'POST' && call.url.endsWith('/api/classes')).length, 1);
  const next = f.api.request('/api/classes', { method: 'POST' });
  assert.equal(f.calls.at(-1).header['X-ICeClass-School'], 'maslg');
  assert.equal(f.calls.at(-1).header['X-CSRF-Token'], 'csrf-2');
  f.calls.at(-1).success({ statusCode: 201, data: {} });
  await next;
});

test('opaque download conflict verifies the session while ordinary conflicts retain their status', async () => {
  const f = fixture(); await signedIn(f);
  f.runtime.downloadFile = options => f.calls.push(options);
  const download = f.api.download('/api/history/export');
  const rejected = assert.rejects(download, { status: 409, code: 'school_changed' });
  f.calls.at(-1).success({ statusCode: 409, tempFilePath: 'discard-this' });
  if (f.calls.at(-1).url.endsWith('/api/session')) finishRefresh(f.calls.at(-1));
  await rejected;
  assert.ok(f.calls.at(-1).url.endsWith('/api/session'));
  const ordinary = f.api.download('/api/history/export');
  const ordinaryRejected = assert.rejects(ordinary, { status: 409, code: '' });
  f.calls.at(-1).success({ statusCode: 409 });
  finishRefresh(f.calls.at(-1));
  await ordinaryRejected;
});

test('an offline school refresh fences uploads until reconnect and logout uses the rotated proof', async () => {
  const f = fixture(); await signedIn(f);
  f.runtime.uploadFile = options => f.calls.push(options);
  const upload = f.api.upload('/api/shouts', 'local.wav', {});
  const rejected = assert.rejects(upload, { code: 'school_changed' });
  f.calls.at(-1).success({ ...changed, data: JSON.stringify(changed.data) });
  const first = f.api.restoreSession();
  assert.ok(f.calls.at(-1).url.endsWith('/api/session'), 'The upload conflict must start a session read.');
  f.calls.at(-1).fail();
  await assert.rejects(first, /网络/);
  await rejected;
  const count = f.calls.filter(call => call.url.endsWith('/api/shouts')).length;
  const blocked = assert.rejects(f.api.upload('/api/shouts', 'local.wav', {}), { code: 'school_changed' });
  assert.equal(f.calls.filter(call => call.url.endsWith('/api/shouts')).length, count);
  await blocked;
  const restoring = f.api.restoreSession(), refreshCall = f.calls.at(-1);
  const logout = f.api.logout();
  finishRefresh(refreshCall);
  await restoring;
  const logoutCall = f.calls.at(-1);
  assert.ok(logoutCall.url.endsWith('/api/auth/logout'));
  assert.equal(logoutCall.header['X-CSRF-Token'], 'csrf-2');
  assert.equal(logoutCall.header['X-ICeClass-School'], 'maslg');
  logoutCall.success({ statusCode: 200, data: {} });
  await logout;
  assert.equal(f.api.getUser(), null);
});

test('a late school refresh cannot replace a newer login or restore the abandoned selection', async () => {
  const f = fixture(); await signedIn(f);
  f.api.selectClass('old-class');
  const stale = f.api.request('/api/classes');
  const stopped = assert.rejects(stale, { code: 'school_changed' });
  f.calls.at(-1).success(changed);
  const restoring = f.api.restoreSession(), refreshCall = f.calls.at(-1);
  const abandoned = assert.rejects(restoring, { code: 'session_changed' });
  await signedIn(f, 'new-account');
  f.api.selectClass('new-class');
  finishRefresh(refreshCall);
  await Promise.all([stopped, abandoned]);
  assert.equal(f.api.getUser().id, 'new-account');
  assert.equal(f.api.getClassId(), 'new-class');
});

test('old pages stay fenced until the workbench relaunches and the user sees the school-change notice', async () => {
  const f = fixture();
  const messages = [];
  let opening, unlockCount = 0;
  Object.assign(f.runtime, {
    reLaunch(options) { opening = options; },
    disableAlertBeforeUnload() { unlockCount++; },
    showModal(options) { messages.push(options); }
  });
  const source = require.resolve('../miniprogram/teacher/lib/api');
  const loaded = { exports: {} };
  vm.runInNewContext(fs.readFileSync(source, 'utf8'), { require: createRequire(source), module: loaded, wx: f.runtime }, { filename: source });
  f.api = loaded.exports;
  await signedIn(f);
  const stale = f.api.request('/api/classes');
  const stopped = assert.rejects(stale, { code: 'school_changed' });
  f.calls.at(-1).success(changed);
  const restoring = f.api.restoreSession();
  finishRefresh(f.calls.at(-1));
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(opening?.url, '/pages/workbench/index');
  assert.equal(unlockCount, 1);
  const blocked = assert.rejects(f.api.request('/api/classes', { method: 'POST', data: { name: '原学校未发送内容' } }), { code: 'school_changed' });
  assert.equal(f.calls.at(-1).method, 'GET');
  await blocked;
  opening.success();
  assert.equal((await restoring).school.code, 'maslg');
  await stopped;
  assert.match(messages[0].content, /未保存的草稿已清除.*maslg/);
});

test('legacy cache without school does not dispatch unscoped class operations', async () => {
  const f = fixture();
  const { school, ...legacy } = user();
  f.storage.set('iceclass.wechat.session.v1', { cookie: 'iceclass_session=session-token', user: legacy, classId: 'legacy-class',
    expiresAt: Date.now() + 30000, agreementsVersion: 1 });
  const api = createClient(f.runtime);
  const rejected = assert.rejects(api.request('/api/classes', { method: 'POST' }), { code: 'school_changed' });
  assert.deepEqual(f.calls.map(call => call.method), ['GET']);
  await rejected;
  assert.equal(api.getClassId(), '');
  const restoring = api.restoreSession();
  finishRefresh(f.calls.at(-1), 'mas22');
  assert.equal((await restoring).school.code, 'mas22');
  assert.deepEqual(f.calls.map(call => call.method), ['GET']);
});
