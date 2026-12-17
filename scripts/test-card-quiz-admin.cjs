'use strict';
const {test,before,after}=require('node:test');
const assert=require('node:assert/strict');
const {chromium}=require('playwright');
const {open,navigate}=require('./test-teacher-ui.cjs');
let browser;
before(async()=>{browser=await chromium.launch({channel:'msedge',headless:true});});
after(async()=>{await browser?.close();});
const copy=x=>JSON.parse(JSON.stringify(x));
const count={samples:1,correct:1,wrong:0,unanswered:1,exempt:0,ungraded:0,practice:0,accuracy:1};
const png=Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aD1sAAAAASUVORK5CYII=','base64');
async function setup(t,width=1280){
  const q={id:'q1',revision:1,ownerId:'review-teacher',subjectId:'math',type:'single',text:'已有题目',imageId:null,options:['一','二','三','四'],answer:'A',tags:['集合']};
  const sq={...q,id:'sq1',bankId:'q1',bankVersion:1,revealed:false,rounds:[]};
  const fixture={className:'高一（9）班',studentsRevision:1,cards:{classId:'c1',revision:0,canEdit:true,students:[{id:'s1',name:'学生甲',cardNumber:null},{id:'s2',name:'学生乙',cardNumber:null}]},questions:[q],decks:[],publications:[],writes:[],conflict:false};
  const accounts=()=>({classId:'c1',className:fixture.className,revision:fixture.studentsRevision,rosterRevision:1,cardRevision:fixture.cards.revision,classCode:'109',canEdit:fixture.cards.canEdit,students:fixture.cards.students.map((s,i)=>({studentId:s.id,name:s.name,cardNumber:s.cardNumber,accountId:'account-'+s.id,username:'26109'+String(i+1).padStart(2,'0'),accountRevision:1,activeHere:true}))});
  fixture.detail={revision:1,session:{id:'session1',classId:'c1',subjectId:'math',startedAt:1794700000000,endedAt:1794700100000,teacherId:null,roster:[{id:'s1',name:'学生甲',cardNumber:1},{id:'s2',name:'学生乙',cardNumber:2}],questions:[sq]},report:{totals:count,students:[{studentId:'s1',studentName:'学生甲',...count}],questions:[{id:'sq1',text:sq.text,answer:'A',tags:['集合'],rounds:[{id:'r1',purpose:'formal',status:'closed',...count,students:[{studentId:'s1',studentName:'学生甲',option:'A',status:'correct'},{studentId:'s2',studentName:'学生乙',option:null,status:'unanswered'}]}]}]}};
  const result=await open(browser,{width,handle:async({url,request})=>{
    if(!url.pathname.startsWith('/api/card-quiz'))return;
    const relative=url.pathname.slice('/api/card-quiz'.length),method=request.method(),body=method==='GET'?null:request.postDataJSON();
    if(body)fixture.writes.push({path:relative,method,body});
    if(body&&fixture.holdSave){const hold=fixture.holdSave;fixture.holdSave=null;fixture.saveStarted?.();await hold;}
    if(relative.endsWith('/cards')){
      if(body){fixture.cards.revision++;fixture.cards.students.forEach((s,i)=>s.cardNumber=body.initialize?i+1:body.bindings.find(b=>b.studentId===s.id).cardNumber);}
      return{json:copy(fixture.cards)};
    }
    if(relative==='/classes/c1/students'&&method==='GET')return{json:accounts()};
    if(relative==='/classes/c1/students/reset'&&method==='POST'){
      fixture.studentsRevision++;
      const value=accounts();
      return{json:{...value,credentials:value.students.filter(s=>body.studentIds.includes(s.studentId)).map(s=>({accountId:s.accountId,username:s.username,password:'001234',classId:value.classId,className:value.className,studentId:s.studentId,cardNumber:s.cardNumber}))}};
    }
    if(relative==='/images'&&body)return fixture.imageResponse?.(body) || {json:{draftKey:body.draftKey, ...(body.abandon?{abandoned:true}:{})}};
    if(relative.startsWith('/images/'))return{body:png,contentType:'image/png'};
    if(relative==='/questions'&&method==='GET')return fixture.readError?{status:503,json:{error:'隔离题库读取失败'}}:{json:{questions:copy(fixture.questions)}};
    if(relative.startsWith('/questions')&&body){
      if(fixture.questionError)return{status:400,json:{error:fixture.questionError}};
      if(fixture.conflict){fixture.conflict=false;return{status:409,json:{error:'题目版本冲突，请重新载入'}};}
      const id=relative.split('/')[2]||'q'+(fixture.questions.length+1),saved={...body.value,id,revision:(body.revision||0)+1};
      if(body.draftKey) saved.imageId='image1';
      const i=fixture.questions.findIndex(q=>q.id===id);if(i<0)fixture.questions.push(saved);else fixture.questions[i]=saved;
      return{json:copy(saved)};
    }
    if(relative==='/decks'&&method==='GET')return{json:{decks:copy(fixture.decks)}};
    if(relative==='/decks'&&body){const d={...body,id:'deck1',revision:1};fixture.decks.push(d);return{json:d};}
    if(relative.endsWith('/publish')){const p={id:'publication1',classId:'c1',title:fixture.decks[0].title,questions:fixture.decks[0].questionIds.map(id=>copy(fixture.questions.find(q=>q.id===id)))};fixture.publications.push(p);return{json:p};}
    if(relative==='/classes/c1/publications')return{json:{publications:copy(fixture.publications)}};
    if(relative==='/publications/publication1'&&method==='DELETE'){fixture.publications=[];return{json:{ok:true}};}
    if(relative==='/report'||relative==='/sessions'){
      const history=fixture.historyPage?fixture.historyPage(url):{canManageSessions:fixture.cards.canEdit,
        sessions:Boolean(fixture.deleted)===(url.searchParams.get('deleted')==='1')
          ? [{...fixture.detail.session,questionCount:1,revision:fixture.detail.revision}] : []};
      return{json:relative==='/sessions'?history:{...history,students:fixture.detail.report.students,knowledge:fixture.knowledge||[{subjectId:'math',tag:'集合',questionCount:1,answers:1,...count}]}};
    }
    if((relative==='/sessions/session1'&&method==='DELETE')||(relative==='/sessions/session1/restore'&&method==='POST')){
      if(body.revision!==fixture.detail.revision)return{status:409,json:{error:'课堂记录已变化，请重新载入后核对。'}};
      fixture.deleted=method==='DELETE';
      return{json:{id:'session1',revision:++fixture.detail.revision,deleted:fixture.deleted}};
    }
    if(relative==='/sessions/session1'){
      if(body){fixture.detail.revision++;if(body.teacherId)fixture.detail.session.teacherId=body.teacherId;for(const q of body.questions||[]){Object.assign(fixture.detail.session.questions[0],q);Object.assign(fixture.detail.report.questions[0],q);}}
      return{json:copy(fixture.detail)};
    }
    if(relative==='/export')return{body:'学生,状态\n学生甲,正确',contentType:'text/csv'};
    return{status:404,json:{error:'隔离接口不存在 '+relative}};
  }});
  t.after(async()=>{await result.context.close();assert.deepEqual(result.errors,[],'no page errors');});
  await navigate(result.page,'card-quiz');await result.page.locator('[data-cq-action=initialize]:not([disabled])').waitFor();
  return{...result,fixture};
}
test('真实教师入口分配卡号，未保存离开保护，保存及单卡补印',async t=>{
  const{page,fixture}=await setup(t,390);
  await page.locator('[data-cq-action=initialize]').click();await page.locator('[data-card-student=s1]').waitFor();
  await page.locator('[data-card-student=s1]').fill('8');
  if(await page.locator('#menuToggle').isVisible())await page.locator('#menuToggle').click();
  await page.locator('#mainNav [data-view=history]').click();await page.locator('#workbenchConfirm[open] #workbenchConfirmCancel').click();
  assert.equal(await page.locator('[data-card-student=s1]').inputValue(),'8');
  if(await page.locator('#navBackdrop').isVisible())await page.keyboard.press('Escape');
  await page.locator('[data-cq-action=save-cards]').click();await page.waitForFunction(()=>document.querySelector('.cq-feedback').textContent.includes('已保存'));
  assert.equal(fixture.cards.students[0].cardNumber,8);
  const popupEvent=page.waitForEvent('popup');await page.locator('[data-cq-action=print-one]').first().click();const popup=await popupEvent;
  await popup.locator('#prepare:not([disabled])').click();await popup.locator('#confirm-reset').click();
  await popup.locator('#print:not([disabled])').waitFor();assert.equal(await popup.locator('.card-sheet').count(),1);assert.equal(await popup.locator('.card-sheet svg').count(),1);
  assert.match(popup.url(),/card=8/);await popup.emulateMedia({media:'print'});assert.ok(await popup.locator('.card-sheet').evaluate(el=>Math.abs(el.getBoundingClientRect().width-210*96/25.4)<1));
  await popup.close();assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1));
});
test('纸卡后台在桌面和窄屏显示编辑焦点，底部操作避开班班', async t => {
  const {page,fixture}=await setup(t);
  await page.locator('#bbLauncher').waitFor();
  const original=fixture.questions[0];
  fixture.questions=Array.from({length:8},(_,index)=>({...original,id:'question-'+index,text:'测试题目 '+index}));
  const tabs=page.locator('.cq-tabs'), stem=page.getByRole('textbox',{name:'题干',exact:true});
  const header=page.locator('.topbar'), launcher=page.locator('#bbLauncher');
  const atBottom=()=>page.evaluate(()=>window.scrollTo(0,document.documentElement.scrollHeight));
  const noPageOverflow=()=>page.evaluate(()=>document.documentElement.scrollWidth<=document.documentElement.clientWidth);
  for (const viewport of [{width:1280,height:800},{width:390,height:844}]) {
    await page.setViewportSize(viewport);
    await tabs.getByRole('button',{name:'我的题库'}).click();
    const edit=page.getByRole('button',{name:'编辑',exact:true}).last();
    await edit.focus();
    await page.keyboard.press('Enter');
    await stem.waitFor();
    assert.ok(await stem.evaluate(el=>el===document.activeElement&&el.matches(':focus-visible')));
    const [tabsBox,stemBox,headerBox,launcherBox]=await Promise.all([tabs,stem,header,launcher].map(el=>el.boundingBox()));
    assert.ok(tabsBox.y>=headerBox.y+headerBox.height, 'Tabs clear the sticky header');
    assert.ok(stemBox.y>=tabsBox.y+tabsBox.height && stemBox.y+stemBox.height<=launcherBox.y, 'Full question field is visible');
    assert.ok(await noPageOverflow());

    await page.locator('[data-cq-action=cancel-editor]').click();
    await atBottom();
    const remove=await page.getByRole('button',{name:'删除',exact:true}).last().boundingBox();
    assert.ok(remove.y>=headerBox.y+headerBox.height&&remove.y+remove.height<=launcherBox.y, 'Last delete button clears Banban');

    await tabs.getByRole('button',{name:'班级纸卡'}).click();
    const table=page.getByRole('region',{name:'本班学生账号',exact:true});
    await table.evaluate(el=>{el.scrollLeft=el.scrollWidth;});
    await atBottom();
    assert.ok(await table.locator('tbody tr:last-child td:last-child').evaluate(el=>{
      const box=el.getBoundingClientRect();
      return el.contains(document.elementFromPoint(box.right-8,box.top+box.height/2));
    }), 'Far-right table column is reachable');
    assert.ok(await noPageOverflow());
  }
});
test('卡号校验区分无效输入、重复号码与留空解绑', async t => {
  const {page, fixture} = await setup(t, 390);
  await page.locator('[data-cq-action=initialize]').click();
  const card = page.locator('[data-card-student=s1]'), save = page.locator('[data-cq-action=save-cards]');
  await page.locator('.cq-feedback').filter({hasText:'缺失卡号已分配'}).waitFor();
  assert.equal(await card.getAttribute('step'), '1');
  assert.equal(await card.getAttribute('inputmode'), 'numeric');
  await card.fill('2');
  assert.equal(await page.locator('[data-card-student][aria-invalid=true]').count(), 2);
  assert.match(await page.locator('.cq-card-error').first().textContent(), /重复分配/);
  await card.fill('1.5');
  assert.equal(await save.isDisabled(), true);
  await card.fill('');
  await card.press('Minus');
  assert.ok(await card.evaluate(input => input.validity.badInput && input.value === ''));
  assert.equal(await save.isDisabled(), true);
  assert.equal(fixture.writes.length, 1);
  await card.press('Backspace');
  await save.click();
  await page.locator('.cq-feedback').filter({hasText:'本班卡号已保存'}).waitFor();
  assert.deepEqual(fixture.writes[1].body.bindings, [{studentId:'s1',cardNumber:null},{studentId:'s2',cardNumber:2}]);
});
test('页签仅请求所需数据，按学科勾题保留隐藏选择及原表单', async t => {
  const {page, fixture, requests} = await setup(t, 390);
  fixture.questions.push({...fixture.questions[0], id:'english', subjectId:'english', text:'英语题'});
  const paths = () => requests.filter(r => r.path.startsWith('/api/card-quiz')).map(r => r.path.slice('/api/card-quiz'.length));
  const tab = name => page.locator(`[data-cq-tab=${name}]`);
  const action = name => page.locator(`[data-cq-action=${name}]`);
  assert.deepEqual(paths(), ['/classes/c1/cards','/classes/c1/students']);
  await tab('bank').click(); await action('new-question').waitFor();
  assert.deepEqual(paths().slice(2), ['/questions']);
  await page.locator('#cq-bank-subject').selectOption('english');
  assert.equal(await page.locator('#cq-bank-questions .cq-item').count(), 1);
  await tab('decks').click(); await action('new-deck').waitFor();
  assert.deepEqual(paths().slice(3).sort(), ['/classes/c1/publications','/decks']);
  await action('new-deck').click();
  const title = page.locator('#cq-deck-form [name=title]'), subject = page.locator('#cq-deck-subject');
  await title.fill('两科题单');
  await subject.selectOption('english');
  const english = page.locator('[data-deck-question=english]');
  await english.evaluate(node => { window.selectedQuestion = node; window.titleInput = document.querySelector('[name=title]'); });
  await english.press('Space');
  assert.ok(await english.evaluate(node => node === window.selectedQuestion && node === document.activeElement));
  await subject.selectOption('math');
  await page.locator('[data-deck-question=q1]').press('Space');
  assert.ok(await title.evaluate(node => node === window.titleInput && node.value === '两科题单'));
  await subject.selectOption('english');
  assert.equal(await english.isChecked(), true);
  assert.deepEqual(paths().slice(5), ['/questions']);
  await action('save-deck').click(); await action('new-deck').waitFor();
  assert.deepEqual(fixture.decks[0].questionIds, ['english','q1']);
  const before = paths().length;
  await tab('reports').click(); await action('open-session').click();
  await action('review-question').waitFor();
  assert.deepEqual(paths().slice(before), ['/report','/sessions/session1']);
  await action('review-question').click(); await page.locator('[name=bankLink]').waitFor();
  assert.deepEqual(paths().slice(before + 2), ['/questions']);
});
test('文字图片题保存、版本冲突保留草稿，题单按序发布和撤回',async t=>{
  const{page,fixture}=await setup(t);
  fixture.questions[0].subjectId='art';
  const questionText=page.getByRole('textbox',{name:'题干',exact:true});
  const specialText = `<b>甲</b> "乙" '丙' & 丁`;
  const stem = '新建图文题 ' + specialText;
  await page.locator('[data-cq-tab=bank]').click();await page.locator('[data-cq-action=new-question]').click();
  const subject=page.locator('[name=subjectId]');
  assert.equal(await subject.locator('option').count(),16);
  await subject.selectOption({label:'艺术'});
  await questionText.fill(stem);await page.locator('[name=count]').selectOption('2');await page.locator('[name=answer]').selectOption('B');await page.locator('[name=tags]').fill('集合，函数');
  await page.locator('[name=option-0]').fill(specialText);
  await page.locator('[name=image]').setInputFiles({name:'fixture.png',mimeType:'image/png',buffer:png});
  await page.locator('[data-cq-action=save-question]').click();await page.locator('[data-cq-action=new-question]').waitFor();
  assert.equal(fixture.questions[1].imageId,'image1');assert.equal(fixture.questions[1].answer,'B');assert.deepEqual(fixture.questions[1].tags,['集合','函数']);
  assert.equal(fixture.questions[1].subjectId,'art');
  assert.ok(fixture.writes[0].body.draftKey);
  assert.equal(fixture.writes[0].body.draftKey,fixture.writes[1].body.draftKey);
  assert.equal(fixture.writes[1].body.value.imageId,null);
  await page.getByText(stem,{exact:true}).waitFor();
  await page.locator('[data-cq-action=edit-question][data-id=q2]').click();
  assert.equal(await questionText.inputValue(),stem);
  assert.equal(await page.locator('[name=option-0]').inputValue(),specialText);
  await questionText.fill('未保存的冲突草稿');fixture.conflict=true;
  await page.locator('[data-cq-action=save-question]').click();await page.locator('.cq-feedback.cq-error').waitFor();assert.equal(await questionText.inputValue(),'未保存的冲突草稿');
  assert.equal(await page.locator('[data-cq-action=save-question]').isDisabled(),true);
  await page.locator('[data-cq-action=cancel-editor]').click();await page.locator('#workbenchConfirm[open] #workbenchConfirmAccept').click();
  await page.locator('[data-cq-tab=decks]').click();await page.locator('[data-cq-action=new-deck]').click();await page.locator('[name=title]').fill('复习题单');
  await page.locator('[data-deck-question=q1]').check();await page.locator('[data-deck-question=q2]').check();await page.locator('[data-cq-action=deck-up][data-index="1"]').click();
  await page.locator('[data-cq-action=save-deck]').click();await page.locator('[data-cq-action=publish]').click();await page.locator('#workbenchConfirm[open] #workbenchConfirmAccept').click();
  await page.locator('.cq-panel details.cq-item summary').click();await page.locator('[data-cq-action=withdraw]').waitFor();assert.deepEqual(fixture.decks[0].questionIds,['q2','q1']);assert.equal(fixture.publications[0].questions[0].text,stem);
  await page.locator('[data-cq-action=withdraw]').click();
  const withdrawal = page.waitForResponse(response => response.request().method() === 'DELETE' &&
    new URL(response.url()).pathname === '/api/card-quiz/publications/publication1');
  await page.locator('#workbenchConfirm[open] #workbenchConfirmAccept').click();
  assert.ok((await withdrawal).ok());
  await page.getByRole('status').filter({hasText:'题单已撤回未来使用。'}).waitFor();
  assert.equal(fixture.publications.length,0);
});
test('更换、移除和离开编辑时只清理实际上传的草稿',async t=>{
  const {page,fixture}=await setup(t,390);
  const action=name=>page.locator(`[data-cq-action=${name}]`);
  const choose=name=>page.locator('[name=image]').setInputFiles({name,mimeType:'image/png',buffer:png});
  const currentFile=name=>page.getByRole('status').filter({hasText:name}).waitFor();
  const error=text=>page.getByRole('alert').filter({hasText:text}).waitFor();
  const stem=page.getByRole('textbox',{name:'题干',exact:true});
  fixture.questionError='请检查选项';
  await page.locator('[data-cq-tab=bank]').click(); await action('new-question').click();
  await stem.fill('保留未保存的题干');
  await choose('first.png'); await currentFile('first.png');
  await action('save-question').press('Enter'); await error('请检查选项');
  const [first] = fixture.writes;
  await choose('second.png'); await currentFile('second.png');
  assert.deepEqual(fixture.writes[2].body,{draftKey:first.body.draftKey,abandon:true});
  assert.equal(await stem.inputValue(),'保留未保存的题干');
  await action('save-question').click(); await error('请检查选项');
  const second=fixture.writes[3];
  assert.notEqual(second.body.draftKey,first.body.draftKey);
  fixture.imageResponse=body=>body.abandon?{status:503,json:{error:'暂未清理配图，请重试'}}:null;
  await action('remove-image').click(); await error('暂未清理配图'); await currentFile('second.png');
  fixture.imageResponse=null;
  await action('remove-image').click(); await action('remove-image').waitFor({state:'hidden'});
  assert.deepEqual(fixture.writes.slice(-2).map(write=>write.body),Array(2).fill({draftKey:second.body.draftKey,abandon:true}));
  await choose('third.png'); await currentFile('third.png');
  await action('save-question').click(); await error('请检查选项');
  const {draftKey}=fixture.writes.at(-1).body;
  await action('cancel-editor').click(); await page.locator('#workbenchConfirmCancel').click(); await currentFile('third.png');
  assert.equal(fixture.writes.at(-1).body.abandon,undefined);
  await action('cancel-editor').click(); await page.locator('#workbenchConfirmAccept').click(); await action('new-question').waitFor();
  assert.deepEqual(fixture.writes.at(-1).body,{draftKey,abandon:true});
});

