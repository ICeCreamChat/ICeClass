'use strict';
const {test}=require('node:test');
const assert=require('node:assert/strict');
const {readFileSync}=require('node:fs');
const path=require('node:path');
const vm=require('node:vm');
const code=name=>readFileSync(path.join(__dirname,'../web_controller/card-quiz',name),'utf8');

test('圆盘取景收起或离开后不再查询本机轨道，重新展开时读取当前相机',()=>{
  const window={}, frames=[];
  let reads=0;
  const scanner={stream:{getVideoTracks(){reads++;return ['camera-'+reads];}}};
  const liveVideo={set:(key,track)=>frames.push([key,track])};
  vm.runInNewContext(code('classroom-preview.js'),{window});
  const lens=window.CardQuizClassroomPreview({scanner,liveVideo});
  lens.display({key:'first'});
  for(let i=0;i<100;i++)lens.display({key:'first',folded:true});
  lens.display(null);
  assert.equal(reads,1);
  assert.deepEqual(frames.at(-1),[null,null]);
  lens.display({key:'second'});
  assert.deepEqual(frames.at(-1),['second','camera-2']);
});

function videoBridge(delay,{lost=0,late=0,duplicate=false,bufferAvailable=true}={}){
  let now=0,pixel=0,serial=0,renderer;
  const listeners={},tasks=[],visible=[],draws=[],fills=[],buffersByRun=new Map(),releases=new Set();
  const bridge={
    addEventListener:(type,fn)=>{listeners[type]=fn;},
    releaseBuffer:buffer=>{assert.ok(!releases.has(buffer));releases.add(buffer);},
    postMessage(message){
      if(message.type==='preview-buffer'){
        const buffers=Array.from({length:3},()=>new ArrayBuffer(640*360*4));
        buffersByRun.set(message.id,buffers);
        if(bufferAvailable)buffers.forEach((buffer,slot)=>listeners.sharedbufferreceived({
          getBuffer:()=>buffer,additionalData:{...message,slot}
        }));
      }else if(message.type==='preview-pixels'){
        const buffer=buffersByRun.get(message.id)[message.slot??0];
        const at=now,expected=pixel,consumed={...message,type:'preview-consumed'};
        tasks.push({at:at+delay,run:()=>{
          // The UI reads at the end of the delay. Each posted slot must stay immutable until then.
          assert.equal(new Uint8Array(buffer)[0],expected,'native must read the announced frame');
          visible.push({id:message.id,at:now,expected});
          if(lost>0){lost--;if(late)tasks.push({at:now+late,run:()=>renderer.acknowledge(consumed)});}
          else {
            renderer.acknowledge(consumed);
            if(duplicate){duplicate=false;tasks.push({at:now+44,run:()=>renderer.acknowledge(consumed)});}
          }
        }});
      }else if(message.type==='preview-frame')visible.push({at:now});
    }
  };
  const canvas={getContext:()=>({fillRect(...args){fills.push(args);},drawImage(source,...args){draws.push(args);},getImageData:()=>({data:[++pixel]})}),
    toDataURL:()=> 'data:image/jpeg;base64,x'};
  const window={};
  vm.runInNewContext(code('classroom-video.js'),{window,performance:{now:()=>now},
    document:{createElement:type=>type==='canvas'?canvas:{play:()=>new Promise(()=>{}),pause(){}}},
    MediaStream:class{},crypto:{randomUUID:()=>String(++serial)},clearInterval});
  renderer=new window.CardQuizClassroomVideo(bridge);
  const set=key=>renderer.set(key,{readyState:'live'});
  const step=(at,{time=at,width=1280,height=720}={})=>{
    now=at;
    const queued=tasks.splice(0);
    for(const task of queued)if(task.at<=now)task.run();else tasks.push(task);
    renderer.draw(renderer.run,{},width,height,time);
  };
  return {renderer,set,step,visible,draws,fills,releases,buffersByRun};
}

