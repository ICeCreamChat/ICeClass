'use strict';
const {test} = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const Model = require('../web_controller/card-quiz/model.js');
const window = {CardQuizModel:Model, ICeClassEscapeHtml:require('../web_controller/assets/html-escape.js')};
vm.runInNewContext(fs.readFileSync(path.join(__dirname,'../web_controller/card-quiz/classroom-results.js'),'utf8'), {window});
const {cardState, pendingNumbers, companionRecord, officialCounts, summaryRows, tally, createDistribution} = window.CardQuizResults;

function lesson(mode = 'assigned') {
  const students = [7,2,11].map(cardNumber => ({id:'id'+cardNumber, name:'内部姓名'+cardNumber, cardNumber}));
  let s = Model.createSession({classId:'lesson',deviceId:'board',students}, 'math', 1, mode);
  return (action, payload) => {
    s = Model.apply(s, {id:'command'+s.seq, sessionId:s.id, questionId:s.currentQuestionId,
      roundId:s.currentRoundId, sourceId:s.sourceId, generation:s.generation, action, payload}, 2+s.seq);
    return s;
  };
}

test('多选换项、免答和封存时，卡号核对与待收提示一致，旧轮次保留未完成和未答', () => {
  const send = lesson();
  send('add_question',{type:'multiple'});
  send('start_round');
  send('set_exempt',{studentId:'id11',exempt:true});
  const s = send('answer',{cardNumber:7, option:'B', targetOption:'A'});
  const q = Model.activeQuestion(s), r = Model.activeRound(s), exempt = new Set(r.exempt);
  assert.deepEqual(pendingNumbers(s,q,r,exempt),[2]);
  assert.equal(cardState(q,r,'id7',exempt),'received');
  const next = send('set_multi_option',{option:'B'});
  assert.deepEqual(pendingNumbers(next,Model.activeQuestion(next),Model.activeRound(next),exempt),[2,7]);
  const closed = send('end_round'), sealed = Model.activeRound(closed);
  const states = round => closed.roster.map(({id}) => cardState(q,round,id,exempt));
  assert.deepEqual(states(sealed),['received','abstained','exempt']);
  assert.match(summaryRows(closed),/已答 1 \/ 2 人 · 弃权 1 人/);
  const legacy = structuredClone(closed);
  delete Model.activeRound(legacy).noCardPolicy;
  assert.deepEqual(states(Model.activeRound(legacy)),['partial','unanswered','exempt']);
  assert.match(summaryRows(legacy),/未完成 1 人 · 未答 1 人/);
});

test('随发随扫只看正式封存的应答范围，后来的练习与新卡不改写课堂汇总', () => {
  const send = lesson('scanned');
  send('add_question',{type:'boolean', answer:'A'});
  send('start_round');
  send('answer',{cardNumber:7,option:'A'});
  send('end_round');
  send('start_round',{practice:true});
  send('answer',{cardNumber:91,option:'B'});
  send('end_round');
  const s = send('add_question',{type:'single'});
  const [first, second] = s.questions;
  const counts = officialCounts(s,first), record = companionRecord(s,first);
  assert.equal(tally(counts),'1 人');
  assert.deepEqual([record.expected,record.participantCount,record.received,record.abstained],[1,1,1,0]);
  assert.equal(record.bars[0].count,1);
  assert.equal(companionRecord(s,second).bars,null);
  const html = summaryRows(s);
  assert.match(html,/已答正确 1 \/ 1 人/);
  assert.match(html,/无正式收答/);
  assert.doesNotMatch(html,/91 号卡|内部姓名|card:/);
});

test('零人、免答和弃权使用不同提示，独立窗口与圆盘互不影响', () => {
  const q = {type:'single'}, empty = {received:0,expected:0,distribution:{A:0,B:0}};
  const disc = createDistribution({},true), board = createDistribution({},false);
  assert.match(disc.distributionRows(q,{...empty,participantCount:0}),/本轮未收到卡/);
  assert.match(disc.distributionRows(q,empty),/全员免答/);
  assert.match(disc.distributionRows(q,{...empty,expected:2,abstained:2}),/弃权 2 人/);
  assert.match(board.distributionRows(q,empty),/A · 0 人 · 暂无作答/);
});

test('分页分布按整题最高人数标记并列，换页和轮次变化刷新，重复轮询不重画', () => {
  const writes = [];
  const {paintDistribution,distributionRows} = createDistribution({set innerHTML(value) { writes.push(value); }},true);
  const q = {type:'multiple'}, counts = {received:6,expected:6,distribution:{A:2,B:2,C:2}};
  const page = [{label:'A',count:2}];
  assert.equal(distributionRows(q,counts).match(/人数最多/g).length,3);
  paintDistribution(q,counts,page);
  paintDistribution(q,counts,page);
  assert.equal(writes.length,1);
  assert.match(writes[0],/人数最多/);
  paintDistribution(q,{...counts,distribution:{A:2,B:3,C:1}},page);
  assert.doesNotMatch(writes[1],/人数最多/);
  paintDistribution(q,counts,[{label:'<题目>',count:2}]);
  assert.match(writes[2],/&lt;题目&gt;/);
  assert.doesNotMatch(writes[2],/<题目>/);
  paintDistribution(null);
  assert.equal(writes[3],'');
});