test('从课堂另存只有配图的题，随新题一次提交草稿配图',async t=>{
  const {page,fixture}=await setup(t);
  Object.assign(fixture.detail.session.questions[0],{text:'',imageId:'original-room-image'});
  await page.locator('[data-cq-tab=reports]').click();
  await page.locator('[data-cq-action=open-session]').click();
  await page.locator('[data-cq-action=copy-session]').click();
  await page.locator('[data-cq-action=save-question]').click();
  await page.getByText('题目已保存到我的私有题库。').waitFor();
  const [upload,create]=fixture.writes;
  assert.ok(upload.body.draftKey);
  assert.equal(create.body.draftKey,upload.body.draftKey);
  assert.equal(create.body.value.text,'');
  assert.equal(create.body.value.imageId,null);
  assert.equal(fixture.questions.at(-1).imageId,'image1');
});
for (const width of [390,880,1000,1280]) test('课堂报告学生汇总单行可滚动，末列避开班班 '+width,async t=>{
  const {page,fixture}=await setup(t,width);
  fixture.detail.report.students[0].studentName='演示学生 01';
  await page.setViewportSize({width,height:800});
  await page.locator('[data-cq-tab=reports]').click();
  const region=page.getByRole('region',{name:'学生统计'});
  await page.locator('#bbLauncher').waitFor();
  await region.focus();
  const layout=await region.evaluate(el=>{
    const first=el.querySelector('tbody td'),last=el.querySelector('th:last-child');
    const text=document.createRange();
    text.selectNodeContents(first);
    el.scrollLeft=el.scrollWidth;
    const box=el.getBoundingClientRect(),end=last.getBoundingClientRect();
    return {lines:text.getClientRects().length,columns:el.querySelectorAll('th').length,
      pageWidth:document.documentElement.scrollWidth,tableWidth:el.scrollWidth,visible:el.clientWidth,
      gap:document.querySelector('#bbLauncher').getBoundingClientRect().left-box.right,
      inset:parseFloat(getComputedStyle(last).paddingRight),lastVisible:end.left>=box.left&&end.right<=box.right+1};
  });
  t.diagnostic(JSON.stringify(layout));
  assert.equal(layout.columns,11);
  assert.equal(layout.lines,1);
  assert.ok(layout.pageWidth<=width&&layout.lastVisible&&layout.gap>=0&&layout.inset>=16);
});
test('删除课堂的确认框保持清晰，减少动态和强制颜色下可取消',async t=>{
  const {page,fixture}=await setup(t);
  await page.locator('[data-cq-tab=reports]').click();
  const remove=page.locator('[data-cq-action=delete-session]'),dialog=page.locator('#workbenchConfirm[open]');
  for(const forcedColors of ['none','active']){
    await page.emulateMedia({reducedMotion:'reduce',forcedColors});
    await remove.press('Enter');
    await dialog.waitFor();
    const color=await dialog.evaluate(el=>getComputedStyle(el).backgroundColor);
    t.diagnostic(forcedColors+' '+color);
    assert.ok(color.startsWith('rgb(')||Number(color.match(/[,/]\s*([.\d]+)\)$/)?.[1])>=0.97);
    assert.ok(await dialog.locator('#workbenchConfirmCancel').evaluate(el=>el===document.activeElement));
    await page.keyboard.press('Escape');
    await dialog.waitFor({state:'hidden'});
  }
  assert.equal(fixture.writes.length,0);
});
test('课堂记录在窄屏可取消、删除未结束课堂并在已删除中恢复，确认前不写入',async t=>{
  const {page,fixture}=await setup(t,390);
  fixture.detail.session.endedAt=null;
  const remove=page.locator('[data-cq-action=delete-session]'),toggle=page.locator('[data-cq-action=toggle-trash]');
  const accept=page.locator('#workbenchConfirmAccept');
  await page.locator('[data-cq-tab=reports]').click();
  await remove.waitFor();
  assert.match(await remove.getAttribute('aria-label'),/删除课堂记录：数学/);
  assert.equal(await remove.evaluate(b=>b.getBoundingClientRect().right<=innerWidth && b.offsetHeight>=44),true);
  await remove.press('Enter');
  await page.locator('#workbenchConfirm[open]').waitFor();
  assert.match(await page.locator('#workbenchConfirmText').textContent(),/高一（1）班.*数学.*1 题.*尚未结束.*白板.*已删除/);
  assert.equal(await page.locator('#workbenchConfirmCancel').evaluate(b=>document.activeElement===b),true);
  await page.keyboard.press('Escape');
  await page.locator('#workbenchConfirm[open]').waitFor({state:'hidden'});
  assert.equal(fixture.writes.length,0);
  await remove.click();await accept.click();
  await page.getByText('当前筛选下暂无已同步课堂。').waitFor();
  assert.deepEqual(fixture.writes,[{path:'/sessions/session1',method:'DELETE',body:{classId:'c1',revision:1}}]);
  await toggle.click();
  await page.locator('[data-cq-action=restore-session]').waitFor();
  assert.equal(await page.locator('[data-cq-action=export], [data-cq-action=open-session]').count(),0);
  await page.locator('[data-cq-action=restore-session]').click();await accept.click();
  await page.getByText('当前筛选下没有已删除的课堂。').waitFor();
  assert.deepEqual(fixture.writes[1],{path:'/sessions/session1/restore',method:'POST',body:{classId:'c1',revision:2}});
  await toggle.click();await remove.waitFor();
});
test('课堂记录删除尊重管理权限，版本冲突保留条目，成功后刷新失败不再展示旧统计',async t=>{
  const {page,fixture}=await setup(t);
  const remove=page.locator('[data-cq-action=delete-session]'),reload=page.locator('[data-cq-action=reload]');
  const accept=page.locator('#workbenchConfirmAccept');
  fixture.cards.canEdit=false;
  await page.locator('[data-cq-tab=reports]').click();
  await page.locator('[data-cq-action=open-session]').waitFor();
  assert.equal(await page.locator('[data-cq-action=delete-session], [data-cq-action=toggle-trash]').count(),0);
  fixture.cards.canEdit=true;
  await reload.click();await remove.waitFor();
  fixture.detail.revision++;
  await remove.click();await accept.click();
  await page.getByText('课堂记录已变化，请重新载入后核对。').waitFor();
  assert.equal(await remove.isVisible(),true);
  await reload.click();await page.getByText('已重新载入。').waitFor();
  await page.route('**/api/card-quiz/report?*',route=>route.fulfill({status:503,json:{error:'报告读取中断'}}),{times:1});
  await remove.click();await accept.click();
  await page.locator('.cq-feedback.cq-error').filter({hasText:'已删除，可在“已删除”中恢复。列表刷新失败'}).waitFor();
  assert.equal(await page.locator('#cardQuizRoot .cq-panel').count(),0);
  await reload.click();await page.getByText('当前筛选下暂无已同步课堂。').waitFor();
  assert.equal(fixture.writes.length,2);
});
test('课堂翻页保留全班统计，往期课堂可打开并返回原页，切学科回到首页',async t=>{
  const {page,fixture}=await setup(t,390);
  const reads=[];
  fixture.historyPage=url=>{
    reads.push(new URL(url));
    const summary={...fixture.detail.session,questionCount:1};
    if(url.searchParams.get('subjectId')==='art')return {sessions:[{...summary,id:'art-lesson',subjectId:'art'}],nextCursor:null,total:1};
    if(url.searchParams.get('beforeId')==='recent')return {sessions:[summary],nextCursor:null,total:21};
    const sessions=Array.from({length:20},(_,i)=>({...summary,id:i===0?'recent':'recent-'+i,startedAt:summary.startedAt+i}));
    return {sessions,nextCursor:{beforeId:'recent',beforeStartedAt:summary.startedAt},total:21};
  };
  await page.getByRole('button',{name:'课堂报告'}).click();
  await page.locator('[data-cq-action=open-session][data-id=recent]').waitFor();
  const next=page.getByRole('button',{name:'下一页课堂',exact:true});
  const previous=page.getByRole('button',{name:'上一页课堂',exact:true});
  assert.equal(await next.count(),1);
  assert.equal(await previous.isDisabled(),true);
  assert.equal(reads.length,1);
  await page.route('**/api/card-quiz/sessions?*',route=>route.fulfill({status:503,json:{error:'课堂读取中断'}}),{times:1});
  await next.press('Enter');
  await page.locator('.cq-feedback.cq-error').waitFor();
  assert.match(await page.locator('.cq-feedback').innerText(),/课堂读取中断/);
  assert.equal(await page.locator('[data-cq-action=open-session][data-id=recent]').isVisible(),true);
  await next.press('Enter');
  const older=page.locator('[data-cq-action=open-session][data-id=session1]');
  await older.waitFor();
  assert.equal(await page.locator('.cq-feedback.cq-error').isVisible(),false);
  assert.equal(await next.isDisabled(),true);
  assert.match(await page.locator('#cardQuizRoot').innerText(),/学生甲/);
  assert.deepEqual(reads.map(url=>url.pathname),['/api/card-quiz/report','/api/card-quiz/sessions']);
  assert.equal(reads[1].searchParams.get('classId'),'c1');
  assert.equal(reads[1].searchParams.get('beforeStartedAt'),String(fixture.detail.session.startedAt));
  await older.click();
  await page.getByRole('button',{name:'返回报告'}).click();
  await older.waitFor();
  await previous.press('Enter');
  await page.locator('[data-cq-action=open-session][data-id=recent]').waitFor();
  await next.press('Enter');
  await older.waitFor();
  await page.locator('#cq-subject').selectOption({label:'艺术'});
  await page.locator('[data-cq-action=open-session][data-id=art-lesson]').waitFor();
  assert.match(await page.locator('#cardQuizRoot').innerText(),/艺术 · /);
  assert.equal(reads.at(-1).searchParams.has('beforeId'),false);
  assert.equal(await next.count(),0);
  assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1));
});
test('教师报告展示样本和未答，课后修订及本人认领、CSV下载',async t=>{
  const{page,fixture}=await setup(t,390);
  await page.locator('[data-cq-tab=reports]').click();await page.locator('[data-cq-action=open-session]').click();await page.locator('[data-cq-action=review-question]').click();
  await page.getByRole('textbox',{name:'题干',exact:true}).fill('课后补录题干');await page.locator('[name=answer]').selectOption('B');await page.locator('[name=tags]').fill('数与式');await page.locator('[data-cq-action=save-review]').click();
  await page.locator('[data-cq-action=claim]').click();await page.waitForFunction(()=>document.querySelector('.cq-feedback').textContent.includes('认领'));
  assert.equal(fixture.detail.session.teacherId,'review-teacher');assert.equal(fixture.detail.session.questions[0].text,'课后补录题干');
  await page.locator('.cq-round summary').click();
  await page.locator('[aria-label="本题作答明细"]').waitFor();
  assert.match(await page.locator('#cardQuizRoot').innerText(),/未答/);
  await page.locator('[data-cq-action=close-detail]').click();await page.locator('[data-cq-action=export]').waitFor();const downloadEvent=page.waitForEvent('download');await page.locator('[data-cq-action=export]').click();
  const download = await downloadEvent;
  assert.match(download.suggestedFilename(),/\.csv$/);
  assert.equal(await download.failure(),null);
  assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1));await page.keyboard.press('Tab');assert.ok(await page.evaluate(()=>document.activeElement!==document.body));
});

