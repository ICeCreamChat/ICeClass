'use strict';

const assert = require('node:assert/strict');
const path = require('node:path');
const {test, before, after} = require('node:test');
const {chromium} = require('playwright');
const {open, navigate, settingsSection} = require('./test-teacher-ui.cjs');
const {createSettingsFixture} = require('./test-account-settings.cjs');
const {selfStudyFixture} = require('./measure-teacher-ui.cjs');
let browser;
before(async () => { browser = await chromium.launch({channel:'msedge',headless:true}); });
after(async () => { await browser?.close(); });
async function setup(t, options = {}) {
  const handle = options.handle;
  const result = await open(browser,{...options,handle:async args => {
    const answer=await handle?.(args);
    if(answer !== undefined)return answer;
    if(args.url.pathname === '/api/auth/logout')return {json:{ok:true}};
    return selfStudyFixture(args);
  }});
  t.after(async () => { await result.context.close(); assert.deepEqual(result.errors,[]); });
  return result;
}
async function editReading(page) {
  await page.waitForFunction(() => document.getElementById('readingThreshold').value === '30');
  await page.locator('.reading-settings > summary').click();
  await page.locator('#readingThreshold').fill('42');
}
async function logout(page) {
  await page.locator('#headerAccount').press('ArrowDown');
  await page.locator('#logoutButton').click();
}

async function stagedStartup(t, width, gatePaths) {
  const context=await browser.newContext({viewport:{width,height:850},reducedMotion:'reduce'});
  let release;
  const gate=new Promise(resolve=>{release=resolve;});
  const created=context.waitForEvent('page');
  const opening=open({newContext:async()=>context},{width,handle:async args=>{
    if(gatePaths.includes(args.url.pathname))await gate;
    return selfStudyFixture(args);
  }});
  t.after(async()=>{release();await opening.catch(()=>{});await context.close();});
  const page=await created;
  await page.locator('#appShell:not(.hidden)').waitFor();
  return {page,release,opening};
}

for(const width of [1280,390,320]) {
  test(`Class hydration keeps the page heading and permitted navigation in place at ${width}px`,async t=>{
    const {page,release,opening}=await stagedStartup(t,width,['/api/classes']);
    const positions=()=>page.evaluate(()=>['#view-reading','#mainNav [data-view="island"]'].map(selector=>{
      const node=document.querySelector(selector);return {top:node.getBoundingClientRect().top,visible:!!node.getClientRects().length};
    }));
    const before=await positions();
    release();const {errors}=await opening;
    const after=await positions();
    assert.ok(Math.abs(before[0].top-after[0].top)<=1,'The preview notice is present before the workbench is shown');
    if(before[1].visible)assert.ok(Math.abs(before[1].top-after[1].top)<=1,'Permitted navigation is stable before class data arrives');
    assert.deepEqual(errors,[]);
  });
  test(`Reading data hydration keeps summary and ranking positions stable at ${width}px`,async t=>{
    const {page,release,opening}=await stagedStartup(t,width,['/api/reading/report','/api/reading/settings']);
    await page.waitForFunction(()=>document.getElementById('headerAccountName').textContent.length>0);
    const positions=()=>page.evaluate(()=>({height:document.getElementById('readingOverview').getBoundingClientRect().height,
      ruleHeight:document.getElementById('readingRuleStatus').getBoundingClientRect().height,
      rankingTop:document.querySelector('.ranking-panel').getBoundingClientRect().top}));
    const before=await positions();
    release();const {errors}=await opening;
    await page.waitForFunction(()=>document.getElementById('readingRuleStatus').dataset.enabled==='true');
    const after=await positions();
    assert.ok(Math.abs(before.height-after.height)<=1,'Loading and loaded summaries use the same space');
    assert.ok(Math.abs(before.rankingTop-after.rankingTop)<=1,`Rule and summary hydration do not move the ranking: ${JSON.stringify({before,after})}`);
    assert.deepEqual(errors,[]);
  });
}

