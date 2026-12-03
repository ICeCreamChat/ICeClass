'use strict';

const assert = require('node:assert/strict');
const { randomBytes } = require('node:crypto');
const { createServer } = require('node:http');
const fs = require('node:fs/promises');
const path = require('node:path');
const { after, before, test } = require('node:test');
const { chromium } = require('playwright');

const root = path.resolve(__dirname, '..', 'web_controller');
const types = {
  '.css': 'text/css', '.html': 'text/html', '.js': 'text/javascript', '.txt': 'text/plain',
  '.json': 'application/json', '.png': 'image/png', '.webp': 'image/webp',
  '.svg': 'image/svg+xml', '.woff2': 'font/woff2', '.mp4': 'video/mp4',
};
const legacyRevision = '20261121-type';
const cspRevision = '20261203-csp';
const legacyTemplate = '<!doctype html><title>旧版活动测试夹具</title>';
let origin, server, browser, authorized = false;

function sendJson(response, data, status = 200) {
  response.writeHead(status, {'Content-Type':'application/json'}).end(JSON.stringify(data));
}

before(async () => {
  server = createServer(async (request, response) => {
    const url = new URL(request.url, 'http://127.0.0.1');
    if (url.pathname === '/api/session') return sendJson(response, {authenticated:true, user:{role:'teacher'}});
    if (url.pathname === '/api/homework/classroom') {
      if (!authorized) return sendJson(response, {error:'教室绑定已失效，请重新打开班级管理。'}, 401);
      return sendJson(response, {className:'测试班', date:'2026-12-03', records:[],
        value:{students:[], activeTermId:'term', terms:[{id:'term',label:'测试学期',subjects:[]}]}});
    }
    if (url.pathname.startsWith('/api/')) return sendJson(response, {}, 404);
    const pathname = decodeURIComponent(url.pathname);
    const relative = pathname === '/reading' || pathname === '/reading/' ? '/reading/index.html' : pathname;
    const target = path.resolve(root, '.' + relative);
    if (!target.startsWith(root + path.sep)) return response.writeHead(404).end();
    try {
      const extension = path.extname(target), type = types[extension] || 'application/octet-stream';
      const html = extension === '.html', headers = {'Content-Type':html || ['.js','.css','.txt'].includes(extension)
        ? type + '; charset=utf-8' : type};
      const activityTemplate = /^\/reading\/assets\/v2\.2\.4\/(classic|rocket)\.txt$/.test(pathname);
      const revision = url.searchParams.get('v');
      const legacy = activityTemplate && (revision === null || revision === legacyRevision);
      let body = legacy ? legacyTemplate : await fs.readFile(target);
      if (activityTemplate) headers['Cache-Control'] = 'public, max-age=86400';
      if (html && !url.searchParams.has('native')) {
        const nonce = randomBytes(18).toString('base64url');
        const reading = relative === '/reading/index.html';
        const noncePolicy = `default-src 'self'; script-src 'nonce-${nonce}'; style-src 'nonce-${nonce}'; `;
        headers['Content-Security-Policy'] = reading
          ? noncePolicy + "img-src 'self' data:; font-src 'self' data:; media-src 'self' blob:; connect-src 'self'; " +
            "frame-src 'self' blob:; object-src 'none'; base-uri 'none'; frame-ancestors 'self'; form-action 'self'"
          : noncePolicy + "img-src 'self' data: blob:; media-src 'self' blob:; connect-src 'self'; " +
            "base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
        if (reading) headers['X-Frame-Options'] = 'SAMEORIGIN';
        headers['Cache-Control'] = 'no-store';
        body = body.toString('utf8').replaceAll('__CSP_NONCE__', nonce);
      }
      response.writeHead(200, {...headers,'Content-Length':Buffer.byteLength(body)}).end(body);
    } catch {
      response.writeHead(404).end();
    }
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  origin = 'http://127.0.0.1:' + server.address().port;
  browser = await chromium.launch({channel:'msedge', headless:true});
});
after(async () => {
  await browser?.close();
  await new Promise(resolve => server?.close(resolve));
});

async function fixture(t, width = 1280) {
  const context = await browser.newContext({viewport:{width,height:850}, reducedMotion:'reduce'});
  const page = await context.newPage(), errors = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', entry => {
    if (entry.type() === 'error' && /Content Security Policy/.test(entry.text())) errors.push(entry.text());
  });
  t.after(async () => { await context.close(); assert.deepEqual(errors, []); });
  return page;
}

