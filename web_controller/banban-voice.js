(() => {
  'use strict';
  const normalize = text => String(text || '').replace(/[\s\p{P}\p{S}]/gu, '').toLowerCase();
  const unrecognized = text => /(?:<|\[)\s*(?:unk|unknown)\s*(?:>|\])|\uFFFD/i.test(String(text || ''));
  const stopPhrases = ['停一下','停止播报','别说了','等一下','先停一下','暂停播报','别念了'];
  const intent = text => {
    const value = normalize(text).replace(/^(?:斑斑|班伴|斑班)/u, '班班').replace(/^再见(?:斑斑|班伴|斑班)$/u, '再见班班');
    if (['取消操作','班班取消操作','先别做了','算了','取消刚才的操作'].includes(value)) return 'cancel';
    if (stopPhrases.some(phrase => value === phrase || value === '班班' + phrase)) return 'interrupt';
    if (['再见班班','班班再见','结束对话'].includes(value)
      || /^(?:班班)?请?你?先?(?:退下|离开|回去|去休息|休息)(?:吧|了)?$/u.test(value)) return 'leave';
    if (['确认执行','确认这项操作'].includes(value)) return 'confirm';
    if (['好','好的','好哒','嗯','嗯嗯','知道了','明白了','收到'].includes(value)) return 'acknowledge';
    if (/^(?:班班)?(?:你好|您好|谢谢|谢谢你|谢谢您|辛苦了)(?:班班)?$/.test(value)) return 'social';
    return 'question';
  };
  const spoken = text => String(text || '').replace(/```[\s\S]*?```/g, '详细内容请看文字结果。')
    .replace(/!?(?:\[([^\]]*)\])\([^)]*\)/g, '$1').replace(/^[\s]*[-*#>]+\s*/gm, '')
    .replace(/[`*_]/g, '').trim().slice(0, 1000);
  function confirmationText(operation, renewed = false) {
    const title = String(operation.title || '这项操作').trim(), target = String(operation.target || '').trim();
    let summary = target && !normalize(title).includes(normalize(target)) ? target + '，' + title : title;
    const impact = String(operation.impact || '').trim();
    if (impact && !normalize(summary).includes(normalize(impact))) summary += '。' + impact;
    return summary.replace(/[。！？!?；;\s]+$/, '') + '。请' + (renewed ? '再次' : '') + '说“确认执行”。';
  }
  let current = null;

  function mount(client) {
    current?.dispose();
    const native = window.ICeClassVoiceHost?.version === 1 && Boolean(window.chrome?.webview);
    if (!native) {
      current = window.ICeClassBanbanWebVoice.mount(client);
      return current;
    }
    const input = client.root.querySelector('#bbInput');
    const inputPlaceholder = input.placeholder;
    const caption = client.root.querySelector('.bb-privacy');
    const mic = document.createElement('button');
    mic.type = 'button'; mic.className = 'bb-voice-button'; mic.setAttribute('aria-pressed', 'false');
    mic.setAttribute('aria-label', '开启语音对话'); mic.title = '开启后台语音唤醒';
    mic.innerHTML = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" aria-hidden="true"><rect x="9" y="2" width="6" height="12" rx="3"/><path d="M5 10v2a7 7 0 0 0 14 0v-2M12 19v3M8 22h8"/></svg>';
    input.before(mic);
    caption.setAttribute('role', 'status'); caption.setAttribute('aria-live', 'polite');
    let enabled = false, active = false, disposed = false, speaking = false, working = false, voiceTurn = false, speechPaused = false;
    let binding = null, generation = 0, dismissed = false;
    let nativeConversation = 0;
    let prompt = null, cancelling = 0, consentBusy = false;
    let inputSequence = 0, cancelTask = null;
    let speechStream = null, streamed = false, streamEnded = false;
    const operations = new Map(), prompted = new Set();
    const post = (kind, data = {}) => window.chrome.webview.postMessage({type:'banban-voice', kind, ...data});
    function paint(next, text) {
      if (disposed) return;
      speaking = next === 'speaking';
      if (!enabled || !['listening','confirming','thinking'].includes(next)) input.placeholder = inputPlaceholder;
      mic.dataset.state = next; mic.setAttribute('aria-pressed', String(enabled));
      mic.setAttribute('aria-label', enabled ? '关闭语音对话' : '开启语音对话');
      mic.title = enabled ? '关闭语音对话' : '开启后台语音唤醒';
      caption.textContent = text || (enabled ? '等候“你好班班”' : '开启后，说“你好班班”');
      caption.dataset.voiceState = next;
      if (!enabled || next === 'error') delete mic.dataset.level;
    }
    function work(next = 'listening') {
      if (!enabled || !active) return;
      post('work', {text:next});
      if (!speaking) paint(next, next === 'thinking' ? '正在处理…' : next === 'confirming' ? '等您确认' : '您说，我在听');
    }
    function stopSpeech(notify = true) {
      if (notify) post('stop-speech');
      speaking = false;
    }
    function interruptSpeech(nativeStopped = false) {
      // Stopping playback also silences late callbacks from this turn. The task
      // keeps its real status; only a fresh voice request or wake resumes speech.
      speechPaused = true;
      stopSpeech(!nativeStopped); work(prompt ? 'confirming' : working ? 'thinking' : 'listening');
    }
    function say(text) {
      if (!enabled || !active || disposed || speechPaused) return;
      text = spoken(text); if (!text) { work(); return; }
      stopSpeech(); paint('speaking', '班班正在说…');
      post('speak', {text});
    }
    function sentence(event) {
      if (!enabled || !active || disposed || speechPaused || !/^[a-f0-9]{32}$/.test(event.turnId || '') || !Number.isInteger(event.sequence)) return;
      if (!speechStream) {
        if (event.sequence !== 0) return;
        stopSpeech(); speechStream = {id:event.turnId, sequence:0}; streamed = true; streamEnded = false;
      }
      if (event.turnId !== speechStream.id || event.sequence < speechStream.sequence || streamEnded) return;
      if (event.sequence !== speechStream.sequence) { interruptSpeech(); return; }
      speechStream.sequence++; streamEnded = event.end === true;
      post('speech-segment', {turnId:event.turnId, sequence:event.sequence, text:spoken(event.text), end:streamEnded});
    }
    function authorize(value) {
      if (disposed) return;
      binding = value;
      const allowed = client.setBinding(value);
      post('authorized', {value:allowed});
      if (!allowed) { enabled = false; paint('error', '班级关联已变化，请重新连接班班'); }
    }
    function refreshAuthorization() {
      // A restored session can mount the chat before its class request finishes.
      // Recheck the same native binding after loading and after scope changes.
      if (binding) authorize(binding);
    }
    async function cancelCurrent(announce = true, supersede = true) {
      if (supersede) inputSequence++;
      if (announce) speechPaused = false;
      if (cancelTask) return cancelTask;
      const token = ++generation;
      stopSpeech(); prompt = null; voiceTurn = false; working = false; cancelling++;
      const ids = [...operations.values()].filter(o => ['awaiting_confirmation','running','stopping','unconfirmed'].includes(o.status)).map(o => o.id);
      cancelTask = (async () => { try {
        await client.interrupt();
        const results = await window.ICeClassBanbanOperations.cancelVoice(ids);
        if (token !== generation || disposed) return;
        if (announce) say(results.some(o => ['running','stopping','unconfirmed'].includes(o.status))
          ? '已请求停止，还需要设备确认。'
          : results.some(o => o.status === 'succeeded') ? '任务已经完成，无法取消。'
          : results.some(o => o.status === 'cancelled') ? '已取消。' : '这轮已停止。');
        else work();
      } catch (error) { if (token === generation && !disposed && active) paint('error', '停止结果未确认：' + error.message); throw error; }
      finally { cancelling--; }
      })();
      try { return await cancelTask; } finally { cancelTask = null; }
    }
    function leave(notify = true) {
      if (dismissed) return;
      dismissed = true; active = false; speechPaused = true;
      void cancelCurrent(false).catch(() => {});
      stopSpeech(); prompt = null;
      if (notify) post('leave', {conversation:nativeConversation});
      paint('standby');
    }
    function resumeConversation() {
      if (dismissed) generation++;
      dismissed = false; active = true;
    }
    async function confirm() {
      const waiting = [...operations.values()].filter(o => o.status === 'awaiting_confirmation');
      if (prompt && waiting.length === 1 && waiting[0].id === prompt.operation.id && Date.now() - prompt.at > 45000) {
        prompt.at = Date.now();
        say(confirmationText(prompt.operation, true)); return;
      }
      if (!prompt || waiting.length !== 1 || waiting[0].id !== prompt.operation.id) {
        say(waiting.length > 1 ? '有多项待确认操作，请在窗口选择。' : '当前没有待确认的操作。'); return;
      }
      if (prompt.operation.needsPassword) { say('这项操作需要在窗口填写密码，请手动确认。'); return; }
      if (consentBusy) return;
      consentBusy = true;
      const pending = prompt, token = generation; prompt = null; work('thinking');
      try {
        const result = await window.ICeClassBanbanOperations.confirmVoice(pending.operation, () => token === generation && enabled && active && !disposed);
        if (token !== generation || disposed) return;
        if (!working) say(result.status === 'succeeded' ? '已完成。'
          : result.status === 'running' ? '已确认，等电脑执行。' : result.result?.detail || '操作还没有完成。');
      } catch (error) { if (token === generation && !disposed) say(error.message); }
      finally { consentBusy = false; }
    }
    function observe(operation, allowPrompt = true) {
      if (!operation?.id || disposed) return;
      const previous = operations.get(operation.id)?.status;
      operations.set(operation.id, operation);
      if (voiceTurn && enabled && active && allowPrompt && previous !== operation.status && ['succeeded','failed','cancelled'].includes(operation.status))
        post('task-result', {text:operation.status});
      if (prompt?.operation.id === operation.id && operation.status !== 'awaiting_confirmation') prompt = null;
      if (!enabled || !active || !allowPrompt || cancelling || operation.status !== 'awaiting_confirmation') return;
      const stamp = JSON.stringify([operation.id, operation.title, operation.target, operation.impact, operation.parameters, operation.expiresAt]);
      if (prompted.has(stamp)) return;
      prompted.add(stamp);
      prompt = {operation, at:Date.now()}; work('confirming');
      say(operation.needsPassword ? `${operation.title}需要在窗口填写密码，请手动确认。`
        : confirmationText(operation));
    }
    async function question(text) {
      if (!enabled || !active || disposed) return;
      if (unrecognized(text)) {
        input.placeholder = inputPlaceholder; speechPaused = false;
        say(prompt ? '没听清，请重新说。待确认操作还未执行。' : '没听清，请完整再说一遍。');
        return;
      }
      const kind = intent(text);
      if (kind === 'social' && (working || prompt)) return;
      // Acknowledging the assistant is neither a new instruction nor consent.
      // Do not invalidate a running request or discard its confirmation card.
      if (kind === 'acknowledge') {
        if (prompt && !prompt.reminded) { prompt.reminded = true; say('请说“确认执行”。'); }
        else if (!prompt && !working) say('好。');
        return;
      }
      const ticket = ++inputSequence;
      if (kind === 'interrupt') { interruptSpeech(); return; }
      speechPaused = false;
      if (kind === 'cancel') { await cancelCurrent().catch(() => {}); return; }
      if (kind === 'leave') {
        leave(); return;
      }
      if (kind === 'confirm') { await confirm(); return; }
      stopSpeech();
      // A new request replaces a pending plan. Never replay or blindly retry a write.
      if (cancelTask || working || prompt || [...operations.values()].some(o => ['running','stopping'].includes(o.status))) {
        try { await cancelCurrent(false, false); } catch { return; }
      }
      if (ticket !== inputSequence || disposed || !enabled || !active) return;
      const token = ++generation;
      voiceTurn = true; operations.clear(); prompted.clear(); prompt = null;
      if (!navigator.onLine) { say('网络已断开，请联网后重新告诉我要做什么。'); return; }
      working = true;
      try { await client.ask(text, () => ticket === inputSequence && !disposed && enabled && active); }
      catch (error) { if (token === generation && !disposed) say(error.message); }
      finally { if (token === generation && !disposed) { working = false; work(prompt ? 'confirming' : 'listening'); } }
    }
    function toggle() {
      post('enabled', {value:!enabled});
    }
    function nativeEvent(e) {
      const data = e.data;
      if (disposed || !data || data.type !== 'banban-voice') return;
      if (data.kind === 'binding') { authorize(data); return; }
      if (data.kind === 'partial') {
        if (enabled && active && !speaking) input.placeholder = unrecognized(data.text) ? inputPlaceholder : String(data.text || '').slice(0, 120) || inputPlaceholder;
        return;
      }
      if (data.kind === 'unrecognized') { input.placeholder = inputPlaceholder; return; }
      if (data.kind === 'audio-level') {
        if (enabled) mic.dataset.level = String(Math.min(3, Math.max(0, Math.ceil(Number(data.level || 0) / 25))));
        return;
      }
      if (data.kind === 'state') {
        if (data.conversation < nativeConversation) return;
        const wasEnabled = enabled; enabled = data.enabled === true;
        if (!enabled || data.state === 'standby' || data.state === 'login' || data.state === 'error') active = false;
        paint(data.state, data.text);
        if (wasEnabled && !enabled) void cancelCurrent(false).catch(() => {});
      } else if (data.kind === 'wake') { nativeConversation = data.conversation; resumeConversation(); }
      else if (data.kind === 'transcript') void question(data.text);
      else if (data.kind === 'cancel') void cancelCurrent().catch(() => {});
      else if (['interrupt','barge-in'].includes(data.kind)) interruptSpeech(data.kind === 'barge-in');
      else if (data.kind === 'leave') { if (data.conversation === nativeConversation) leave(false); }
      else if (data.kind === 'idle') { void cancelCurrent(false).catch(() => {}); active = false; prompt = null; }
      else if (data.kind === 'suspended') { void cancelCurrent(false).catch(() => {}); active = false; prompt = null; paint('off', '电脑已锁定或休眠，语音已暂停'); }
      else if (data.kind === 'audio-device-changed') { void cancelCurrent(false).catch(() => {}); active = false; prompt = null; paint('connecting', '音频设备已切换，正在重新连接…'); }
    }
    function updated(e) { if (operations.has(e.detail?.id)) observe(e.detail); }
    function offline() { if (enabled && active) { void cancelCurrent(false).catch(() => {}); paint('error', '网络已断开，联网后请重新下达指令'); } }
    mic.addEventListener('click', toggle);
    window.addEventListener('banban-operation-updated', updated);
    window.addEventListener('offline', offline);
    window.chrome.webview.addEventListener('message', nativeEvent);
    window.addEventListener('iceclass-ready', refreshAuthorization);
    window.addEventListener('iceclass-classes-changed', refreshAuthorization);
    queueMicrotask(() => { if (!disposed) { client.open(); post('ready'); } });
    paint('off');
    const controller = {
      context: () => ({mode:'voice', ...(binding ? {deviceId:binding.deviceId, classId:binding.classId} : {})}),
      hide: () => post('hide'),
      begin: mode => {
        working = true; voiceTurn = mode === 'voice';
        speechStream = null; streamed = false; streamEnded = false;
        if (voiceTurn) work('thinking');
        else { generation++; inputSequence++; stopSpeech(); prompt = null; operations.clear(); prompted.clear(); }
      },
      event: event => {
        if (!voiceTurn || !enabled || !active) return;
        if (event.type === 'operation') observe(event.operation);
        if (event.type === 'confirmation') work(event.waiting ? 'confirming' : 'thinking');
        if (event.type === 'speech') sentence(event);
        if (event.type === 'done') {
          if (!prompt && !streamed) say(event.message.content);
        }
      },
      failed: message => { if (voiceTurn) say(message); },
      settled: () => {
        working = false;
        if (streamed && !streamEnded) interruptSpeech();
        if (enabled && active) work(prompt ? 'confirming' : 'listening');
      },
      dispose: () => {
        if (disposed) return;
        post('logout'); stopSpeech();
        if (working || operations.size) { void client.interrupt().catch(() => {}); void window.ICeClassBanbanOperations.cancelVoice([...operations.keys()]).catch(() => {}); }
        disposed = true; enabled = active = false; generation++; inputSequence++;
        input.placeholder = inputPlaceholder;
        window.removeEventListener('banban-operation-updated', updated); window.removeEventListener('offline', offline);
        window.chrome.webview.removeEventListener('message', nativeEvent);
        window.removeEventListener('iceclass-ready', refreshAuthorization);
        window.removeEventListener('iceclass-classes-changed', refreshAuthorization);
        mic.removeEventListener('click', toggle); mic.remove(); operations.clear();
        if (current === controller) current = null;
      }
    };
    current = controller; return controller;
  }
  window.ICeClassBanbanVoice = {mount};
})();
