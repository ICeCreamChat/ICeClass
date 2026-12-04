'use strict';
const assert = require('node:assert/strict');
const { test, before, after } = require('node:test');
const fs = require('node:fs');
const path = require('node:path');
const { chromium } = require('playwright');
const root = path.resolve(__dirname, '../plugins/VideoBooth/Site');
const shots = process.env.BOOTH_SCREENSHOTS_DIR || path.resolve(__dirname, '../output/playwright/video-booth-workbench');
let browser;
before(async () => {
  browser = await chromium.launch({ channel: 'msedge', headless: true });
  if (process.env.BOOTH_SCREENSHOTS === '1') fs.mkdirSync(shots, { recursive: true });
});
after(async () => { await browser?.close(); });
function initialConfig() {
  return { room: 'synthetic-room', key: 'synthetic-key', signalUrl: 'ws://127.0.0.1/signal', iceServers: [], joinUrl: 'http://127.0.0.1/phone?room=synthetic-room&join=synthetic-join', qrUrl: '/api/qr', wifiQrUrl: '/api/wifi-qr', networkAvailable: true, localOnly: true, equipment: { certificateReady: false }, publicPhone: { enabled: false, generation: 'first', ready: false }, connection: { ready: true } };
}
async function environment(t, { width = 1200, height = 780, managed = true, forcedColors = 'none', hasTouch = false, deviceScaleFactor = 1, preparedFloat = false } = {}) {
  const context = await browser.newContext({ viewport: { width, height }, reducedMotion: 'reduce', forcedColors, hasTouch, deviceScaleFactor });
  t.after(() => context.close());
  let config = initialConfig(), configError = false, publicAnswer = null;
  const requests = [], sockets = new Map(), errors = [];
  await context.route('**/*', async route => {
    const url = new URL(route.request().url());
    assert.equal(url.hostname, '127.0.0.1', 'test must not contact external services');
    requests.push(url.pathname);
    if (url.pathname === '/api/desktop') return route.fulfill({ status: configError ? 503 : 200, json: configError ? { error: '连接配置暂不可用' } : config });
    if (url.pathname === '/api/phone') return route.fulfill({ json: config });
    if (url.pathname === '/api/public-phone/offer') { config.publicPhone.ready = true; return route.fulfill({ json: config }); }
    if (url.pathname === '/api/public-phone/answer') return publicAnswer ? route.fulfill({ json: publicAnswer }) : route.fulfill({ status: 204 });
    if (url.pathname === '/api/desktop-ice') return route.fulfill({ json: { iceServers: [] } });
    if (url.pathname === '/api/setup') return route.fulfill({ json: { phoneUrl: 'http://127.0.0.1/phone', certificateName: '视频展台' } });
    if (url.pathname === '/api/browser-ready') return route.fulfill({ json: { ready: false } });
    if (url.pathname === '/api/connect-info') return route.fulfill({ json: { ready: false, message: '合成测试：等待连接', phoneUrl: '/phone' } });
    if (url.pathname.startsWith('/api/')) {
      if (url.pathname.endsWith('qr')) return route.fulfill({ contentType: 'image/svg+xml', body: '<svg xmlns="http://www.w3.org/2000/svg" width="152" height="152"><rect width="152" height="152" fill="white"/><text x="12" y="78">合成二维码</text></svg>' });
      return route.fulfill({ json: {} });
    }
    if (url.pathname === '/assets/workbench-art.webp') return route.fulfill({ contentType: 'image/webp',
      path: path.resolve(__dirname, '../web_controller/homework/classroom/illustrations/video-booth.webp') });
    let filename = url.pathname === '/desktop' ? 'desktop.html' : url.pathname === '/phone' ? 'phone.html' : url.pathname.startsWith('/assets/') ? url.pathname.slice(8) : url.pathname.slice(1);
    const file = path.resolve(root, filename);
    assert.ok(file.startsWith(root + path.sep));
    if (!fs.existsSync(file)) return route.fulfill({ status: 404 });
    let body = fs.readFileSync(file);
    if (filename === 'preparation-phone.html') body = body.toString().replace('__RELAY_JSON__', '{}');
    return route.fulfill({ contentType: filename.endsWith('.js') ? 'text/javascript' : filename.endsWith('.css') ? 'text/css' : filename.endsWith('.png') ? 'image/png' : 'text/html', body });
  });
  await context.routeWebSocket('**/signal?**', socket => {
    const role = new URL(socket.url()).searchParams.get('role');
    sockets.set(role, socket);
    const other = () => sockets.get(role === 'viewer' ? 'sender' : 'viewer');
    socket.onMessage(message => {
      const payload = JSON.parse(message);
      if (payload.type === 'ping') return socket.send(JSON.stringify({ type: 'pong' }));
      other()?.send(message);
    });
    if (other()) { socket.send(JSON.stringify({ type: 'peer', present: true })); other().send(JSON.stringify({ type: 'peer', present: true })); }
    socket.onClose(() => { if (sockets.get(role) === socket) { sockets.delete(role); other()?.send(JSON.stringify({ type: 'peer', present: false })); } });
  });
  await context.addInitScript(preparedFloat => {
    if (preparedFloat) window.nativeBooth = { floating: true, hostCamera: true };
    window.__messages = []; window.__captures = []; window.__cameraCalls = 0; window.__cameraEnumerations = 0;
    window.__synthRunning = true; window.__cameraLabel = '合成摄像头'; window.__cameraError = null; window.__delayCamera = false;
    window.chrome ||= {};
    window.chrome.webview = { postMessage(message) { window.__messages.push(message); } };
    Object.defineProperty(navigator.mediaDevices, 'enumerateDevices', { value: async () => {
      ++window.__cameraEnumerations;
      return [{ kind: 'videoinput', deviceId: 'synthetic-camera', label: '合成摄像头' }];
    } });
    Object.defineProperty(navigator.mediaDevices, 'getUserMedia', { value: async () => {
      ++window.__cameraCalls;
      if (window.__cameraError) throw new DOMException('合成摄像头错误', window.__cameraError);
      const canvas = document.createElement('canvas'); canvas.width = 640; canvas.height = 480;
      const ctx = canvas.getContext('2d'); let counter = 0;
      const draw = () => { if (!window.__synthRunning) return; ctx.fillStyle = '#fffefa'; ctx.fillRect(0, 0, 640, 480); ctx.fillStyle = '#be2736'; ctx.fillRect(0, 0, 200, 130); ctx.fillStyle = '#194f91'; ctx.font = '30px sans-serif'; ctx.fillText('合成视频 · 非真实学生作答', 40, 200); ctx.fillText('x² - 5x + 6 = 0', 90, 285); ctx.fillText('x = 2 或 x = 3', 90, 345); ctx.fillText(String(counter++), 520, 440); };
      draw(); const timer = setInterval(draw, 40), stream = canvas.captureStream(24);
      const track = stream.getVideoTracks()[0], stop = track.stop.bind(track);
      Object.defineProperty(track, 'label', { value: window.__cameraLabel });
      track.stop = () => { clearInterval(timer); stop(); };
      window.__captures.push(stream);
      if (window.__delayCamera) await new Promise(resolve => { window.__resolveCamera = resolve; });
      return stream;
    } });
  }, preparedFloat);
  const page = await context.newPage(); page.on('pageerror', error => errors.push(error.message));
  t.after(() => assert.deepEqual(errors, [], 'uncaught browser errors'));
  await page.goto(`http://127.0.0.1/desktop?key=test${managed ? '&managed=1' : ''}`);
  await page.waitForFunction(() => window.booth?.ready, null, { timeout: 5000 }).catch(async error => { throw new Error(`Page readiness: ${errors.join('; ')}; ${await page.locator('#status').textContent()}; ${error.message}`); });
  return { context, page, requests, sockets, setConfig(value) { config = value; }, getConfig() { return config; }, failConfig(value) { configError = value; }, setAnswer(value) { publicAnswer = value; } };
}
async function start(page) { await page.locator('#startCamera').click(); await page.waitForFunction(() => !document.getElementById('requestReview').disabled); }
async function request(page) {
  await page.locator('#requestReview').click();
  return page.evaluate(() => window.__messages.findLast(message => message.type === 'review_requested').payload.generation);
}
async function freeze(page, generation, acceptHeldFrame = false) {
  return page.evaluate(payload => window.booth.freezeFrame(payload), { generation, acceptHeldFrame });
}
async function rejectOld(page, generation) {
  assert.deepEqual(await page.evaluate(generation => ['freezeFrame', 'resumeReview', 'setReviewState'].map(name => {
    try { window.booth[name]({ generation, state: 'complete', verdict: 'correct', strength: '旧结论', knowledgePoints: ['因式分解'] }); return false; }
    catch (error) { return /失效/.test(error.message); }
  }), generation), [true, true, true]);
}
test('opt-in capture, synchronous bridge, frozen image, manual continuation and stale generations', async t => {
  const { page, requests } = await environment(t);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);
  assert.equal(requests.filter(url => url.includes('preparation')).length, 0);
  assert.equal(await page.locator('video').count(), 1);
  assert.equal(await page.locator('#frameState').getAttribute('data-state'), 'idle');
  await start(page); const generation = await request(page), frame = await freeze(page, generation);
  assert.equal(await page.locator('#frameState').getAttribute('data-state'), 'frozen');
  assert.equal(await page.locator('#reviewPhase').textContent(), '分析中…');
  assert.equal(frame.width, 640); assert.equal(frame.height, 480); assert.equal(frame.generation, generation);
  assert.ok(Number.isSafeInteger(frame.capturedAt)); assert.ok(Buffer.from(frame.dataUrl.split(',')[1], 'base64').length <= 2 * 1024 * 1024);
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frame.dataUrl);
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'complete', verdict: 'correct', strength: '因式分解正确。', nextStep: '继续保持清晰的步骤。', knowledgePoints: ['因式分解'] }), generation);
  assert.equal(await page.locator('#reviewTitle').textContent(), '作答正确');
  assert.equal(await page.locator('#reviewVerdict').getAttribute('data-tone'), 'correct');
  assert.equal(await page.locator('#reviewVerdict use').getAttribute('href'), '#i-check');
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frame.dataUrl);
  assert.equal(await page.locator('#resumeReview').isVisible(), true);
  await page.locator('#resumeReview').click(); await rejectOld(page, generation);
  assert.equal(await page.locator('#reviewPanel').isVisible(), false);
  await page.evaluate(() => window.booth.stop());
  assert.equal(await page.evaluate(() => window.__captures[0].getVideoTracks()[0].readyState), 'ended');
});
test('pause and review use identical transformed pixels, no transformed frozen image twice', async t => {
  const { page } = await environment(t); await start(page);
  await page.locator('#moreButton').click(); await page.locator('#rotateVideo').click();
  await page.locator('#moreButton').click(); await page.locator('#mirrorVideo').click();
  await page.locator('#pauseVideo').click(); const paused = await page.locator('#frozenFrame').getAttribute('src');
  await page.evaluate(() => { window.__synthRunning = false; });
  await page.waitForFunction(() => document.getElementById('status').textContent.includes('画面已中断'));
  const generation = await request(page), frame = await freeze(page, generation, true);
  const { heldAnswer } = await page.evaluate(() => window.__messages.findLast(message => message.type === 'review_requested').payload);
  assert.equal(frame.capturedAt, heldAnswer.capturedAt);
  assert.ok(heldAnswer.selectedAt - heldAnswer.capturedAt > 2000);
  assert.equal(frame.dataUrl, paused); assert.equal(frame.width, 480); assert.equal(frame.height, 640); assert.equal(frame.rotation, 90); assert.equal(frame.mirrored, true);
  assert.equal(await page.locator('#frozenFrame').evaluate(node => getComputedStyle(node).transform), 'none');
  await page.evaluate(() => { window.__synthRunning = true; });
  await page.locator('#moreButton').click(); await page.locator('#rotateVideo').click(); await rejectOld(page, generation);
});
test('managed camera handoff ignores a cancelled grant and releases only the shared camera', async t => {
  const { page } = await environment(t);
  await page.evaluate(() => { window.nativeBooth = { cameraHandoff: true }; });
  const requestAt = index => page.waitForFunction(index => window.__messages.filter(m => m.type === 'camera_requested')[index]?.payload, index)
    .then(handle => handle.jsonValue());
  const settled = id => page.waitForFunction(id => window.__messages.some(m => m.type === 'camera_settled' && m.payload.id === id), id);
  await page.locator('#startCamera').click();
  const first = await requestAt(0);
  assert.equal(first.label, '合成摄像头');
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);
  await page.evaluate(() => window.booth.stop());
  await settled(first.id);
  await page.evaluate(({ id }) => window.booth.cameraAccess({ id, released: true }), first);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);

  await page.locator('#startCamera').click();
  const second = await requestAt(1);
  await page.evaluate(({ id }) => window.booth.cameraAccess({ id, released: true }), second);
  await settled(second.id);
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
  assert.deepEqual(await page.evaluate(() => window.booth.releaseLocalCamera({ label: '另一台 USB' })), { released: false });
  assert.equal(await page.evaluate(() => window.__captures[0].getVideoTracks()[0].readyState), 'live');
  assert.deepEqual(await page.evaluate(() => window.booth.releaseLocalCamera({ label: '合成摄像头' })), { released: true });
  assert.equal(await page.evaluate(() => window.__captures[0].getVideoTracks()[0].readyState), 'ended');
});
const onboard = { id: 'onboard-webview-id', label: '内置摄像头' };
const usb = { id: 'usb-webview-id', label: 'USB 高拍仪' };
async function hostedMessage(page, type, index) {
  const handle = await page.waitForFunction(({ type, index }) => window.__messages.filter(m => m.type === type)[index]?.payload, { type, index });
  return handle.jsonValue();
}
async function replyWithDevices(page, id, devices, error) {
  await page.evaluate(reply => window.booth.cameraDevices(reply), { id, devices, error });
}
test('host camera discovery keeps selection by ID and reports refresh, unplug and empty states without capture', async t => {
  const { page } = await environment(t, { width: 360, height: 280 });
  await page.evaluate(() => { window.nativeBooth = { hostCamera: true }; window.booth.setFloating(true); });
  await page.locator('#chooseCamera').press('Enter');
  const first = await hostedMessage(page, 'list_cameras', 0);
  assert.equal(await page.locator('#localSource').evaluate(el => el === document.activeElement), true);
  assert.equal(await page.locator('#cameraStatus').textContent(), '正在查找摄像头…');
  const picker = page.locator('#cameraSelect');
  const refresh = page.locator('#refreshDevices');
  const longLabel = '教室后排外接超高清实物展示专用摄像头'.repeat(4);
  await replyWithDevices(page, first.id, [onboard, usb, { id: 'long-camera-id', label: longLabel }]);
  await picker.selectOption('long-camera-id');
  const connect = page.getByRole('button', { name: '开始展示 ' + longLabel, exact: true });
  assert.equal(await connect.getAttribute('title'), '开始展示 ' + longLabel);
  assert.equal(await connect.locator('#connectCameraCaption').evaluate(caption => {
    const { whiteSpace, textOverflow, overflow } = getComputedStyle(caption);
    return whiteSpace === 'nowrap' && textOverflow === 'ellipsis' && overflow === 'hidden' && caption.scrollWidth > caption.clientWidth;
  }), true, 'long camera name uses visual ellipsis and retains its full accessible name');
  await picker.selectOption({ label: usb.label });
  assert.equal(await page.locator('#connectCamera').textContent(), '开始展示 USB 高拍仪');
  assert.equal(await page.locator('#startCamera').getAttribute('aria-label'), '打开 USB 高拍仪');
  await refresh.press('Enter');
  const second = await hostedMessage(page, 'list_cameras', 1);
  await replyWithDevices(page, first.id, []);
  assert.equal(await picker.inputValue(), usb.id);
  assert.equal(await refresh.getAttribute('aria-disabled'), 'true');
  await replyWithDevices(page, second.id, [usb, onboard]);
  assert.equal(await picker.inputValue(), usb.id);
  assert.equal(await refresh.evaluate(el => el === document.activeElement), true);

  await refresh.press('Enter');
  const failed = await hostedMessage(page, 'list_cameras', 2);
  await replyWithDevices(page, failed.id, null, '无法读取摄像头名称，请检查摄像头权限后刷新。');
  assert.match(await page.locator('#cameraStatus').textContent(), /摄像头权限/);
  assert.equal(await picker.inputValue(), usb.id);
  await refresh.press('Enter');
  const unplugged = await hostedMessage(page, 'list_cameras', 3);
  await replyWithDevices(page, unplugged.id, [onboard]);
  assert.match(await page.locator('#cameraStatus').textContent(), /所选摄像头已不可用/);
  assert.equal(await picker.inputValue(), '');
  assert.equal(await page.locator('#connectCamera').textContent(), '开始展示');
  assert.equal(await page.locator('#startCamera').textContent(), '打开摄像头');
  await refresh.press('Enter');
  const empty = await hostedMessage(page, 'list_cameras', 4);
  await replyWithDevices(page, empty.id, []);
  assert.match(await page.locator('#cameraStatus').textContent(), /未找到可用摄像头/);
  assert.equal(await picker.locator('option').count(), 1);

  await page.locator('#phoneSource').click();
  await page.locator('#localSource').click();
  const back = await hostedMessage(page, 'list_cameras', 5);
  await replyWithDevices(page, back.id, [onboard, usb]);
  assert.deepEqual(await page.evaluate(() => [
    window.__cameraCalls, window.__cameraEnumerations, document.getElementById('video').srcObject,
    window.__messages.filter(m => /^camera_(requested|settled|stopped)$/.test(m.type)).length
  ]), [0, 0, null, 0]);
  if (process.env.BOOTH_SCREENSHOTS === '1') await page.screenshot({ path: path.join(shots, 'hosted-camera-picker-360x280.png') });
});
test('placement waits for a manual camera start, supports a refreshed USB selection and releases a disconnected stream', async t => {
  const { page } = await environment(t, { preparedFloat: true });
  const denied = 'Windows 未允许教室端使用摄像头。';
  assert.deepEqual(await page.evaluate(() => [
    document.body.classList.contains('floating'), window.__messages.some(m => m.type === 'camera_requested'), window.__cameraCalls,
    document.activeElement?.id
  ]), [true, false, 0, 'startCamera']);
  await page.keyboard.press('Enter');
  const first = await hostedMessage(page, 'camera_requested', 0);
  assert.match(first.offer, /a=recvonly/);
  assert.equal(first.deviceId, '');
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);
  await page.evaluate(({ id, error }) => window.booth.cameraAccess({ id, error }), { id: first.id, error: denied });
  await page.waitForFunction(message => document.getElementById('status').textContent === message, denied);
  assert.equal(await page.evaluate(() => window.__messages.filter(m => m.type === 'camera_requested').length), 1);
  await page.locator('#chooseCamera').click();
  const list = await hostedMessage(page, 'list_cameras', 0);
  await replyWithDevices(page, list.id, [onboard, usb]);
  await page.locator('#refreshDevices').click();
  const refreshed = await hostedMessage(page, 'list_cameras', 1);
  await replyWithDevices(page, refreshed.id, [usb, onboard]);
  await page.locator('#cameraSelect').selectOption({ label: usb.label });
  assert.equal(await page.evaluate(() => window.__messages.filter(m => m.type === 'camera_requested').length), 1);
  await page.locator('#connectCamera').click();
  const second = await hostedMessage(page, 'camera_requested', 1);
  assert.equal(second.deviceId, usb.id);
  assert.equal(second.label, usb.label);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);
  await page.evaluate(async ({ id, offer }) => {
    const peer = window.__hostPeer = new RTCPeerConnection();
    const stream = await navigator.mediaDevices.getUserMedia({ video: true });
    await peer.setRemoteDescription({ type: 'offer', sdp: offer });
    peer.addTrack(stream.getVideoTracks()[0], stream);
    await peer.setLocalDescription(await peer.createAnswer());
    if (peer.iceGatheringState !== 'complete') await new Promise(resolve => {
      const timer = setTimeout(finish, 2000);
      function finish() { clearTimeout(timer); peer.removeEventListener('icegatheringstatechange', check); resolve(); }
      function check() { if (peer.iceGatheringState === 'complete') finish(); }
      peer.addEventListener('icegatheringstatechange', check);
    });
    window.booth.cameraAccess({ id, capture: { sdp: peer.localDescription.sdp, label: 'USB 高拍仪' } });
  }, second);
  await page.waitForFunction(() => !document.getElementById('pauseVideo').disabled);
  assert.equal(await page.locator('#sourceName').textContent(), usb.label);
  await page.evaluate(() => window.booth.setFloating(true));
  await page.evaluate(id => window.booth.cameraAccess({ id, error: '过期错误' }), first.id);
  assert.equal(await page.locator('#pauseVideo').isEnabled(), true);
  await page.evaluate(() => { window.__liveHostedStream = document.getElementById('video').srcObject; });
  await page.waitForFunction(() => document.getElementById('sourcePanel').hidden);
  await page.getByRole('button', { name: '显示展台工具栏' }).click();
  await page.locator('#sourceButton').click();
  const whileLive = await hostedMessage(page, 'list_cameras', 2);
  await replyWithDevices(page, whileLive.id, [usb, onboard]);
  const settledBeforeRefresh = await page.evaluate(() => window.__messages.filter(m => /^camera_(requested|settled|stopped)$/.test(m.type)).length);
  await page.locator('#refreshDevices').click();
  const refresh = await hostedMessage(page, 'list_cameras', 3);
  await replyWithDevices(page, refresh.id, [onboard, usb]);
  assert.equal(await page.locator('#cameraSelect').inputValue(), usb.id);
  assert.deepEqual(await page.evaluate(() => [
    window.__liveHostedStream === document.getElementById('video').srcObject, window.__cameraCalls, window.__cameraEnumerations,
    window.__messages.filter(m => /^camera_(requested|settled|stopped)$/.test(m.type)).length
  ]), [true, 1, 0, settledBeforeRefresh]);
  await page.evaluate(id => {
    window.__captures.at(-1).getTracks().forEach(track => track.stop());
    window.__hostPeer.close();
    window.booth.cameraAccess({ id, error: '教室端摄像头已断开，请重试。' });
  }, second.id);
  await page.waitForFunction(id => !document.getElementById('video').srcObject &&
    window.__messages.some(m => m.type === 'camera_stopped' && m.payload.id === id), second.id);
  assert.equal(await page.locator('#startCamera').isEnabled(), true);
});
test('two seconds without decoded frames invalidates once and rejects old completion', async t => {
  const { page } = await environment(t); await start(page); const generation = await request(page); await freeze(page, generation);
  await page.evaluate(() => { window.__synthRunning = false; });
  await page.waitForFunction(() => document.getElementById('status').textContent.includes('画面已中断'));
  const count = await page.evaluate(() => window.__messages.filter(message => message.type === 'review_invalidated').length);
  await rejectOld(page, generation);
  await page.evaluate(() => { window.__synthRunning = true; });
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
  assert.equal(await page.evaluate(() => window.__messages.filter(message => message.type === 'review_invalidated').length), count);
  assert.equal(await page.locator('#reviewPanel').isVisible(), false);
});
test('permissions, no devices, track end and canceled pending camera remain recoverable', async t => {
  const { page } = await environment(t);
  for (const [name, text] of [['NotAllowedError', '权限未获允许'], ['NotFoundError', '没有找到摄像头']]) {
    await page.evaluate(name => { window.__cameraError = name; }, name);
    await page.locator('#startCamera').click(); await page.waitForFunction(text => document.getElementById('status').textContent.includes(text), text);
    assert.equal(await page.locator('#startCamera').isEnabled(), true);
  }
  await page.evaluate(() => { window.__cameraError = null; window.__delayCamera = true; });
  await page.locator('#startCamera').click(); await page.waitForFunction(() => !!window.__resolveCamera);
  await page.evaluate(() => { window.booth.stop(); window.__resolveCamera(); });
  await page.waitForFunction(() => window.__captures.at(-1).getVideoTracks()[0].readyState === 'ended');
  await page.evaluate(() => { window.__delayCamera = false; }); await start(page);
  const generation = await request(page); await freeze(page, generation);
  await page.evaluate(() => window.__captures.at(-1).getVideoTracks()[0].dispatchEvent(new Event('ended')));
  await rejectOld(page, generation); assert.match(await page.locator('#status').textContent(), /已断开/);
});
test('phone selection releases local camera, preparation and polling replace QR without fake success', async t => {
  const env = await environment(t), { page } = env; await start(page);
  const generation = await request(page); await freeze(page, generation);
  await page.locator('#sourceButton').click(); await page.locator('#phoneSource').click();
  assert.equal(await page.evaluate(() => window.__captures[0].getVideoTracks()[0].readyState), 'ended'); await rejectOld(page, generation);
  await page.locator('#preparePhone').click(); assert.equal(await page.locator('#preparePhone').isDisabled(), true);
  assert.equal(await page.evaluate(() => window.__messages.filter(message => message.type === 'prepare_phone').length), 1);
  await page.evaluate(() => window.booth.setNativeStatus('手机连接准备失败：合成网络错误'));
  assert.equal(await page.locator('#preparePhone').isEnabled(), true); assert.match(await page.locator('#status').textContent(), /准备失败/);
  assert.equal(await page.locator('#cameraFigure').isVisible(), false);
  env.setConfig({ ...env.getConfig(), equipment: { certificateReady: true }, joinUrl: 'http://127.0.0.1/phone?room=second', room: 'second' });
  await page.evaluate(() => window.booth.setNativeStatus('手机连接已准备，请扫码。'));
  await page.waitForFunction(() => document.getElementById('phoneQr').src.includes('second'));
  env.failConfig(true); await page.waitForFunction(() => document.getElementById('phoneStatus').textContent.includes('未能更新'));
  assert.equal(await page.locator('#cameraFigure').isVisible(), false);
});
test('actual WebRTC phone stream, front/back switch invalidation and phone manual start', async t => {
  const env = await environment(t), { page, context } = env;
  await page.locator('#choosePhone').click();
  await page.locator('#preparePhone').click();
  env.setConfig({ ...env.getConfig(), equipment: { certificateReady: true } });
  await page.evaluate(() => window.booth.setNativeStatus('手机连接已准备，请扫码。'));
  await page.locator('#cameraFigure').waitFor();
  const phone = await context.newPage(); await phone.goto('http://127.0.0.1/phone?room=synthetic-room&join=synthetic-join');
  await phone.waitForFunction(() => window.phoneBooth?.diagnostics().ready);
  assert.equal(await phone.evaluate(() => window.__cameraCalls), 0);
  await phone.locator('#startPhone').click();
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
  const generation = await request(page); await freeze(page, generation);
  await phone.locator('#frontCamera').click(); await page.waitForFunction(() => document.getElementById('reviewPanel').hidden);
  await rejectOld(page, generation);
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
  await page.locator('#stopVideo').click(); await phone.waitForFunction(() => !window.phoneBooth.diagnostics().live);
});
test('independent preview explains managed AI rather than fabricating results', async t => {
  const { page } = await environment(t, { managed: false }); await start(page); await page.locator('#requestReview').click();
  assert.match(await page.locator('#status').textContent(), /创意工坊/); assert.equal(await page.locator('#reviewPanel').isVisible(), false);
  assert.equal(await page.evaluate(() => window.__messages.some(message => message.type === 'review_requested')), false);
});
test('public receiver keeps same stream across replaceTrack and invalidates frozen review', async t => {
  const env = await environment(t), { page } = env;
  await page.locator('#choosePhone').click(); await page.locator('#preparePhone').click();
  const published = page.waitForResponse(response => response.ok() && response.request().method() === 'POST' &&
    new URL(response.url()).pathname === '/api/public-phone/offer', { timeout: 5000 });
  env.setConfig({ ...env.getConfig(), publicPhone: { enabled: true, generation: 'public-first', ready: false } });
  const [response] = await Promise.all([published, page.evaluate(() => window.booth.setNativeStatus('手机连接已准备，请扫码。'))]);
  const { offer } = response.request().postDataJSON();
  assert.ok(offer, 'public receiver created an actual WebRTC offer');
  const answer = await page.evaluate(async offer => {
    const peer = window.__publicSender = new RTCPeerConnection({ iceServers: [] });
    peer.ondatachannel = event => { window.__publicControl = event.channel; event.channel.onopen = () => event.channel.send(JSON.stringify({ type: 'state', payload: { streaming: true } })); };
    await peer.setRemoteDescription(offer);
    const media = await navigator.mediaDevices.getUserMedia({ video: true });
    window.__publicVideoSender = peer.addTrack(media.getVideoTracks()[0], media);
    await peer.setLocalDescription(await peer.createAnswer());
    if (peer.iceGatheringState !== 'complete') await new Promise(resolve => peer.addEventListener('icegatheringstatechange', () => { if (peer.iceGatheringState === 'complete') resolve(); }));
    return peer.localDescription.toJSON();
  }, offer);
  env.setAnswer(answer);
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
  const streamId = await page.locator('#video').evaluate(video => video.srcObject.id);
  const generation = await request(page); await freeze(page, generation);
  await page.evaluate(async () => {
    window.__publicControl.send(JSON.stringify({ type: 'state', payload: { streaming: false, message: '正在切换手机摄像头…' } }));
    const next = await navigator.mediaDevices.getUserMedia({ video: true });
    await window.__publicVideoSender.replaceTrack(next.getVideoTracks()[0]);
    window.__publicControl.send(JSON.stringify({ type: 'state', payload: { streaming: true } }));
  });
  await page.waitForFunction(() => document.getElementById('reviewPanel').hidden);
  await rejectOld(page, generation);
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
  assert.equal(await page.locator('#video').evaluate(video => video.srcObject.id), streamId);
  await page.evaluate(() => { window.__publicSender.close(); window.__captures.forEach(stream => stream.getTracks().forEach(track => track.stop())); });
});
async function openPortalForStartup(t) {
  const { page } = await environment(t, { width: 390, height: 844 });
  const offer = await page.evaluate(async () => {
    const { gatherIce } = await import('/assets/public-peer.js');
    const receiver = new RTCPeerConnection({ iceServers: [] });
    receiver.addTransceiver('video', { direction: 'recvonly' });
    await receiver.setLocalDescription(await receiver.createOffer()); await gatherIce(receiver);
    const offer = receiver.localDescription.toJSON(); receiver.close(); return offer;
  });
  const pair = require('node:zlib').gzipSync(JSON.stringify({ v: 1, nonce: 'a'.repeat(48), key: Buffer.alloc(32, 1).toString('base64url'), endpoint: 'http://192.168.1.2/pair-phone', offer })).toString('base64url');
  await page.goto('http://127.0.0.1/portal.html#pair=' + pair);
  await page.waitForFunction(() => window.phoneBooth && !window.phoneBooth.diagnostics().fatal);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);
  return page;
}
test('public portal startup can stop during delayed getUserMedia and releases late stream', async t => {
  const page = await openPortalForStartup(t);
  await page.evaluate(() => { window.__delayCamera = true; });
  await page.locator('#startPhone').click(); await page.waitForFunction(() => !!window.__resolveCamera);
  assert.equal(await page.locator('#startPhone').isVisible(), false);
  assert.equal(await page.locator('#stopPhone').isEnabled(), true);
  await page.locator('#stopPhone').click();
  assert.equal(await page.evaluate(() => window.phoneBooth.diagnostics().wanted), false);
  await page.evaluate(() => window.__resolveCamera());
  await page.waitForFunction(() => !window.phoneBooth.diagnostics().busy);
  assert.equal(await page.evaluate(() => window.__captures[0].getVideoTracks()[0].readyState), 'ended');
  assert.equal(await page.evaluate(() => window.phoneBooth.diagnostics().live), false);
  assert.equal(await page.locator('#stopPhone').isDisabled(), true);
  assert.equal(await page.locator('#startPhone').isEnabled(), true);
  assert.match(await page.locator('#phoneStatus').textContent(), /已停止展示/);
});
test('public portal startup can stop during delayed transport preparation without late success', async t => {
  const page = await openPortalForStartup(t);
  await page.evaluate(() => {
    const original = RTCPeerConnection.prototype.setRemoteDescription;
    RTCPeerConnection.prototype.setRemoteDescription = async function(description) {
      RTCPeerConnection.prototype.setRemoteDescription = original;
      await new Promise(resolve => { window.__resolveTransport = resolve; });
      return original.call(this, description);
    };
  });
  await page.locator('#startPhone').click();
  await page.waitForFunction(() => !!window.__resolveTransport && window.phoneBooth.diagnostics().live);
  assert.equal(await page.locator('#startPhone').isVisible(), false);
  assert.equal(await page.locator('#stopPhone').isEnabled(), true);
  assert.equal(await page.evaluate(() => window.__captures[0].getVideoTracks()[0].readyState), 'live');
  await page.locator('#stopPhone').click();
  assert.equal(await page.evaluate(() => window.__captures[0].getVideoTracks()[0].readyState), 'ended');
  assert.equal(await page.evaluate(() => window.phoneBooth.diagnostics().live), false);
  await page.evaluate(() => window.__resolveTransport());
  await page.waitForFunction(() => !window.phoneBooth.diagnostics().busy);
  assert.equal(await page.evaluate(() => window.phoneBooth.diagnostics().wanted), false);
  assert.equal(await page.locator('#connectComputer').isDisabled(), true);
  assert.equal(await page.locator('#startPhone').isEnabled(), true);
  assert.match(await page.locator('#phoneStatus').textContent(), /已停止展示/);
  await page.locator('#startPhone').click();
  await page.waitForFunction(() => !document.getElementById('connectComputer').disabled);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 2);
  assert.equal(await page.evaluate(() => window.phoneBooth.diagnostics().live), true);
  await page.locator('#stopPhone').click();
  assert.equal(await page.evaluate(() => window.__captures.every(stream => stream.getVideoTracks()[0].readyState === 'ended')), true);
});
async function portalWithFailureEvents(t, { delayWake = false, delayTransport = false } = {}) {
  const page = await openPortalForStartup(t);
  await page.evaluate(({ delayWake, delayTransport }) => {
    window.__wakeRequests = 0; window.__wakeReleases = 0; window.__trackStops = 0;
    Object.defineProperty(navigator, 'wakeLock', { configurable: true, value: { async request() {
      ++window.__wakeRequests;
      if (delayWake) await new Promise(resolve => { window.__resolveWake = resolve; });
      const lock = new EventTarget();
      lock.release = async () => { ++window.__wakeReleases; lock.dispatchEvent(new Event('release')); };
      return lock;
    } } });
    const NativePeer = RTCPeerConnection;
    window.RTCPeerConnection = function(config) {
      const peer = new NativePeer(config); window.__portalPeer = peer;
      if (delayTransport) {
        const original = peer.setRemoteDescription.bind(peer);
        peer.setRemoteDescription = async description => {
          await new Promise(resolve => { window.__resolveTransport = resolve; });
          return original(description);
        };
      }
      return peer;
    };
    window.__installControl = () => {
      // Real WebRTC prepares the offer/answer; terminal transport events and this
      // data-channel boundary are synthetic, without a real phone/network failure.
      const channel = { readyState: 'open', send() {}, close() { this.readyState = 'closed'; ++this.closeCalls; this.onclose?.(); }, closeCalls: 0 };
      window.__portalPeer.ondatachannel({ channel }); window.__portalControl = channel;
      channel.onopen?.();
      window.__lateControlOpen = channel.onopen; window.__lateControlMessage = channel.onmessage;
      window.__lateControlClose = channel.onclose; window.__lateControlError = channel.onerror;
    };
    window.__failPeer = state => {
      Object.defineProperty(window.__portalPeer, 'connectionState', { configurable: true, value: state });
      window.__portalPeer.dispatchEvent(new Event('connectionstatechange'));
    };
  }, { delayWake, delayTransport });
  await page.locator('#startPhone').click();
  await page.waitForFunction(() => window.__portalPeer && window.phoneBooth.diagnostics().live);
  await page.evaluate(() => {
    const track = window.__captures[0].getVideoTracks()[0], stop = track.stop.bind(track);
    track.stop = () => { ++window.__trackStops; stop(); };
  });
  if (delayTransport) await page.waitForFunction(() => !!window.__resolveTransport);
  else if (delayWake) await page.waitForFunction(() => !!window.__resolveWake);
  else await page.waitForFunction(() => !window.phoneBooth.diagnostics().busy);
  return page;
}
async function assertPortalTerminated(page) {
  assert.deepEqual(await page.evaluate(() => {
    const state = window.phoneBooth.diagnostics();
    return { live: state.live, wanted: state.wanted, paired: state.viewer, allowed: state.ready, fatal: state.fatal };
  }), { live: false, wanted: false, paired: false, allowed: false, fatal: true });
  assert.equal(await page.evaluate(() => window.__captures.every(stream => stream.getTracks().every(track => track.readyState === 'ended'))), true);
  assert.equal(await page.locator('#phoneVideo').evaluate(video => video.srcObject), null);
  assert.equal(await page.locator('#connectComputer').isDisabled(), true);
  assert.equal(await page.locator('#stopPhone').isDisabled(), true);
  assert.equal(await page.locator('#startPhone').isVisible(), false);
  assert.equal(await page.locator('#phoneStatus').textContent(), '请在电脑上点“停止”，再点“连接手机”并重新扫码。');
  assert.doesNotMatch(await page.locator('#phoneStatus').textContent(), /更换配对/);
}
for (const state of ['failed', 'disconnected', 'closed']) {
  test(`public portal terminal peer ${state} releases capture and wake lock idempotently`, async t => {
    const page = await portalWithFailureEvents(t);
    await page.evaluate(() => { window.__installControl(); window.__latePeerState = window.__portalPeer.onconnectionstatechange; window.__failPeer('connected'); });
    assert.equal(await page.evaluate(() => window.phoneBooth.diagnostics().viewer), true);
    await page.evaluate(state => window.__failPeer(state), state);
    await assertPortalTerminated(page);
    await page.evaluate(async () => {
      window.__latePeerState(); window.__lateControlClose?.(); window.__lateControlError?.(); window.__lateControlOpen();
      await window.__lateControlMessage({ data: JSON.stringify({ type: 'ready' }) });
      document.dispatchEvent(new Event('visibilitychange'));
    });
    await assertPortalTerminated(page);
    assert.deepEqual(await page.evaluate(() => [window.__trackStops, window.__wakeReleases, window.__cameraCalls, window.__portalControl.closeCalls, window.__portalPeer.signalingState]), [1, 1, 1, 1, 'closed']);
  });
}
for (const event of ['close', 'error']) {
  test(`public portal terminal control ${event} releases capture without pause delivery`, async t => {
    const page = await portalWithFailureEvents(t);
    await page.evaluate(event => { window.__installControl(); window.__portalControl['on' + event]?.(); }, event);
    await assertPortalTerminated(page);
    assert.deepEqual(await page.evaluate(() => [window.__trackStops, window.__wakeReleases, window.__portalPeer.signalingState]), [1, 1, 'closed']);
  });
}
test('public portal terminal failure releases late wake lock and ignores late completion', async t => {
  const page = await portalWithFailureEvents(t, { delayWake: true });
  await page.evaluate(() => window.__failPeer('failed'));
  await assertPortalTerminated(page);
  await page.evaluate(() => window.__resolveWake());
  await page.waitForFunction(() => !window.phoneBooth.diagnostics().busy);
  await assertPortalTerminated(page);
  assert.deepEqual(await page.evaluate(() => [window.__trackStops, window.__wakeReleases, window.__cameraCalls]), [1, 1, 1]);
});
test('public portal terminal control loss rejects late getUserMedia and stale ready callbacks', async t => {
  const page = await portalWithFailureEvents(t);
  await page.evaluate(() => window.__installControl());
  await page.locator('#stopPhone').click();
  await page.evaluate(() => { window.__delayCamera = true; });
  await page.locator('#startPhone').click(); await page.waitForFunction(() => !!window.__resolveCamera);
  await page.evaluate(() => window.__lateControlError?.());
  // The pending permission result is not owned by the page until it resolves.
  assert.equal(await page.evaluate(() => window.phoneBooth.diagnostics().wanted), false);
  await page.evaluate(async () => { window.__resolveCamera(); window.__lateControlOpen(); await window.__lateControlMessage({ data: JSON.stringify({ type: 'ready' }) }); });
  await page.waitForFunction(() => !window.phoneBooth.diagnostics().busy);
  await assertPortalTerminated(page);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 2);
});
test('public portal terminal failure during transport preparation rejects late answer', async t => {
  const page = await portalWithFailureEvents(t, { delayTransport: true });
  await page.evaluate(() => window.__failPeer('failed'));
  await assertPortalTerminated(page);
  await page.evaluate(() => window.__resolveTransport());
  await page.waitForFunction(() => !window.phoneBooth.diagnostics().busy);
  await assertPortalTerminated(page);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 1);
});
test('review question label names the existing read-only question action', async t => {
  const { page } = await environment(t); await start(page);
  const generation = await request(page); await freeze(page, generation);
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'complete', verdict: 'correct', strength: '正确', knowledgePoints: ['因式分解'] }), generation);
  const question = page.getByRole('button', { name: '本次题目', exact: true });
  assert.equal(await question.textContent(), '题目');
  assert.equal(await question.locator('use').getAttribute('href'), '#i-question');
  await page.locator('#reviewQuestion').focus(); await page.keyboard.press('Enter');
  assert.equal(await page.evaluate(() => window.__messages.filter(message => message.type === 'question_requested').length), 1);
  assert.equal(await page.evaluate(() => window.__messages.filter(message => message.type === 'review_requested').length), 1);
});