test('保存期间锁住完整题目草稿，延迟成功响应不吞掉后续输入',async t=>{
  const{page,fixture}=await setup(t);await page.locator('[data-cq-tab=bank]').click();await page.locator('[data-cq-action=edit-question]').click();
  const questionText=page.getByRole('textbox',{name:'题干',exact:true});
  await questionText.fill('已提交版本');let release;fixture.holdSave=new Promise(resolve=>release=resolve);const started=new Promise(resolve=>fixture.saveStarted=resolve);
  await page.locator('[data-cq-action=save-question]').click();await started;
  try{
    assert.equal(await page.locator('.cq-form input:not([disabled]),.cq-form textarea:not([disabled]),.cq-form select:not([disabled])').count(),0);
    await page.keyboard.type('保存途中新内容');assert.equal(await questionText.inputValue(),'已提交版本');
  }finally{release();}
  await page.locator('[data-cq-action=new-question]').waitFor();assert.equal(fixture.questions[0].text,'已提交版本');
});

test('重新载入失败保留错误和旧数据，不报成功',async t=>{
  const{page,fixture}=await setup(t);await page.locator('[data-cq-tab=bank]').click();await page.locator('[data-cq-action=edit-question]').waitFor();
  fixture.readError=true;await page.locator('[data-cq-action=reload]').click();await page.locator('.cq-feedback.cq-error').waitFor();
  assert.equal(await page.locator('.cq-feedback').innerText(),'隔离题库读取失败');assert.equal(await page.locator('.cq-feedback').getAttribute('role'),'alert');
  assert.match(await page.locator('#cardQuizRoot').innerText(),/已有题目/);
});