test('A stalled auxiliary startup request cannot hold account information or background refreshes',async t => {
  let release;
  const gate = new Promise(resolve => {release=resolve;});
  t.after(() => release());
  const {page} = await setup(t,{handle:async ({url}) => {
    if(url.pathname === '/api/devices') { await gate; return {json:{devices:[]}}; }
  }});
  await page.waitForFunction(() => {
    const {presenceTimer,quietTimer,classroomVoiceTimer} = ICeClass.state;
    return document.getElementById('settingsAccount').textContent.includes('测试教师') &&
      Boolean(presenceTimer && quietTimer && classroomVoiceTimer);
  }, null, {timeout:4000});
});

test('A stalled read times out with feedback and a later explicit retry can succeed',async t => {
  let release, calls=0;
  const gate = new Promise(resolve => {release=resolve;});
  t.after(() => release());
  const {page} = await setup(t,{handle:async ({url}) => {
    if(url.pathname === '/api/audit-stalled-read') {
      if(++calls === 1) await gate;
      return {json:{ok:true}};
    }
  }});
  await page.clock.install();
  const requested = page.waitForRequest(request => new URL(request.url()).pathname === '/api/audit-stalled-read');
  await page.evaluate(() => {
    window.readResult = ICeClass.api('/api/audit-stalled-read').catch(error => ({error:error.message}));
  });
  await requested;
  await page.clock.fastForward(16000);
  assert.match((await page.evaluate(() => window.readResult)).error || '',/超时/);
  release();
  assert.deepEqual(await page.evaluate(() => ICeClass.api('/api/audit-stalled-read')),{ok:true});
});

test('A caller can still cancel a read without it becoming a timeout error',async t => {
  let release;
  const gate=new Promise(resolve => {release=resolve;});
  t.after(() => release());
  const {page}=await setup(t,{handle:async ({url}) => {
    if(url.pathname === '/api/audit-cancelled-read'){await gate;return {json:{ok:true}};}
  }});
  const result=await page.evaluate(async () => {
    const controller=new AbortController();
    const request=ICeClass.api('/api/audit-cancelled-read',{signal:controller.signal});
    controller.abort();
    try {await request;return 'unexpected-success';}catch(error){return error.name;}
  });
  assert.equal(result,'AbortError');
});

test('A stalled notice write releases the confirmation and preserves the draft', async t => {
  let release;
  const gate = new Promise(resolve => { release = resolve; });
  t.after(() => release());
  const {page,requests} = await setup(t, {handle: async ({url,request}) => {
    if (url.pathname === '/api/shouts' && request.method() === 'POST') {
      await gate;
      return {json:{id:'fixture-notice',status:'sent'}};
    }
  }});
  await page.clock.install();
  await navigate(page, 'console');
  await page.locator('#targetClass').selectOption('c2');
  const draft = '请带练习册。';
  await page.locator('#shoutText').fill(draft);
  await page.locator('#sendButton').press('Enter');
  await page.locator('#confirmDialog[open]').waitFor();
  const send = page.locator('#confirmSend');
  const posted = page.waitForRequest(request => new URL(request.url()).pathname === '/api/shouts');
  await send.press('Enter');
  await posted;
  assert.equal(await send.isDisabled(), true);
  await page.clock.fastForward(31000);
  await page.locator('#confirmSendError').filter({hasText:'未能确认发送结果。可重试本次发送'}).waitFor();
  assert.equal(await send.isEnabled(), true);
  assert.equal(await send.textContent(), '重试本次发送');
  assert.equal(await page.locator('#shoutText').inputValue(), draft);
  assert.equal(requests.filter(request => request.path === '/api/shouts').length, 1);
  await page.locator('#cancelNoticeSend').press('Enter');
  await page.locator('#confirmDialog').waitFor({state:'hidden'});
});