test('capture algorithm rejects stale frames and PNG over 2 MiB; longest edge is 1920', async t => {
  const { page } = await environment(t); await start(page);
  const results = await page.evaluate(async () => {
    const { captureFrame } = await import('/assets/managed-review.js'); const now = performance.now(), source = document.getElementById('video');
    let stale = '', large = '';
    try { captureFrame(source, { lastFrameAt: now - 2001, now }); } catch (error) { stale = error.message; }
    const fake = () => ({ width: 0, height: 0, getContext: () => ({ translate() {}, rotate() {}, scale() {}, drawImage() {} }), toDataURL: () => 'data:image/png;base64,' + 'A'.repeat(3 * 1024 * 1024) });
    try { captureFrame(source, { lastFrameAt: now, now, createCanvas: fake }); } catch (error) { large = error.message; }
    const minimal = () => ({ ...fake(), toDataURL: () => 'data:image/png;base64,AA==' });
    const scaled = captureFrame({ videoWidth: 4000, videoHeight: 3000 }, { lastFrameAt: now, now, createCanvas: minimal });
    return { stale, large, width: scaled.width, height: scaled.height };
  });
  assert.match(results.stale, /新鲜画面/); assert.match(results.large, /2 MiB/); assert.equal(results.width, 1920); assert.equal(results.height, 1440);
});
function inFirstView(page, id, size = 44) {
  return page.locator('#' + id).evaluate((node, minimum) => {
    const r = node.getBoundingClientRect();
    const panel = node.closest('#sourcePanel')?.getBoundingClientRect();
    if (r.width < minimum || r.height < minimum || r.left < 0 || r.right > innerWidth || r.top < 0 || r.bottom > innerHeight) return false;
    if (panel && (r.left < panel.left || r.right > panel.right || r.top < panel.top || r.bottom > panel.bottom)) return false;
    const x = r.x + r.width / 2, y = r.y + r.height / 2;
    const points = [[x, y], [x, r.top + 1], [x, r.bottom - 1], [r.left + 1, y], [r.right - 1, y]];
    return points.every(([px, py]) => node.contains(document.elementFromPoint(px, py)));
  }, size);
}

