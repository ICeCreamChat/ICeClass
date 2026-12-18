window.ICeClassBanbanMessages = function createMessages(elements, actions) {
  'use strict';
  const {node, button, asset, icon} = elements;
  const {classesForAnalysis, canOpenScope, canOpenView, navigate, ask} = actions;
  const $ = id => document.getElementById(id);
  function duration(seconds) { return `${Math.floor(seconds / 60)} 分 ${Math.floor(seconds % 60)} 秒`; }

  function buildMessage(role, text, detailRequested = false) {
    const block = node('article', undefined, 'bb-message bb-message-' + role);
    block.setAttribute('aria-label', role === 'assistant' ? '班班' : '您');
    if (role === 'assistant') {
      const avatar = node('span', undefined, 'bb-message-avatar');
      const image = document.createElement('img');
      image.src = asset('portrait'); image.alt = ''; image.draggable = false; image.width = 36; image.height = 36;
      avatar.append(image); avatar.setAttribute('aria-hidden', 'true');
      block.append(avatar);
    }
    const content = node('div', undefined, 'bb-message-content');
    // Render only text and emphasis. Model/user HTML and links never become executable markup.
    if (role === 'assistant') renderAnswer(content, text, detailRequested); else renderText(content, text);
    if (role === 'assistant') {
      const body = node('div', undefined, 'bb-message-body'); body.append(content); block.append(body);
    } else block.append(content);
    return block;
  }
  function appendMessage(role, text) {
    const block = buildMessage(role, text);
    $('bbMessages').append(block); return block;
  }
  function renderText(content, text) {
    content.replaceChildren();
    String(text).split(/(\*\*[^*]+\*\*)/g).forEach(part => content.append(part.startsWith('**') && part.endsWith('**') ? node('strong', part.slice(2, -2)) : document.createTextNode(part)));
  }
  function renderAnswer(content, text, detailRequested = false) {
    text = String(text).split('\n当时的数据来源（追问时须重新查询）：', 1)[0];
    const wasOpen = content.querySelector('.bb-answer-extra')?.open;
    const ends = [...text.matchAll(/[。！？\n]/g)].map(m => m.index + 1);
    const cut = ends.find(i => i >= 90) || ends[0];
    const present = value => {
      content.replaceChildren();
      const end = value.search(/[。！？]/);
      const balanced = ((value.slice(0, end + 1).match(/\*\*/g) || []).length % 2) === 0;
      if (!detailRequested && end >= 12 && end < 80 && balanced) {
        const lead = node('div', undefined, 'bb-answer-lead'); renderText(lead, value.slice(0, end + 1)); content.append(lead);
        const remaining = value.slice(end + 1).trim();
        if (remaining) { const body = node('div', undefined, 'bb-answer-body'); renderText(body, remaining); content.append(body); }
      } else renderText(content, value);
    };
    if (detailRequested || text.length <= 220 || !cut || cut >= text.length) { present(text); return; }
    present(text.slice(0, cut).trimEnd());
    const more = node('details', undefined, 'bb-answer-extra'), summary = node('summary', '展开补充');
    const rest = node('div'); renderText(rest, text.slice(cut).trim());
    more.append(summary, rest); more.open = Boolean(wasOpen);
    more.addEventListener('toggle', () => { summary.textContent = more.open ? '收起补充' : '展开补充'; });
    content.append(more);
  }
  function metricText(metric, value = metric.value) {
    if (metric.unit === 'seconds') return duration(Math.abs(value));
    const units = {classes: '个班', times: '次', items: '条', devices: '台', accounts: '个'};
    return `${Math.abs(value)} ${units[metric.unit] || ''}`;
  }
  function sourceCard(block, data) {
    if (!data?.scope || !Array.isArray(data.metrics)) return;
    const key = [data.topic, data.scope.start, data.scope.end, data.scope.classId, String(data.scope.grades)].join('|');
    let group = block.querySelector('.bb-results');
    if (!group) { group = node('details', undefined, 'bb-results'); group.append(node('summary', '查看依据', 'bb-evidence-toggle')); block.querySelector('.bb-message-body').append(group); }
    const existing = [...group.children].find(c => c.dataset.sourceKey === key);
    const card = node('section', undefined, 'bb-result'); card.dataset.sourceKey = key;
    card.setAttribute('aria-label', data.title + '数据来源');
    const head = node('div', undefined, 'bb-result-head');
    const tag = data.previousScope ? '时段对比' : data.temporal === 'current' ? '当前状态' : data.temporal === 'mixed' ? '时段与当前状态' : '已核对记录';
    head.append(node('strong', data.title), node('span', tag, 'bb-result-tag')); card.append(head);
    const className = classesForAnalysis().find(c => c.id === data.scope.classId)?.name;
    const rangeName = className || data.scope.grades?.join('、') || '全部授权班级';
    const dateLabel = data.scope.start === data.scope.end ? data.scope.start : `${data.scope.start} - ${data.scope.end}`;
    card.append(node('p', data.scopeLabel || (data.temporal === 'current' ? rangeName + ' · 当前' : `${dateLabel} · ${rangeName}`), 'bb-result-range'));
    const figures = node('div', undefined, 'bb-result-metrics');
    data.metrics.forEach(metric => {
      const item = node('div'); item.append(node('span', metric.label), node('strong', metricText(metric)));
      if (typeof metric.delta === 'number') item.append(node('small', metric.delta === 0 ? '记录与对照期持平' : `比对照期${metric.delta > 0 ? '多' : '少'} ${metricText(metric, metric.delta)}`, 'bb-metric-change'));
      figures.append(item);
    }); if (data.metrics.length) card.append(figures);
    if (data.previousScope) card.append(node('p', `对照期 ${data.previousScope.start} - ${data.previousScope.end}`, 'bb-result-range'));
    if (data.rows?.length) {
      const rows = node('div', undefined, 'bb-result-classes'), maximum = Math.max(1, ...data.rows.map(r => r.value));
      data.rows.forEach(row => {
        const canOpen = canOpenScope({...data.scope, classId: row.classId});
        const item = canOpen ? button('', 'bb-result-class', () => { navigate('reading', {...data.scope, classId: row.classId}); window.ICeClassCalendar?.showClass(row.classId, data.scope.end); }) : node('div', undefined, 'bb-result-class bb-result-static');
        if (canOpen) item.setAttribute('aria-label', `查看${row.label}的早读日历`);
        const line = node('span', undefined, 'bb-class-line'); line.append(node('span', row.label), node('strong', duration(row.value)));
        const track = node('span', undefined, 'bb-class-track'), fill = node('span'); fill.style.width = `${Math.max(2, row.value / maximum * 100)}%`; track.append(fill);
        item.append(line, track); rows.append(item);
      }); card.append(rows);
    }
    const names = {reading: '查看晨读', history: '查看回执', console: '班级通知', 'classroom-voice': '查看来音', controls: '查看设备', classes: '班级管理', teachers: '用户管理', quiet: '禁言时间', settings: '账号设置'};
    const allowed = view => Boolean(names[view]) && canOpenView(view) && (['quiet', 'settings'].includes(view) || canOpenScope(data.scope));
    const findings = Array.isArray(data.findings) ? data.findings : [];
    function findingItem(item) {
      const line = allowed(item.view) ? button('', 'bb-finding', () => navigate(item.view, data.scope)) : node('div', undefined, 'bb-finding');
      const copy = node('span'); copy.append(node('strong', item.title), node('span', item.text)); line.append(copy);
      if (typeof item.count === 'number') line.append(node('span', String(item.count), 'bb-finding-count'));
      return line;
    }
    if (findings.length) {
      const list = node('div', undefined, 'bb-findings'); findings.slice(0, 3).forEach(item => list.append(findingItem(item))); card.append(list);
    }
    if (findings.length > 3 || data.details?.length) {
      const more = node('details', undefined, 'bb-result-details');
      more.append(node('summary', data.topic === 'help' ? '更多操作指南' : '查看检查与说明'));
      findings.slice(3).forEach(item => more.append(findingItem(item)));
      (data.details || []).forEach(text => more.append(node('p', text)));
      if (data.findingsOmitted) more.append(node('p', `另有 ${data.findingsOmitted} 项，可在对应页面查看。`));
      card.append(more);
    }
    if (data.note) card.append(node('p', data.note, 'bb-result-note'));
    const bottom = node('div', undefined, 'bb-result-footer');
    const actions = node('div', undefined, 'bb-result-actions');
    (data.actions || (data.view ? [{view: data.view}] : [])).forEach(item => { if (allowed(item.view)) actions.append(button(names[item.view], 'bb-source', () => navigate(item.view, data.scope, item.anchor))); });
    bottom.append(actions);
    const time = new Intl.DateTimeFormat('zh-CN', {timeZone: 'Asia/Shanghai', hour: '2-digit', minute: '2-digit'}).format(new Date(data.generatedAt));
    bottom.append(node('small', `${time} 核对`, 'bb-answer-time')); card.append(bottom);
    if (existing) existing.replaceWith(card); else group.append(card);
    const count = group.querySelectorAll(':scope > .bb-result').length;
    const chevron = node('img', undefined, 'bb-icon'); chevron.src = icon('chevron-down'); chevron.alt = '';
    group.querySelector(':scope > summary').replaceChildren(chevron, node('strong', '查看依据'), node('span', `${count} 项记录`));
  }
  function followups(cards = []) {
    const row = $('bbFollowups'); row.replaceChildren();
    const topic = cards.at(-1)?.topic;
    const admin = ['superadmin', 'principal'].includes(window.ICeClass.state.user.role);
    const choices = topic === 'platform' ? [['看看晨读同步', '核对刚才范围各班的晨读同步情况。'], [admin ? '检查设备与绑定' : '通知回执呢？', admin ? '核对当前设备连接、版本和班级绑定，有哪些需要人工检查？' : '核对刚才范围的通知回执。']]
      : topic === 'devices' || topic === 'bindings' ? [[admin ? '绑定核查' : '操作指南', admin ? '检查当前范围的班级绑定，哪些班级无设备或有多台设备，需要怎样核实？' : '教室客户端怎样绑定和更新？'], ['统计规则', '解释当前统计规则与通知禁言规则。']]
      : topic === 'rules' || topic === 'accounts' || topic === 'help' ? [['平台检查', '综合检查当前范围的晨读、通知、来音与设备状态。']]
      : topic === 'sync' ? [['查看晨读', '分析刚才范围的晨读，注意同步数据完整性。']]
      : topic === 'reading' ? [['上周同期呢？', '和刚才范围的上周同期晨读数据比较一下。'], ['同步情况呢？', '刚才这些班级的同步情况如何，哪些结论需要谨慎？']]
      : topic === 'notifications' ? [['关注哪些回执？', '刚才的通知中，哪些回执状态值得继续核对？'], ['与上期比较', '比较刚才范围与前一个同样长时段的通知回执统计。']]
      : topic === 'voice' ? [['与上期比较', '比较刚才范围与前一个同样长时段的来音数量和时长。']] : [];
    row.hidden = !choices.length;
    choices.forEach(([label, question]) => row.append(button(label, 'bb-followup', () => ask(question))));
  }

  function renderSaved(messages) {
    const fragment = document.createDocumentFragment();
    messages.forEach(m => {
      const block = buildMessage(m.role, m.content, m.detailRequested);
      (m.cards || []).forEach(c => sourceCard(block, c)); fragment.append(block);
      queueMicrotask(() => {
        if (block.isConnected) window.ICeClassBanbanOperations?.hydrate(block.querySelector('.bb-message-body') || block, m.operations);
      });
    });
    return fragment;
  }

  return {appendMessage, renderAnswer, sourceCard, followups, renderSaved};
};
