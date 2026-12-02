(() => {
  'use strict';

  function capture(csrf, events) {
    let audio, media, source, worklet, socket, timer, closed = false;
    const close = () => {
      if (closed) return;
      closed = true;
      clearTimeout(timer);
      media?.getTracks().forEach(track => track.stop());
      source?.disconnect();
      if (worklet) { worklet.port.close(); worklet.disconnect(); }
      if (socket?.readyState < WebSocket.CLOSING) socket.close();
      if (audio) void audio.close().catch(() => {});
    };
    const fail = text => { if (!closed) { close(); events.error(text); } };

    async function connect() {
      audio = new AudioContext({sampleRate: 16000});
      const microphone = navigator.mediaDevices.getUserMedia({audio: {echoCancellation: true, noiseSuppression: true}})
        .then(stream => {
          if (closed) stream.getTracks().forEach(track => track.stop());
          else media = stream;
        });
      await Promise.all([microphone, audio.resume(), audio.audioWorklet.addModule('/banban-pcm-worklet.js?v=2')]);
      if (closed) return;
      if (audio.sampleRate !== 16000) { fail('当前浏览器无法以所需格式录音，请尝试 Edge 或 Chrome。'); return; }

      const url = new URL('/ws/banban-voice', location.href);
      url.protocol = url.protocol === 'https:' ? 'wss:' : 'ws:';
      socket = new WebSocket(url);
      socket.onopen = () => { if (!closed) socket.send(csrf); };
      socket.onclose = socket.onerror = () => fail('连不上学校语音服务，请重试或继续打字。');
      socket.onmessage = ({data}) => {
        if (closed) return;
        let reply;
        try { reply = JSON.parse(data); }
        catch { fail('语音服务返回异常，请重试。'); return; }
        if (reply.type === 'ready' && !worklet) {
          clearTimeout(timer);
          timer = setTimeout(() => fail('录音已超时，请分短句重试。'), 24000);
          try {
            source = audio.createMediaStreamSource(media);
            worklet = new AudioWorkletNode(audio, 'banban-pcm', {channelCount: 1, channelCountMode: 'explicit'});
            worklet.onprocessorerror = () => fail('录音已中断，请重试。');
            worklet.port.onmessage = ({data: frame}) => {
              if (closed || socket.readyState !== WebSocket.OPEN) return;
              if (socket.bufferedAmount > 48 * 1024) { fail('网络太慢，语音未发送，请重试。'); return; }
              if (frame.finished) socket.send('finish');
              else socket.send(frame.pcm);
            };
            media.getAudioTracks().forEach(track => { track.onended = () => fail('麦克风连接已中断，请检查后重试。'); });
            source.connect(worklet).connect(audio.destination);
            events.ready();
          } catch { fail('麦克风未能开始录音，请检查设备后重试。'); }
        } else if (reply.type === 'partial') events.partial(reply.text);
        else if (reply.type === 'final') { close(); events.final(reply.text); }
        else if (reply.type === 'error') fail(reply.text || '语音识别暂时不可用，请重试。');
      };
    }

    timer = setTimeout(() => fail('语音启动超时，请确认麦克风权限后重试。'), 12000);
    void connect().catch(error => {
      const messages = {
        NotAllowedError: '麦克风未获授权，请在站点设置中允许后重试。',
        NotFoundError: '未找到麦克风，请连接设备后重试。',
        NotReadableError: '麦克风无法读取，请检查设备是否被占用。'
      };
      fail(messages[error.name] || '语音输入未能启动，请重试或继续打字。');
    });
    return {close, finish: () => worklet?.port.postMessage('finish')};
  }

  function mount(client) {
    const input = client.root.querySelector('#bbInput');
    const send = client.root.querySelector('#bbSend');
    const placeholder = input.placeholder;
    const mic = document.createElement('button');
    mic.type = 'button';
    mic.className = 'bb-voice-button bb-web-voice-button';
    mic.innerHTML = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" aria-hidden="true"><g class="bb-mic-icon"><rect x="9" y="2.5" width="6" height="12" rx="3"/><path d="M5.5 10.5v1a6.5 6.5 0 0 0 13 0v-1M12 18v3.5M9 21.5h6"/></g><rect class="bb-mic-stop" x="6.5" y="6.5" width="11" height="11" rx="2.5" fill="currentColor" stroke="none"/></svg>';
    mic.setAttribute('aria-description', '音频由学校服务转写，文字留在输入框。');
    input.before(mic);

    const cancel = document.createElement('button');
    cancel.type = 'button';
    cancel.className = 'bb-send bb-web-voice-cancel';
    cancel.textContent = '取消';
    cancel.setAttribute('aria-label', '取消语音输入');
    send.after(cancel);
    let recording = null, draft = null, disposed = false, working = false, revision = 0;
    let voiceTurn = false, voicePlayed = false, speaking = false, utteranceCount = 0, speechRevision = 0;
    function paint(state, label = '', transcript = '') {
      const active = state !== 'off' && state !== 'error';
      mic.dataset.state = state;
      const action = state === 'listening' ? '结束录音' : state === 'connecting' || state === 'finishing' ? '取消语音输入' : '开始语音输入';
      mic.setAttribute('aria-label', action);
      mic.title = action;
      if (!active && document.activeElement === cancel) mic.focus({preventScroll: true});
      cancel.hidden = !active;
      send.hidden = active;
      input.placeholder = active ? label : placeholder;
      if (!active && draft) {
        const original = draft;
        draft = null;
        input.readOnly = false;
        if (transcript) {
          const text = original.text ? original.text + '\n' + transcript : transcript;
          client.acceptTranscript(text);
          input.setSelectionRange(text.length, text.length);
          input.scrollTop = input.scrollHeight;
        } else {
          input.value = original.text;
          input.setSelectionRange(original.start, original.end, original.direction);
          client.composeState();
          input.scrollTop = original.scroll;
        }
      }
      if (transcript && input.value.length > input.maxLength) {
        client.setDraftStatus('草稿超过 2000 字，请删减后发送。', true);
      } else client.setDraftStatus(label, state === 'error');
    }
    function stopRecording(state = 'off', label = '') {
      revision++;
      recording?.close(); recording = null;
      paint(state, label);
    }
    function stopSpeaking() {
      speechRevision++;
      if (speaking) window.speechSynthesis.cancel();
      speaking = false;
    }
    function speak(text) {
      const synthesis = window.speechSynthesis;
      const voice = synthesis?.getVoices().find(item => item.localService && /^zh[-_]/i.test(item.lang));
      text = String(text || '').replace(/```[\s\S]*?```/g, '详细内容请看文字结果。')
        .replace(/!?\[([^\]]*)\]\([^)]*\)/g, '$1').replace(/[`*_]/g, '').trim().slice(0, 1000);
      if (!voice || !text || utteranceCount >= 48) return;
      const utterance = new SpeechSynthesisUtterance(text);
      utterance.voice = voice; utterance.lang = 'zh-CN';
      const ticket = speechRevision;
      utterance.onend = utterance.onerror = () => { if (ticket === speechRevision) speaking = synthesis.pending || synthesis.speaking; };
      utteranceCount++; speaking = true; synthesis.speak(utterance);
    }
    function toggle() {
      if (working || disposed) return;
      if (recording) {
        if (mic.dataset.state !== 'listening') { stopRecording(); return; }
        paint('finishing', '正在转写…'); recording.finish(); return;
      }
      if (!window.isSecureContext || !navigator.mediaDevices?.getUserMedia || !window.AudioWorkletNode) {
        paint('error', '请在 HTTPS 页面用支持录音的浏览器打开。'); return;
      }
      const csrf = window.ICeClass.state.csrf;
      if (!csrf) { paint('error', '登录已失效，请刷新后重试。'); return; }
      if (!navigator.onLine) { paint('error', '网络已断开，请联网后重试。'); return; }
      if (!client.canRecord()) { paint('error', '对话尚未就绪，请稍后重试。'); return; }
      const ticket = ++revision;
      stopSpeaking();
      client.draftChanged();
      draft = {text: input.value, start: input.selectionStart, end: input.selectionEnd, direction: input.selectionDirection, scroll: input.scrollTop};
      input.value = '';
      input.readOnly = true;
      paint('connecting', '正在连接麦克风…');
      client.composeState();
      const valid = () => !disposed && ticket === revision && !document.hidden && window.ICeClass.state.csrf === csrf;
      recording = capture(csrf, {
        ready: () => paint('listening', '正在听…'),
        partial: text => {
          if (!valid() || typeof text !== 'string' || text === input.value) return;
          input.value = text;
          client.composeState();
          input.scrollTop = input.scrollHeight;
        },
        final: text => {
          recording = null;
          if (!valid()) { paint('off'); return; }
          const transcript = String(text || '').trim();
          if (!/[\p{L}\p{N}]/u.test(transcript) || /(?:<|\[)\s*(?:unk|unknown)\s*(?:>|\])|\uFFFD/i.test(transcript)) {
            paint('error', '没听清，请靠近麦克风再说一遍。'); return;
          }
          paint('off', '转写完成，待发送', transcript);
        },
        error: text => {
          recording = null;
          paint('error', text);
        }
      });
    }
    const hide = () => { voiceTurn = false; stopRecording(); stopSpeaking(); };
    const visibility = () => { if (document.hidden) hide(); };
    const offline = () => {
      if (recording) stopRecording('error', '网络已断开，请联网后重试。');
    };
    const clearError = () => { if (mic.dataset.state === 'error') paint('off'); };
    mic.addEventListener('click', toggle);
    cancel.addEventListener('click', () => stopRecording());
    input.addEventListener('input', clearError);
    document.addEventListener('visibilitychange', visibility);
    window.addEventListener('offline', offline);
    paint('off');

    return {
      context: () => ({mode: 'voice'}),
      hide,
      cancelRecording: () => {
        if (!recording) return false;
        stopRecording(); return true;
      },
      begin: mode => {
        working = true; voiceTurn = mode === 'voice'; voicePlayed = false; utteranceCount = 0;
        mic.setAttribute('aria-disabled', 'true');
        if (!voiceTurn) {
          if (recording) stopRecording();
          stopSpeaking();
        }
      },
      event: event => {
        if (!voiceTurn || document.hidden) return;
        if (event.type === 'speech') { voicePlayed = true; speak(event.text); }
        if (event.type === 'done' && !voicePlayed) speak(event.message.content);
      },
      settled: () => { working = voiceTurn = false; mic.removeAttribute('aria-disabled'); },
      dispose: () => {
        if (disposed) return;
        disposed = true; hide();
        document.removeEventListener('visibilitychange', visibility);
        window.removeEventListener('offline', offline);
        input.removeEventListener('input', clearError);
        mic.remove(); cancel.remove();
      }
    };
  }

  window.ICeClassBanbanWebVoice = {mount};
})();