for (const [width, height] of [[360, 280], [580, 440]]) test(`floating source first view and QR access ${width}x${height}`, async t => {
  const env = await environment(t, { width, height });
  const { page } = env;
  await page.evaluate(() => window.booth.setFloating(true));
  await page.locator('#chooseCamera').focus();
  await page.keyboard.press('Enter');
  await page.locator('#localSource:focus').waitFor();
  for (const id of ['localSource', 'phoneSource', 'closeSource', 'cameraSelect', 'refreshDevices', 'connectCamera']) {
    assert.ok(await inFirstView(page, id), id);
  }
  await page.keyboard.press('Escape');
  await page.locator('#chooseCamera:focus').waitFor();

  await page.locator('#choosePhone').focus();
  await page.keyboard.press('Enter');
  await page.locator('#phoneSource:focus').waitFor();
  assert.ok(await inFirstView(page, 'preparePhone'), 'initial preparation button');
  await page.locator('#preparePhone').click();
  env.setConfig({ ...env.getConfig(), equipment: { certificateReady: true }, connection: { ready: true, ssid: 'SyntheticClassroomAccessPoint_01' } });
  await page.evaluate(() => window.booth.setNativeStatus('手机连接已准备，请扫码。'));
  await page.locator('#wifiQr').waitFor();
  await page.waitForFunction(() => ['wifiQr', 'phoneQr'].every(id => document.getElementById(id).naturalWidth > 0));
  assert.ok(await inFirstView(page, 'wifiQr', 152), 'Wi-Fi QR');
  assert.ok(await inFirstView(page, 'preparePhone'), 'reprepare button with QR');
  if (width === 360) {
    assert.equal(await page.locator('#phoneQr').isVisible(), false);
    assert.equal(await page.locator('#wifiStep').getAttribute('aria-pressed'), 'true');
    for (const id of ['wifiStep', 'cameraStep']) assert.ok(await inFirstView(page, id), id);
    await page.locator('#wifiStep').focus();
    await page.keyboard.press('Tab');
    await page.locator('#cameraStep:focus').waitFor();
    await page.keyboard.press('Enter');
    assert.equal(await page.locator('#cameraStep').getAttribute('aria-pressed'), 'true');
    assert.equal(await page.locator('#wifiQr').isVisible(), false);
  } else {
    assert.equal(await page.locator('#qrSteps').isVisible(), false);
  }
  assert.ok(await inFirstView(page, 'phoneQr', 152), 'camera QR');
  assert.ok(await inFirstView(page, 'preparePhone'), 'reprepare button with camera QR');
  assert.equal(await page.locator('#sourcePanel').evaluate(node => node.scrollTop), 0);
  await page.keyboard.press('Escape');
  await page.locator('#choosePhone:focus').waitFor();

  await page.locator('#chooseCamera').click();
  await page.locator('#connectCamera').click();
  await page.locator('#sourcePanel').waitFor({ state: 'hidden' });
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
});