test('Uploads and operation receipts remain available after the ordinary write deadline', async t => {
  let release;
  const gate = new Promise(resolve => { release = resolve; });
  t.after(() => release());
  const {page} = await setup(t, {handle: async ({url}) => {
    if (url.pathname === '/api/audit-upload') { await gate; return {json:{id:'fixture-upload'}}; }
    if (url.pathname === '/api/banban/operations/fixture-operation/confirm') {
      await gate;
      return {json:{id:'fixture-operation',status:'running'}};
    }
    if (url.pathname === '/api/audit-cancel-write') { await gate; return {json:{ok:true}}; }
  }});
  await page.clock.install();
  const paths = ['/api/audit-upload', '/api/banban/operations/fixture-operation/confirm', '/api/audit-cancel-write'];
  const started = paths.map(path => page.waitForRequest(request => new URL(request.url()).pathname === path));
  await page.evaluate(([upload, operation, cancelled]) => {
    const form = new FormData();
    form.append('file', new Blob(['test file']), 'fixture.txt');
    window.writeResults = [];
    window.pendingWrites = Promise.all([
      ICeClass.api(upload, {method:'POST',body:form}),
      ICeClass.api(operation, {method:'POST',body:JSON.stringify({confirmed:true})})
    ].map(request => request.then(data => { writeResults.push(data); return data; }, error => {
      writeResults.push(error.name);
      return error.name;
    })));
    const controller = new AbortController(), reason = new DOMException('fixture cancellation', 'AbortError');
    window.cancelWrite = () => controller.abort(reason);
    window.cancelledWrite = ICeClass.api(cancelled, {method:'POST',signal:controller.signal})
      .then(() => false, error => error === reason);
  }, paths);
  await Promise.all(started);
  assert.equal(await page.evaluate(() => { cancelWrite(); return cancelledWrite; }), true);
  await page.clock.fastForward(31000);
  assert.deepEqual(await page.evaluate(() => writeResults), []);
  release();
  assert.deepEqual(await page.evaluate(() => pendingWrites), [
    {id:'fixture-upload'}, {id:'fixture-operation',status:'running'}
  ]);
});

test('Reading and device polls preserve focused rows and scroll across heartbeats and visible updates', async t => {
  let seconds = 60, volume = 30, heartbeat = 0;
  const {page} = await setup(t, {width:390,prepareContext:context => context.clock.install(),handle:({url}) => {
    if (url.pathname === '/api/reading/report') {
      const rows = Array.from({length:12}, (_, i) => ({
        classId:'room-' + i, className:`高一测试${i + 1}班`, grade:'高一', rank:i + 1,
        sessions:1, days:1, activeSeconds:120, effectiveSeconds:i ? 30 : seconds, ratio:i ? 25 : seconds / 1.2,
        modes:['classic'], completed:{carrots:1}, sync:{state:'current',lastSyncedAt:++heartbeat}
      }));
      return {json:{start:url.searchParams.get('start'),end:url.searchParams.get('end'),grades:['高一'],rows,daily:[]}};
    }
    if (url.pathname === '/api/classroom-controls') return {json:{devices:[{
      id:'fixture-device',class_id:'c1',class_name:'高一（1）班',name:'测试设备',computer_name:'测试电脑',
      device_code:'FIXTURE',enabled:1,online:true,capabilities:['volume'],desired_volume:30,actual_volume:volume,
      command_id:'volume',desired_command:'volume',last_seen_at:++heartbeat
    }]}};
  }});
  const poll = async (path, period) => {
    const requested = page.waitForResponse(response => new URL(response.url()).pathname === path);
    await page.clock.fastForward(period);
    await (await requested).finished();
  };
  const remember = async (container, row) => page.evaluate(([container, row]) => {
    const region = document.querySelector(container), button = region.querySelector(row);
    button.focus({preventScroll:true});
    region.scrollLeft = 100;
    return region.scrollLeft;
  }, [container, row]);
  const state = (container, row) => page.evaluate(([container, row]) => {
    const region = document.querySelector(container);
    return {scroll:region.scrollLeft,focused:region.querySelector(row) === document.activeElement};
  }, [container, row]);
  const ranking = '#rankingScroll', classButton = 'button[data-class-id="room-0"]', rankingPath = '/api/reading/report';
  const chartScroll = await remember(ranking, classButton);
  assert.ok(chartScroll > 0);
  const originalRank = await page.locator(ranking + ' ' + classButton).elementHandle();
  await poll(rankingPath, 15000);
  await page.locator('#readingRanking[aria-busy=false]').waitFor();
  assert.equal(await originalRank.evaluate(node => node.isConnected), true);
  seconds = 72;
  await poll(rankingPath, 15000);
  await page.locator(ranking + ' ' + classButton).filter({hasText:'1分12秒'}).waitFor();
  assert.deepEqual(await state(ranking, classButton), {scroll:chartScroll,focused:true});

  await navigate(page, 'controls');
  const controls = '#controlDeviceScroll', deviceButton = 'button[data-device-id="fixture-device"]';
  await page.locator(controls + ' ' + deviceButton).waitFor();
  const controlsScroll = await remember(controls, deviceButton);
  assert.ok(controlsScroll > 0);
  const originalDevice = await page.locator(controls + ' ' + deviceButton).elementHandle();
  const controlsPath = '/api/classroom-controls';
  await poll(controlsPath, 5000);
  assert.equal(await originalDevice.evaluate(node => node.isConnected), true);
  volume = 41;
  await poll(controlsPath, 5000);
  await page.locator(controls).getByText('41%', {exact:true}).waitFor();
  assert.deepEqual(await state(controls, deviceButton), {scroll:controlsScroll,focused:true});
});