test('报告显示图题选项快照和准确的匿名分布及未答',async t=>{
  const{page,fixture}=await setup(t,390);const q=fixture.detail.session.questions[0];q.text='';q.imageId='image1';q.options=['图中方案甲','图中方案乙'];fixture.detail.report.questions[0].text='';
  await page.locator('[data-cq-tab=reports]').click();await page.locator('[data-cq-action=open-session]').click();await page.locator('.cq-round summary').waitFor();
  assert.equal(await page.locator('#cardQuizRoot img[src="/api/card-quiz/images/image1"]').count(),1);assert.match(await page.locator('#cardQuizRoot').innerText(),/图中方案甲/);
  await page.locator('.cq-round summary').click();
  const distribution=page.locator('[aria-label="本轮匿名选项分布"]');
  await distribution.waitFor();
  const rows=await distribution.locator('tbody tr').allTextContents();
  assert.deepEqual(rows,['A图中方案甲1100.0%','B图中方案乙00.0%','未答1']);
  assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1));
});

test('键盘连续调整题单顺序后焦点跟随移动题目',async t=>{
  const{page,fixture}=await setup(t,390);fixture.questions.push({...fixture.questions[0],id:'q2',text:'第二题'},{...fixture.questions[0],id:'q3',text:'第三题'});
  await page.locator('[data-cq-tab=decks]').click();await page.locator('[data-cq-action=new-deck]').click();await page.locator('[name=title]').fill('键盘题单');
  for(const id of ['q1','q2','q3'])await page.locator(`[data-deck-question=${id}]`).check();
  await page.locator('[data-cq-action=deck-up][data-index="2"]').focus();await page.keyboard.press('Enter');
  assert.deepEqual(await page.evaluate(()=>[document.activeElement.dataset.cqAction,document.activeElement.dataset.index]),['deck-up','1']);
  await page.keyboard.press('Enter');assert.deepEqual(await page.evaluate(()=>[document.activeElement.dataset.cqAction,document.activeElement.dataset.index]),['deck-down','0']);
  await page.locator('[data-cq-action=save-deck]').click();await page.locator('[data-cq-action=publish]').waitFor();assert.deepEqual(fixture.decks[0].questionIds,['q3','q1','q2']);
});