test('floating resize grip captures primary pointer and sends logical screen deltas and keyboard steps', async t => {
  const { page } = await environment(t, { width: 360, height: 280, deviceScaleFactor: 1.5 });
  const grip = page.getByRole('button', { name: '调整浮窗大小' });
  assert.equal(await grip.isVisible(), false);
  await page.evaluate(() => window.booth.setFloating(true));
  assert.ok(await inFirstView(page, 'resizeGrip'));
  const { x, y, width, height } = await grip.boundingBox();
  assert.deepEqual([width, height], [44, 44]);
  const cx = x + width / 2, cy = y + height / 2;
  const messages = () => page.evaluate(() => window.__messages.filter(message => message.type === 'window' && message.payload.action === 'resize').map(message => message.payload));

  await page.mouse.click(cx, cy, { button: 'right' });
  assert.deepEqual(await messages(), []);
  await page.mouse.move(cx, cy);
  await page.mouse.down();
  await page.mouse.move(cx - 24, cy - 16);
  await page.mouse.move(cx - 60, cy - 39);
  await page.mouse.up();
  assert.deepEqual(await messages(), [
    { action: 'resize', phase: 'start', dx: 0, dy: 0 },
    { action: 'resize', phase: 'move', dx: -24, dy: -16 },
    { action: 'resize', phase: 'move', dx: -60, dy: -39 },
    { action: 'resize', phase: 'end', dx: -60, dy: -39 }
  ]);
  await page.locator('#chooseCamera').focus();
  await page.keyboard.press('Tab');
  await page.locator('#resizeGrip:focus-visible').waitFor();
  await page.keyboard.press('ArrowRight');
  await page.keyboard.press('ArrowUp');
  assert.deepEqual((await messages()).slice(4), [
    { action: 'resize', phase: 'step', dx: 16, dy: 0 },
    { action: 'resize', phase: 'step', dx: 0, dy: -16 }
  ]);
});