test('Nonce-only HTTP policy loads both reading activities with old template URLs in the browser cache', async t => {
  const page = await fixture(t);
  const templates = [];
  page.on('response', response => {
    if (new URL(response.url()).pathname.endsWith('.txt')) templates.push(response.url());
  });
  const legacyUrls = ['classic', 'rocket'].flatMap(mode => [
    `/reading/assets/v2.2.4/${mode}.txt`,
    `/reading/assets/v2.2.4/${mode}.txt?v=${legacyRevision}`
  ]);
  const observed = new Set();
  const visits = [
    ['/reading/?preview=1', 'classic'],
    ['/reading/index.html?preview=1', 'rocket'],
    ['/reading?preview=1', 'classic']
  ];
  for (const [entry, mode] of visits) {
    const response = await page.goto(origin + entry);
    const nonce = (await response.headerValue('Content-Security-Policy')).match(/script-src 'nonce-([^']+)'/)[1];
    assert.equal(await response.headerValue('X-Frame-Options'), 'SAMEORIGIN');
    if (!observed.size) {
      const primed = await page.evaluate(async urls => {
        const fetched = await Promise.all(urls.map(url => fetch(url).then(response => response.text())));
        const cached = await Promise.all(urls.map(url => fetch(url, {cache:'only-if-cached',mode:'same-origin'}).then(response => response.text())));
        return [...fetched, ...cached];
      }, legacyUrls);
      assert.deepEqual(primed, Array(legacyUrls.length * 2).fill(legacyTemplate));
      templates.length = 0;
    }
    observed.add(nonce);
    await page.locator('body:not(.reading-loading)').waitFor();
    await page.locator('#open-' + mode).press('Enter');
    const iframe = page.locator('#classic-frame-holder iframe');
    await page.waitForFunction(() => document.querySelector('iframe')?.contentWindow?.ReadingMonitor?.getState);
    const frame = await iframe.contentFrame();
    await frame.locator('#big-start-btn.lg-pane').waitFor();
    assert.equal(await frame.locator('html').evaluate(html => html.classList.contains('reading-game')), true);
    assert.ok(await frame.locator('link[rel=stylesheet],script[src]').evaluateAll(
      (elements, nonce) => elements.length > 0 && elements.every(element => element.nonce === nonce), nonce));
    assert.equal(await frame.locator('#vol-line').evaluate(element => getComputedStyle(element).width), '2px');
    await frame.locator('button[aria-label="隐藏操作面板"]').waitFor({state:'attached'});
  }
  assert.equal(observed.size, visits.length);
  assert.deepEqual([...new Set(templates)].sort(), ['classic', 'rocket'].map(mode =>
    `${origin}/reading/assets/v2.2.4/${mode}.txt?v=${cspRevision}`));
});

test('Raw bundled reading page keeps the native bridge and recovers its sync status after a failed poll', async t => {
  const page = await fixture(t, 390);
  await page.clock.install();
  await page.addInitScript(() => {
    if (window !== top) return;
    const hosts = new EventTarget();
    window.__readingMessages = [];
    window.ICeClassDesktop = {offline:true, fullscreen:true, send(message){ __readingMessages.push(message); }};
    window.chrome.webview = hosts;
    hosts.postMessage = message => {
      if (message.type !== 'reading-local') return;
      const data = {className:'测试班', hasRules:true, online:true, pendingCount:0};
      const result = window.__statusFails && message.action === 'status' ? {error:'模拟状态暂不可用'} : {data};
      queueMicrotask(() => hosts.dispatchEvent(new MessageEvent('message', {
        data:{type:'reading-local-reply', requestId:message.requestId, ...result}
      })));
    };
  });
  const response = await page.goto(origin + '/reading/index.html?native=1');
  assert.equal(await response.headerValue('Content-Security-Policy'), null);
  const policy = await page.locator('meta[http-equiv="Content-Security-Policy"]').getAttribute('content');
  assert.ok(!policy.includes('unsafe-inline'));
  const status = page.locator('#reading-session-status [role=status]');
  await status.filter({hasText:'已同步'}).waitFor();
  assert.ok(await page.evaluate(() => __readingMessages.includes('reading-ready')));
  await page.evaluate(() => { window.__statusFails = true; });
  await page.clock.fastForward(5000);
  await status.filter({hasText:'暂未确认同步状态'}).waitFor();
  await page.locator('#reading-session-status[data-warning=true]').waitFor();
  await page.evaluate(() => { window.__statusFails = false; });
  await page.clock.fastForward(5000);
  await status.filter({hasText:'已同步'}).waitFor();
  await page.locator('#reading-session-status[data-warning=false]').waitFor();
  await page.locator('#open-classic').click();
  const frame = page.frameLocator('#classic-frame-holder iframe');
  await frame.locator('html[data-reading-touch-fullscreen=true]').waitFor({state:'attached'});
  assert.equal(await frame.locator('body').evaluate(body => getComputedStyle(body).userSelect), 'none');
  await frame.locator('#big-start-btn.lg-pane').waitFor();
});

async function watchTimers(page) {
  await page.addInitScript(() => {
    window.__intervals = new Map();
    const set = window.setInterval, clear = window.clearInterval;
    window.setInterval = (fn, delay, ...args) => {
      const id = set(fn, delay, ...args);
      __intervals.set(id, delay);
      return id;
    };
    window.clearInterval = id => { __intervals.delete(id); return clear(id); };
    window.__setHidden = value => {
      Object.defineProperty(document, 'hidden', {configurable:true, value});
      document.dispatchEvent(new Event('visibilitychange'));
    };
  });
}
const intervals = (page, delay) => page.evaluate(delay => [...__intervals.values()].filter(value => value === delay).length, delay);