test('三种题型提供真实多选复选框，键盘选择按 ABCD 顺序保存，空标准答案保存 null',async t=>{
  const{page,fixture}=await setup(t,390);
  await page.locator('[data-cq-tab=bank]').click();await page.locator('[data-cq-action=new-question]').click();
  assert.deepEqual(await page.locator('[name=type] option').evaluateAll(nodes=>nodes.map(n=>n.value)),['single','boolean','multiple']);
  await page.getByRole('textbox',{name:'题干',exact:true}).fill('多选题');await page.locator('[name=type]').selectOption('multiple');
  const answers=page.locator('fieldset.cq-answer-set input[type=checkbox][name=answer]');assert.equal(await answers.count(),4);
  await answers.nth(2).focus();await page.keyboard.press('Space');await answers.nth(0).check();
  assert.equal(await answers.nth(2).isChecked(),true);assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1));
  await page.locator('[data-cq-action=save-question]').click();await page.locator('[data-cq-action=new-question]').waitFor();
  assert.equal(fixture.questions[1].type,'multiple');assert.equal(fixture.questions[1].answer,'AC');
  assert.match(await page.locator('[data-cq-tab=bank]').evaluate(el=>el.closest('#cardQuizRoot').innerText),/多选/);
  await page.locator('[data-cq-action=edit-question][data-id=q2]').click();
  assert.deepEqual(await page.locator('[name=answer]:checked').evaluateAll(nodes=>nodes.map(n=>n.value)),['A','C']);
  for(const value of ['A','C'])await page.locator(`[name=answer][value=${value}]`).uncheck();
  await page.locator('[data-cq-action=save-question]').click();await page.locator('[data-cq-action=new-question]').waitFor();
  assert.equal(fixture.questions[1].answer,null);
});