for(const width of [1280,390]) test(`Unsaved reading rules protect keyboard navigation and restore the saved draft at ${width}px`,async t => {
  const {page} = await setup(t,{width});
  await editReading(page);
  const beforeUnload = () => page.evaluate(() => {const event=new Event('beforeunload',{cancelable:true});window.dispatchEvent(event);return event.defaultPrevented;});
  assert.equal(await beforeUnload(),true);
  if(await page.locator('#menuToggle').isVisible())await page.locator('#menuToggle').click();
  await page.locator('#mainNav [data-view="console"]').press('Enter');
  assert.equal(await page.locator('#workbenchConfirm[open]').count(),1);
  await page.keyboard.press('Escape');
  assert.equal(await page.locator('#readingThreshold').inputValue(),'42');
  assert.equal(await page.locator('#view-reading').isVisible(),true);
  if(await page.locator('#mainContent').evaluate(node => node.inert))await page.keyboard.press('Escape');
  if(await page.locator('#menuToggle').isVisible() && !await page.locator('body').evaluate(node => node.classList.contains('nav-open')))await page.locator('#menuToggle').click();
  await page.locator('#mainNav [data-view="console"]').press('Enter');
  const dialog=page.locator('#workbenchConfirm');
  assert.ok(await dialog.evaluate(node => node.scrollWidth <= innerWidth));
  await dialog.getByRole('button',{name:'放弃并继续',exact:true}).press('Enter');
  await page.locator('#view-console:not(.hidden)').waitFor();
  assert.equal(await beforeUnload(),false);
  await navigate(page,'reading');
  assert.equal(await page.locator('#readingThreshold').inputValue(),'30');
});

test('Logout waits for an explicit decision about unsaved reading rules',async t => {
  const {page,requests} = await setup(t);
  await editReading(page);
  await logout(page);
  assert.equal(await page.locator('#workbenchConfirm[open]').count(),1);
  assert.equal(requests.filter(r => r.path === '/api/auth/logout').length,0);
  await page.locator('#workbenchConfirm').getByRole('button',{name:'继续编辑',exact:true}).click();
  assert.equal(await page.locator('#readingThreshold').inputValue(),'42');
  assert.equal(await page.locator('#banbanRoot').count(),1,'Cancelling logout keeps the assistant mounted');
  await page.locator('#bbLauncher').click();
  assert.equal(await page.locator('#bbPanel').isVisible(),true,'The retained assistant still opens');
});