test('取景时间戳回退后立即恢复，重复帧不发送，只有留边画面填底色',()=>{
  const video=videoBridge(0);
  video.set('board');
  video.step(0,{time:16000});
  video.step(45,{time:15});
  video.step(90,{time:15});
  video.step(97,{time:57,width:720,height:1280});
  assert.equal(video.draws.length,3);
  assert.deepEqual(video.draws.slice(0,2),[[0,0,640,360],[0,0,640,360]]);
  assert.deepEqual(video.fills,[[0,0,640,360]]);
  assert.deepEqual(video.draws[2],[218.75,0,202.5,360]);
});

test('60 fps 来源取景限到约 24 fps，30 fps 来源不降为隔帧的 15 fps',()=>{
  for(const fps of [30,60]){
    const video=videoBridge(0);
    video.set('board');
    for(let i=0;i<fps*4;i++)video.step(i*1000/fps);
    assert.ok(video.draws.length>=94 && video.draws.length<=96,`${fps} fps source produced ${video.draws.length} draws in four seconds`);
    assert.equal(video.fills.length,0);
  }
});

test('23 帧每秒的取景不再因 45 或 80 毫秒的原生确认而隔帧丢失',()=>{
  for(const delay of [45,80]){
    const video=videoBridge(delay,{duplicate:true});
    video.set('phone');
    for(let at=0;at<2000;at+=44)video.step(at);
    assert.ok(video.visible.length>=43,`${delay} ms: ${video.visible.length} frames in 2 seconds`);
    assert.equal(video.buffersByRun.size,1);
  }
});

test('丢失全部在途确认可恢复，迟到确认不能释放新取景正在使用的帧',()=>{
  const video=videoBridge(80,{lost:3,late:1300});
  video.set('phone');
  for(let at=0;at<=2000;at+=40)video.step(at);
  assert.ok(video.buffersByRun.size>=2);
  assert.ok(video.visible.length>=22);
  const after=video.visible.length;
  video.set('board');
  const board=video.renderer.run.id;
  for(let at=2040;at<=2600;at+=40)video.step(at);
  assert.ok(video.visible.slice(after).filter(frame=>frame.id===board).length>=12);
  assert.equal(video.releases.size,6);
});

test('缺少共享缓冲时超时改用 JPEG，收起后释放当前取景',()=>{
  const video=videoBridge(0,{bufferAvailable:false});
  video.set('board');
  for(let at=0;at<=2000;at+=40)video.step(at);
  assert.ok(video.visible.length>=5);
  video.renderer.stop();
  assert.equal(video.renderer.run,null);
});

test('WebRTC 短暂 disconnected 恢复原连接，持续断开或 failed 则关闭',()=>{
  let time=0,serial=0,closed=0;
  const timers=new Map(),window={};
  class PeerConnection{
    state(value){this.connectionState=value;this.onconnectionstatechange();}
    close(){this.state('closed');}
  }
  vm.runInNewContext(code('camera-preview.js'),{window,RTCPeerConnection:PeerConnection,
    setTimeout:(fn,delay)=>{timers.set(++serial,{at:time+delay,fn});return serial;},clearTimeout:id=>timers.delete(id)});
  const peer=()=>new window.CardQuizPreview.Peer('test',{onClose:()=>closed++});
  const step=delta=>{time+=delta;for(const [id,timer] of timers)if(timer.at<=time){timers.delete(id);timer.fn();}};
  const recovering=peer();
  recovering.pc.state('disconnected');step(7000);
  assert.equal(closed,0);
  recovering.pc.state('connected');step(10000);
  assert.equal(closed,0);
  recovering.pc.state('disconnected');step(10000);
  assert.equal(closed,1);
  peer().pc.state('failed');
  assert.equal(closed,2);
});

