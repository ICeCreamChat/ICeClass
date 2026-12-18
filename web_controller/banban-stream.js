(() => {
  'use strict';
  const abortReason = signal => signal.reason ?? new DOMException('已停止等待。', 'AbortError');

  async function streamQuestion(text, signal, context, receive) {
    const page = document.querySelector('#mainNav button.active')?.dataset.view || 'reading';
    if (signal.aborted) throw abortReason(signal);
    let cancelCatalog;
    const cancelled = new Promise((_, reject) => { cancelCatalog = () => reject(abortReason(signal)); });
    signal.addEventListener('abort', cancelCatalog, {once:true});
    let teacherClient;
    try {
      teacherClient = await Promise.race([window.ICeClassBanbanOperations?.clientCatalog(), cancelled]);
    } finally {
      signal.removeEventListener('abort', cancelCatalog);
    }
    if (signal.aborted) throw abortReason(signal);
    // Recheck the active conversation after the asynchronous client catalog lookup.
    const {scope, conversationId, voice} = context();
    const response = await window.ICeClass.api('/api/banban/chat/stream', {method: 'POST', cache: 'no-store',
      body: JSON.stringify({message:text, scope, page, conversationId, ...(teacherClient ? {teacherClient} : {}), ...(voice ? {voice} : {})}),
      signal, read: value => value});
    if (!response.body || !response.headers.get('Content-Type')?.includes('application/x-ndjson')) throw new Error('连接未返回完整回复，请刷新后重试。');
    await readEvents(response.body.getReader(), signal, receive);
  }

  async function readEvents(reader, signal, receive) {
    const decoder = new TextDecoder();
    let buffer = '', finished = false, received = 0;
    try {
      while (true) {
        if (signal.aborted) throw abortReason(signal);
        const {done, value} = await reader.read();
        if (signal.aborted) throw abortReason(signal);
        if (done) { buffer += decoder.decode(); break; }
        received += value.byteLength;
        if (received > 2000000) throw new Error('回复过长，请缩小范围后重试。');
        buffer += decoder.decode(value, {stream: true});
        let position;
        while ((position = buffer.indexOf('\n')) >= 0) {
          const line = buffer.slice(0, position); buffer = buffer.slice(position + 1);
          if (!line.trim()) continue;
          if (signal.aborted) throw abortReason(signal);
          if (finished) throw new Error('回复已结束，收到多余内容，请核对本次结果。');
          const event = JSON.parse(line);
          receive(event);
          if (event.type === 'error') throw new Error(event.error);
          if (event.type === 'done') finished = true;
        }
      }
      if (!finished || buffer.trim()) throw new Error('回复中途断开，已收到的内容保留，可以重试。');
    } finally { await reader.cancel().catch(() => {}); reader.releaseLock(); }
  }

  window.ICeClassBanbanStream = streamQuestion;
})();