test('Cancelling logout from unsaved acknowledgements preserves both the draft and assistant',async t => {
  const fixture=createSettingsFixture();
  const {page,requests}=await setup(t,{handle:args=>fixture.handle(args)});
  await settingsSection(page,'thanks');
  const title=page.locator('#acknowledgementsFields input').first();
  await title.fill('取消退出后保留的内容');
  await logout(page);
  await page.locator('#workbenchConfirmCancel').click();
  assert.equal(requests.filter(r=>r.path==='/api/auth/logout').length,0);
  assert.equal(await title.inputValue(),'取消退出后保留的内容');
  assert.equal(await page.locator('#banbanRoot').count(),1);
});

test('A 401 during the shared refresh confirmation prevents reload and cancelling sign-in keeps the draft',async t => {
  const {page}=await setup(t,{width:1280,handle:({url})=>{
    if(url.pathname==='/api/audit-expired-session')return {status:401,json:{error:'会话过期'}};
  }});
  await editReading(page);
  assert.ok(await page.evaluate(()=>scrollY>0),'The editor has scrolled below the header');
  await page.locator('#headerToolsToggle').press('ArrowDown');
  await page.getByRole('menuitem',{name:'刷新页面'}).click();
  const dialog=page.locator('#workbenchConfirm');
  await dialog.locator('#workbenchConfirmExtra').filter({hasText:'保存并继续'}).waitFor();
  let navigations=0;page.on('framenavigated',frame=>{if(frame===page.mainFrame())navigations++;});
  assert.equal(await page.evaluate(()=>ICeClass.api('/api/audit-expired-session').catch(error=>error.status)),401);
  await dialog.locator('#workbenchConfirmExtra').waitFor({state:'hidden'});
  await dialog.locator('#workbenchConfirmAccept').click();
  await page.locator('#toastRegion').getByText(/登录状态或页面已变化，刷新未执行/).waitFor();
  await page.locator('#signInAgain').click();
  assert.match(await dialog.locator('#workbenchConfirmText').textContent(),/早读规则/);
  await dialog.getByRole('button',{name:'继续编辑',exact:true}).click();
  await dialog.waitFor({state:'hidden'});
  assert.equal(await page.locator('#readingThreshold').inputValue(),'42');
  assert.equal(await page.locator('#signInAgain').evaluate(node=>document.activeElement===node),true);
  assert.equal(navigations,0);
});

test('A failed homework class switch keeps the old roster draft and retries the requested class',async t => {
  let attempts=0;
  const {page}=await setup(t,{handle:({url})=>{
    if(url.pathname==='/api/homework/classes/c2/profile'){
      if(++attempts===1)return {status:503,json:{error:'班级暂时不可用。'}};
      return {json:{classId:'c2',revision:2,canEdit:true,value:{activeTermId:'',students:[{id:'s2',name:'第二个班的学生'}],terms:[]}}};
    }
  }});
  await navigate(page,'homework');
  const classSelect=page.locator('#hw-class');
  await classSelect.selectOption('c1');
  await page.locator('#hw-class:enabled').filter({has:page.locator('option[value="c1"]:checked')}).waitFor();
  await page.getByRole('button',{name:'名单与学期预设'}).click();
  const student=page.locator('#hw-student-s1');
  await student.fill('第一个班的草稿');
  await classSelect.selectOption('c2');
  const dialog=page.locator('#workbenchConfirm');
  await dialog.getByRole('button',{name:'放弃并继续'}).click();
  await page.locator('.hw-feedback[role="alert"]').filter({hasText:'当前仍显示高一（1）班'}).waitFor();
  assert.equal(await classSelect.inputValue(),'c1');
  assert.equal(await student.inputValue(),'第一个班的草稿');
  await page.getByRole('button',{name:'重试载入'}).click();
  await dialog.getByRole('button',{name:'放弃并继续'}).click();
  await page.locator('#hw-student-s2').waitFor();
  assert.equal(await classSelect.inputValue(),'c2');
  assert.equal(await page.locator('#hw-student-s2').inputValue(),'第二个班的学生');
  assert.equal(await student.count(),0);
  assert.equal(attempts,2);
});