for (const [width, height, floating] of [[1200,780,false],[900,620,false],[580,440,true],[360,280,true]]) test(`layout, keyboard and visible actions ${width}x${height}`, async t => {
  const { page } = await environment(t, { width, height, hasTouch: floating, deviceScaleFactor: floating ? 1.5 : 1 });
  if (floating) await page.evaluate(() => window.booth.setFloating(true));
  const reachable = id => inFirstView(page, id);
  const assertBorderless = async () => {
    const layout = await page.locator('#stage').evaluate(stage => {
      const r = stage.getBoundingClientRect(), style = getComputedStyle(stage);
      const corners = [[0, 0], [innerWidth - 1, 0], [0, innerHeight - 1], [innerWidth - 1, innerHeight - 1]];
      return { bounds: [r.x, r.y, r.width, r.height], border: style.borderWidth, radius: style.borderRadius,
        stageAtEdges: corners.every(([x, y]) => stage.contains(document.elementFromPoint(x, y))) };
    });
    assert.deepEqual(layout, { bounds: [0, 0, width, height], border: '0px', radius: '0px', stageAtEdges: true });
  };
  assert.ok(await reachable(floating ? 'restoreWindow' : 'floatWindow'));
  if (floating) {
    await assertBorderless();
    assert.equal(await page.evaluate(() => window.__cameraCalls), 0);
    assert.equal(await page.locator('#startCamera').evaluate(node => node === document.activeElement), true);
    for (const id of ['startCamera', 'choosePhone', 'chooseCamera', 'minimizeWindow', 'closeWindow', 'openWorkshopEmpty', 'resizeGrip']) {
      assert.ok(await reachable(id), id);
    }
    assert.equal(await page.locator('#moreButton').isVisible(), false);
    await page.locator('#openWorkshopEmpty').click();
    assert.equal(await page.evaluate(() => window.__messages.filter(message => message.type === 'open_workshop').length), 1);
    assert.equal(await page.locator('#requestReview').isVisible(), false);
    if (process.env.BOOTH_SCREENSHOTS === '1') await page.screenshot({ path: path.join(shots, `floating-ready-${width}x${height}.png`) });
    await page.locator('#chooseCamera').focus();
    await page.keyboard.press('Enter');
    assert.ok(await reachable('closeSource'));
    await page.keyboard.press('Escape');
    assert.equal(await page.locator('#chooseCamera').evaluate(node => node === document.activeElement), true);

    await page.evaluate(() => { window.__cameraError = 'NotAllowedError'; });
    await page.locator('#startCamera').click();
    await page.locator('#status.error').waitFor();
    assert.match(await page.locator('#status').textContent(), /摄像头权限/);
    const error = await page.locator('#status').boundingBox(), retry = await page.locator('#startCamera').boundingBox();
    assert.ok(error.y + error.height <= retry.y);
    await page.evaluate(() => { window.__cameraError = null; });
  }
  if (process.env.BOOTH_SCREENSHOTS === '1' && width === 1200) await page.screenshot({ path: path.join(shots, 'workbench-empty-1200.png') });
  await start(page);
  if (floating) {
    await assertBorderless();
    const show = page.getByRole('button', { name: '显示展台工具栏' });
    await show.waitFor();
    assert.equal(await page.locator('#stopVideo').isVisible(), false);
    assert.equal(await page.locator('#restoreWindow').isVisible(), false);
    assert.ok(await reachable('resizeGrip'));
    assert.ok(await reachable('toggleControls'));
    assert.equal(await show.getAttribute('aria-expanded'), 'false');
    assert.deepEqual(await show.evaluate(node => {
      const rect = node.getBoundingClientRect(), hint = getComputedStyle(node, '::before');
      return [rect.left + rect.width / 2, hint.width, hint.height];
    }), [width / 2, '36px', '4px']);
    assert.equal(await page.locator('#resizeGrip svg').evaluate(node => getComputedStyle(node).visibility), 'hidden');
    assert.equal(await page.locator('#stage').evaluate(node => getComputedStyle(node, '::after').content), 'none');
    await page.touchscreen.tap(width / 2, height / 2);
    for (const group of ['.movement-tools', '.source-and-window', '.display-tools', '.primary-tools']) {
      assert.equal(await page.locator(group).evaluate(node => {
        const glass = getComputedStyle(node, '::before');
        return glass.borderWidth === '1px' && glass.backdropFilter === 'blur(14px)';
      }), true, group);
    }
    for (const id of ['dragHandle', 'toggleControls', 'sourceButton', 'restoreWindow', 'minimizeWindow', 'closeWindow', 'pauseVideo', 'moreButton', 'requestReview', 'stopVideo', 'resizeGrip']) {
      assert.ok(await reachable(id), id);
      assert.equal(await page.locator('#' + id).evaluate(node => getComputedStyle(node).borderWidth), '0px', id);
    }
    assert.equal(await page.locator('#stopVideo span').isVisible(), true);
    assert.equal(await page.getByRole('button', { name: '停止展示' }).count(), 1);
    await page.touchscreen.tap(width / 2, height / 2);
    assert.equal(await page.locator('#stopVideo').isVisible(), false);
    assert.equal(await page.locator('#restoreWindow').isVisible(), false);
    await page.locator('#resizeGrip').focus();
    await page.keyboard.press('Shift+Tab');
    await page.locator('#toggleControls:focus-visible').waitFor();
    await page.keyboard.press('Enter');
    assert.ok(await reachable('stopVideo'));
  }
  assert.ok(await reachable('requestReview')); assert.ok(await reachable('stopVideo'));
  const generation = await request(page); await freeze(page, generation);
  assert.ok(await reachable('resumeReview')); assert.ok(await reachable('stopVideo'));
  if (floating) {
    await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'complete',
      verdict: 'correct', strength: '写出两个根，再逐一代回原式检验。'.repeat(7), knowledgePoints: ['一元二次不等式求解', '代入原式检验方程的根'] }), generation);
    assert.ok(await reachable('reviewQuestion'));
    assert.ok(await reachable('toggleReview'));
    const review = await page.locator('#reviewPanel').boundingBox(), resume = await page.locator('#resumeReview').boundingBox();
    assert.ok(review.y + review.height <= resume.y);
    const tools = await page.locator('.primary-tools').boundingBox();
    assert.equal(review.x + review.width, tools.x + tools.width, 'review card aligns with the primary controls');
    assert.ok(await reachable('resumeReview'));
    assert.equal(await page.locator('#status').evaluate(node => getComputedStyle(node).clipPath), 'inset(50%)');
    if (width === 360) {
      await page.locator('#reviewDetails.has-more').waitFor();
      assert.equal(await page.locator('#reviewCopy').getAttribute('tabindex'), '0');
      await page.locator('#reviewCopy').focus();
      await page.keyboard.press('End');
      await page.locator('#reviewDetails.has-more').waitFor({ state: 'detached' });
      assert.equal(await page.locator('#reviewKnowledge li').last().evaluate(node => {
        const text = node.getBoundingClientRect(), scroll = node.closest('#reviewCopy').getBoundingClientRect();
        return text.bottom <= scroll.bottom && text.top >= scroll.top;
      }), true);
    }
    const frozen = await page.locator('#frozenFrame').getAttribute('src');
    const collapse = page.getByRole('button', { name: '收起点评' });
    await collapse.focus(); await page.keyboard.press('Enter');
    await page.locator('#toggleReview:focus').waitFor();
    assert.equal(await page.locator('#reviewCopy').isVisible(), false);
    assert.equal(await page.locator('#reviewQuestion').isVisible(), false);
    assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frozen);
    assert.equal(await page.evaluate(() => window.__messages.some(message => message.type === 'resume_requested')), false);
    assert.ok(await reachable('resumeReview'));
    await page.getByRole('button', { name: '展开点评' }).click();
    assert.ok(await reachable('reviewQuestion'));
  }
  if (process.env.BOOTH_SCREENSHOTS === '1' && width === 360) await page.screenshot({ path: path.join(shots, 'workbench-review-360.png') });
  await page.locator('#resumeReview').focus(); await page.keyboard.press('Enter');
  assert.equal(await page.locator('#reviewPanel').isVisible(), false);
  if (floating) await page.getByRole('button', { name: '显示展台工具栏' }).press('Enter');
  await page.locator('#moreButton').focus(); await page.keyboard.press('Enter'); await page.keyboard.press('Escape');
  assert.equal(await page.locator('#moreButton').evaluate(node => node === document.activeElement), true);
  const ring = await page.locator('#moreButton').evaluate(node => getComputedStyle(node).outlineWidth); assert.notEqual(ring, '0px');
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth && document.documentElement.scrollHeight <= innerHeight));
  if (process.env.BOOTH_SCREENSHOTS === '1') await page.screenshot({ path: path.join(shots, `workbench-${width}x${height}.png`) });
});
test('floating controls time out only on an unobstructed live picture', async t => {
  const { page } = await environment(t, { width: 580, height: 440 });
  await page.evaluate(() => window.booth.setFloating(true));
  await start(page);
  const show = page.getByRole('button', { name: '显示展台工具栏' });
  const tapPaper = () => page.mouse.click(110, 215);
  const afterHideDelay = () => new Promise(resolve => setTimeout(resolve, 3700));
  await show.waitFor();
  await tapPaper();
  await page.locator('#sourceButton').waitFor();
  await show.waitFor({ timeout: 5200 });

  await tapPaper();
  await page.locator('#sourceButton').click();
  await page.locator('#localSource:focus').waitFor();
  await afterHideDelay();
  assert.equal(await page.locator('#sourcePanel').isVisible(), true);
  assert.equal(await show.count(), 0);
  await tapPaper();
  assert.equal(await page.locator('#sourcePanel').isVisible(), false);

  await page.locator('#pauseVideo').click();
  await afterHideDelay();
  assert.equal(await page.locator('#frozenFrame').isVisible(), true);
  assert.equal(await show.count(), 0);
  await page.getByRole('button', { name: '取消定格' }).click();
  await show.waitFor();
  assert.equal(await page.locator('#toggleControls:focus-visible').count(), 0);
  await page.evaluate(() => window.booth.setNativeStatus('无法连接摄像头，请重试。'));
  await afterHideDelay();
  assert.equal(await page.locator('#status.error').isVisible(), true);
  assert.equal(await show.count(), 0);
});
test('touch and mouse tool actions still time out while keyboard navigation holds the tools open', { timeout: 40000 }, async t => {
  const { page } = await environment(t, { width: 360, height: 280, hasTouch: true, deviceScaleFactor: 1.5 });
  page.setDefaultTimeout(5500);
  await page.evaluate(() => window.booth.setFloating(true));
  await start(page);
  const show = page.getByRole('button', { name: '显示展台工具栏' });
  const hide = page.getByRole('button', { name: '隐藏工具栏' });
  const control = id => page.locator('#' + id);
  const open = async () => { await page.touchscreen.tap(135, 135); await hide.waitFor(); };
  async function timesOut(id) {
    assert.equal(await control(id).evaluate(node => node.matches(':focus-visible')), false, id);
    await hide.waitFor();
    await show.waitFor({ timeout: 5100 });
    assert.equal(await page.locator('#toggleControls:focus-visible').count(), 0);
  }

  await show.tap();
  await timesOut('toggleControls');
  for (const action of ['rotateVideo', 'mirrorVideo']) {
    await open();
    await control('moreButton').click();
    await control(action).click();
    await page.locator('#moreButton:focus').waitFor();
    await timesOut('moreButton');
  }
  for (const closer of ['closeSource', 'sourceButton']) {
    await open();
    await control('sourceButton').click();
    await control(closer).click();
    await page.locator('#sourceButton:focus').waitFor();
    await timesOut('sourceButton');
  }
  await open();
  const grip = await control('resizeGrip').boundingBox();
  await page.mouse.move(grip.x + 22, grip.y + 22);
  await page.mouse.down();
  await page.mouse.move(grip.x + 39, grip.y + 38);
  await page.mouse.up();
  assert.deepEqual(await page.evaluate(() => window.__messages
    .filter(message => message.payload.action === 'resize').map(message => message.payload.phase)), ['start', 'move', 'end']);
  await timesOut('resizeGrip');

  // Navigate from the still-focused resize handle back to the wake target by keyboard.
  await page.keyboard.press('Shift+Tab');
  await page.locator('#toggleControls:focus-visible').waitFor();
  await page.keyboard.press('Enter');
  await hide.waitFor();
  await page.keyboard.press('Tab');
  await page.locator('#sourceButton:focus-visible').waitFor();
  await new Promise(resolve => setTimeout(resolve, 3700));
  assert.equal(await hide.isVisible(), true);
  await page.keyboard.press('Shift+Tab');
  await page.locator('#toggleControls:focus-visible').waitFor();
});
test('high contrast, untrusted review text and error are readable', async t => {
  const { page } = await environment(t, { forcedColors: 'active' }); await start(page); const generation = await request(page); await freeze(page, generation);
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'error', message: '<img src=x onerror=alert(1)> 无法看清作答，请调整镜头。' }), generation);
  assert.equal(await page.locator('#reviewMessage img').count(), 0); assert.match(await page.locator('#reviewMessage').textContent(), /无法看清/);
  assert.equal(await page.locator('#reviewTitle').textContent(), ''); assert.equal(await page.locator('#resumeReview').isEnabled(), true);
});
test('narrow float keeps the USB camera label and inset keyboard outline within their targets', async t => {
  const { page } = await environment(t, { width: 360, height: 280, deviceScaleFactor: 1.5 });
  await page.evaluate(() => window.booth.setFloating(true));
  for (const [label, truncated] of [[usb.label, false], ['USB 高拍仪 · 教室后排外接超高清实物展示专用摄像头', true]]) {
    await page.evaluate(value => { window.__cameraLabel = value; }, label);
    await start(page);
    const wake = page.getByRole('button', { name: '显示展台工具栏' });
    await wake.click();
    const source = page.locator('#sourceButton');
    assert.equal(await source.getAttribute('title'), '选择画面来源：' + label);
    assert.equal(await source.getAttribute('aria-label'), label + '，选择画面来源');
    assert.equal(await source.locator('span').evaluate(name => name.scrollWidth > name.clientWidth), truncated);
    await page.keyboard.press('Tab');
    await page.locator('#sourceButton:focus-visible').waitFor();
    assert.deepEqual(await source.evaluate(button => {
      const style = getComputedStyle(button);
      return [style.outlineOffset, style.boxShadow];
    }), ['-4px', 'none']);
    const [left, right] = await Promise.all([page.locator('.movement-tools').boundingBox(), page.locator('.source-and-window').boundingBox()]);
    assert.ok(left.x + left.width + 7 <= right.x && right.x + right.width <= 360 - 8, 'top groups fit without collision');
    assert.ok(await inFirstView(page, 'sourceButton'));
    await page.locator('#stopVideo').click();
  }
});
test('narrow forced-color float keeps its borderless stage and keyboard targets', async t => {
  const { page } = await environment(t, { width: 360, height: 280, deviceScaleFactor: 1.5, forcedColors: 'active' });
  await page.evaluate(() => window.booth.setFloating(true));
  await page.evaluate(label => { window.__cameraLabel = label; }, usb.label);
  await start(page);
  const wake = await page.locator('#toggleControls').evaluate(node => {
    const bar = getComputedStyle(node, '::before');
    return [getComputedStyle(node).borderTopWidth, bar.width, bar.height, bar.display];
  });
  assert.deepEqual(wake, ['0px', '36px', '4px', 'block']);
  await page.getByRole('button', { name: '显示展台工具栏' }).press('Enter');
  assert.deepEqual(await page.locator('.movement-tools, .source-and-window, .display-tools, .primary-tools, .window-controls')
    .evaluateAll(groups => groups.map(group => getComputedStyle(group, '::before').display)), Array(5).fill('none'));
  assert.equal(await page.locator('#sourceButton').evaluate(node => getComputedStyle(node).borderTopWidth), '1px');
  assert.equal(await page.locator('#sourceName').evaluate(name => name.scrollWidth > name.clientWidth), false);
  const generation = await request(page);
  await freeze(page, generation);
  const bounds = await page.locator('#stage').evaluate(node => {
    const r = node.getBoundingClientRect(), style = getComputedStyle(node);
    return [r.left, r.top, r.width, r.height, style.borderWidth, style.borderRadius];
  });
  assert.deepEqual(bounds, [0, 0, 360, 280, '0px', '0px']);
  for (const id of ['resumeReview', 'stopVideo', 'resizeGrip', 'closeWindow']) {
    assert.ok(await inFirstView(page, id), id);
    await page.locator('#' + id).focus();
    await page.keyboard.press('Shift');
    assert.notEqual(await page.locator('#' + id).evaluate(node => getComputedStyle(node).outlineWidth), '0px', id);
  }
});
for (const [width, height] of [[900, 620], [1200, 780]]) {
  test(`high contrast workbench keeps independent control borders ${width}x${height}`, async t => {
    const { page } = await environment(t, { width, height, forcedColors: 'active', deviceScaleFactor: 1.5 });
    const separator = await page.locator('.window-controls').evaluate(node => getComputedStyle(node, '::before').display);
    assert.equal(separator, 'none');
    assert.ok(await inFirstView(page, 'sourceButton'));
    assert.equal(await page.locator('#sourceButton').evaluate(node => getComputedStyle(node).borderTopWidth), '1px');
    assert.deepEqual(await page.locator('.source-and-window, .display-tools, .primary-tools')
      .evaluateAll(groups => groups.map(group => getComputedStyle(group).boxShadow)), ['none', 'none', 'none']);
  });
}
test('phone entry pages and module graph load locally with new brand and no camera on open', async t => {
  const { context } = await environment(t, { width: 390, height: 844 });
  const ready = {
    phone: '#phoneConnection:text-is("等待电脑就绪")',
    'portal.html': '#phoneConnection:text-is("暂时无法连接")',
    'setup.html': '#certificateSetup',
    'connect.html': '#retryConnect',
    'preparation-phone.html': '#preparationRetry',
    'phone-preparation-return.html': '#preparationRetry'
  };
  for (const [route, initialized] of Object.entries(ready)) {
    const page = await context.newPage(), errors = []; page.on('pageerror', error => errors.push(error.message));
    await page.goto('http://127.0.0.1/' + route);
    await page.locator(initialized).waitFor({ timeout: 5000 });
    assert.match(await page.title(), /视频展台/); assert.doesNotMatch(await page.locator('body').textContent(), /善忠/);
    assert.equal(await page.evaluate(() => window.__cameraCalls), 0); assert.deepEqual(errors, [], route);
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), route);
    if (route === 'phone') {
      assert.equal(await page.locator('meta[name="theme-color"]').getAttribute('content'), '#e7f4fc');
      assert.equal(await page.locator('#phoneConnection').getAttribute('data-state'), 'connecting');
      assert.equal(await page.getByText('仅画面 · 静音').isVisible(), true);
    } else if (route === 'setup.html') {
      await page.locator('#appleTab').press('Enter');
      assert.equal(await page.locator('#appleTab').getAttribute('aria-pressed'), 'true');
      assert.match(await page.locator('#appleSteps').textContent(), /VPN 与设备管理[\s\S]*证书信任设置/);
      assert.equal(await page.locator('#androidSteps').isVisible(), false);
    }
    if (process.env.BOOTH_SCREENSHOTS === '1' && route === 'phone') await page.screenshot({ path: path.join(shots, 'phone-390.png') });
    await page.close();
  }
  for (const file of fs.readdirSync(root).filter(file => file.endsWith('.js'))) {
    const source = fs.readFileSync(path.join(root, file), 'utf8');
    for (const match of source.matchAll(/(?:from\s*|import\s*)['"](?:\.\/|\/assets\/)([^'"]+)['"]/g)) assert.ok(fs.existsSync(path.join(root, match[1])), `${file}: ${match[1]}`);
  }
});
