'use strict';
const assert=require('node:assert/strict');
const {test,before,after}=require('node:test');
const {chromium}=require('playwright');
const fs=require('node:fs');
const path=require('node:path');
const root=path.resolve(__dirname,'..','web_controller');
let browser;
before(async()=>{browser=await chromium.launch({channel:'msedge',headless:true});});
after(async()=>{await browser?.close();});
async function open(t,{native=true,width=1280,height=780,forcedColors='none',installed=false}={}){
  const context=await browser.newContext({viewport:{width,height},reducedMotion:'reduce',forcedColors});t.after(()=>context.close());
  const page=await context.newPage();const errors=[];page.on('pageerror',error=>errors.push(error.message));t.after(()=>assert.deepEqual(errors,[]));
  await context.route('**/*',route=>{
    const url=new URL(route.request().url());assert.equal(url.origin,'http://127.0.0.1');
    if(url.pathname.startsWith('/api/'))return route.fulfill({json:{className:'虚构验收班',classId:'fixture',records:[],terms:[],students:[],value:{terms:[],students:[]}}});
    const file=path.resolve(root,'.'+decodeURIComponent(url.pathname));assert.ok(file.startsWith(root+path.sep));
    return fs.existsSync(file)?route.fulfill({path:file}):route.fulfill({status:404});
  });
  if(native)await context.addInitScript(installed=>{
    window.ICeClassNativeHome=true;const listeners=[];window.__workshopCalls=[];window.__cardQuizCalls=0;window.__cancelVoiceCalls=0;
    window.__emit=data=>listeners.forEach(listener=>listener({data}));
    window.__plugin={installed,enabled:installed,version:installed?'1.0.1':null,running:false,starting:false,busy:false,ready:false,
      name:'视频展台',message:installed?'已启用，可以打开视频展台。':'导入本机插件包，开始课堂展示。'};
    window.chrome||={};window.chrome.webview={addEventListener(type,listener){if(type==='message')listeners.push(listener);},postMessage(message){
      if(message.type==='classroom-ready')return queueMicrotask(()=>window.__emit({type:'home-state',state:{className:'虚构验收班',deviceCaption:'隔离测试',connected:true,connectionText:'已连接',capabilities:{reading:true,plan:true,banban:true,workshop:true,cardQuiz:true},voice:{recording:false,sending:false}}}));
      if(!message.id)return;
      if(message.action==='card-quiz')window.__cardQuizCalls++;
      if(message.action==='cancel-voice')window.__cancelVoiceCalls++;
      if(message.action==='workshop'){
        const op=message.operation;window.__workshopCalls.push(op);
        if(window.__workshopError)return queueMicrotask(()=>window.__emit({type:'response',id:message.id,error:window.__workshopError}));
        if(op==='install'&&!window.__cancelInstall)Object.assign(window.__plugin,{installed:true,version:'1.0.0',message:'已安装，打开时自动启用。'});
        if(op==='enable')Object.assign(window.__plugin,{enabled:true,message:'已启用，可以打开视频展台。'});
        if(op==='open'){
          const finish=placed=>{
            if(placed)Object.assign(window.__plugin,{installed:true,enabled:true,preparing:false,busy:false,running:true,ready:true,message:'视频展台已打开。'});
            window.__emit({type:'response',id:message.id,value:{state:window.__plugin,placed}});
          };
          if(window.__deferOpen){window.__finishOpen=finish;return;}
          return queueMicrotask(()=>finish(true));
        }
        if(op==='cancel-open'&&!window.__dropOpenResult)window.__finishOpen(false);
        if(op==='stop')Object.assign(window.__plugin,{running:false,ready:false,message:'展示已停止。'});
        if(op==='disable')Object.assign(window.__plugin,{enabled:false,running:false,ready:false,message:'已禁用，展示已停止。'});
        if(op==='uninstall')Object.assign(window.__plugin,{installed:false,enabled:false,version:null,running:false,ready:false,message:'已卸载，展台配对和连接资料已保留。'});
        return queueMicrotask(()=>window.__emit({type:'response',id:message.id,value:window.__plugin}));
      }
      queueMicrotask(()=>window.__emit({type:'response',id:message.id,value:{classId:'fixture',className:'虚构验收班',records:[],value:{terms:[],students:[]}}}));
    }};
  },installed);
  await page.goto('http://127.0.0.1/homework/classroom/index.html');
  // The browser embed opens management only; exercise the no-bridge handler explicitly.
  if(native)await page.locator('[data-action="workshop"]').click();
  else await page.locator('[data-action="workshop"]').dispatchEvent('click');
  return page;
}