test('缩减选项保留有效多选答案，切换单选判断不留下非法组合，焦点随题型控件保留',async t=>{
  const{page,fixture}=await setup(t);Object.assign(fixture.questions[0],{type:'multiple',answer:'AD'});
  await page.locator('[data-cq-tab=bank]').click();await page.locator('[data-cq-action=edit-question]').click();
  assert.equal(await page.locator('[name=answer][type=checkbox]').count(),4);
  await page.locator('[name=count]').selectOption('2');
  assert.deepEqual(await page.locator('[name=answer]:checked').evaluateAll(nodes=>nodes.map(n=>n.value)),['A']);
  await page.locator('[name=answer][value=B]').check();await page.locator('[name=type]').selectOption('single');
  assert.equal(await page.locator('select[name=answer]').inputValue(),'');
  assert.equal(await page.evaluate(()=>document.activeElement.name),'type');
  await page.locator('[name=answer]').selectOption('B');await page.locator('[name=type]').selectOption('boolean');
  assert.equal(await page.locator('[name=count]').isDisabled(),true);
  assert.deepEqual(await page.locator('[name^=option-]').evaluateAll(nodes=>nodes.map(n=>n.value)),['正确','错误']);
  await page.locator('[data-cq-action=save-question]').click();await page.locator('[data-cq-action=new-question]').waitFor();
  assert.equal(fixture.questions[0].type,'boolean');assert.equal(fixture.questions[0].answer,'B');
});