test('The actual idea review draft participates in the shared sign-out confirmation',async t => {
  let signedOut=false;
  const item={id:'review-check',title:'课堂建议',text:'学生的建议',classId:'c1',className:'高一（1）班',
    status:'pending',reply:'',version:1,createdAt:1793491200000,published:false,media:[]};
  const {page,requests}=await setup(t,{handle:({url})=>{
    if(url.pathname==='/api/ideas/admin')return {json:{items:[item],total:1}};
    if(url.pathname==='/api/auth/logout'){signedOut=true;return {json:{ok:true}};}
    if(url.pathname==='/api/session'&&signedOut)return {json:{authenticated:false}};
  }});
  await navigate(page,'ideas');
  const reply=page.locator('#ideasReply');
  await reply.fill('尚未保存的评审回复');
  const dialog=page.locator('#workbenchConfirm');
  await logout(page);
  assert.match(await dialog.locator('#workbenchConfirmText').textContent(),/创意评审/);
  await dialog.getByRole('button',{name:'继续编辑'}).click();
  assert.equal(await reply.inputValue(),'尚未保存的评审回复');
  assert.equal(requests.filter(request=>request.path==='/api/auth/logout').length,0);
  await logout(page);
  await dialog.getByRole('button',{name:'放弃并继续'}).click();
  await page.locator('#loginForm:not(.hidden)').waitFor();
  assert.equal(requests.filter(request=>request.path==='/api/auth/logout').length,1);
});

test('A failed logout preserves the signed-in page and draft, reports failure and supports retry',async t => {
  const fixture=createSettingsFixture();
  let attempts=0,signedOut=false;
  const {page}=await setup(t,{handle:async args=>{
    if(args.url.pathname==='/api/auth/logout'){
      if(++attempts===1)return {status:503,json:{error:'退出服务暂不可用，请重试。'}};
      signedOut=true;return {json:{ok:true}};
    }
    if(args.url.pathname==='/api/session'&&signedOut)return {json:{authenticated:false}};
    return fixture.handle(args);
  }});
  page.setDefaultTimeout(5000);
  await settingsSection(page,'thanks');
  await page.locator('#acknowledgementsFields input').first().fill('退出失败也保留的草稿');
  let navigations=0;page.on('framenavigated',frame=>{if(frame===page.mainFrame())navigations++;});
  await logout(page);
  await page.locator('#workbenchConfirmAccept').click();
  await page.locator('#toastRegion').getByText(/退出未完成/).waitFor();
  assert.equal(navigations,0);
  assert.equal(await page.locator('#appShell').isVisible(),true);
  assert.equal(await page.locator('#banbanRoot').count(),1);
  assert.equal(await page.locator('#acknowledgementsFields input').first().inputValue(),'退出失败也保留的草稿');
  assert.equal(await page.locator('#logoutButton').isDisabled(),false);
  await logout(page);
  await page.locator('#workbenchConfirmAccept').click();
  await page.locator('#loginForm:not(.hidden)').waitFor();
  assert.equal(attempts,2);
  assert.equal(await page.locator('#banbanRoot').count(),0);
});

test('A lost logout response completes cleanup when the server confirms the session has ended',async t => {
  let signedOut=false;
  const {page}=await setup(t,{handle:({url})=>{
    if(url.pathname==='/api/auth/logout'){
      signedOut=true;return {status:503,json:{error:'退出响应未送达。'}};
    }
    if(url.pathname==='/api/session'&&signedOut)return {json:{authenticated:false}};
  }});
  await logout(page);
  await page.locator('#loginForm:not(.hidden)').waitFor();
  assert.equal(await page.locator('#banbanRoot').count(),0);
});