test('returning from the booth can reopen the workshop and safely leave an active recording',async t=>{
  const page=await open(t,{installed:true});
  const dialog=page.locator('#detail-dialog');
  const workshop=page.locator('#workshop-primary');
  await workshop.locator('.workshop-entry-hint').waitFor({state:'hidden'});
  await dialog.evaluate(element=>{
    const original=element.showModal.bind(element);
    element.showModal=()=>{if(element.open)throw new DOMException('already open','InvalidStateError');original();};
  });
  await page.evaluate(()=>window.__emit({type:'open-workshop'}));
  await page.waitForFunction(()=>window.__workshopCalls.filter(operation=>operation==='status').length===2);
  await workshop.locator('.workshop-entry-hint').waitFor({state:'hidden'});
  await dialog.locator('[data-action="close-detail"]').click();
  await page.locator('[data-action="voice"]').click();
  await page.evaluate(()=>window.__emit({type:'voice-state',state:{recording:true,sending:false,duration:'00:01'}}));
  await page.locator('[data-action="voice-toggle"]').filter({hasText:'结束并发送'}).waitFor();
  await page.evaluate(()=>window.__emit({type:'open-workshop'}));
  await workshop.waitFor();
  await workshop.locator('.workshop-entry-hint').waitFor({state:'hidden'});
  assert.equal(await page.evaluate(()=>window.__cancelVoiceCalls),1);
});
for(const width of [1280,720,523,390,320])test(`Illustrated workshop entries and keyboard at ${width}px`,async t=>{
  const page=await open(t,{width,installed:true});
  const booth=page.getByRole('button',{name:'打开视频展台',exact:true});
  const cardQuiz=page.getByRole('button',{name:'打开纸卡答题',exact:true});
  const artwork=await page.locator('.workshop-entry img').evaluateAll(async images=>{
    await Promise.all(images.map(image=>image.decode()));
    return images.map(image=>[image.naturalWidth,image.naturalHeight,image.alt]);
  });
  assert.deepEqual(artwork,[[480,320,''],[480,320,'']]);
  await page.locator('#workshop-entry-hint').waitFor({state:'hidden'});
  assert.equal(await page.locator('#workshop-status').textContent(),'');
  assert.equal((await booth.innerText()).trim(),'视频展台');
  assert.equal((await cardQuiz.innerText()).trim(),'纸卡答题');
  assert.equal(await page.locator('#workshop-version').count(),0);
  const boothRect=await booth.boundingBox();
  const quizRect=await cardQuiz.boundingBox();
  const boothImage=await booth.locator('img').boundingBox();
  const quizImage=await cardQuiz.locator('img').boundingBox();
  const boothTitle=await booth.locator('.workshop-entry-title').boundingBox();
  const quizTitle=await cardQuiz.locator('.workshop-entry-title').boundingBox();
  const divider=await page.locator('.workshop-entries').evaluate(entries=>{
    const style=getComputedStyle(entries,'::before');
    return {display:style.display,width:style.borderInlineStartWidth,pointerEvents:style.pointerEvents};
  });
  assert.equal(boothRect.width,quizRect.width);
  assert.equal(boothImage.width,quizImage.width);
  assert.ok([boothRect,quizRect].every(rect=>rect.x>=0&&rect.x+rect.width<=width&&rect.height>=44));
  if(width===320){
    assert.equal(divider.display,'none');
    assert.equal(boothRect.x,quizRect.x);
    assert.ok(quizRect.y>=boothRect.y+boothRect.height);
    assert.ok(boothTitle.x>boothImage.x+boothImage.width);
    assert.equal(boothTitle.x,quizTitle.x);
  }else{
    assert.deepEqual(divider,{display:'block',width:'1px',pointerEvents:'none'});
    assert.equal(boothRect.y,quizRect.y);
    assert.equal(boothRect.height,quizRect.height);
    assert.ok(quizRect.x>=boothRect.x+boothRect.width);
    assert.equal(boothTitle.y,quizTitle.y);
    assert.equal(boothTitle.x,boothImage.x);
    assert.ok(boothTitle.y+boothTitle.height<=boothImage.y);
  }
  assert.ok(await page.locator('#detail-dialog').evaluate(dialog=>dialog.scrollWidth<=dialog.clientWidth));
  await page.getByRole('button',{name:'关闭弹窗'}).focus();
  await page.keyboard.press('Tab');
  assert.equal(await booth.evaluate(button=>document.activeElement===button&&getComputedStyle(button).outlineStyle==='solid'),true);
  await page.evaluate(()=>window.__deferOpen=true);
  await page.keyboard.press('Enter');
  assert.deepEqual(await page.evaluate(()=>window.__workshopCalls),['status','open']);
  assert.equal(await page.locator('#detail-dialog').evaluate(dialog=>dialog.open),true);
  assert.equal(await page.locator('#workshop-entry-hint').textContent(),'打开中…');
  await page.evaluate(()=>{window.__finishOpen(false);window.__deferOpen=false;});
  assert.equal(await booth.evaluate(button=>document.activeElement===button),true);
  await page.keyboard.press('Tab');
  await page.keyboard.press('Enter');
  assert.equal(await page.evaluate(()=>window.__cardQuizCalls),1);
  await cardQuiz.locator('img').click();
  assert.equal(await page.evaluate(()=>window.__cardQuizCalls),2);
  await cardQuiz.locator('.workshop-entry-title').click();
  assert.equal(await page.evaluate(()=>window.__cardQuizCalls),3);
  await booth.locator('img').click();
  assert.deepEqual(await page.evaluate(()=>window.__workshopCalls),['status','open','open']);
  assert.equal(await page.locator('#detail-dialog').evaluate(dialog=>dialog.open),false);
});
test('A lost opening reply does not lock the next opening or close its dialog',async t=>{
  const page=await open(t,{installed:true});
  const button=page.locator('#workshop-primary');
  await page.evaluate(()=>{window.__deferOpen=true;window.__dropOpenResult=true;});
  await button.click();
  await page.waitForFunction(()=>window.__finishOpen);
  await page.evaluate(()=>{window.__late=window.__finishOpen;});
  await page.keyboard.press('Escape');
  await page.waitForFunction(()=>window.__workshopCalls.includes('cancel-open'));
  await page.locator('[data-action="workshop"]').click();
  await button.click();
  await page.waitForFunction(()=>window.__workshopCalls.filter(x=>x==='open').length===2);
  await page.evaluate(()=>window.__late(true));
  assert.equal(await page.locator('#detail-dialog').evaluate(node=>node.open),true);
  await page.evaluate(()=>window.__finishOpen(true));
  await page.locator('#detail-dialog').waitFor({state:'hidden'});
});