test('多选报告区分完整空选择、未完成和未答，分布只统计完整作答，修订保存规范字符串',async t=>{
  const{page,fixture}=await setup(t,390),q=fixture.detail.session.questions[0],rq=fixture.detail.report.questions[0];
  Object.assign(q,{type:'multiple',answer:'AC'});rq.answer='AC';
  const all={A:false,B:false,C:false,D:false},students=[
    {studentName:'全对',option:'AC',choices:{...all,A:true,C:true},status:'correct'},
    {studentName:'少选',option:'A',choices:{...all,A:true},status:'wrong'},
    {studentName:'多选',option:'ABC',choices:{...all,A:true,B:true,C:true},status:'wrong'},
    {studentName:'全不选',option:'',choices:all,status:'wrong'},
    {studentName:'部分作答',option:'A',choices:{A:true,B:false},status:'incomplete'},
    {studentName:'完全未答',option:null,status:'unanswered'},
    {studentName:'免答学生',option:'A',choices:{A:true},status:'exempt'}
  ];
  fixture.detail.session.roster=students.map((s,i)=>({id:'s'+i,name:s.studentName,cardNumber:i+1}));
  Object.assign(rq.rounds[0],{students,correct:1,wrong:3,incomplete:1,unanswered:1,exempt:1,ungraded:0});
  await page.locator('[data-cq-tab=reports]').click();await page.locator('[data-cq-action=open-session]').click();await page.locator('.cq-round summary').click();
  const distribution=page.locator('[aria-label="本轮匿名组合分布"]');
  await distribution.waitFor();
  const rows=await distribution.locator('tbody tr').allTextContents();
  assert.deepEqual(rows,['A125.0%','ABC125.0%','AC125.0%','全不选125.0%']);
  assert.equal(await page.locator('.cq-combinations .cq-most').count(),4);
  assert.ok(await page.getByRole('region',{name:'本轮匿名组合分布'}).evaluate(node=>node.scrollWidth<=node.clientWidth+1));
  assert.match(await page.locator('.cq-round > .cq-note').innerText(), /未完成 1 · 未答 1 · 免答 1/);
  const text=await page.locator('.cq-round').innerText();assert.match(text,/参与 4\/6/);assert.match(text,/25\.0%/);
  const detailRows=await page.locator('[aria-label="本题作答明细"] tbody tr').allTextContents();
  assert.match(detailRows[3],/全不选.*全不选.*错误/);
  assert.match(detailRows[4],/A 选.*B 不选.*C 未答.*D 未答.*未完成/);
  assert.match(detailRows[5],/完全未答.*未答.*未答/);
  assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1));
  await page.locator('[data-cq-action=review-question]').click();
  assert.deepEqual(await page.locator('[name=answer]:checked').evaluateAll(nodes=>nodes.map(n=>n.value)),['A','C']);
  await page.locator('[name=answer][value=A]').uncheck();await page.locator('[name=answer][value=D]').check();
  await page.locator('[data-cq-action=save-review]').click();await page.locator('[data-cq-action=review-question]').waitFor();
  assert.equal(fixture.detail.session.questions[0].answer,'CD');
  assert.equal(fixture.writes.at(-1).body.questions[0].answer,'CD');
});

test('未设标准答案及练习多选的有效空选择仍计完成，部分作答不进入选项分布',async t=>{
  const{page,fixture}=await setup(t);const q=fixture.detail.session.questions[0],rq=fixture.detail.report.questions[0];
  Object.assign(q,{type:'multiple',options:['一','二'],answer:null});rq.answer=null;
  const students=[{studentName:'空选择',option:'',choices:{A:false,B:false},status:'practice'},{studentName:'未收齐',option:'A',choices:{A:true},status:'incomplete'}];
  rq.rounds=[{...rq.rounds[0],purpose:'practice',correct:0,wrong:0,ungraded:0,practice:1,incomplete:1,unanswered:0,combinationDistribution:{'':1},students}];
  await page.locator('[data-cq-tab=reports]').click();await page.locator('[data-cq-action=open-session]').click();await page.locator('.cq-round summary').click();
  const distribution=page.locator('[aria-label="本轮匿名组合分布"]');
  await distribution.waitFor();
  assert.match(await page.locator('.cq-round').innerText(),/参与 1\/2/);
  assert.deepEqual(await distribution.locator('tbody tr').allTextContents(),['全不选1100.0%']);
});

test('多选轮全员免答时，报告显示状态与个人明细', async t=>{
  const {page,fixture}=await setup(t);
  const {session,report}=fixture.detail;
  session.questions[0].type='multiple';
  const r=report.questions[0].rounds[0];
  Object.assign(r,{exempt:2,correct:0,unanswered:0,combinationDistribution:{},
    students:session.roster.map(s=>({studentName:s.name,option:null,status:'exempt'}))});
  await page.locator('[data-cq-tab=reports]').click();await page.locator('[data-cq-action=open-session]').click();
  await page.locator('.cq-round summary').click();
  await page.getByText('全员免答',{exact:true}).waitFor();
  assert.equal(await page.getByRole('region',{name:'本轮匿名组合分布'}).count(),0);
  assert.equal(await page.locator('[aria-label="本题作答明细"] tbody tr').count(),2);
});