function iceGathering({servers=[],gatherAll=false,initial=[]}={}) {
  let now=0,serial=0;
  const timers=new Map(),window={};
  class PeerConnection extends EventTarget {
    iceGatheringState='gathering';
    createDataChannel(){return {label:'banban-preview',close(){}};}
    async createOffer(){return {type:'offer',sdp:'v=0\r\n'};}
    async setLocalDescription(offer){this.localDescription={...offer,sdp:offer.sdp+initial.join('')};}
    candidate(address,type='host'){
      const candidate=`candidate:1 1 udp 2122260223 ${address} 5000 typ ${type}`;
      this.localDescription.sdp+=`a=${candidate}\r\n`;
      this.dispatchEvent(Object.assign(new Event('icecandidate'),{candidate:{candidate}}));
    }
    complete(){this.iceGatheringState='complete';this.dispatchEvent(new Event('icegatheringstatechange'));}
    close(){}
  }
  vm.runInNewContext(code('camera-preview.js'),{window,URL,RTCPeerConnection:PeerConnection,
    setTimeout:(fn,delay)=>{timers.set(++serial,{at:now+delay,fn});return serial;},clearTimeout:id=>timers.delete(id)});
  const peer=new window.CardQuizPreview.Peer('test',{onClose(){},gatherAll},servers);
  const advance=ms=>{
    now+=ms;
    for(const [id,timer] of [...timers].sort((a,b)=>a[1].at-b[1].at))
      if(timer.at<=now && timers.delete(id))timer.fn();
  };
  return {peer,timers,advance};
}

test('无 TURN 忽略回环和非 host 候选，mDNS 首个直连地址启动 400 ms 宽限',async()=>{
  const {peer,timers,advance}=iceGathering(), offer=peer.describe('offer');
  await new Promise(setImmediate);
  for(const address of ['127.2.3.4','0:0:0:0:0:0:0:1','::ffff:127.0.0.1','0.0.0.0','::','localhost'])peer.pc.candidate(address);
  peer.pc.candidate('10.1.2.3','srflx');
  assert.equal(timers.size,1,'仅保留全量收集的超时');
  advance(500);
  peer.pc.candidate('camera-test.local');
  advance(350);
  peer.pc.candidate('192.168.1.2');
  advance(49);
  assert.equal(timers.size,2);
  advance(1);
  assert.match(await offer,/camera-test\.local[\s\S]*192\.168\.1\.2/);
  assert.equal(timers.size,0);
});

test('已出现的 LAN 候选可启动宽限，TURN 等待 relay，重试走完整收集并且关闭可取消',async()=>{
  const startup=iceGathering({servers:[{urls:'stun:isolated.test'}],initial:['a=candidate:1 1 udp 1 2001:db8::1 5 typ host\r\n']});
  const lanOffer=startup.peer.describe('offer');
  await new Promise(setImmediate);
  assert.equal(startup.timers.size,2);
  startup.advance(400);
  assert.match(await lanOffer,/2001:db8::1/);

  const turn=iceGathering({servers:[{urls:['stun:isolated.test','turns:isolated.test']}]});
  const turnOffer=turn.peer.describe('offer');
  await new Promise(setImmediate);
  turn.peer.pc.candidate('10.0.0.2'); turn.advance(500);
  assert.equal(turn.timers.size,1);
  turn.peer.pc.candidate('192.0.2.1','relay'); turn.advance(249);
  assert.equal(turn.timers.size,2);
  turn.advance(1);
  assert.match(await turnOffer,/typ relay/);

  const full=iceGathering({gatherAll:true}), fullOffer=full.peer.describe('offer');
  await new Promise(setImmediate);
  full.peer.pc.candidate('192.168.1.2'); full.advance(2999);
  assert.equal(full.timers.size,1);
  full.peer.pc.complete();
  assert.match(await fullOffer,/typ host/);
  assert.equal(full.timers.size,0);

  const cancelled=iceGathering(), stopped=cancelled.peer.describe('offer');
  await new Promise(setImmediate);
  cancelled.peer.pc.candidate('192.168.1.3');
  cancelled.peer.close();
  await assert.rejects(stopped,/连接已结束/);
  cancelled.peer.pc.candidate('192.168.1.4');
  assert.equal(cancelled.timers.size,0);
});