test('A single open waits for bundled preparation, ignores repeat taps and cancels on Escape',async t=>{
  const page=await open(t);
  const dialog=page.locator('#detail-dialog'),booth=page.locator('#workshop-primary');
  await booth.getByText('视频展台').waitFor();
  await page.clock.install();
  await page.evaluate(()=>{
    window.__deferOpen=true;
    window.__emit({type:'workshop-state',state:{...window.__plugin,preparing:true,busy:true}});
  });
  assert.equal(await booth.getAttribute('aria-label'),'打开视频展台');
  await booth.focus();
  await page.keyboard.press('Enter');
  await page.keyboard.press('Enter');
  await page.clock.runFor(31000);
  assert.equal(await dialog.isVisible(),true);
  assert.deepEqual(await page.evaluate(()=>window.__workshopCalls),['status','open']);
  await page.keyboard.press('Escape');
  await page.waitForFunction(()=>window.__workshopCalls.includes('cancel-open'));
  await page.evaluate(()=>window.__emit({type:'open-workshop'}));
  await page.evaluate(()=>window.__emit({type:'workshop-state',state:{...window.__plugin,preparing:true,busy:true}}));
  await booth.click();
  await page.evaluate(()=>window.__finishOpen(true));
  assert.equal(await dialog.isVisible(),false);
  assert.deepEqual(await page.evaluate(()=>window.__workshopCalls),['status','open','cancel-open','status','open']);
});
test('A disabled booth opens directly and an unsuccessful open remains focused for retry',async t=>{
  const page=await open(t,{installed:true});
  const booth=page.locator('#workshop-primary');
  await page.evaluate(()=>{
    window.__plugin.enabled=false;
    window.__emit({type:'workshop-state',state:window.__plugin});
    window.__workshopError='文件被占用，请重试。';
  });
  assert.equal(await booth.getAttribute('aria-label'),'打开视频展台');
  await booth.click();
  await page.locator('#workshop-status').filter({hasText:'文件被占用'}).waitFor();
  assert.equal(await booth.evaluate(button=>document.activeElement===button),true);
  await page.evaluate(()=>window.__workshopError='');
  await page.keyboard.press('Enter');
  assert.equal(await page.locator('#detail-dialog').isVisible(),false);
  assert.deepEqual(await page.evaluate(()=>window.__workshopCalls),['status','open','open']);
});
test('Bundled preparation failures retry without requesting a file',async t=>{
  const page=await open(t);
  await page.evaluate(()=>window.__emit({type:'workshop-state',state:{...window.__plugin,retryPreparation:true,needsAttention:true,message:'请重试'}}));
  await page.locator('#workshop-primary').click();
  assert.deepEqual(await page.evaluate(()=>window.__workshopCalls),['status','open']);
});
test('Only successful workshop imports open automatically; management retains separate actions',async t=>{
  const page=await open(t,{width:390});
  const install=page.getByRole('button',{name:'安装视频展台',exact:true});
  const hint=page.locator('#workshop-entry-hint');
  await hint.filter({hasText:'安装'}).waitFor();
  await page.evaluate(()=>window.__cancelInstall=true);
  await install.click();
  assert.deepEqual(await page.evaluate(()=>window.__workshopCalls),['status','install']);
  await page.evaluate(()=>window.__cancelInstall=false);
  await install.focus();
  await page.keyboard.press('Enter');
  await page.locator('#detail-dialog').waitFor({state:'hidden'});
  await page.locator('[data-action="settings"]').click();
  const management=page.locator('summary').filter({hasText:'视频展台管理'});
  assert.equal(await page.locator('#workshop-panel').evaluate(details=>details.open),false);
  await management.focus();
  await page.keyboard.press('Enter');
  await page.getByRole('button',{name:'停止并关闭展台',exact:true}).click();
  assert.match(await page.locator('#workshop-version').textContent(),/1\.0\.0/);
  await page.getByRole('button',{name:'禁用并停止',exact:true}).click();
  await page.getByRole('button',{name:'卸载并停止',exact:true}).click();
  await install.waitFor();
  assert.match(await page.locator('#workshop-status').textContent(),/资料已保留/);
  await install.click();
  await page.getByRole('button',{name:'启用视频展台',exact:true}).click();
  assert.deepEqual(await page.evaluate(()=>window.__workshopCalls),['status','install','install','open','status','stop','disable','uninstall','install','enable']);
});
test('Browser clearly explains native installation in a narrow window',async t=>{
  const page=await open(t,{native:false,width:320});
  assert.deepEqual(await page.locator('.workshop-entry-hint').allTextContents(),['需使用 Windows 教室端','需使用 Windows 教室端']);
  assert.ok(await page.locator('#detail-dialog').evaluate(dialog=>dialog.scrollWidth<=dialog.clientWidth));
  assert.equal(await page.locator('#workshop-actions button').count(),0);
  assert.equal(await page.getByRole('button',{name:'打开纸卡答题',exact:true}).count(),0);
});
test('A short workshop window can scroll to plugin feedback',async t=>{
  const page=await open(t,{width:320,height:260,installed:true});
  await page.evaluate(()=>window.__emit({type:'workshop-state',state:{...window.__plugin,
    needsAttention:true,message:'视频展台连接中断，请检查摄像头连接及权限，再重新打开视频展台。'}}));
  const content=page.locator('#detail-dialog .detail-content');
  const status=page.locator('#workshop-status');
  assert.match(await status.textContent(),/连接中断/);
  assert.ok(await content.evaluate(panel=>panel.scrollHeight>panel.clientHeight));
  await status.scrollIntoViewIfNeeded();
  const panel=await content.boundingBox();
  const feedback=await status.boundingBox();
  assert.ok(feedback.y>=panel.y&&feedback.y+feedback.height<=panel.y+panel.height);
});
test('Error, high contrast and untrusted text remain readable',async t=>{
  const page=await open(t,{forcedColors:'active'});
  await page.evaluate(()=>window.__workshopError='插件包架构不适用于本机，请选择 win-x64 视频展台包。');
  await page.getByRole('button',{name:'安装视频展台',exact:true}).click();
  await page.locator('#workshop-status').filter({hasText:'架构不适用'}).waitFor();
  assert.equal(await page.getByRole('button',{name:'安装视频展台',exact:true}).isEnabled(),true);
  await page.evaluate(()=>window.__emit({type:'workshop-state',state:{...window.__plugin,needsAttention:true,
    message:'<img src=x onerror=alert(1)>'}}));
  assert.equal(await page.locator('#workshop-status img').count(),0);
  assert.match(await page.locator('#workshop-status').textContent(),/<img/);
});
test('The booth card shows startup and allows retry after an asynchronous issue',async t=>{
  const page=await open(t,{installed:true});
  const booth=page.locator('#workshop-primary');
  await page.evaluate(()=>window.__emit({type:'workshop-state',state:{...window.__plugin,
    starting:true,message:'正在打开视频展台…'}}));
  const hint=page.locator('#workshop-entry-hint');
  assert.equal(await hint.isVisible(),true);
  assert.equal(await hint.textContent(),'打开中…');
  assert.equal(await booth.isEnabled(),false);
  await booth.focus();
  await page.keyboard.press('Enter');
  assert.deepEqual(await page.evaluate(()=>window.__workshopCalls),['status']);
  await page.evaluate(()=>window.__emit({type:'workshop-state',state:{...window.__plugin,
    needsAttention:true,message:'视频展台连接中断，请重新打开。'}}));
  assert.match(await page.locator('#workshop-status').textContent(),/连接中断/);
  assert.equal(await hint.isVisible(),false);
  assert.equal(await booth.isEnabled(),true);
});
