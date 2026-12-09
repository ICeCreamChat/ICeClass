(function(root,factory){if(typeof module==='object'&&module.exports)module.exports=factory(require('./model.js'));else root.CardQuizJournal=factory(root.CardQuizModel);})(globalThis,function(Model){
  'use strict';
  const clone=value=>JSON.parse(JSON.stringify(value));
  function canonical(value){
    if(value===null||typeof value!=='object')return JSON.stringify(value);
    if(Array.isArray(value))return'['+value.map(canonical).join(',')+']';
    return'{'+Object.keys(value).filter(k=>value[k]!==undefined).sort().map(k=>JSON.stringify(k)+':'+canonical(value[k])).join(',')+'}';
  }
  function create(session){return{session:clone(session),events:[],receipts:{},syncedSeq:0,reviewError:null};}
  class Controller{
    constructor(journal,persist){this.journal=clone(journal);this.persist=persist;this.queue=Promise.resolve();this.pending=null;}
    get session(){return this.journal.session;}
    updateSync(syncedSeq,reviewError){
      const journal=this.journal;
      if(!Number.isSafeInteger(syncedSeq)||syncedSeq<journal.syncedSeq||syncedSeq>journal.session.seq||
          (syncedSeq===journal.syncedSeq&&reviewError===journal.reviewError))return false;
      this.journal={...journal,syncedSeq,reviewError};return true;
    }
    dispatch(command){
      const captured=clone(command),operation=this.queue.then(()=>this.process(captured));
      this.queue=operation.catch(()=>{});return operation;
    }
    async process(command){
      const fingerprint=canonical(command),receipts=this.journal.receipts;
      const previous=Object.hasOwn(receipts,command.id)&&receipts[command.id];
      if(previous){
        let stored;try{stored=canonical(JSON.parse(previous.fingerprint));}catch{}
        if(stored!==fingerprint)throw new Error('请求编号已用于不同内容，请重新操作。');return clone(previous.result);
      }
      if(this.pending){
        if(this.pending.id!==command.id)throw new Error('保存尚未确认，请先重试原请求或重新打开核对本机记录。');
        if(this.pending.fingerprint!==fingerprint)throw new Error('请求编号已用于不同内容，请重新操作。');
      }else{
        if(new TextEncoder().encode(canonical(command.payload||{})).byteLength>64*1024)
          throw new Error('题干、选项和知识点的合计内容超过 64 KiB，请缩短后再保存。');
        const at=Date.now(),session=Model.apply(this.session,command,at);
        const event={seq:session.seq,id:command.id,action:command.action,at,payload:command.payload||{},questionId:command.questionId||null,roundId:command.roundId||null,generation:command.generation,sourceId:command.sourceId};
        // The board chooses the rule when it opens the round, including for an older phone command.
        if (command.action === 'start_round') event.noCardPolicy = Model.activeRound(session).noCardPolicy;
        const result={seq:session.seq,state:Model.publicState(session),status:'confirmed'};
        const journal={...this.journal,session,events:[...this.journal.events,event],receipts:{...receipts,[command.id]:{fingerprint,result}}};
        // A rejected bridge reply can follow a successful durable write. Never recompute this proposal.
        this.pending={id:command.id,fingerprint,journal,result};
      }
      // The WebView bridge serializes the proposal and gives us a separate acknowledgement.
      const pending=this.pending,before=this.journal,persisted=await this.persist(pending.journal);
      if(!persisted||typeof persisted!=='object'||Array.isArray(persisted))throw new Error('保存回执缺失，请重新打开核对本机记录。');
      const receipt=persisted.receipts?.[command.id];
      if(receipt?.fingerprint!==fingerprint||canonical(receipt.result)!==canonical(pending.result)||
          persisted.session?.id!==pending.journal.session.id||persisted.session.seq!==pending.result.seq)
        throw new Error('保存回执与请求不匹配，请重新打开核对本机记录。');
      const latest=this.journal;
      this.journal={...pending.journal,syncedSeq:latest.syncedSeq,reviewError:latest.reviewError};
      if(latest===before||persisted.syncedSeq>latest.syncedSeq)this.updateSync(persisted.syncedSeq,persisted.reviewError);
      this.pending=null;return clone(pending.result);
    }
  }
  return{create,Controller,canonical};
});