for (const width of [1280,390]) test('Strict CSP preserves the classroom timetable columns at ' + width + 'px', async t => {
  const page = await fixture(t, width);
  await watchTimers(page);
  await page.addInitScript(() => {
    window.ICeClassNativeHome = true;
    const host = new EventTarget();
    window.chrome.webview = host;
    const emit = data => host.dispatchEvent(new MessageEvent('message', {data}));
    const date = '2026-12-03', subject = '数学 <试> & "讲解"';
    const lessons = ['07','08','09','10'].map((hour, i) => ({
      name:i === 0 ? subject : '测试课程 ' + i, start:hour + ':10', end:hour + ':50', current:i === 0
    }));
    host.postMessage = message => {
      if (message.type === 'classroom-ready') queueMicrotask(() => emit({type:'home-state',state:{
        className:'测试班',deviceCaption:'测试设备',connected:true,capabilities:{reading:true,plan:true,banban:true},
        voice:{},island:{date,lessons,scheduleKnown:true}
      }}));
      if (message.action === 'homework') queueMicrotask(() => emit({type:'response',id:message.id,
        value:{className:'测试班',date,records:[],value:{students:[],activeTermId:'term',terms:[{id:'term',label:'测试学期',subjects:[]}]}}}));
      if (message.action === 'self-study') {
        const reply = state => emit({type:'response',id:message.id,value:{state,schedule:[],inPeriod:false}});
        if (window.__delayStudyStatus) window.__finishStudyStatus = () => reply('warning');
        else queueMicrotask(() => reply(window.__studyState || 'inactive'));
      }
    };
  });
  await page.goto(origin + '/homework/classroom/index.html');
  const group = page.locator('.period-lessons');
  await group.waitFor();
  const columns = await group.evaluate(element => {
    const lessons = [...element.children].map(item => item.getBoundingClientRect());
    return {columns:getComputedStyle(element).gridTemplateColumns.split(' ').length, top:lessons.map(item => item.top)};
  });
  assert.equal(columns.columns, 2);
  assert.deepEqual(columns.top.slice(0,2), [columns.top[0],columns.top[0]]);
  assert.ok(columns.top[2] > columns.top[0]);
  assert.match(await group.locator('[aria-current=true]').getAttribute('aria-label'), /数学 <试> & "讲解"/);
  if (width === 390) return;
  await page.getByRole('button',{name:'管理班级',exact:true}).press('Enter');
  const selfStudy = page.locator('#self-study-open'), dialog = page.locator('.self-study-dialog');
  await selfStudy.press('Enter');
  await dialog.locator('#classroom-ss-state').filter({hasText:'等待晚自习'}).waitFor();
  assert.equal(await intervals(page, 5000), 1);
  await page.evaluate(() => __setHidden(true));
  assert.equal(await intervals(page, 5000), 0);
  await page.evaluate(() => __setHidden(false));
  assert.equal(await intervals(page, 5000), 1);

  await page.evaluate(() => { window.__delayStudyStatus = true; });
  await dialog.getByRole('button',{name:'重新载入自习状态'}).press('Enter');
  await page.waitForFunction(() => typeof window.__finishStudyStatus === 'function');
  await page.evaluate(() => {
    document.querySelector('.self-study-dialog').close();
    document.getElementById('self-study-open').click();
    window.__delayStudyStatus = false;
    window.__studyState = 'listening';
    __finishStudyStatus();
  });
  await dialog.locator('#classroom-ss-state').filter({hasText:'正在听声'}).waitFor({timeout:4000});
  assert.equal(await intervals(page, 5000), 1);
  await page.keyboard.press('Escape');
  await dialog.waitFor({state:'hidden'});
  await page.waitForFunction(() => ![...__intervals.values()].includes(5000));
  assert.equal(await page.evaluate(() => document.activeElement.id), 'self-study-open');
});

test('Rejected standalone classroom binding stops the timer until explicit recovery', async t => {
  const page = await fixture(t);
  await watchTimers(page);
  await page.goto(origin + '/homework/classroom/index.html');
  await page.locator('#page-feedback').filter({hasText:'教室绑定已失效'}).waitFor();
  assert.equal(await intervals(page, 60000), 0);
  await page.evaluate(() => { __setHidden(true); __setHidden(false); });
  assert.equal(await intervals(page, 60000), 0);
  authorized = true;
  t.after(() => { authorized = false; });
  await page.getByRole('button',{name:'重新载入作业数据'}).press('Enter');
  await page.locator('#record-summary').filter({hasText:'待登记'}).waitFor();
  assert.equal(await intervals(page, 60000), 1);
  await page.evaluate(() => __setHidden(true));
  assert.equal(await intervals(page, 60000), 0);
  await page.evaluate(() => __setHidden(false));
  assert.equal(await intervals(page, 60000), 1);
  await page.evaluate(() => window.dispatchEvent(new PageTransitionEvent('pagehide')));
  assert.equal(await intervals(page, 60000), 0);
});