test('An in-flight logout rejects duplicate activation and keeps the assistant until success',async t => {
  let release,attempts=0,signedOut=false;
  const gate=new Promise(resolve=>{release=resolve;});t.after(()=>release());
  const {page}=await setup(t,{handle:async({url})=>{
    if(url.pathname==='/api/auth/logout'){
      attempts++;await gate;signedOut=true;return {json:{ok:true}};
    }
    if(url.pathname==='/api/session'&&signedOut)return {json:{authenticated:false}};
  }});
  await logout(page);
  await page.waitForFunction(()=>document.getElementById('logoutButton').disabled);
  await page.locator('#logoutButton').dispatchEvent('click');
  assert.equal(attempts,1);
  assert.equal(await page.locator('#banbanRoot').count(),1);
  release();await page.locator('#loginForm:not(.hidden)').waitFor();
});

test('Save-and-continue retains reading edits after failure and retries the exact rules',async t => {
  let writes=0, saved;
  const {page} = await setup(t,{handle:({url,request}) => {
    if(url.pathname === '/api/reading/settings' && request.method() === 'PUT') {
      saved=request.postDataJSON();
      return ++writes === 1 ? {status:503,json:{error:'暂时不能保存，请重试。'}} : {json:{config:saved}};
    }
    if(url.pathname === '/api/reading/settings' && saved && writes > 1)return {json:{config:saved}};
  }});
  await editReading(page);
  await page.locator('#mainNav [data-view="console"]').click();
  const dialog=page.locator('#workbenchConfirm');
  assert.equal(await dialog.isVisible(),true);
  await dialog.getByRole('button',{name:'保存并继续',exact:true}).click();
  await dialog.getByRole('alert').filter({hasText:'请重试'}).waitFor();
  assert.equal(await page.locator('#readingThreshold').inputValue(),'42');
  assert.equal(await page.locator('#view-reading').isVisible(),true);
  await dialog.getByRole('button',{name:'保存并继续',exact:true}).click();
  await page.locator('#view-console:not(.hidden)').waitFor();
  assert.equal(writes,2);
  assert.equal(saved.threshold,42);
});

test('Reading settings keep the stale draft until the administrator confirms reloading', async t => {
  let revision = 4, threshold = 30;
  const writes = [];
  const config = () => ({enabled:true, reminderEnabled:true, threshold, periods:[]});
  const {page} = await setup(t, {width:390, handle:({url,request}) => {
    if (url.pathname !== '/api/reading/settings') return;
    if (request.method() === 'PUT') {
      const value = request.postDataJSON();
      writes.push(value.revision);
      if (value.revision !== revision) return {status:409,json:{code:'revision_conflict', error:'晨读参数已被修改，请重新载入后核对。'}};
      threshold = value.threshold;
      revision++;
    }
    return {json:{config:config(), revision}};
  }});
  await editReading(page);
  revision++;
  threshold = 55;
  const form = page.locator('#readingSettingsForm');
  await form.getByRole('button', {name:'保存早读规则', exact:true}).click();
  await form.getByRole('alert').filter({hasText:'已被修改'}).waitFor();
  const editor = form.getByRole('spinbutton');
  assert.equal(await editor.inputValue(), '42');
  await form.getByRole('button', {name:'重新载入早读规则'}).press('Enter');
  await page.locator('#workbenchConfirm').getByRole('button', {name:'重新载入', exact:true}).click();
  await page.waitForFunction(() => document.getElementById('readingThreshold').value === '55');
  await editor.fill('57');
  await form.getByRole('button', {name:'保存早读规则', exact:true}).click();
  await page.getByText('早读规则已保存', {exact:false}).filter({visible:true}).first().waitFor();
  assert.deepEqual(writes, [4,5]);
  assert.equal(threshold, 57);
});