test('新轮次只在 A、C 举卡也显示 AC，弃权和免答在组合外统计',async t=>{
  const {page,fixture}=await setup(t,390);
  const {session,report}=fixture.detail, q=session.questions[0], round=report.questions[0].rounds[0];
  Object.assign(q,{type:'multiple',options:[...'ABCD'],rounds:[{id:round.id,noCardPolicy:'abstain'}]});
  const students=[
    {studentName:'甲',option:'AC',choices:{A:true,C:true},status:'correct'},
    {studentName:'乙',option:'B',choices:{B:true},status:'wrong'},
    {studentName:'丙',option:null,status:'abstained'}, {studentName:'丁',option:null,status:'exempt'}
  ];
  session.roster=students.map((student,i)=>({id:'s'+i,name:student.studentName,cardNumber:i+1}));
  Object.assign(round,{students,abstained:1,exempt:1,correct:1,wrong:1,incomplete:0,unanswered:0});
  await page.locator('[data-cq-tab=reports]').click(); await page.locator('[data-cq-action=open-session]').click();
  await page.locator('.cq-round summary').focus(); await page.keyboard.press('Enter');
  const distribution=page.locator('.cq-combinations');
  await distribution.waitFor();
  assert.deepEqual(await distribution.locator('tbody tr').allTextContents(),['AC150.0%','B150.0%']);
  assert.match(await page.locator('.cq-round > .cq-note').innerText(),/参与 2\/3.*弃权 1 · 免答 1/);
  const rows=await page.locator('[aria-label="本题作答明细"] tbody tr').allTextContents();
  assert.deepEqual(rows,['甲AC正确','乙B错误','丙弃权弃权','丁—免答']);
  assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1));
});

test('通用卡报告按封存时的人数展示，后来举卡的号码不进早先的轮次',async t=>{
  const {page,fixture}=await setup(t,390);
  const {session,report}=fixture.detail, round=report.questions[0].rounds[0];
  session.attendanceMode='scanned';
  session.roster=[1,47].map(n=>({id:'card:session1:'+n,name:n+' 号卡',cardNumber:n}));
  session.questions[0].rounds=[{id:round.id,noCardPolicy:'abstain',participantCount:1}];
  Object.assign(round,{unanswered:0,abstained:0,students:[{studentId:session.roster[0].id,studentName:'1 号卡',option:'A',status:'correct'}]});
  await page.locator('[data-cq-tab=reports]').click();
  await page.locator('[data-cq-action=open-session]').click();
  await page.locator('.cq-round summary').press('Enter');
  assert.equal(await page.locator('.cq-round > .cq-note').innerText(),'本题已答 1 人 · 截至本轮已参与 1 人 · 已答正确率 100.0%');
  assert.deepEqual(await page.locator('[aria-label="本题作答明细"] tbody tr').allTextContents(),['1 号卡A正确']);
});

test('学生、知识点与本课汇总保留服务端未完成数，不混入错误或正确率',async t=>{
  const{page,fixture}=await setup(t,390),totals={samples:4,correct:1,wrong:3,incomplete:2,unanswered:1,exempt:0,ungraded:0,practice:0,accuracy:.25};
  fixture.detail.report.totals=totals;fixture.detail.report.students=[{studentName:'学生甲',...totals}];
  fixture.knowledge=[{subjectId:'math',tag:'集合',questionCount:1,answers:7,...totals}];
  await page.locator('[data-cq-tab=reports]').click();await page.locator('[data-cq-action=open-session]').waitFor();
  assert.deepEqual(await page.locator('[aria-label="学生统计"] tbody tr').first().locator('td').allTextContents(),['学生甲','4','1','3','2','1','0','0','0','0','25.0%']);
  assert.deepEqual(await page.locator('[aria-label="知识点样本与正确率"] tbody tr').first().locator('td').allTextContents(),['数学','集合','1','7','4','1','3','2','25.0%']);
  await page.locator('[data-cq-action=open-session]').click();
  const incomplete = page.locator('.cq-summary .wb-metric').filter({has:page.getByText('未完成',{exact:true})});
  assert.equal(await incomplete.locator('strong').innerText(),'2');
});

test('A4 黑框边长 170 mm，长班名和三位卡号各在一页内完整打印',async t=>{
  const{page,context,fixture}=await setup(t,390);
  fixture.cards.students=[{id:'s1',name:'很长的复姓学生姓名'.repeat(6),cardNumber:1},{id:'s2',name:'学生乙',cardNumber:157}];
  fixture.className='高一年级国际课程实验班'.repeat(8);
  const popup=await context.newPage();await popup.goto('http://127.0.0.1/card-quiz/print.html?classId=c1');
  await popup.locator('#prepare:not([disabled])').click();await popup.locator('#confirm-reset').click();await popup.locator('#print:not([disabled])').waitFor();
  assert.ok(await popup.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1));
  await popup.emulateMedia({media:'print'});
  const dimensions=await popup.locator('.card-sheet').evaluateAll(nodes=>nodes.map(sheet=>{
    const svg=sheet.querySelector('svg'),black=svg.querySelector('g[shape-rendering="crispEdges"]').getBBox(),box=sheet.getBoundingClientRect();
    return{blackMm:black.width/svg.viewBox.baseVal.width*svg.getBoundingClientRect().width*25.4/96,heightMm:box.height*25.4/96,overflow:sheet.scrollHeight-sheet.clientHeight,caption:sheet.innerText,labels:[...svg.querySelectorAll('text')].map(n=>n.textContent)};
  }));
  assert.equal(dimensions.length,2);
  for(const d of dimensions){
    assert.ok(Math.abs(d.blackMm-170)<0.1);
    assert.ok(Math.abs(d.heightMm-297)<0.1 && d.overflow<=1);
    assert.doesNotMatch(d.caption,/ice-v1|姓名|学生乙|很长的复姓学生/);
    for(const field of [fixture.className,'编号','卡号','密码','001234']) assert.ok(d.caption.includes(field),field);
    assert.match(d.caption,/朝上/);
    assert.deepEqual(d.labels,['A','B','C','D']);
  }
  const pdf=await popup.pdf({preferCSSPageSize:true});assert.equal([...pdf.toString('latin1').matchAll(/\/Type\s*\/Page\b/g)].length,2,'one A4 page per student');
  await popup.close();
});
