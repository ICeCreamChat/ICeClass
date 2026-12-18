window.ICeClassBanbanHistory = function createHistory(elements, actions) {
  'use strict';
  const $ = id => document.getElementById(id);
  const {node, button, icon, localDay} = elements;
  const {api, current, state, switchConversation, showHistory, setChanging, onDeleted, prepend} = actions;
  let threads = [], threadCursor = null, threadLoading = false, threadRevision = 0, retryMore = false;
  let deletingThread = null, deleteBusy = false;
  let historyPolicy = null, historyPolicyBusy = false, policyRevision = 0;
  let olderCursor = null, olderRequest = null;

  function historyDate(timestamp, full = false) {
    return new Intl.DateTimeFormat('zh-CN', {timeZone:'Asia/Shanghai', month:'numeric', day:'numeric',
      ...(full ? {hour:'2-digit', minute:'2-digit', hour12:false} : {})}).format(new Date(timestamp));
  }
  function paintHistoryPolicy(policy) {
    if (!policy) return;
    historyPolicy = policy;
    $('bbHistoryPolicy').textContent = policy.cycle === 'weekly' ? '每周一清理' : '每月1日清理';
    $('bbHistoryNext').replaceChildren(node('span', `下次 ${historyDate(policy.nextCleanupAt, true)}`), node('span', '北京时间'));
    $('bbHistoryPolicyPlan').textContent = `下次清理：${historyDate(policy.nextCleanupAt, true)}（北京时间）`;
    if ($('bbHistoryPolicyEditor').hidden) $('bbHistoryCycle').value = policy.cycle;
    historyPolicyControls();
  }
  function historyPolicyControls() {
    $('bbHistoryAdmin').disabled = historyPolicyBusy || !historyPolicy;
    $('bbHistoryPolicyBack').disabled = historyPolicyBusy;
    $('bbHistoryCycle').disabled = historyPolicyBusy;
    $('bbHistoryPolicySave').disabled = historyPolicyBusy || !historyPolicy || $('bbHistoryCycle').value === historyPolicy.cycle;
    $('bbHistoryPolicySave').textContent = historyPolicyBusy ? '正在保存…' : '保存设置';
  }
  function showHistoryPolicy(show, focus = true) {
    $('bbHistoryOverview').hidden = show; $('bbHistoryPolicyEditor').hidden = !show;
    if (show) {
      $('bbHistoryCycle').value = historyPolicy?.cycle || 'monthly';
      $('bbHistoryPolicyStatus').textContent = '';
      historyPolicyControls();
      if (focus) $('bbHistoryPolicyBack').focus({preventScroll:true});
    } else if (focus) $('bbHistoryAdmin').focus({preventScroll:true});
  }
  function renderThreads() {
    const {conversationId, busy, conversationLoaded} = state();
    const list = $('bbHistoryList'); list.replaceChildren();
    list.setAttribute('aria-busy', String(threadLoading));
    let lastGroup = '';
    threads.forEach(thread => {
      const day = new Intl.DateTimeFormat('en-CA', {timeZone:'Asia/Shanghai', year:'numeric', month:'2-digit', day:'2-digit'}).format(new Date(thread.updatedAt));
      const group = day === localDay() ? '今天' : historyDate(thread.updatedAt);
      if (group !== lastGroup) { list.append(node('h3', group, 'bb-history-day')); lastGroup = group; }
      const item = button('', 'bb-thread', () => switchConversation(thread.id));
      item.title = thread.title; item.dataset.conversationId = thread.id;
      if (thread.id === conversationId) item.setAttribute('aria-current', 'true');
      item.disabled = busy;
      const heading = node('span', undefined, 'bb-thread-heading');
      heading.append(node('strong', thread.title));
      const time = new Intl.DateTimeFormat('zh-CN', {timeZone:'Asia/Shanghai', hour:'2-digit', minute:'2-digit', hour12:false}).format(new Date(thread.updatedAt));
      const meta = node('span', undefined, 'bb-thread-meta');
      meta.append(node('small', `${time} · ${Math.floor(thread.messageCount / 2)}轮`));
      if (thread.id === conversationId) meta.append(node('span', '当前', 'bb-thread-current'));
      item.append(heading, meta);
      const row = node('div', undefined, 'bb-thread-row');
      const remove = button('', 'bb-tool bb-icon-button bb-thread-delete', () => showHistoryDelete(thread));
      remove.dataset.deleteId = thread.id;
      remove.setAttribute('aria-controls', 'bbHistoryDeleteEditor');
      remove.setAttribute('aria-label', `删除对话：${thread.title}`); remove.title = '删除这段对话';
      remove.disabled = item.disabled;
      const trash = document.createElement('img'); trash.className = 'bb-icon'; trash.src = icon('trash-2'); trash.alt = '';
      remove.append(trash); row.append(item, remove); list.append(row);
    });
    $('bbHistoryEmpty').hidden = threadLoading || Boolean(threads.length);
    $('bbHistoryMore').hidden = !threadCursor;
    $('bbHistoryMore').disabled = threadLoading;
    $('bbHistoryNew').disabled = busy || !conversationLoaded;
    $('bbNew').disabled = busy || !conversationLoaded;
  }
  async function loadThreads(more = false) {
    if (!current() || deleteBusy || (more && (threadLoading || !threadCursor))) return;
    const rev = ++threadRevision, policyAtStart = policyRevision;
    retryMore = more;
    threadLoading = true; $('bbHistoryStatus').textContent = '正在加载对话…'; $('bbHistoryRetry').hidden = true;
    renderThreads();
    const params = more && threadCursor ? '?' + new URLSearchParams({beforeUpdated:threadCursor.updatedAt, beforeId:threadCursor.id}) : '';
    try {
      const data = await api('/api/banban/conversations' + params);
      if (!current() || rev !== threadRevision) return;
      const unique = new Map((more ? threads : []).map(t => [t.id, t]));
      data.conversations.forEach(t => unique.set(t.id, t)); threads = [...unique.values()]; threadCursor = data.nextCursor;
      if (policyAtStart === policyRevision && !historyPolicyBusy) paintHistoryPolicy(data.policy);
      $('bbHistoryStatus').textContent = '';
    } catch (error) {
      if (current() && rev === threadRevision) { $('bbHistoryStatus').textContent = '暂时无法加载对话，请重试。'; $('bbHistoryRetry').hidden = false; }
    } finally {
      if (rev === threadRevision) {
        threadLoading = false;
        if (current()) renderThreads();
      }
    }
  }
  function closeHistoryDelete(focus = false) {
    const id = deletingThread?.id;
    deletingThread = null; $('bbHistoryDeleteEditor').hidden = true; $('bbHistoryOverview').hidden = false;
    if (focus) ($('bbHistoryList').querySelector(`[data-delete-id="${CSS.escape(id || '')}"]`) || $('bbHistoryClose')).focus({preventScroll:true});
  }
  function showHistoryDelete(thread) {
    if (state().busy || deleteBusy) return;
    deletingThread = thread; showHistoryPolicy(false, false);
    $('bbHistoryOverview').hidden = true; $('bbHistoryDeleteEditor').hidden = false;
    $('bbHistoryDeleteTitle').textContent = thread.title; $('bbHistoryDeleteStatus').textContent = '';
    $('bbHistoryDeleteCancel').focus({preventScroll:true});
  }
  async function deleteConversation(e) {
    e.preventDefault();
    if (!deletingThread || deleteBusy || state().busy) return;
    const target = deletingThread;
    $('bbHistoryDeleteCancel').disabled = true; $('bbHistoryDeleteConfirm').disabled = true;
    $('bbHistoryDeleteConfirm').textContent = '删除中…'; $('bbHistoryDeleteStatus').textContent = '';
    // A list request started before deletion must not restore its stale row.
    threadRevision++; threadLoading = false;
    $('bbHistoryStatus').textContent = '';
    deleteBusy = true; setChanging(true); updateOlder(); renderThreads();
    try {
      const result = await api(`/api/banban/conversations/${encodeURIComponent(target.id)}`, {method:'DELETE'});
      if (!current()) return;
      threads = threads.filter(t => t.id !== target.id);
      onDeleted(target.id, result.conversation);
      closeHistoryDelete(); $('bbHistoryClose').focus({preventScroll:true});
      window.ICeClass.toast('对话已永久删除');
    } catch (error) {
      if (current()) {
        $('bbHistoryDeleteStatus').textContent = error.message;
        window.ICeClass.toast('对话未删除：' + error.message);
      }
    } finally {
      if (current()) {
        deleteBusy = false; setChanging(false);
        $('bbHistoryDeleteCancel').disabled = false; $('bbHistoryDeleteConfirm').disabled = false;
        $('bbHistoryDeleteConfirm').textContent = '永久删除';
        updateOlder(); renderThreads();
        if (!deletingThread) void loadThreads();
        else if (document.activeElement === document.body) $('bbHistoryDeleteCancel').focus({preventScroll:true});
      }
    }
  }

  function updateOlder() {
    const older = $('bbOlder');
    older.hidden = !olderCursor;
    older.disabled = Boolean(olderRequest) || state().busy;
    older.textContent = olderRequest ? '正在读取…' : '查看更早的消息';
  }

  function restore(saved) {
    olderRequest = null;
    olderCursor = saved.hasMore ? saved.beforeId : null;
    updateOlder();
    if (!historyPolicyBusy) paintHistoryPolicy(saved.policy);
    renderThreads();
  }

  async function loadOlder() {
    const {conversationId, busy} = state();
    if (!olderCursor || olderRequest || busy) return;
    const request = new URLSearchParams({conversationId, before:olderCursor});
    const active = () => current() && request === olderRequest && state().conversationId === conversationId;
    olderRequest = request;
    updateOlder();
    try {
      const saved = await api('/api/banban/conversation?' + request);
      if (!active()) return;
      const scroller = $('bbScroll'), height = scroller.scrollHeight, top = scroller.scrollTop;
      prepend(saved.messages);
      olderCursor = saved.hasMore ? saved.beforeId : null;
      updateOlder();
      scroller.scrollTop = top + scroller.scrollHeight - height;
    } catch (error) {
      if (active()) window.ICeClass.toast('历史消息未读取：' + error.message);
    } finally {
      if (current() && olderRequest === request) {
        olderRequest = null;
        updateOlder();
      }
    }
  }

  function resetEditors() {
    closeHistoryDelete();
    showHistoryPolicy(false, false);
  }

  function back() {
    if (!$('bbHistoryDeleteEditor').hidden) { if (!deleteBusy) closeHistoryDelete(true); }
    else if (!$('bbHistoryPolicyEditor').hidden) { if (!historyPolicyBusy) showHistoryPolicy(false); }
    else showHistory(false);
  }

  $('bbHistoryNew').onclick = () => switchConversation();
  $('bbHistoryToggle').onclick = () => showHistory(true);
  $('bbHistoryClose').onclick = () => showHistory(false);
  $('bbHistoryScrim').onclick = () => showHistory(false);
  $('bbHistoryMore').onclick = () => loadThreads(true);
  $('bbHistoryRetry').onclick = () => loadThreads(retryMore);
  $('bbHistoryDeleteCancel').onclick = () => closeHistoryDelete(true);
  $('bbHistoryDeleteEditor').onsubmit = deleteConversation;
  $('bbOlder').onclick = loadOlder;
  $('bbHistoryAdmin').onclick = () => showHistoryPolicy(true);
  $('bbHistoryPolicyBack').onclick = () => showHistoryPolicy(false);
  $('bbHistoryCycle').onchange = () => { $('bbHistoryPolicyStatus').textContent = ''; historyPolicyControls(); };
  $('bbHistoryPolicyEditor').onsubmit = async e => {
    e.preventDefault();
    if ($('bbHistoryPolicySave').disabled) return;
    historyPolicyBusy = true; historyPolicyControls(); $('bbHistoryPolicyStatus').textContent = '正在保存…';
    try {
      const policy = await api('/api/banban/history-policy', {method:'PUT', body:JSON.stringify({cycle:$('bbHistoryCycle').value})});
      if (current()) {
        policyRevision++;
        paintHistoryPolicy(policy);
        showHistoryPolicy(false, false);
        window.ICeClass.toast('清理周期已保存');
      }
    } catch (error) { if (current()) $('bbHistoryPolicyStatus').textContent = '未保存：' + error.message; }
    finally {
      if (current()) {
        historyPolicyBusy = false; historyPolicyControls();
        if ($('bbHistoryPolicyEditor').hidden && !$('bbHistory').hidden) $('bbHistoryAdmin').focus({preventScroll:true});
      }
    }
  };

  return {restore, resetEditors, back, loadThreads, refresh() { updateOlder(); renderThreads(); }};
};