test('Quiet hours reject a stale editor revision and reload the saved schedule on confirmation', async t => {
  let revision = 2, name = '原时间表';
  const writes = [];
  const {page} = await setup(t, {handle:({url,request}) => {
    if (url.pathname !== '/api/quiet-hours') return;
    if (request.method() === 'PUT') {
      const value = request.postDataJSON();
      writes.push(value.revision);
      if (value.revision !== revision) return {status:409,json:{code:'revision_conflict', error:'禁言时间表已被修改，请重新载入后核对。'}};
      name = value.periods[0].name;
      revision++;
    }
    return {json:{revision, activePeriod:null, periods:[{id:'p1',name,startTime:'08:00',endTime:'08:40',weekdays:[1]}]}};
  }});
  await navigate(page, 'quiet');
  const editor = page.locator('#quietScheduleList [data-schedule-field="name"]');
  await page.waitForFunction(() => document.querySelector('#quietScheduleList [data-schedule-field="name"]')?.value === '原时间表');
  await editor.fill('未保存草稿');
  revision++;
  name = '另一位管理员已保存';
  await page.locator('#saveQuietSchedule').click();
  await page.locator('#quietScheduleError').filter({hasText:'已被修改'}).waitFor();
  assert.equal(await editor.inputValue(), '未保存草稿');
  await page.locator('#reloadQuietSchedule').press('Enter');
  await page.locator('#workbenchConfirm').getByRole('button', {name:'重新载入', exact:true}).click();
  await page.waitForFunction(() => document.querySelector('#quietScheduleList [data-schedule-field="name"]')?.value === '另一位管理员已保存');
  await editor.fill('核对后保存');
  await page.locator('#saveQuietSchedule').click();
  await page.getByText('禁言时间已保存', {exact:true}).waitFor();
  assert.deepEqual(writes, [2,3]);
  assert.equal(name, '核对后保存');
});

test('The timetable editor loads on entry once and a failed script load can be retried',async t => {
  const {page,context} = await setup(t);
  const loaded = await page.evaluate(() => performance.getEntriesByType('resource').some(item => new URL(item.name).pathname === '/island-admin.js'));
  assert.equal(loaded,false,'An unopened timetable must not load its editor');
  let attempts=0;
  await context.route('**/island-admin.js?*',route => ++attempts === 1 ? route.fulfill({status:503,body:'Unavailable'})
    : route.fulfill({path:path.resolve(__dirname,'../web_controller/island-admin.js')}));
  await navigate(page,'island');
  await page.locator('.toast').filter({hasText:'重新进入'}).waitFor();
  await navigate(page,'reading');
  await navigate(page,'island');
  await page.locator('.island-week table').waitFor();
  await navigate(page,'reading');
  await navigate(page,'island');
  assert.equal(attempts,2);
});

test('The default mascot settles at rest and wakes for an interaction without a permanent draw loop',async t => {
  const {page} = await setup(t);
  await page.evaluate(() => {
    const root=document.createElement('div');root.innerHTML='<span class="bb-mascot" style="display:block;width:80px;height:100px"></span>';
    document.body.append(root);window.reviewRig=ICeClassBanbanRig(root);
    reviewRig.update({state:'idle',mood:'neutral',gesture:'',reduced:false,paused:false});
  });
  await page.waitForFunction(() => reviewRig.status().ready);
  await page.waitForFunction(() => !reviewRig.status().animating);
  const before=await page.evaluate(() => reviewRig.status());
  await page.clock.install();
  await page.clock.runFor(400);
  const idle=await page.evaluate(() => reviewRig.status());
  assert.equal(idle.animating,false);
  assert.equal(idle.frames,before.frames,'Idle must retain the painted pose without continuous redraws');
  await page.evaluate(() => reviewRig.update({state:'thinking',pose:'think',mood:'thinking'}));
  await page.waitForFunction(frames => reviewRig.status().frames > frames + 5, idle.frames, {timeout:2500});
  await page.evaluate(() => reviewRig.update({state:'idle',pose:'',mood:'neutral'}));
  await page.waitForFunction(() => !reviewRig.status().animating);
  await page.evaluate(() => reviewRig.look(.6,-.2));
  await page.waitForFunction(() => reviewRig.status().pose.gazeX > .1);
  await page.evaluate(() => reviewRig.dispose());
});
