'use strict';

// Isolated production-page checks. Every API request is answered by fixtures;
// no school service, account, physical microphone, notification or AI is used.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { test, before, after } = require('node:test');
const { chromium } = require('playwright');
const root = path.resolve(__dirname, '..', 'web_controller');
const origin = 'http://127.0.0.1';

function historyItem(classId = 'c1', id = 'notice-1') {
  return {id, class_id:classId, class_name:classId === 'c1' ? '高一（1）班' : '高二（1）班', sender_name:'测试教师',
    created_at:1794000000000, alert_level:'info', content_type:'text', text:id, status:'received'};
}
function fixture(url, role = 'superadmin') {
  const classes = [{id:'c1',name:'高一（1）班',enabled:1,canReceiveVoice:true,canManage:true}, {id:'c2',name:'高二（1）班',enabled:1,canReceiveVoice:true,canManage:true}];
  const user = {id:'review-teacher',username:'review',displayName:'测试教师',role,csrfToken:'fixture',
    permissions:{receiveClassroomVoice:role !== 'subject_teacher',assignableRoles:['principal','director','grade_leader','teacher','subject_teacher']}};
  switch (url.pathname) {
    case '/api/session': return {authenticated:true,user};
    case '/api/bootstrap': return {required:false};
    case '/api/schools': return {schools:[{code:'mas22',name:'马鞍山市第二十二中学'}]};
    case '/api/classes': return {classes};
    case '/api/history': return {history:[historyItem(url.searchParams.get('classId') || 'c1')],hasMore:true};
    case '/api/teachers': return {teachers:[{id:'staff-1',username:'teacher1',display_name:'林老师',role:'teacher',enabled:1,canManage:true,classes,headClasses:[classes[0]],teachingClasses:[classes[1]]}]};
    case '/api/devices': return {devices:[]};
    case '/api/classroom-controls': return {devices:[]};
    case '/api/classroom-voice': return {messages:[]};
    case '/api/card-quiz/questions': return {questions:[]};
    case '/api/card-quiz/decks': return {decks:[]};
    case '/api/card-quiz/classes/c1/publications': return {publications:[]};
    case '/api/card-quiz/classes/c1/cards': return {classId:'c1',revision:1,canEdit:true,students:[{id:'s1',name:'测试学生',cardNumber:1}]};
    case '/api/card-quiz/classes/c1/students': return {classId:'c1',className:classes[0].name,revision:1,rosterRevision:1,cardRevision:1,classCode:'101',canEdit:false,students:[]};
    case '/api/quiet-hours': return {periods:[{id:'p1',name:'上课时间',startTime:'08:00',endTime:'08:40',weekdays:[1,2,3,4,5]}],activePeriod:null};
    case '/api/reading/settings': return {config:{enabled:true,threshold:30,reminderEnabled:true,periods:[{weekdays:[1,2,3,4,5],start:440,end:470}]}};
    case '/api/reading/report': return {start:url.searchParams.get('start'),end:url.searchParams.get('end'),grades:[],rows:[],daily:[]};
    case '/api/homework/report': return {rows:[],group:'assignments',total:0,totals:{assignments:0,expected:0,submitted:0,missing:0,noHomework:0}};
    case '/api/ideas/admin': return {items:[],total:0};
    case '/api/ideas/admin/summary': return {pending:0,total:0,published:0,digest:{enabled:false}};
    case '/api/enrollment/school-code': return {enabled:false};
    case '/api/island/visibility': return {revision:0,config:{hideDaytimeLessons:true,hideFirstEvening:true}};
    default:
      if (/^\/api\/classes\/[^/]+\/status$/.test(url.pathname)) return {online:false};
      if (/^\/api\/homework\/classes\/[^/]+\/profile$/.test(url.pathname)) return {classId:'c1',revision:1,canEdit:true,value:{activeTermId:'term',students:[{id:'s1',name:'张三'}],terms:[{id:'term',label:'第一学期',subjects:[{id:'chinese',name:'语文',items:[{id:'book',name:'练习册',active:true}]}]}]}};
      if (/^\/api\/island\/classes\//.test(url.pathname)) return {classId:'c1',revision:1,devices:[],schoolVisibility:fixture(new URL('/api/island/visibility',origin)),config:{schemaVersion:1,enabled:true,weekAnchor:'2026-09-07',slots:[{id:'p1',label:'第一节',start:475,end:520}],lessons:[{slotId:'p1',weekday:1,week:'all',subject:'数学',teacher:'测试教师',location:''}],overrides:[],visibility:{followSchool:true,hiddenSlotIds:[]},dutyRotations:{midday:{enabled:false,cycleWeeks:1,weekAnchor:'2026-09-07',slotIds:[],lessons:[]},evening:{enabled:false,cycleWeeks:1,weekAnchor:'2026-09-07',slotIds:[],lessons:[]}},reminders:{enabled:false,prepare:false,start:false,end:false,prepareMinutes:2,volume:65,displaySeconds:8},appearance:{position:'top-center',width:560,opacity:100,theme:'light',offsetX:0,offsetY:0},components:[],rotationSeconds:8,automation:[]}};
      return undefined;
  }
}

async function open(browser, {role = 'superadmin', width = 1280, height = 850, authenticated = true, touch = false, nativeVoice = false, prepareContext, handle} = {}) {
  const context = await browser.newContext({viewport:{width,height},hasTouch:touch,reducedMotion:'reduce'});
  await prepareContext?.(context);
  const page = await context.newPage(), requests = [], errors = [];
  if (nativeVoice) await page.addInitScript(() => {
    window.ICeClassVoiceHost = {version:1, classroomAccount:true};
    window.chrome.webview = new EventTarget();
    window.chrome.webview.postMessage = () => {};
    document.addEventListener('DOMContentLoaded', () => document.documentElement.classList.add('bb-native-voice-page'), {once:true});
  });
  page.on('pageerror', e => errors.push(e.message));
  await context.route('**/*', async route => {
    const request = route.request(), url = new URL(request.url());
    assert.equal(url.origin, origin, 'Only isolated local resources are used');
    if (url.pathname.startsWith('/api/')) {
      requests.push({path:url.pathname,query:url.search,method:request.method()});
      const answer = handle && await handle({route,url,request});
      if (answer !== undefined) return route.fulfill(answer);
      assert.ok(['GET','HEAD'].includes(request.method()), 'No real business writes');
      const value = url.pathname === '/api/session' && !authenticated ? {authenticated:false} : fixture(url,role);
      return route.fulfill(value === undefined ? {status:503,json:{error:'隔离检查：此接口暂时不可用。'}} : {json:value,headers:{'X-ICeClass-Preview':'1'}});
    }
    const file = path.resolve(root, '.' + decodeURIComponent(url.pathname === '/' ? '/index.html' : url.pathname));
    assert.ok(file.startsWith(root + path.sep));
    return fs.existsSync(file) && fs.statSync(file).isFile() ? route.fulfill({path:file}) : route.fulfill({status:404,body:'Not found'});
  });
  await page.goto(origin + '/');
  if (!authenticated) { await page.locator('#loginForm:not(.hidden)').waitFor(); return {page,context,requests,errors}; }
  await page.locator('#appShell:not(.hidden)').waitFor({state:nativeVoice ? 'attached' : 'visible'});
  await page.waitForFunction(() => !!window.ICeClass?.state.user);
  await page.locator('#readingRanking[aria-busy="false"]').waitFor({state:nativeVoice ? 'attached' : 'visible'});
  return {page,context,requests,errors};
}
async function navigate(page, view) {
  if (await page.locator('#menuToggle').isVisible()) await page.locator('#menuToggle').click();
  await page.locator(`#mainNav [data-view="${view}"]`).click();
  await page.locator(`#view-${view}:not(.hidden)`).waitFor();
}
async function settingsSection(page, section) {
  if (!await page.locator('#view-settings').isVisible()) await navigate(page, 'settings');
  const link = page.locator(`#view-settings [data-section="${section}"]`);
  if (await link.isVisible()) await link.click();
  else await page.locator('#sectionSelect').selectOption(section);
}
async function moveBanbanAside(page) {
  // Keep the floating assistant active; drag it away from the settings controls.
  const box = await page.locator('#bbLauncher').boundingBox();
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.down();
  await page.mouse.move(12 + box.width / 2, box.y + box.height / 2, {steps:8});
  await page.mouse.up();
}
function launchWorkbenchBrowser(options = {}) {
  const executablePath = process.env.ICECLASS_WHITEBOARD_CHROMIUM;
  return chromium.launch({...options, ...(executablePath ? {executablePath} : {channel:'msedge'})});
}
module.exports = {open,navigate,settingsSection,moveBanbanAside,fixture,historyItem,launchWorkbenchBrowser};

if (require.main === module) {
  let browser;
  before(async () => {
    browser = await launchWorkbenchBrowser({args:['--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream']});
  });
  after(async () => { await browser?.close(); });
  async function setup(t,options) {
    const result = await open(browser,options);
    t.after(async () => { await result.context.close(); assert.deepEqual(result.errors,[], 'No browser script errors'); });
    return result;
  }
  test('Startup reuses the session response for the local preview notice', async t => {
    const {page,requests} = await setup(t);
    await page.locator('#previewNotice').waitFor();
    assert.equal(requests.filter(r => r.path === '/api/session').length,1);
  });
  test('纸卡管理首次打开时载入，失败可原地重试，重复进入复用模块', async t => {
    const {page} = await setup(t);
    const paper = page.locator('#mainNav [data-view="card-quiz"]');
    const loaded = () => page.evaluate(() => Boolean(window.ICeClassCardQuiz));
    assert.equal(await loaded(), false);
    let downloads = 0;
    await page.route('**/card-quiz-admin.js*', route => ++downloads === 1 ? route.abort() : route.fallback());
    await paper.click();
    await page.locator('#toastRegion').getByText(/重试/).waitFor();
    assert.equal(await page.locator('#view-card-quiz').isVisible(), false);
    await navigate(page, 'card-quiz');
    await page.locator('[data-cq-action=initialize]').waitFor();
    await navigate(page, 'history');
    await navigate(page, 'card-quiz');
    assert.equal(downloads, 2);
  });
  test('教师首页按入口加载账号管理和设置资源', async t => {
    const {page} = await setup(t);
    const modules = () => page.evaluate(() => performance.getEntriesByType('resource')
      .map(r => new URL(r.name).pathname).filter(p => ['/users.js','/client-diagnostics.js'].includes(p)).sort());
    assert.deepEqual(await modules(), []);
    await navigate(page, 'teachers');
    assert.deepEqual(await modules(), ['/users.js']);
    await navigate(page, 'settings');
    assert.deepEqual(await modules(), ['/client-diagnostics.js','/users.js']);
  });
  test('Login shows a recoverable error and password visibility keeps an accessible name',async t=>{
    const {page}=await setup(t,{authenticated:false,handle:({url,request})=>url.pathname==='/api/auth/login'&&request.method()==='POST'?{status:401,json:{error:'账号或密码不正确，请重试。'}}:undefined});
    await page.locator('#loginUsername').fill('review');await page.locator('#loginPassword').fill('fixture-password');
    await page.locator('#loginPasswordToggle').click();assert.equal(await page.locator('#loginPassword').getAttribute('type'),'text');
    assert.equal(await page.locator('#loginPasswordToggle').getAttribute('aria-label'),'隐藏密码');
    await page.locator('#loginSubmit').click();await page.locator('#loginError').filter({hasText:'账号或密码不正确'}).waitFor();
    assert.equal(await page.locator('#loginSubmit').isEnabled(),true);
    assert.equal(await page.locator('#loginPassword').inputValue(),'fixture-password');
  });
  async function signIn(page) {
    await page.locator('#loginUsername').fill('review');
    await page.locator('#loginPassword').fill('fixture-password');
    await page.locator('#loginPassword').press('Enter');
  }
  test('选中学校后直接切换，失败时恢复原学校', async t => {
    const first = {code:'mas22',name:'马鞍山市第二十二中学'};
    const second = {code:'maslg',name:'马鞍山理工学校'};
    let current = first;
    const attempts = [];
    const {page} = await setup(t, {handle:({url,request}) => {
      if (url.pathname === '/api/session') {
        const session = fixture(url);
        session.user.school = current;
        return {json:session};
      }
      if (url.pathname === '/api/schools') return {json:{schools:[first,second]}};
      if (url.pathname === '/api/schools/current') {
        attempts.push({method:request.method(),code:request.postDataJSON().code});
        if (attempts.length === 1) return {status:503,json:{error:'学校切换暂时不可用。'}};
        current = second;
        return {json:{school:current}};
      }
    }});
    await navigate(page, 'classes');
    const school = page.getByRole('combobox', {name:/切换学校/});
    assert.equal(await page.getByRole('button', {name:'切换学校',exact:true}).count(),0);
    await school.selectOption(second.code);
    await page.locator('#classSchoolError').filter({hasText:'学校切换暂时不可用。'}).waitFor();
    assert.equal(await school.inputValue(),first.code);
    await school.selectOption(second.code);
    await page.waitForURL(url => url.searchParams.get('school') === second.code && url.searchParams.get('view') === 'classes');
    await school.waitFor();
    await page.waitForFunction(code => document.getElementById('schoolSwitch').value === code,second.code);
    assert.deepEqual(attempts,[{method:'PUT',code:second.code},{method:'PUT',code:second.code}]);
  });
  test('登录资源中断仍可提交，重试工作台重新核对账号且不重复登录', async t => {
    let user = null;
    const {page,requests} = await setup(t, {authenticated:false, handle:({url}) => {
      if (url.pathname === '/api/session') return {json:{authenticated:!!user,user}};
      if (url.pathname === '/api/auth/login') {
        user = fixture(new URL('/api/session', origin), 'teacher').user;
        return {json:{user}};
      }
    }});
    await page.route('**/assets/page-assets.js*', route => route.abort());
    await page.reload();
    await page.locator('#loginForm').waitFor({timeout:5000});
    await signIn(page);
    const retry = page.getByRole('button', {name:'重新载入工作台'});
    await retry.waitFor({timeout:5000});
    assert.equal(await page.locator('#appShell').isVisible(), false);
    assert.match(await page.getByRole('alert').innerText(), /工作台.*载入/);
    assert.equal(await retry.evaluate(button => button === document.activeElement), true);
    user = {...user, id:'second', displayName:'另一位教师'};
    await page.unroute('**/assets/page-assets.js*');
    await retry.press('Enter');
    await page.getByRole('button', {name:'另一位教师，账号菜单'}).waitFor();
    assert.equal(requests.filter(call => call.path === '/api/auth/login').length, 1);
  });
  test('班班动画慢加载时教师可打开纸卡，班班失败后可单独重试', async t => {
    const user = fixture(new URL('/api/session', origin), 'teacher').user;
    const {page,requests} = await setup(t, {authenticated:false, handle:({url}) => {
      if (url.pathname === '/api/auth/login') return {json:{user}};
    }});
    let motion, attempts = 0, rigs = 0, mounts = 0;
    page.on('request', request => {
      const path = new URL(request.url()).pathname;
      if (path === '/banban-rig.js') rigs++;
      if (path === '/banban.js') mounts++;
    });
    await page.route('**/banban-motion.js*', route => { attempts++; motion = route; });
    await signIn(page);
    await page.locator('#appShell').waitFor({timeout:5000});
    await navigate(page, 'card-quiz');
    await page.locator('[data-cq-action=initialize]').waitFor();
    assert.equal(attempts, 1);
    assert.equal(await page.locator('#bbLauncher').count(), 0);
    await motion.abort();
    const retry = page.getByRole('button', {name:'重新载入班班'});
    await retry.waitFor();
    await retry.press('Enter');
    await retry.press('Enter');
    assert.equal(attempts, 2);
    await motion.fallback();
    await page.getByRole('button', {name:'打开班班'}).click();
    assert.equal(await page.locator('#bbPanel').isVisible(), true);
    assert.equal(await page.locator('#view-card-quiz').isVisible(), true);
    assert.equal(await retry.isVisible(), false);
    assert.equal(rigs, 1);
    assert.equal(mounts, 1);
    assert.equal(requests.filter(call => call.path === '/api/auth/login').length, 1);
  });
  test('账号过期后返回的班班脚本不会启动旧账号的助手', async t => {
    const user = fixture(new URL('/api/session', origin), 'teacher').user;
    let expired = false, pending;
    const {page,requests} = await setup(t, {authenticated:false, handle:({url}) => {
      if (url.pathname === '/api/auth/login') return {json:{user}};
      if (expired && url.pathname === '/api/history') return {status:401,json:{}};
    }});
    await page.route('**/banban.js?*', route => { pending = route; });
    await signIn(page);
    await page.locator('#appShell').waitFor({timeout:5000});
    await navigate(page, 'history');
    await page.locator('#historyContainer tbody').waitFor();
    expired = true;
    await page.locator('#refreshHistory').press('Enter');
    await page.locator('#sessionExpired').waitFor();
    const script = page.locator('script[src*="/banban.js?"]');
    await script.evaluate(element => {
      element.addEventListener('load', () => {
        setTimeout(() => { element.dataset.testLoaded = 'true'; }, 0);
      }, {once:true});
    });
    await pending.fallback();
    await script.and(page.locator('[data-test-loaded="true"]')).waitFor({state:'attached'});
    assert.equal(await page.locator('#bbLauncher').count(), 0);
    assert.equal(requests.some(call => call.path.startsWith('/api/banban/')), false);
  });
  test('班班切换对话后丢弃旧分页的结果，保留每段草稿和新对话的翻页入口', async t => {
    const saved = id => ({id, messages:[{role:'assistant',content:id + '的消息'}],hasMore:true,beforeId:id + '-cursor'});
    const threads = ['甲','乙'].map(id => ({id,title:id,updatedAt:1794000000000,messageCount:2}));
    let release;
    const gate = new Promise(resolve => { release = resolve; });
    t.after(() => release());
    const {page} = await setup(t, {width:390,handle:async ({url}) => {
      if (url.pathname === '/api/banban/conversation') {
        const id = url.searchParams.get('conversationId');
        if (!id) return {json:saved('甲')};
        assert.equal(url.searchParams.get('before'), id + '-cursor');
        if (id === '甲') await gate;
        return {json:{id,messages:[{role:'assistant',content:id + '的早期消息'}]}};
      }
      if (url.pathname === '/api/banban/conversations') return {json:{conversations:threads}};
      if (url.pathname.endsWith('/open')) return {json:saved(decodeURIComponent(url.pathname.split('/').at(-2)))};
    }});
    await page.locator('#bbLauncher').click();
    const input = page.locator('#bbInput'), older = page.locator('#bbOlder');
    async function switchTo(id) {
      await page.locator('#bbMore').click();
      await page.locator('#bbHistoryToggle').click();
      await page.locator('[data-conversation-id="' + id + '"]').click();
      await page.locator('#bbMessages').getByText(id + '的消息',{exact:true}).waitFor({timeout:3000});
    }
    await older.waitFor();
    await input.fill('甲的草稿');
    await Promise.all([page.waitForRequest(r => r.url().includes('conversation?conversationId=')), older.click()]);
    await switchTo('乙');
    assert.equal(await input.inputValue(), '');
    assert.equal(await older.textContent(), '查看更早的消息');
    await input.fill('乙的草稿');
    const response = page.waitForResponse(r => r.url().includes('conversation?conversationId='));
    release();
    await (await response).finished();
    await older.click();
    await page.locator('#bbMessages').getByText('乙的早期消息').waitFor({timeout:3000});
    assert.doesNotMatch(await page.locator('#bbMessages').innerText(), /甲/);
    await switchTo('甲');
    assert.equal(await input.inputValue(), '甲的草稿');
    await switchTo('乙');
    assert.equal(await input.inputValue(), '乙的草稿');
  });

  test('班班加载更多对话失败后按原位置重试，删除失败仍能返回原列表', async t => {
    let pages = 0;
    const row = id => ({id,title:id,updatedAt:1794000000000,messageCount:2});
    const {page} = await setup(t,{handle:({url,request}) => {
      if (url.pathname === '/api/banban/conversation') return {json:{id:'a',messages:[]}};
      if (url.pathname === '/api/banban/conversations') {
        if (!url.search) return {json:{conversations:[row('a')],nextCursor:row('a')}};
        assert.equal(url.searchParams.get('beforeId'),'a');
        if (++pages === 1) return {status:503,json:{error:'暂时不可用'}};
        return {json:{conversations:[row('a'),row('b')]}};
      }
      if (url.pathname.endsWith('/conversations/b') && request.method() === 'DELETE') return {status:503,json:{error:'请稍后再试'}};
    }});
    await page.locator('#bbLauncher').click();
    await page.locator('#bbMore').click();
    await page.locator('#bbHistoryToggle').click();
    await page.locator('#bbHistoryMore').click();
    await page.locator('#bbHistoryRetry').click();
    await page.locator('#bbHistoryRetry').waitFor({state:'hidden'});
    await page.locator('#bbHistoryList[aria-busy="false"]').waitFor();
    assert.equal(pages, 2);
    assert.equal(await page.locator('.bb-thread').count(), 2);
    const remove = page.locator('[data-delete-id="b"]');
    await remove.click();
    await page.locator('#bbHistoryDeleteConfirm').click();
    await page.locator('#bbHistoryDeleteStatus').getByText(/请稍后再试/).waitFor({timeout:3000});
    await page.keyboard.press('Escape');
    assert.equal(await remove.evaluate(el => el === document.activeElement), true);
    assert.equal(await page.locator('.bb-thread').count(), 2);
  });

  test('班班保存清理周期后迟到的旧列表不会改回原设置，键盘焦点回到设置入口', async t => {
    let release;
    const gate = new Promise(resolve => { release = resolve; });
    t.after(() => release());
    const policy = {cycle:'monthly',nextCleanupAt:1794000000000};
    const {page} = await setup(t,{handle:async ({url,request}) => {
      if (url.pathname === '/api/banban/conversation') return {json:{id:'a',messages:[],policy}};
      if (url.pathname === '/api/banban/conversations') {
        await gate;
        return {json:{conversations:[],policy}};
      }
      if (url.pathname === '/api/banban/history-policy') {
        assert.equal(request.method(),'PUT');
        assert.deepEqual(request.postDataJSON(),{cycle:'weekly'});
        return {json:{...policy,cycle:'weekly'}};
      }
    }});
    await page.locator('#bbLauncher').click();
    await page.locator('#bbMore').click();
    await page.locator('#bbHistoryToggle').click();
    const admin = page.locator('#bbHistoryAdmin');
    await admin.click();
    await page.locator('#bbHistoryCycle').selectOption('weekly');
    await page.locator('#bbHistoryPolicySave').press('Enter');
    await admin.waitFor({timeout:3000});
    assert.ok(await admin.evaluate(el => el === document.activeElement));
    release();
    await page.locator('#bbHistoryList[aria-busy="false"]').waitFor({state:'attached',timeout:3000});
    assert.equal(await page.locator('#bbHistoryPolicy').textContent(), '每周一清理');
  });

  test('班班桌面面板可移动、独立调整宽高和恢复大小，收起后保留草稿', async t => {
    const {page} = await setup(t, {handle:({url,request}) => {
      if (url.pathname === '/api/banban/conversation') return {json:{id:'thread',messages:[]}};
      if (url.pathname === '/api/banban/conversations') return {json:request.method() === 'GET'
        ? {conversations:[]} : {id:'new-thread',messages:[]}};
    }});
    const panel = page.locator('#bbPanel'), more = panel.locator('#bbMore'), input = panel.locator('#bbInput');
    const history = panel.locator('#bbHistory'), chat = panel.locator('#bbChatPane'), corner = panel.locator('#bbResizeCorner');
    const heightGrip = panel.getByRole('button', {name:'调整窗口高度'});
    const close = panel.getByRole('button', {name:'收起班班'});
    const drag = async (handle, dx, dy) => {
      const box = await handle.boundingBox(), x = box.x + box.width / 2, y = box.y + box.height / 2;
      await page.mouse.move(x, y);
      await page.mouse.down();
      await page.mouse.move(x + dx, y + dy, {steps:8});
      await page.mouse.up();
    };
    await page.locator('#bbLauncher').click();
    await panel.locator('#bbNew:enabled').waitFor({state:'attached'});
    await more.press('Enter');
    assert.deepEqual(await panel.locator('.bb-window-tools > button, #bbMore').evaluateAll(buttons => buttons.map(button => button.id)), ['bbMore','bbClose']);
    assert.equal(await panel.locator('#bbOptions button:focus').getAttribute('id'), 'bbNew');
    await page.keyboard.press('Escape');
    assert.equal(await more.evaluate(e => e === document.activeElement), true);
    const draft = '仍在编辑的草稿';
    await input.fill(draft);
    const original = await panel.boundingBox();
    await drag(panel.locator('#bbTitle'), -90, -115);
    const moved = await panel.boundingBox();
    assert.deepEqual(moved, {...original,x:original.x - 90,y:original.y - 115});

    await drag(heightGrip, 90, 0);
    assert.deepEqual(await panel.boundingBox(), moved);
    await drag(heightGrip, 90, 100);
    assert.deepEqual(await panel.boundingBox(), {...moved,y:moved.y + 100,height:moved.height - 100});
    await drag(heightGrip, -90, -100);
    assert.deepEqual(await panel.boundingBox(), moved);

    await more.focus();
    await page.keyboard.press('Shift+Tab');
    assert.equal(await heightGrip.evaluate(e => e === document.activeElement && e.matches(':focus-visible')), true);
    await page.keyboard.press('ArrowDown');
    assert.deepEqual(await panel.boundingBox(), {...moved,y:moved.y + 24,height:moved.height - 24});
    await page.keyboard.press('ArrowUp');
    assert.deepEqual(await panel.boundingBox(), moved);

    const bottom = moved.y + moved.height;
    await heightGrip.click();
    assert.deepEqual(await panel.boundingBox(), {...moved,y:bottom - 320,height:320});
    await heightGrip.press('Enter');
    assert.deepEqual(await panel.boundingBox(), {...moved,y:16,height:bottom - 16});
    await drag(heightGrip, 0, moved.y - 16);
    assert.deepEqual(await panel.boundingBox(), moved);

    await drag(panel.locator('.bb-resize-width'), -130, 30);
    let size = await panel.boundingBox();
    assert.deepEqual(size, {...moved,x:moved.x - 130,width:moved.width + 130});
    await drag(corner, -170, 80);
    size = await panel.boundingBox();
    assert.deepEqual(size, {...moved,x:moved.x - 300,width:moved.width + 300,height:moved.height + 80});

    await more.press('Enter');
    await page.keyboard.press('Tab');
    assert.equal(await panel.locator('#bbOptions button:focus').getAttribute('id'), 'bbHistoryToggle');
    await page.keyboard.press('Enter');
    await history.getByText('还没有历史对话').waitFor();
    assert.equal(await panel.locator('#bbHistoryClose').evaluate(e => e === document.activeElement), true);
    assert.equal(await chat.evaluate(e => e.inert), false);
    assert.equal(await history.evaluate(e => getComputedStyle(e).position), 'static');
    await input.focus();
    await page.setViewportSize({width:690,height:540});
    await page.waitForFunction(() => document.getElementById('bbChatPane').inert);
    assert.equal(await panel.locator('#bbHistoryClose').evaluate(e => e === document.activeElement), true);
    const clamped = await panel.boundingBox();
    assert.ok(clamped.x >= 0 && clamped.y >= 0 && clamped.x + clamped.width <= 690 && clamped.y + clamped.height <= 540);
    await page.keyboard.press('Escape');
    assert.equal(await more.evaluate(e => e === document.activeElement), true);
    assert.equal(await chat.evaluate(e => e.inert), false);
    await page.setViewportSize({width:390,height:560});
    assert.equal(await corner.isVisible(), false);
    assert.equal(await heightGrip.isVisible(), false);
    const mobile = await panel.boundingBox();
    assert.ok(mobile.width < 390 && mobile.y + mobile.height <= 560);
    await page.setViewportSize({width:1280,height:850});
    assert.deepEqual(await panel.boundingBox(), size);

    await more.press('Enter');
    await panel.locator('#bbResetSize').press('Enter');
    const restored = await panel.boundingBox();
    assert.equal(restored.width, original.width);
    assert.equal(restored.height, original.height);
    assert.equal(await more.evaluate(e => e === document.activeElement), true);
    await corner.press('ArrowRight');
    assert.equal((await panel.boundingBox()).width, restored.width - 24);
    await corner.press('ArrowUp');
    assert.equal((await panel.boundingBox()).height, restored.height - 24);
    await corner.press('Enter');
    assert.equal((await panel.boundingBox()).width, restored.width);
    await corner.click();
    assert.ok((await panel.boundingBox()).height > restored.height);

    const large = await panel.boundingBox();
    await drag(corner, large.width - 40, -large.height + 25);
    const minimum = await panel.boundingBox();
    assert.equal(minimum.width, 360);
    assert.equal(minimum.height, 320);
    const composer = await panel.locator('#bbComposer').boundingBox();
    assert.ok(composer.y >= minimum.y && composer.y + composer.height <= minimum.y + minimum.height + 1);
    assert.equal(await input.inputValue(), draft);
    assert.equal(await close.locator('svg use').getAttribute('href'), '#settings-i-close');
    await close.click();
    assert.equal(await panel.isVisible(), false);
    const launcher = page.locator('#bbLauncher');
    assert.equal(await launcher.evaluate(e => e === document.activeElement), true);
    await launcher.click();
    assert.deepEqual(await panel.boundingBox(), minimum);
    assert.equal(await input.inputValue(), draft);
    await more.press('Enter');
    await panel.locator('#bbNew').press('Enter');
    await page.waitForFunction(() => document.activeElement.id === 'bbInput' && !document.activeElement.value);
  });

  test('班班历史只恢复消息，长回复按文本展示，折叠、强调和新提问各自独立', async t => {
    const first = '今天各班早读记录均已核对完成。';
    const text = first + '补充说明。'.repeat(50) + '**最后一条** <i>原样展示</i>';
    const {page,requests} = await setup(t, {handle:({url}) => {
      if (url.pathname === '/api/banban/conversation') return {json:{id:'thread',messages:[
        {role:'user',content:'**情况**如何？'},
        {role:'assistant',content:text+'\n当时的数据来源（追问时须重新查询）：旧依据',mode:'local',operations:[{id:'saved'}]}
      ]}};
      if (url.pathname === '/api/banban/operations/saved') return {json:{id:'saved',kind:'teacher',
        action:'teacher.page.reading',title:'查看早读记录',status:'succeeded',updatedAt:1,result:{detail:'已查看'}}};
      if (url.pathname === '/api/banban/chat/stream') return {contentType:'application/x-ndjson',
        body:[{type:'delta',text:'暂存回答'},{type:'answer_reset'},{type:'delta',text:first},
          {type:'done',conversationId:'thread',message:{content:text,detailRequested:true,mode:'local',cards:[]}}]
          .map(event => JSON.stringify(event)+'\n').join('')};
    }});
    await page.locator('#bbLauncher').click();
    const replies = page.locator('#bbMessages .bb-message-assistant');
    const history = replies.first(), details = history.locator('.bb-answer-extra');
    await details.waitFor();
    await history.getByRole('article',{name:'查看早读记录'}).waitFor();
    assert.equal(await page.locator('#bbMessages .bb-message-user strong').textContent(),'情况');
    assert.equal(await history.locator('.bb-answer-lead').textContent(),first);
    assert.equal(await details.getAttribute('open'),null);
    await details.locator('summary').press('Enter');
    await details.getByText('最后一条',{exact:true}).waitFor();
    assert.doesNotMatch(await history.textContent(),/旧依据/);
    assert.equal(await history.locator('i').count(),0);
    await page.locator('#bbInput').fill('请详细说明');
    await page.locator('#bbComposer').evaluate(form => form.requestSubmit());
    await replies.nth(1).getByText('最后一条',{exact:true}).waitFor();
    assert.equal(await replies.nth(1).locator('.bb-answer-extra').count(),0);
    assert.doesNotMatch(await replies.nth(1).textContent(),/暂存回答/);
    assert.equal(await details.evaluate(node => node.open),true);
    assert.deepEqual(requests.filter(r => r.path.startsWith('/api/banban/operations/')).map(r => [r.method,r.path]),
      [['GET','/api/banban/operations/saved']]);
  });

  test('触屏横屏和窄屏自适应，查看依据整行可点击和用键盘切换', async t => {
    const scope = {start:'2026-12-02',end:'2026-12-02'};
    const {page} = await setup(t, {width:850,height:400,touch:true,handle:({url}) => {
      if (url.pathname === '/api/banban/conversation') return {json:{id:'thread',scope,messages:[
        {role:'user',content:'今天晨读怎么样？'},
        {role:'assistant',content:'有两条晨读记录。',mode:'local',cards:[{topic:'reading',title:'晨读记录',scope,
          metrics:[{label:'晨读次数',unit:'times',value:2}],generatedAt:Date.parse(scope.start)}]}
      ]}};
    }});
    assert.equal(await page.evaluate(() => matchMedia('(pointer: coarse) and (hover: none)').matches), true);
    await page.locator('#bbLauncher').tap();
    const panel = page.locator('#bbPanel'), summary = panel.locator('.bb-evidence-toggle');
    const details = panel.locator('.bb-results'), result = details.getByRole('region', {name:'晨读记录数据来源'});
    for (const [width,height] of [[850,400],[320,560]]) {
      await page.setViewportSize({width,height});
      assert.equal(await panel.locator('#bbResizeCorner').isVisible(), false);
      assert.equal(await panel.locator('#bbResizeHeight').isVisible(), false);
      await panel.locator('#bbMore').tap();
      assert.equal(await panel.locator('#bbResetSize').isVisible(), false);
      assert.equal(await panel.locator('#bbHistoryToggle').isVisible(), true);
      await panel.locator('#bbMore').tap();
      const rect = await panel.boundingBox(), composer = await panel.locator('#bbComposer').boundingBox();
      assert.ok(rect.x >= 0 && rect.y >= 0 && rect.x + rect.width <= width && composer.y + composer.height <= height);
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
    }
    await summary.scrollIntoViewIfNeeded();
    const body = await panel.locator('.bb-message-body').boundingBox(), box = await summary.boundingBox();
    const mid = box.y + box.height / 2;
    await page.touchscreen.tap(body.x + body.width - 12, mid);
    await result.waitFor();
    await summary.press('Space');
    assert.equal(await details.getAttribute('open'), null);
    await summary.press('Enter');
    await result.waitFor();
    await summary.scrollIntoViewIfNeeded();
    const openBox = await summary.boundingBox();
    await page.touchscreen.tap(openBox.x + 12, openBox.y + openBox.height / 2);
    assert.equal(await details.getAttribute('open'), null);
  });

  test('原生语音宿主继续使用整窗布局和原有语音入口', async t => {
    const personal = {configured:true,enabled:true,baseUrl:'https://api.deepseek.com',model:'deepseek-flash'};
    const {page} = await setup(t, {role:'teacher',width:900,height:640,nativeVoice:true,handle:({url}) => {
      if (url.pathname === '/api/banban/conversation') return {json:{id:'thread',messages:[]}};
      if (url.pathname === '/api/banban/connection') return {json:{...personal,source:'personal',personal}};
    }});
    const panel = page.locator('#bbPanel');
    await panel.waitFor();
    assert.equal(await panel.locator('.bb-resize, #bbResetSize').count(), 0);
    assert.equal(await panel.getByRole('button',{name:'开启语音对话'}).isVisible(), true);
    for (const [width,height] of [[900,640],[560,480]]) {
      await page.setViewportSize({width,height});
      const documentWidth = await page.evaluate(() => document.documentElement.offsetWidth);
      assert.deepEqual(await panel.boundingBox(), {x:0,y:0,width:documentWidth,height});
    }
    await panel.getByRole('button', {name:'班班更多选项'}).press('Enter');
    await panel.getByRole('button', {name:'连接设置',exact:true}).press('Enter');
    const settings = panel.locator('#bbSettings');
    const title = panel.getByRole('heading', {name:'连接设置',exact:true});
    const back = panel.getByRole('button', {name:'返回对话',exact:true});
    const provider = settings.getByLabel('AI 服务商'), model = settings.getByLabel('模型 ID');
    await provider.waitFor();
    assert.equal(await panel.locator('#bbManageSchool').isVisible(), false);
    assert.equal(await title.evaluate(el => el.closest('.bb-header')?.id), 'bbDragHandle');
    assert.equal((await provider.boundingBox()).y, (await model.boundingBox()).y);
    await page.setViewportSize({width:320,height:480});
    assert.ok((await provider.boundingBox()).y < (await model.boundingBox()).y);
    await back.press('Enter');
    assert.equal(await panel.getByRole('button',{name:'开启语音对话'}).isVisible(), true);
  });

  test('班班连接设置按面板宽度排版，支持键盘切换、校验和保存测试', async t => {
    const school = {configured:true,enabled:false,baseUrl:'https://school.example.test/v1',model:'school-fixture'};
    let personal = {configured:true,enabled:true,baseUrl:'https://api.deepseek.com',model:'deepseek-flash'};
    let finishSchoolRead;
    const schoolRead = new Promise(resolve => { finishSchoolRead = resolve; });
    const saves = [], tests = [];
    const {page} = await setup(t, {handle:({url,request}) => {
      if (url.pathname === '/api/banban/conversation') return {json:{id:'settings-thread',messages:[]}};
      if (url.pathname === '/api/banban/settings') return schoolRead.then(() => ({json:school}));
      if (url.pathname === '/api/banban/connection/test') {
        tests.push(request.method());
        return {json:{ok:true}};
      }
      if (url.pathname !== '/api/banban/connection') return;
      if (request.method() === 'PUT') {
        const change = request.postDataJSON();
        saves.push(change);
        personal = {configured:true,enabled:change.enabled,baseUrl:change.baseUrl,model:change.model};
      }
      return {json:{...personal,source:'personal',personal,school}};
    }});
    await page.locator('#bbLauncher').click();
    const panel = page.locator('#bbPanel'), settings = panel.locator('#bbSettings');
    const header = panel.locator('#bbSettingsHeading');
    const back = header.getByRole('button', {name:'返回对话',exact:true});
    const backToAccount = header.getByRole('button', {name:'返回个人设置',exact:true});
    const manageSchool = settings.getByRole('button', {name:'管理学校服务'});
    const title = header.locator('#bbSettingsTitle');
    const provider = settings.getByLabel('AI 服务商'), model = settings.getByLabel('模型 ID');
    const key = settings.getByLabel('API 密钥'), save = settings.getByRole('button', {name:'保存并测试'});
    const providerGuide = settings.getByRole('link', {name:/服务商配置说明/});
    const analysisSwitch = settings.getByRole('switch', {name:'启用智能分析'});
    const status = settings.locator('#bbSettingsStatus'), badge = header.locator('#bbConnectionBadge');
    const body = settings.locator('#bbSettingsBody'), footer = settings.locator('.bb-settings-footer');
    const more = panel.locator('#bbMore'), draft = '返回后继续编辑的草稿';
    await panel.locator('#bbInput').fill(draft);
    const conversationWindow = await panel.boundingBox();
    await more.press('Enter');
    await panel.locator('#bbSettingsOpen').press('Enter');
    await badge.getByText('已配置', {exact:true}).waitFor();
    assert.equal(await back.evaluate(el => el === document.activeElement), true);
    assert.equal(await panel.locator('#bbModeNote').isVisible(), false);
    assert.equal(await more.isVisible(), false);
    assert.equal(await title.textContent(), '连接设置');
    const settingsWindow = await panel.boundingBox();
    assert.ok(settingsWindow.height < conversationWindow.height);
    assert.equal(settingsWindow.y + settingsWindow.height, conversationWindow.y + conversationWindow.height);
    assert.equal(await save.isDisabled(), true);
    assert.equal((await provider.boundingBox()).y, (await model.boundingBox()).y);
    assert.equal((await provider.boundingBox()).height, (await model.boundingBox()).height);
    assert.equal(await header.getByRole('button').count(), 1);
    assert.equal(await back.textContent(), '');
    assert.equal(await manageSchool.textContent(), '');
    assert.equal((await manageSchool.boundingBox()).height, 44);
    assert.equal(await settings.getByText('仅数据速览', {exact:true}).isVisible(), false);
    assert.equal(await providerGuide.isVisible(), true);

    await page.keyboard.press('Tab');
    assert.equal(await panel.locator('#bbClose').evaluate(el => el === document.activeElement), true);
    await page.keyboard.press('Tab');
    const personalRadio = settings.getByRole('radio', {name:'自行配置'});
    assert.equal(await personalRadio.evaluate(el => el === document.activeElement), true);
    assert.equal(await personalRadio.evaluate(el => getComputedStyle(el.parentElement).outlineStyle), 'solid');
    assert.equal(await personalRadio.evaluate(el => getComputedStyle(el.parentElement.querySelector('.bb-choice-check')).visibility), 'visible');
    await page.keyboard.press('ArrowLeft');
    await settings.getByText('学校智能分析已关闭').waitFor();
    assert.equal(await provider.isVisible(), false);
    assert.equal(await providerGuide.isVisible(), false);
    assert.equal(await manageSchool.isDisabled(), true);
    assert.equal(await badge.textContent(), '待保存');
    await page.keyboard.press('ArrowRight');
    assert.equal(await provider.inputValue(), 'deepseek');
    assert.equal(await save.isDisabled(), true);
    await page.keyboard.press('Tab');
    assert.equal(await manageSchool.evaluate(el => el === document.activeElement), true);

    await page.setViewportSize({width:320,height:560});
    assert.ok((await provider.boundingBox()).y < (await model.boundingBox()).y);
    assert.equal(await body.evaluate(el => el.scrollWidth === el.clientWidth), true);
    assert.equal(await settings.locator('.bb-connection-choice > span').evaluateAll(labels => labels.every(
      label => label.getBoundingClientRect().height <= parseFloat(getComputedStyle(label).lineHeight) + 1
    )), true);
    const pinned = await footer.boundingBox();
    await provider.selectOption('qwen');
    assert.equal(await model.inputValue(), 'qwen-plus');
    assert.equal(await settings.locator('#bbKeyState').textContent(), '需重新填写');
    await save.click();
    assert.match(await status.textContent(), /请重新填写对应的 API Key/);
    assert.equal(await key.getAttribute('aria-invalid'), 'true');
    assert.equal(await key.evaluate(el => el === document.activeElement), true);
    const keyBox = await key.boundingBox();
    assert.ok(keyBox.y >= (await body.boundingBox()).y && keyBox.y + keyBox.height <= (await footer.boundingBox()).y);
    assert.equal(saves.length, 0);

    await key.fill('fixture-only');
    assert.deepEqual(await footer.boundingBox(), pinned);
    await save.click();
    await settings.getByText('设置已保存，连接测试通过。').waitFor();
    assert.deepEqual(saves, [{source:'personal',enabled:true,baseUrl:'https://dashscope.aliyuncs.com/compatible-mode/v1',model:'qwen-plus',apiKey:'fixture-only'}]);
    assert.deepEqual(tests, ['POST']);
    assert.equal(await key.inputValue(), '');
    const privacy = settings.locator('summary').filter({hasText:'数据与隐私'});
    await privacy.press('Enter');
    assert.equal(await privacy.evaluate(el => el.parentElement.open), true);
    await privacy.press('Enter');

    await manageSchool.press('Enter');
    await header.getByRole('heading', {name:'学校服务设置'}).waitFor();
    await badge.getByText('读取中…', {exact:true}).waitFor();
    assert.equal(await provider.isVisible(), false, 'Loading does not show the previous page’s values');
    finishSchoolRead();
    await badge.getByText('已关闭', {exact:true}).waitFor();
    assert.equal(await title.evaluate(el => el === document.activeElement), true);
    assert.equal(await settings.getByRole('group', {name:'连接方式'}).isVisible(), false);
    assert.equal(await settings.locator('#bbManageSchool').isVisible(), false);
    assert.equal(await model.inputValue(), 'school-fixture');
    assert.equal(await analysisSwitch.isChecked(), false);
    assert.equal(await body.evaluate(el => el.scrollTop), 0);
    assert.ok((await provider.boundingBox()).y < (await model.boundingBox()).y);
    await page.setViewportSize({width:1280,height:850});
    assert.equal((await provider.boundingBox()).y, (await model.boundingBox()).y);
    await backToAccount.press('Enter');
    await badge.getByText('已配置', {exact:true}).waitFor();
    assert.equal(await title.textContent(), '连接设置');
    assert.equal(await manageSchool.evaluate(el => el === document.activeElement), true);
    await manageSchool.press('Enter');
    await badge.getByText('已关闭', {exact:true}).waitFor();
    await page.emulateMedia({forcedColors:'active'});
    const switchColors = () => analysisSwitch.evaluate(el => ({
      track: getComputedStyle(el).backgroundColor, thumb: getComputedStyle(el, '::after').backgroundColor
    }));
    const off = await switchColors();
    await analysisSwitch.press('Space');
    const on = await switchColors();
    assert.notEqual(off.track, off.thumb);
    assert.notEqual(on.track, on.thumb);
    await page.emulateMedia({forcedColors:'none'});
    await backToAccount.press('Enter');
    const discard = page.getByRole('dialog', {name:'放弃修改？'});
    await discard.getByRole('button', {name:'继续编辑'}).press('Enter');
    await discard.waitFor({state:'hidden'});
    assert.equal(await analysisSwitch.isChecked(), true);
    await backToAccount.press('Enter');
    await discard.getByRole('button', {name:'放弃修改',exact:true}).press('Enter');
    await badge.getByText('已配置', {exact:true}).waitFor();
    await panel.locator('#bbResizeCorner').press('ArrowDown');
    const resizedHeight = (await panel.boundingBox()).height;
    assert.ok(resizedHeight > settingsWindow.height);
    await back.press('Enter');
    assert.equal(await settings.isVisible(), false);
    assert.equal((await panel.boundingBox()).height, resizedHeight);
    assert.equal(await panel.locator('#bbInput').inputValue(), draft);
    assert.equal(await panel.locator('#bbModeNote').isVisible(), true);
    assert.equal(await more.evaluate(el => el === document.activeElement), true);
  });

  for (const width of [320, 1280]) test(`班班语音和 AI 校正只回填草稿，录音提示留在输入框内（${width}px）`, async t => {
    const sent = [], corrected = [];
    let completeCorrection, signalCorrection;
    const correctionStarted = new Promise(resolve => { signalCorrection = resolve; });
    let finishTranscription = false;
    // Playwright injects the socket mock when the document is created.
    const prepareContext = context => context.routeWebSocket('**/ws/banban-voice', socket => {
      let captured = false;
      socket.onMessage(message => {
        if (message === 'fixture') socket.send(JSON.stringify({type:'ready'}));
        else if (!captured && finishTranscription && Buffer.isBuffer(message)) {
          captured = true;
          socket.send(JSON.stringify({type:'partial',text:'打开教室'}));
          socket.send(JSON.stringify({type:'final',text:'打开教室来英'}));
        }
      });
    });
    const {page} = await setup(t, {width, height:640, prepareContext, handle:async ({url,request}) => {
      if (url.pathname === '/api/banban/conversation') return {json:{id:'thread',messages:[]}};
      if (url.pathname === '/api/banban/draft/correct') {
        const text = request.postDataJSON().text;
        corrected.push(text);
        if (corrected.length === 2) return new Promise(resolve => {
          completeCorrection = resolve;
          signalCorrection();
        });
        if (corrected.length === 3) return {status:502,json:{error:'校正暂时不可用，请重试。'}};
        return {json:{text:corrected.length === 1 ? '打开教室来音' : text}};
      }
      if (url.pathname === '/api/banban/chat/stream') {
        sent.push(request.postDataJSON());
        return {contentType:'application/x-ndjson',body: JSON.stringify({type:'done',conversationId:'thread',
          message:{content:'已收到。',mode:'local',cards:[]}}) + '\n'};
      }
    }});
    // Playwright's HTTP routing does not intercept a worklet's module fetch.
    await page.evaluate(source => {
      const addModule = AudioWorklet.prototype.addModule;
      AudioWorklet.prototype.addModule = async function () {
        const url = URL.createObjectURL(new Blob([source], {type:'text/javascript'}));
        try { await addModule.call(this, url); }
        finally { URL.revokeObjectURL(url); }
      };
    }, fs.readFileSync(path.join(root, 'banban-pcm-worklet.js'), 'utf8'));
    await page.getByRole('button',{name:'打开班班'}).click();
    const input = page.locator('#bbInput'), send = page.locator('#bbSend'), status = page.locator('#bbDraftStatus');
    const composer = page.locator('#bbComposer'), frame = composer.locator('.bb-input-box');
    const correct = page.getByRole('button',{name:'AI 校正草稿',exact:true});
    const mic = page.locator('.bb-web-voice-button');
    await page.waitForFunction(() => document.querySelector('#bbHeaderStatus').textContent === '新对话');
    assert.equal(await correct.isEnabled(), false);
    assert.equal((await correct.textContent()).trim(), '');
    assert.equal(await correct.locator('svg[aria-hidden="true"]').isVisible(), true);
    assert.equal(await composer.locator(':scope > *').count(), 1);
    const idleHeight = (await composer.boundingBox()).height;
    await mic.press('Enter');
    await mic.and(page.locator('[data-state="listening"]')).waitFor({timeout:8000});
    assert.equal(await input.getAttribute('placeholder'), '正在听…');
    assert.equal((await composer.boundingBox()).height, idleHeight);
    finishTranscription = true;
    await status.filter({hasText:'转写完成'}).waitFor({state:'attached',timeout:8000});
    assert.equal(await input.inputValue(), '打开教室来英');
    assert.equal(await input.isEditable(), true);
    assert.equal(sent.length, 0);
    const inputBox = await input.boundingBox(), correctBox = await correct.boundingBox(), sendBox = await send.boundingBox();
    if (width === 320) assert.ok(correctBox.y >= inputBox.y + inputBox.height && correctBox.y === sendBox.y);
    assert.ok(correctBox.height >= 44 && sendBox.x + sendBox.width <= width);
    assert.ok((await status.boundingBox()).height <= 1);

    await correct.press('Enter');
    await status.filter({hasText:'校正完成'}).waitFor({state:'attached'});
    assert.deepEqual(corrected, ['打开教室来英']);
    assert.equal(await input.inputValue(), '打开教室来音');
    assert.ok((await status.boundingBox()).height <= 1);
    await input.press('End');
    await input.press('Enter');
    assert.equal(await input.inputValue(), '打开教室来音\n');
    await page.locator('#bbComposer').evaluate(form => form.requestSubmit());
    assert.equal(sent.length, 0);
    await send.press('Enter');
    await page.getByText('已收到。',{exact:true}).waitFor();
    assert.equal(sent.length, 1);
    assert.equal(sent[0].message, '打开教室来音');
    assert.equal(sent[0].voice.mode, 'voice');

    await input.fill('下一条草稿');
    await correct.click();
    await status.filter({hasText:'正在校正'}).waitFor({state:'attached'});
    assert.ok((await status.boundingBox()).height <= 1);
    await correctionStarted;
    const pendingResponse = page.waitForResponse(response => response.url().endsWith('/api/banban/draft/correct'));
    await input.fill('刚刚编辑的正文');
    completeCorrection({json:{text:'迟到的结果'}});
    await pendingResponse;
    await correct.click();
    await frame.locator('#bbDraftStatus').filter({hasText:'校正暂时不可用'}).waitFor();
    assert.ok((await status.boundingBox()).height > 1);
    assert.equal(await input.inputValue(), '刚刚编辑的正文');
    assert.equal(sent.length, 1);

    const unchanged = '等差数列的前 n 项和呢？';
    await input.fill(unchanged);
    await correct.press('Enter');
    await page.locator('#bbCorrect[aria-disabled="false"]').waitFor();
    assert.equal(corrected.at(-1), unchanged);
    assert.equal(await status.textContent(), '');
    assert.equal(await input.inputValue(), unchanged);
    assert.equal(sent.length, 1);

    await input.fill('字'.repeat(1600));
    await frame.getByText('1600 / 2000',{exact:true}).waitFor();
  });
  for (const [width,height] of [[1280,850],[390,740],[320,560]]) {
    test(`Login role switching holds the form in place at ${width} × ${height}`, async t => {
      const {page} = await setup(t,{width,height,authenticated:false,handle:({url,request}) =>
        url.pathname==='/api/student/login' && request.method()==='POST'
          ? {status:401,json:{error:'学生编号或密码错误。',code:'invalid_credentials'}}
          : undefined
      });
      const role = page.locator('#loginRoles label');
      const teacher = page.getByRole('radio',{name:'教师'});
      const student = page.getByRole('radio',{name:'学生'});
      const position = selector => page.locator(selector).evaluateAll(elements => elements.map(element =>
        Math.round((element.getBoundingClientRect().top + window.scrollY) * 2) / 2
      ));
      const controls = '.auth-card, #loginHeading, #loginRoles, #loginUsername, #loginPassword, #loginSubmit';
      const initial = await position(controls);
      const cardHeight = (await page.locator('.auth-card').boundingBox()).height;
      const downloads = page.locator('.auth-downloads a');
      assert.deepEqual(await downloads.evaluateAll(links => links.map(link => [link.pathname, link.hasAttribute('download')])),
        [['/api/client/download/classroom-offline',true],['/api/client/download/teacher-offline',true]]);
      await page.locator('#loginSubmit').press('Tab');
      assert.ok(await downloads.first().evaluate(link => link === document.activeElement));
      await downloads.first().press('Tab');
      assert.ok(await downloads.last().evaluate(link => link === document.activeElement));
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth));
      await role.nth(1).click();
      assert.ok(await student.isChecked());
      assert.equal(await downloads.first().isVisible(), false);
      assert.deepEqual(await position(controls), initial, 'Mouse switch keeps controls in place');
      assert.equal((await page.locator('.auth-card').boundingBox()).height, cardHeight);
      await student.press('ArrowLeft');
      assert.ok(await teacher.isChecked());
      assert.deepEqual(await position(controls), initial, 'Keyboard switch keeps controls in place');

      await page.goto(origin + '/?login=student&notice=signed-out');
      await page.locator('#loginNotice').filter({hasText:'已退出学生账号'}).waitFor();
      assert.ok(await student.isChecked());
      assert.deepEqual(await position(controls), initial, 'A logout notice keeps controls in place');
      await page.locator('#loginUsername').fill('2610901');
      await page.locator('#loginPassword').fill('123456');
      await page.locator('#loginSubmit').click();
      await page.locator('#loginError').filter({hasText:'学生编号或密码错误'}).waitFor();
      assert.deepEqual(await position(controls), initial, 'An error keeps controls in place');
      await role.nth(0).click();
      assert.ok(await teacher.isChecked());
      assert.equal(await page.locator('#loginError').isVisible(), false);
      assert.deepEqual(await position(controls), initial, 'Clearing an error keeps controls in place');
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth));
    });
  }
  test('A secondary startup failure keeps the authenticated workbench and account settings usable', async t => {
    const {page} = await setup(t,{handle:({url}) => url.pathname === '/api/devices' ? {status:503,json:{error:'设备读取失败，请重试。'}} : undefined});
    await page.waitForFunction(() => document.querySelector('#authPage:not(.hidden)') || document.querySelector('.toast')?.textContent.includes('设备读取失败'));
    assert.equal(await page.locator('#authPage').isVisible(),false);
    assert.match(await page.locator('#settingsAccount').textContent(),/测试教师/);
    assert.equal(await page.evaluate(() => !!window.ICeClass.state.presenceTimer && !!window.ICeClass.state.classroomVoiceTimer),true);
  });
  test('A class-loading failure reports the problem without showing a second login form', async t => {
    const {page} = await setup(t,{handle:({url}) => url.pathname === '/api/classes' ? {status:503,json:{error:'班级服务暂时不可用'}} : undefined});
    await page.locator('.toast').filter({hasText:'班级载入失败'}).waitFor();
    assert.equal(await page.locator('#authPage').isVisible(),false);
    await page.waitForFunction(() => !!window.ICeClass.state.quietTimer);
    assert.match(await page.locator('#settingsAccount').textContent(),/测试教师/);
  });
  test('Hold-to-record keeps the playable recording after a failed or offline send', async t => {
    let sendAttempts = 0, deliveryPolls = 0;
    const {page,context} = await setup(t,{handle:({url,request}) => {
      if (sendAttempts === 3 && url.pathname === '/api/history' && url.searchParams.get('limit') === '20') {
        const pending = ++deliveryPolls === 1;
        return {json:{history:[{...historyItem('c1','voice-sent'),content_type:'audio',status:'displayed',
          acknowledged_at:1794000001000,delivery_pending:pending,
          status_detail:pending ? '教室屏幕已反馈 1/2，失败 0 台' : '成功 1 台，超时未确认 1 台'}]}};
      }
      if (url.pathname !== '/api/shouts' || request.method() !== 'POST') return;
      sendAttempts++;
      if (sendAttempts === 1) return {status:503,json:{error:'发送暂时失败，请重试。'}};
      if (sendAttempts === 2) return {json:{id:'voice-offline',status:'offline',detail:'演示教室离线'}};
      return {json:{id:'voice-sent',status:'sent'}};
    }});
    await page.evaluate(() => {
      // Older browser protocols omit file parts from inspected multipart requests.
      const fetch = window.fetch.bind(window);
      window.sentRecordings = []; window.sentOperations = [];
      window.fetch = async (input, options) => {
        const audio = options?.body instanceof FormData && options.body.get('audio');
        if (audio instanceof File) {
          const header = new Uint8Array(await audio.slice(0, 44).arrayBuffer());
          window.sentOperations.push(options.body.get("operationId"));
          window.sentRecordings.push({name:audio.name, header:[...header], size:audio.size});
        }
        return fetch(input, options);
      };
    });
    await context.grantPermissions(['microphone'],{origin});
    await navigate(page,'console');
    await page.getByRole('tab',{name:'语音通知'}).click();
    const record = page.locator('#recordButton');
    await record.scrollIntoViewIfNeeded();
    await record.hover();
    await page.mouse.down();
    try {
      await page.locator('#recordButton[aria-pressed="true"]').waitFor();
      await page.getByText('00:01',{exact:true}).waitFor();
    } finally { await page.mouse.up(); }
    const preview = page.locator('#voicePreview');
    await preview.waitFor();
    assert.equal(await record.isVisible(),false);
    assert.equal(await preview.evaluate(audio=>audio===document.activeElement),true);
    assert.ok(await preview.evaluate(async audio=>{ await audio.play(); return audio.duration; }) >= 0.5);
    const audioUrl = await preview.getAttribute('src');
    await page.getByRole('button',{name:'发送语音通知'}).click();
    const confirm = page.locator('#confirmSend');
    await confirm.click();
    await page.getByRole('alert').filter({hasText:'未能确认发送结果'}).waitFor();
    assert.equal(await preview.getAttribute('src'),audioUrl);
    assert.equal(await confirm.isEnabled(),true);
    await confirm.click();
    await page.locator('#confirmDialog').waitFor({state:'hidden'});
    await page.locator('#deliveryState').filter({hasText:'未送达'}).waitFor();
    assert.equal(await preview.getAttribute('src'),audioUrl);
    await page.getByRole('button',{name:'发送语音通知'}).click();
    await confirm.click();
    await record.waitFor();
    assert.equal(await preview.getAttribute('src'),null);
    assert.equal(sendAttempts,3);
    const ids = await page.evaluate(() => window.sentOperations);
    assert.match(ids[0], /^[0-9a-f]{32}$/);
    assert.equal(ids[0], ids[1]);
    assert.notEqual(ids[0], ids[2]);
    const recordings = await page.evaluate(() => window.sentRecordings);
    assert.equal(recordings.length,3);
    const first = recordings[0];
    assert.equal(first.name,'voice.wav');
    assert.equal(Buffer.from(first.header).toString('ascii',0,4),'RIFF');
    assert.ok(first.size > 44);
    for (const audio of recordings.slice(1)) assert.deepEqual(audio,first);
    await page.locator('#deliveryState').filter({hasText:'超时未确认 1 台'}).waitFor({timeout:5000});
    assert.equal(deliveryPolls,2);
  });
  test('A stale quiet-hours check cannot open a confirmation after leaving the composer', async t => {
    let holdCheck=false, release;
    const gate=new Promise(resolve => {release=resolve;});
    const {page,requests} = await setup(t,{handle:async ({url}) => {
      if (holdCheck && url.pathname==='/api/quiet-hours') { await gate; return {json:{periods:[],activePeriod:null}}; }
    }});
    t.after(() => release());
    await navigate(page,'console');
    await page.locator('#quietScheduleList .schedule-item').waitFor({state:'attached'});
    await page.locator('#shoutText').fill('下节课请带练习册。');
    const send=page.locator('#sendButton');
    const readsBefore=requests.filter(request=>request.path==='/api/quiet-hours').length;
    holdCheck=true;
    await send.press('Enter');
    await send.press('Enter');
    await page.locator('#sendButton[aria-disabled="true"]').waitFor();
    assert.equal(requests.filter(request=>request.path==='/api/quiet-hours').length,readsBefore+1);
    await navigate(page,'history');
    await navigate(page,'console');
    const read=page.waitForResponse(response=>response.url().endsWith('/api/quiet-hours'));
    holdCheck=false; release(); await (await read).finished();
    assert.equal(await page.locator('#confirmDialog').isVisible(),false);
    assert.equal(await page.locator('#shoutText').inputValue(),'下节课请带练习册。');
    assert.equal(requests.filter(request=>request.path==='/api/shouts').length,0);
    await send.press('Enter');
    await page.locator('#confirmDialog').waitFor();
    await page.keyboard.press('Escape');
    assert.equal(await send.evaluate(el=>el===document.activeElement),true);
  });
  test('The confirmed text and settings survive a quiet-hours recheck and receive the classroom receipt', async t => {
    let release; const gate=new Promise(resolve=>{release=resolve;});
    const attempts=[], period={name:'上课时间',startTime:'08:00',endTime:'08:40'};
    const notice='下节课带数学课本。\n'+ 'A'.repeat(470);
    const {page} = await setup(t,{width:390,handle:async ({url,request}) => {
      if (url.pathname==='/api/shouts' && request.method()==='POST') {
        attempts.push(request.postDataJSON());
        if (attempts.length===1) {
          await gate;
          return {status:409,json:{code:'quiet_confirmation_required',quietPeriod:period}};
        }
        return {json:{id:'confirmed-notice',status:'sent'}};
      }
      if (url.pathname==='/api/history' && url.searchParams.get('limit')==='20')
        return {json:{history:[{...historyItem('c2','confirmed-notice'),text:notice,status:'displayed',acknowledged_at:1794000001000}]}};
    }});
    t.after(()=>release());
    await navigate(page,'console');
    await page.locator('#targetClass').selectOption('c2');
    await page.locator('#shoutText').fill(notice);
    await page.locator('input[name="alertLevel"][value="info"]').press('ArrowRight');
    await page.locator('#advancedSettings summary').press('Enter');
    await page.locator('#displayDuration').selectOption('15');
    await page.locator('#ttsSpeed').selectOption('2');
    await page.locator('#sendButton').press('Enter');
    const dialog=page.getByRole('dialog',{name:'确认发送通知'});
    await dialog.waitFor();
    assert.equal(await dialog.locator('#confirmTarget').textContent(),'高二（1）班');
    assert.equal(await dialog.locator('#confirmMode').textContent(),'语音播报，15 秒');
    assert.equal(await dialog.locator('#confirmText').textContent(),notice);
    assert.equal(await dialog.locator('#confirmText').evaluate(e=>e.scrollWidth<=e.clientWidth),true);
    assert.equal(await page.locator('#cancelNoticeSend').evaluate(e=>e===document.activeElement),true);
    const confirm=page.locator('#confirmSend');
    const post=page.waitForRequest(request=>request.url().endsWith('/api/shouts'));
    await confirm.press('Enter'); await post;
    await confirm.press('Enter');
    assert.equal(await confirm.isDisabled(),true);
    assert.equal(attempts.length,1);
    release();
    await page.getByRole('dialog',{name:'当前处于禁言时间'}).waitFor();
    assert.match(await page.locator('#quietWarningTitle').textContent(),/08:00-08:40/);
    assert.equal(await page.locator('#confirmText').textContent(),notice);
    assert.equal(await page.locator('#cancelNoticeSend').evaluate(e=>e===document.activeElement),true);
    await page.getByRole('button',{name:'仍然发送'}).press('Enter');
    await page.locator('#deliveryState').filter({hasText:'教室已知晓'}).waitFor();
    await page.locator('#recentList').getByText('教室已知晓').waitFor();
    assert.equal(await page.locator('#shoutText').inputValue(),'');
    const operationId=attempts[0].operationId;
    assert.match(operationId,/^[0-9a-f]{32}$/);
    assert.deepEqual(attempts,[false,true].map(quietAcknowledged=>({operationId,classId:'c2',alertLevel:'warning',displayDurationSec:15,ttsSpeed:2,ttsVolume:1,quietAcknowledged,text:notice})));
  });
  test('Recent records and classroom status stay with the selected class across a failed read and retry', async t => {
    let releaseStatus, releaseRetry, reads=0;
    const statusGate=new Promise(resolve=>{releaseStatus=resolve;});
    const retryGate=new Promise(resolve=>{releaseRetry=resolve;});
    const {page} = await setup(t,{handle:async ({url}) => {
      if (url.pathname==='/api/classes/c1/status') {await statusGate; return {json:{online:false}};}
      if (url.pathname==='/api/classes/c2/status') return {json:{online:true}};
      if (url.pathname==='/api/history' && url.searchParams.get('limit')==='5' && url.searchParams.get('classId')==='c2') {
        if (++reads===1) return {status:503,json:{error:'最近记录暂不可用。'}};
        await retryGate;
        return {json:{history:[historyItem('c2','高二最新通知')]}};
      }
    }});
    t.after(()=>{releaseStatus(); releaseRetry();});
    await navigate(page,'console');
    await page.locator('#presence[data-state="checking"]').waitFor();
    await page.locator('#recentList').getByText('高一（1）班').waitFor();
    await page.locator('#targetClass').selectOption('c2');
    await page.locator('#presence[data-state="online"]').waitFor();
    const oldStatus=page.waitForResponse(response=>response.url().endsWith('/api/classes/c1/status'));
    releaseStatus(); await (await oldStatus).finished();
    assert.equal(await page.locator('#presenceLabel').textContent(),'教室在线');
    const retry=page.getByRole('button',{name:'重试',exact:true});
    await retry.waitFor();
    assert.match(await page.locator('#recentStatus').textContent(),/暂不可用/);
    assert.doesNotMatch(await page.locator('#recentList').innerText(),/高一/);
    const retryRead=page.waitForRequest(request=>request.url().includes('classId=c2&limit=5'));
    await retry.press('Enter'); await retryRead; await retry.press('Enter');
    assert.equal(await retry.isDisabled(),true);
    assert.equal(reads,2);
    releaseRetry();
    await page.locator('#recentList').getByText('高二最新通知').waitFor();
    await retry.waitFor({state:'hidden'});
    assert.equal(await page.locator('#recentList').evaluate(el=>el===document.activeElement),true);
    await page.getByRole('button',{name:'查看记录'}).click();
    await page.locator('#historyContainer').getByText('高二（1）班').waitFor();
    assert.equal(await page.locator('#historyClass').inputValue(),'c2');
    assert.equal(await page.locator('#historyClass').evaluate(el=>el===document.activeElement),true);
  });
  test('Microphone rejection is recoverable and a late grant never starts a released recording', async t => {
    const {page} = await setup(t,{width:390});
    await navigate(page,'console');
    await page.getByRole('tab',{name:'语音通知'}).click();
    await page.evaluate(()=>{
      navigator.mediaDevices.getUserMedia = () => Promise.reject(new DOMException('Denied','NotAllowedError'));
    });
    const record = page.locator('#recordButton');
    await record.focus();
    await page.keyboard.down('Space');
    await page.locator('#recordStatus.is-error').filter({hasText:'请允许访问麦克风后重试'}).waitFor();
    await page.keyboard.up('Space');
    assert.equal(await record.getAttribute('aria-pressed'),'false');
    assert.equal(await record.evaluate(el=>el===document.activeElement),true);
    await page.evaluate(()=>{
      navigator.mediaDevices.getUserMedia = () => new Promise(resolve=>{
        window.releaseMicrophone = () => resolve({getTracks:()=>[{stop(){window.microphoneStopped = true;}}]});
      });
    });
    await page.keyboard.down('Space');
    await page.locator('#recordStatus').filter({hasText:'正在连接麦克风'}).waitFor();
    await page.keyboard.up('Space');
    await page.evaluate(()=>window.releaseMicrophone());
    await page.waitForFunction(()=>window.microphoneStopped===true);
    assert.equal(await record.getAttribute('aria-pressed'),'false');
    assert.equal(await page.locator('#voiceReview').isVisible(),false);
  });
  test('History ignores a slow response from the previously selected class', async t => {
    let release, started;
    const gate = new Promise(resolve => { release=resolve; });
    const entered = new Promise(resolve => { started=resolve; });
    let delayed=false;
    const {page} = await setup(t,{handle:async ({url}) => {
      if (delayed && url.pathname === '/api/history' && url.searchParams.get('limit') === '100' && url.searchParams.get('classId') === 'c1') {
        started(); await gate; return {json:{history:[historyItem('c1','slow-old-class')],hasMore:false}};
      }
    }});
    t.after(() => release());
    await navigate(page,'history');
    delayed=true; await page.locator('#historyClass').selectOption('c1'); await entered;
    await page.locator('#historyClass').selectOption('c2');
    await page.locator('#historyContainer').getByRole('cell',{name:'高二（1）班',exact:true}).waitFor();
    const staleResponse = page.waitForResponse(response => {
      const url = new URL(response.url());
      return url.pathname === '/api/history' && url.searchParams.get('limit') === '100' && url.searchParams.get('classId') === 'c1';
    });
    release();
    await (await staleResponse).finished();
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    assert.match(await page.locator('#historyContainer').innerText(),/高二/);
    assert.doesNotMatch(await page.locator('#historyContainer').innerText(),/slow-old-class/);
  });
  test('History load more submits one request and appends one page while busy', async t => {
    let release; const gate=new Promise(resolve => {release=resolve;});
    const {page,requests} = await setup(t,{handle:async ({url}) => {
      if (url.pathname === '/api/history' && url.searchParams.get('offset') === '1') { await gate;return {json:{history:[historyItem('c1','second-page')],hasMore:false}}; }
    }});
    t.after(() => release());
    await navigate(page,'history'); await page.locator('#historyContainer .load-more').waitFor();
    const more=page.locator('#historyContainer .load-more');
    await more.focus();
    await Promise.all([
      page.waitForRequest(request => {
        const url = new URL(request.url());
        return url.pathname === '/api/history' && url.searchParams.get('offset') === '1';
      }),
      more.press('Enter')
    ]);
    await more.press('Enter');
    assert.equal(await page.locator('#historyContainer .load-more').isDisabled(),true);
    release(); await page.getByText('second-page',{exact:true}).waitFor();
    assert.equal(requests.filter(r => r.path === '/api/history' && r.query.includes('offset=1')).length,1);
    assert.equal(await page.locator('#historyContainer tbody tr').count(),2);
    assert.equal(await more.count(),0);
    assert.equal(await page.getByRole('region',{name:'通知记录，可左右滚动'}).evaluate(e=>e===document.activeElement),true);
  });
  test('History refresh failure retains records with an explicit status and allows retry', async t => {
    let fail=false;
    const {page} = await setup(t,{handle:({url}) => fail && url.pathname==='/api/history' && url.searchParams.get('limit')==='100' ? {status:503,json:{error:'历史记录服务暂时不可用'}} : undefined});
    await navigate(page,'history');await page.locator('#historyContainer tbody').waitFor();
    fail=true;await page.locator('#refreshHistory').click();
    await page.locator('#historyFeedback:not([hidden])').waitFor();
    assert.match(await page.locator('#historyFeedback').textContent(),/上次读取/);
    assert.equal(await page.locator('#historyContainer tbody tr').count(),1);
    assert.equal(await page.locator('#refreshHistory').isEnabled(),true);
    fail=false;await page.locator('#refreshHistory').click();
    await page.locator('#historyContainer[aria-busy="false"]').waitFor();
    assert.equal(await page.locator('#historyFeedback').isVisible(),false);
  });
  test('A failed history class switch cannot append records to the previous class', async t => {
    let fail=false;
    const {page} = await setup(t,{handle:({url}) => fail && url.pathname==='/api/history' && url.searchParams.get('classId')==='c2' ? {status:503,json:{error:'该班级记录暂时不可用'}} : undefined});
    await navigate(page,'history');await page.locator('#historyClass').selectOption('c1');
    await page.locator('#historyContainer[aria-busy="false"]').waitFor();
    fail=true;await page.locator('#historyClass').selectOption('c2');
    await page.locator('#historyFeedback').filter({hasText:'该班级记录暂时不可用'}).waitFor();
    assert.doesNotMatch(await page.locator('#historyContainer').innerText(),/高一/);
    assert.equal(await page.locator('#historyContainer .load-more').count(),0);
    assert.equal(await page.locator('#refreshHistory').textContent(),'重试');
    fail=false;await page.locator('#refreshHistory').click();
    await page.locator('#historyContainer[aria-busy="false"]').waitFor();
    assert.match(await page.locator('#historyContainer').innerText(),/高二/);
    assert.doesNotMatch(await page.locator('#historyContainer').innerText(),/高一/);
    assert.equal(await page.locator('#historyContainer .load-more').isEnabled(),true);
  });
  test('User actions support arrow keys and dismiss on Escape or an outside click', async t => {
    const {page} = await setup(t); await navigate(page,'teachers');
    const menu = page.locator('#userActionsPopover');
    const trigger=page.getByRole('button',{name:'林老师的更多操作'}); await trigger.click();
    assert.equal(await trigger.getAttribute('aria-expanded'),'true');
    await menu.waitFor();
    assert.equal(await page.evaluate(() => document.activeElement.textContent),'重置密码');
    await page.keyboard.press('ArrowDown');
    assert.equal(await page.evaluate(() => document.activeElement.textContent),'停用账号');
    await page.keyboard.press('Escape');
    await menu.waitFor({state:'hidden'});
    assert.equal(await trigger.evaluate(e => e === document.activeElement),true);
    assert.equal(await trigger.getAttribute('aria-expanded'),'false');
    await trigger.press('ArrowUp');
    assert.equal(await page.evaluate(() => document.activeElement.textContent),'删除账号');
    await page.locator('#userSearch').click();
    await menu.waitFor({state:'hidden'});
    assert.equal(await trigger.getAttribute('aria-expanded'),'false');
    assert.equal(await page.getByRole('region',{name:'用户列表，可左右滚动'}).getAttribute('tabindex'),'0');
  });
  test('Custom school grades populate the web filters and can be assigned by keyboard', async t => {
    const school = {code:'maslg', name:'理工学校 fixture'};
    const classes = [
      {id:'c1', name:'汽修一班', grade:'2026 级', managedGrade:'2026 级', enabled:1},
      {id:'c2', name:'融通一班', grade:'初一', managedGrade:'初一', enabled:1},
      {id:'archive', name:'毕业留存班', grade:null, managedGrade:null, enabled:1},
    ];
    let assignment;
    const {page} = await setup(t, {width:390, handle:({url, request}) => {
      const defaults = fixture(url);
      if (url.pathname === '/api/session') return {json:{...defaults, user:{...defaults.user, school}}};
      if (url.pathname === '/api/schools') return {json:{schools:[school]}};
      if (url.pathname === '/api/classes') return {json:{classes}};
      if (url.pathname === '/api/teachers' && request.method() === 'POST') {
        assignment = request.postDataJSON();
        return {status:201, json:{id:'new-grade-leader'}};
      }
      if (url.pathname === '/api/teachers') return {json:{...defaults, teachers:[
        {id:'leader', username:'grade.fixture', display_name:'年级负责人', enabled:1, role:'grade_leader', canManage:true,
          grade:'2026 级', classes:[classes[0]], headClasses:[], teachingClasses:[]},
      ]}};
    }});
    await navigate(page, 'teachers');
    await page.getByText('年级负责人', {exact:true}).waitFor();
    assert.deepEqual(await page.locator('#userGradeFilter option').allTextContents(), ['全部年级','2026 级','初一','无年级']);
    await page.locator('#userGradeFilter').selectOption('初一');
    await page.getByText('没有符合条件的用户', {exact:true}).waitFor();
    await page.locator('#userGradeFilter').selectOption('2026 级');
    await page.getByText('年级负责人', {exact:true}).waitFor();
    await page.getByRole('button', {name:'编辑权限'}).click();
    assert.equal(await page.locator('#permissionGrade').inputValue(), '2026 级');
    await page.locator('#permissionDialog [data-close]').first().click();
    await page.locator('#addTeacherButton').click();
    await page.locator('#teacherUsername').fill('fixture.new');
    await page.locator('#teacherDisplayName').fill('自定义年级负责人');
    await page.locator('#teacherRole').selectOption('grade_leader');
    const grade = page.locator('#teacherDialog').getByLabel('负责年级', {exact:true});
    assert.equal(await grade.evaluate(field => field.tagName), 'INPUT');
    await grade.fill('七年级');
    assert.equal(await grade.getAttribute('list'), 'classGrades');
    for (const name of ['2026 级', '初一']) await page.locator(`#classGrades option[value="${name}"]`).waitFor({state:'attached'});
    await grade.press('Tab');
    assert.equal(await page.evaluate(() => document.activeElement.id), 'teacherPassword');
    await page.locator('#teacherPassword').fill('FixturePassword123');
    await page.locator('#teacherDialog').getByRole('button', {name:'创建账号'}).click();
    await page.locator('#teacherDialog').waitFor({state:'hidden'});
    assert.equal(assignment.grade, '七年级');
    assert.equal(assignment.role, 'grade_leader');
  });
  for (const width of [390, 1280]) test(`Voice receipt failure survives playback and retries without replay at ${width}px`, async t => {
    let attempts = 0, refreshed = false, releaseReceipt;
    const receipt = new Promise(resolve => { releaseReceipt = resolve; });
    t.after(() => releaseReceipt());
    const {page} = await setup(t, {width, handle:async ({url}) => {
      if (url.pathname === '/api/classroom-voice') return {json:{messages:[{
        id:'receipt', class_name:refreshed ? '合成班（更名）' : '合成班', audio_duration_ms:2000, created_at:1794000000000, audio_url:'/api/mock-voice'
      }]}};
      if (url.pathname === '/api/mock-voice') return {body:'fixture-audio',contentType:'audio/wav'};
      if (url.pathname.endsWith('/played')) {
        if (++attempts > 1) return {json:{ok:true}};
        await receipt;
        return {status:503,json:{error:'未同步'}};
      }
    }});
    await page.evaluate(() => {
      window.plays = 0;
      HTMLMediaElement.prototype.play = async function() {
        window.plays++;
        this.dispatchEvent(new Event('playing'));
        this.dispatchEvent(new Event('playing'));
      };
    });
    await navigate(page,'classroom-voice');
    const play = page.locator('[data-voice-playing="receipt"]');
    await play.click();
    const player = page.locator('.classroom-voice-player');
    // The click starts an asynchronous download. End playback only after play() resolves.
    await player.getByText('正在播放',{exact:true}).waitFor({timeout:3000});
    if (width === 390) {
      releaseReceipt();
      await player.getByText(/已听状态未同步/).waitFor({timeout:3000});
    }
    await player.locator('audio').dispatchEvent('ended');
    if (width === 1280) {
      assert.match(await player.innerText(), /播放完成/);
      assert.doesNotMatch(await player.innerText(), /已听状态未同步/);
      releaseReceipt();
    }
    const retry = player.getByRole('button',{name:'重试同步已听'});
    await retry.waitFor({timeout:3000});
    assert.match(await player.innerText(), /播放完成/);
    assert.match(await player.innerText(), /已听状态未同步/);
    assert.equal(attempts, 1);
    refreshed = true;
    await page.locator('#refreshClassroomVoice').click();
    await page.getByText('合成班（更名）').waitFor({timeout:3000});
    assert.equal(await retry.isVisible(), true);
    assert.match(await player.innerText(), /已听状态未同步/);
    assert.ok(await player.evaluate(p => p.scrollWidth <= p.clientWidth + 1 && document.documentElement.scrollWidth <= innerWidth + 1));
    await retry.focus();
    await retry.press('Enter');
    await player.getByText('已听状态已同步').waitFor({timeout:3000});
    assert.equal(await retry.isVisible(), false);
    assert.ok(await play.evaluate(p => p === document.activeElement));
    assert.equal(attempts, 2);
    assert.equal(await page.evaluate(() => window.plays), 1);
  });

  test('A delayed refresh cannot bring back a deleted classroom voice or hide newer messages', async t => {
    const message = id => ({id, class_name:'高一（1）班', created_at:1794000000000, audio_duration_ms:1000});
    let hold = false, release;
    const gate = new Promise(resolve => { release = resolve; });
    t.after(() => release());
    const {page} = await setup(t, {handle:async ({url,request}) => {
      if (url.pathname === '/api/classroom-voice/remove' && request.method() === 'DELETE') return {json:{ok:true}};
      if (url.pathname !== '/api/classroom-voice') return;
      if (!hold) return {json:{messages:[message('remove')]}};
      await gate;
      return {json:{messages:[message('new'),message('remove')]}};
    }});
    await navigate(page,'classroom-voice');
    const list = page.locator('#classroomVoiceContainer[aria-busy="false"]');
    await list.locator('[data-voice-delete="remove"]').waitFor();
    hold = true;
    await Promise.all([page.waitForRequest(origin + '/api/classroom-voice'), page.locator('#refreshClassroomVoice').click()]);
    await page.locator('[data-voice-delete="remove"]').click();
    await page.getByRole('dialog').getByRole('button',{name:'删除留言'}).click();
    await page.locator('[data-voice-delete="remove"]').waitFor({state:'detached'});
    release();
    await list.locator('[data-voice-delete="new"]').waitFor({timeout:3000});
    assert.deepEqual(await page.evaluate(() => ICeClass.state.classroomVoice.map(item => item.id)), ['new']);
    assert.equal(await list.locator('[data-voice-delete="remove"]').count(), 0);
  });

  test('Deleting another classroom voice keeps the current download and keyboard focus', async t => {
    let release;
    const gate = new Promise(resolve => { release = resolve; });
    t.after(() => release());
    const messages = ['keep', 'remove'].map(id => ({
      id, class_name:'合成班', audio_duration_ms:2000, created_at:1794000000000, audio_url:'/api/mock-' + id
    }));
    const {page} = await setup(t, {width:390, handle:async ({url, request}) => {
      if (url.pathname === '/api/classroom-voice') return {json:{messages}};
      if (url.pathname === '/api/classroom-voice/remove' && request.method() === 'DELETE') return {json:{ok:true}};
      if (url.pathname === '/api/mock-keep') {
        await gate;
        return {body:'fixture-audio', contentType:'audio/wav'};
      }
    }});
    await page.evaluate(() => { HTMLMediaElement.prototype.play = async function() {}; });
    await navigate(page,'classroom-voice');
    const play = page.locator('[data-voice-playing="keep"]');
    await Promise.all([page.waitForRequest(origin + '/api/mock-keep'), play.click()]);
    const remove = page.locator('[data-voice-delete="remove"]');
    await remove.focus();
    await page.keyboard.press('Enter');
    await page.getByRole('dialog').getByRole('button',{name:'删除留言'}).click();
    await remove.waitFor({state:'detached'});
    release();
    await page.getByRole('button',{name:'重新播放', exact:true}).waitFor({timeout:3000});
    assert.deepEqual(await page.evaluate(() => ICeClass.state.classroomVoice.map(item => item.id)), ['keep']);
    assert.equal(await page.evaluate(() => document.activeElement.id), 'refreshClassroomVoice');
  });

  test('Refreshing classroom voice releases audio URLs and late downloads stay detached', async t => {
    let version=1,release; const gate=new Promise(resolve => {release=resolve;});
    const message=() => ({id:'voice-'+version,class_name:'高一（1）班',audio_duration_ms:2000,created_at:1794000000000,audio_url:'/api/review-audio?version='+version});
    const {page} = await setup(t,{handle:async ({url}) => {
      if(url.pathname==='/api/classroom-voice')return {json:{messages:[message()]}};
      if(url.pathname==='/api/review-audio'){
        if(url.searchParams.get('version')==='2')await gate;
        return {body:'fixture-audio',contentType:'audio/wav'};
      }
    }});
    t.after(() => release());
    await page.evaluate(() => {
      window.__audioCreated=[];window.__audioRevoked=[];
      const create=URL.createObjectURL.bind(URL),revoke=URL.revokeObjectURL.bind(URL);
      URL.createObjectURL=blob => {const url=create(blob);window.__audioCreated.push(url);return url;};
      URL.revokeObjectURL=url => {window.__audioRevoked.push(url);return revoke(url);};
      HTMLMediaElement.prototype.play=async function(){};
      HTMLMediaElement.prototype.pause=function(){};
    });
    await navigate(page,'classroom-voice');
    await page.getByRole('button',{name:'播放语音',exact:true}).click();
    await page.getByRole('button',{name:'重新播放',exact:true}).waitFor();
    version=2;await page.locator('#refreshClassroomVoice').click();
    await page.getByRole('button',{name:'播放语音',exact:true}).waitFor();
    assert.equal(await page.evaluate(() => window.__audioCreated.every(url => window.__audioRevoked.includes(url))),true);
    const pendingPlay = await page.locator('button[data-voice-playing="voice-2"]').elementHandle();
    await Promise.all([page.waitForRequest(origin + '/api/review-audio?version=2'), pendingPlay.click()]);
    assert.equal(await pendingPlay.getAttribute('aria-busy'),'true');
    version=3;await page.locator('#refreshClassroomVoice').click();
    await page.locator('button[data-voice-playing="voice-3"]').waitFor();
    release();
    await page.waitForFunction(button => !button.hasAttribute('aria-busy'), pendingPlay);
    assert.equal(await page.evaluate(() => window.__audioCreated.length),1,'Detached results never allocate another URL');
  });
  for (const width of [1280,880,390]) test(`All teacher pages fit at ${width}px and mobile navigation returns focus`, async t => {
    const {page} = await setup(t,{width});
    for (const view of ['reading','homework','ideas','island','console','controls','history','classroom-voice','quiet','classes','teachers','settings']) {
      await navigate(page,view);
      if (view === 'homework') await page.locator('[data-hw-action="query"]:enabled').waitFor();
      if (view === 'island') {
        await page.locator('#islandTabContent .table-wrap').first().waitFor({timeout:5000});
        assert.equal(await page.locator('#islandError').textContent(),'');
      }
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1),view);
      if (width === 390) assert.equal(await page.locator('#mainContent').evaluate(e => e === document.activeElement),true,view);
    }
  });
  for(const role of ['teacher','subject_teacher','grade_leader','principal'])test(`Teacher navigation preserves the ${role} role boundary`,async t=>{
    const {page,requests}=await setup(t,{role});
    assert.equal(await page.locator('[data-view="ideas"]').isVisible(),false);
    assert.equal(await page.locator('[data-view="classroom-voice"]').isVisible(),role!=='subject_teacher');
    assert.equal(await page.locator('[data-view="teachers"]').isVisible(),['grade_leader','principal'].includes(role));
    if(['teacher','subject_teacher'].includes(role))assert.equal(requests.filter(r=>r.path==='/api/teachers'||r.path==='/api/devices').length,0);
  });
  test('Homework navigation protects edited student names until the teacher chooses to leave',async t=>{
    const {page}=await setup(t);await navigate(page,'homework');await page.locator('[data-hw-action="query"]:enabled').waitFor();
    await page.locator('[data-hw-tab="settings"]').click();await page.locator('[data-hw-student]').fill('张三三');
    await page.locator('#mainNav [data-view="history"]').click();
    await page.locator('#workbenchConfirm[open]').waitFor();await page.locator('#workbenchConfirmCancel').click();
    assert.equal(await page.locator('[data-hw-student]').inputValue(),'张三三');
    assert.equal(await page.locator('#view-homework').isVisible(),true);
  });
}
