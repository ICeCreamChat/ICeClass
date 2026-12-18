(() => {
  'use strict';
  const Model = window.CardQuizModel, esc = window.ICeClassEscapeHtml;
  const kindNames = {single:'单选',boolean:'判断',multiple:'多选'};

  // 收答中的多选题只核对当前项，封存后按本轮保存的规则核对整题。
  function cardState(q, round, id, exempt) {
    if (exempt.has(id)) return 'exempt';
    const answer = round.answers[id];
    if (round.status !== 'closed') {
      const received = q.type === 'multiple' ? Object.hasOwn(answer?.choices || {}, round.activeOption) : Boolean(answer);
      return received ? 'received' : 'pending';
    }
    if (!answer) return round.noCardPolicy === 'abstain' ? 'abstained' : 'unanswered';
    return Model.completeAnswer(q, answer, round) ? 'received' : 'partial';
  }

  function pendingNumbers(session, q, round, exempt) {
    return Model.roundRoster(session, round)
      .filter(student => cardState(q, round, student.id, exempt) === 'pending')
      .map(student => student.cardNumber).sort((a,b) => a-b);
  }

  function officialCounts(session, item) {
    const round = Model.officialRound(item);
    return round && Model.roundSummary(session, round);
  }

  function companionRecord(s, item) {
    const totals = officialCounts(s, item);
    return {kind:item.type, bars:totals ? Model.distributionBars(item.type, totals.distribution) : null,
      received:totals?.received || 0, expected:totals?.expected || 0, participantCount:totals?.participantCount,
      unanswered:totals?.unanswered || 0, incomplete:totals?.incomplete || 0, abstained:totals?.abstained || 0};
  }

  function emptyResult(summary) {
    if (summary.received) return null;
    if (summary.participantCount === 0) return {label:'本轮未收到卡',note:''};
    if (!summary.expected) return {label:'全员免答',note:''};
    if (summary.abstained) return {label:`弃权 ${summary.abstained} 人`,note:''};
    const note = [summary.incomplete ? `未完成 ${summary.incomplete} 人` : '',
      summary.unanswered ? `未答 ${summary.unanswered} 人` : ''].filter(Boolean).join(' · ');
    return {label:summary.incomplete ? '暂无完整作答' : '无人作答',note};
  }
  function tally(summary,received = summary.received) {
    return summary.participantCount === undefined ? `${received} / ${summary.expected} 人` : `${received} 人`;
  }

  function gradeLabel(counts) {
    if (!counts?.received) return '';
    return counts.correct === null ? '未设标准答案' : `已答正确 ${counts.correct} / ${counts.received} 人`;
  }

  function summaryRows(s) {
    return s.questions.map((item,index) => {
      const counts = officialCounts(s, item), label = kindNames[item.type];
      const empty = counts && emptyResult(counts);
      const result = !counts ? '无正式收答' : empty ? [counts.expected ? `已答 0 / ${counts.expected} 人` : '', empty.label, empty.note].filter(Boolean).join(' · ') :
        `已答 ${tally(counts)}${counts.abstained ? ` · 弃权 ${counts.abstained} 人` : ''}${counts.incomplete ? ` · 未完成 ${counts.incomplete} 人` : ''}`;
      const options = counts?.received ? Model.distributionBars(item.type,counts.distribution).map(({label,count}) => `${esc(label)} ${count} 人`).join(' · ') : '';
      const grade = gradeLabel(counts);
      return `<li><strong>第 ${index + 1} 题 · ${label}</strong><span>${result}</span>${grade ? `<span>${grade}</span>` : ''}${options ? `<small>${options}</small>` : ''}</li>`;
    }).join('');
  }

  function createDistribution(target, companion) {
    let distributionKey = '';
    function distributionRows(q, summary, bars = Model.distributionBars(q.type,summary.distribution)) {
      const empty = companion && emptyResult(summary);
      if (empty) return `<strong class="distribution-empty">${empty.label}</strong>` +
        (empty.note ? `<small class="distribution-note">${empty.note}</small>` : '');
      const most = Math.max(0, ...Object.values(summary.distribution));
      const options = bars.map(({label,count}) => {
        const percent = summary.received ? (100 * count / summary.received).toFixed(1) : '';
        if (!companion) return `<span>${esc(label)} · ${count} 人 · ${percent ? percent+'%' : '暂无作答'}</span>`;
        const leading = count > 0 && count === most;
        return `<div class="option-result${leading ? ' leading' : ''}"${leading ? ` role="group" aria-label="${esc(label)}，${count} 人，人数最多"` : ''}><strong>${esc(label)}</strong>
          <meter aria-hidden="true" min="0" max="${Math.max(1, summary.received)}" value="${count}"></meter>
          <span>${count} 人</span><small>${percent ? Number(percent)+'%' : ''}</small></div>`;
      });
      const notes = [], numberSeparator = companion ? ' ' : ' · ';
      if (companion) options.unshift(`<div class="distribution-scale" aria-hidden="true"><small><span>0</span><span>${summary.received} 人</span></small></div>`);
      if (summary.abstained) notes.push(`弃权${numberSeparator}${summary.abstained} 人`);
      if (q.type === 'multiple' && ((!companion && summary.abstained === undefined) || summary.incomplete)) notes.push(`未完成${numberSeparator}${summary.incomplete} 人`);
      if ((!companion && summary.abstained === undefined) || summary.unanswered) notes.push(`未答${numberSeparator}${summary.unanswered} 人`);
      if (companion && notes.length) options.push(`<small class="distribution-note">${notes.join(' · ')}</small>`);
      else options.push(...notes.map(note => `<span>${note}</span>`));
      return options.join('');
    }

    function paintDistribution(q, summary, bars) {
      const key = q ? JSON.stringify([q.type, summary.received, summary.expected, summary.participantCount,
        summary.abstained, summary.incomplete, summary.unanswered, summary.distribution, bars]) : '';
      if (key === distributionKey) return;
      distributionKey = key;
      target.innerHTML = q ? distributionRows(q,summary,bars) : '';
    }
    return {distributionRows, paintDistribution};
  }

  window.CardQuizResults = {kindNames, cardState, pendingNumbers, officialCounts, companionRecord, tally,
    gradeLabel, summaryRows, createDistribution};
})();
