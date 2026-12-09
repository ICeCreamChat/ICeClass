(() => {
  'use strict';
  const $=id=>document.getElementById(id), pending=new Map();
  const letters = 'ABCD';
  const {names: subjects} = window.CardQuizSubjects;
  const overlay = $('card-overlay'), overlayContext = overlay.getContext('2d');
  const cardConfirmations = new Map();
  const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)');
  let cornerFrame, cameraHardware;
  const zoomInterval = 100;
  let wakeLock, wakeEpoch = 0, wakeWanted = false, wakePending = false, wakeAfterVisibility = '';
  let user, pair, state, connected=false, pollTimer, polling=false, failures=0, disposed=false, controlBusy=false, uncertain=0, editQuestionId, editContext, cameraIntent=0, captureKey='';
  let cameraOpening=false;
  let followRounds=false, collectingMultiRound='', cardsBeforePause=null;
  const pollTimeout=5000, reconnectGrace=12000;
  const maxPosts = 6, maxReceiptIds = 64, maxTimerDelay = 2147483647;
  let posting = 0, postRetryAt = 0, pollRetryAt = 0, pollRetries = 0, receiptPoll = 0;
  let reconnectTimer;
  const pairStorage = 'iceclass.cardQuizPair';
  const rescan = '请在班班点「手机扫码」，扫新码连接。';
  let scan = null, claimingScan = false, waitingOffline = false;
  const previewFrame = CardQuizPreview.frameSampler();
  let previewPeer = null, previewVisible = false, widePreview = false, previewRetryAt = 0;
  const roundKey = value => value ? [value.sessionId, value.roundId, value.generation].join('/') : '';

  async function requestWakeLock() {
    if (!wakeWanted || document.hidden || wakePending || wakeLock || !navigator.wakeLock) return;
    const epoch = ++wakeEpoch;
    wakePending = true;
    try {
      const lock = await navigator.wakeLock.request('screen');
      if (epoch !== wakeEpoch) {
        await lock.release();
        return;
      }
      if (lock.released) return;
      wakeLock = lock;
      lock.addEventListener('release', () => {
        if (epoch === wakeEpoch && wakeLock === lock) wakeLock = null;
      }, {once:true});
    } catch { /* The next user interaction or foreground capture can retry. */ }
    finally {
      if (epoch === wakeEpoch) wakePending = false;
    }
  }
  async function updateWakeLock(active) {
    if (wakeWanted === active) return;
    wakeWanted = active;
    if (active) return requestWakeLock();
    ++wakeEpoch;
    wakePending = false;
    const previous = wakeLock;
    wakeLock = null;
    try { await previous?.release(); } catch { /* The browser can release the lock first. */ }
  }

  function setZoomLabel(value) {
    const multiplier = Number(value).toLocaleString('zh-CN', {maximumFractionDigits: 2});
    $('camera-zoom').setAttribute('aria-valuetext', multiplier + ' 倍');
    setText('camera-zoom-value', multiplier + '×');
  }
  function showHardware() {
    const track = scanner.running ? scanner.stream?.getVideoTracks()[0] : null;
    if (cameraHardware?.track === track) return;
    clearTimeout(cameraHardware?.zoomTimer);
    cameraHardware = {track};
    const torchControl = $('camera-torch'), zoomControl = $('camera-zoom');
    torchControl.hidden = $('camera-zoom-label').hidden = $('camera-controls').hidden = true;
    setText('camera-control-status', '');
    if (!track?.getCapabilities || !track.applyConstraints) return;
    try {
      const capabilities = track.getCapabilities(), settings = track.getSettings?.() || {};
      const torch = capabilities.torch === true || capabilities.torch?.includes?.(true);
      const zoom = capabilities.zoom;
      const hasZoom = Number.isFinite(zoom?.min) && Number.isFinite(zoom?.max) && zoom.max > zoom.min;
      const constraints = track.getConstraints?.() || {};
      const advanced = [...(constraints.advanced || [])];
      for (const name of ['focusMode', 'exposureMode']) {
        if (capabilities[name]?.includes?.('continuous')) advanced.push({[name]: 'continuous'});
      }
      Object.assign(cameraHardware, {constraints, advanced, wanted: {}, values: {torch: settings.torch ?? false, zoom: settings.zoom ?? zoom?.min}});
      if (torch) {
        torchControl.hidden = false;
        torchControl.setAttribute('aria-pressed', String(cameraHardware.values.torch));
      }
      if (hasZoom) {
        $('camera-zoom-label').hidden = false;
        zoomControl.min = zoom.min;
        zoomControl.max = zoom.max;
        zoomControl.step = zoom.step > 0 ? zoom.step : 'any';
        zoomControl.value = cameraHardware.values.zoom;
        setZoomLabel(zoomControl.value);
      }
      $('camera-controls').hidden = !torch && !hasZoom;
      if (advanced.length > (constraints.advanced?.length || 0)) void applyHardware(cameraHardware);
    } catch { /* Camera capture works with its original settings. */ }
  }
  async function applyHardware(hardware) {
    if (hardware.applying) return;
    hardware.applying = true;
    try {
      while (cameraHardware === hardware) {
        const wanted = hardware.wanted;
        const advanced = [...hardware.advanced, ...Object.entries(wanted).map(([name, value]) => ({[name]: value}))];
        let failed = false, settings = {};
        try {
          await hardware.track.applyConstraints({...hardware.constraints, advanced});
          settings = hardware.track.getSettings?.() || {};
        }
        catch { failed = true; }
        if (cameraHardware !== hardware) return;
        for (const name of Object.keys(wanted)) {
          hardware.values[name] = settings[name] ?? (failed ? hardware.values[name] : wanted[name]);
        }
        if (wanted !== hardware.wanted) continue;
        for (const name of Object.keys(wanted)) wanted[name] = hardware.values[name];
        $('camera-torch').setAttribute('aria-pressed', String(hardware.values.torch));
        if (!$('camera-zoom-label').hidden && hardware.pendingZoom === undefined) {
          $('camera-zoom').value = hardware.values.zoom;
          setZoomLabel($('camera-zoom').value);
        }
        setText('camera-control-status', failed && Object.keys(wanted).length ? '相机设置未应用，请重试。' : '');
        return;
      }
    } finally { hardware.applying = false; }
  }
  function changeHardware(name, value) {
    const hardware = cameraHardware;
    if (!scanner.running || document.hidden || !hardware?.wanted) return;
    hardware.wanted = {...hardware.wanted, [name]: value};
    void applyHardware(hardware);
  }
  function changeZoom(value, flush = false) {
    const hardware = cameraHardware;
    if (!scanner.running || document.hidden || !hardware?.wanted || !Number.isFinite(value)) return;
    hardware.pendingZoom = value;
    setZoomLabel(value);
    const apply = () => {
      hardware.zoomTimer = undefined;
      if (cameraHardware !== hardware) return;
      const zoom = hardware.pendingZoom;
      hardware.pendingZoom = undefined;
      if (zoom !== (hardware.wanted.zoom ?? hardware.values.zoom)) changeHardware('zoom', zoom);
    };
    if (flush) {
      clearTimeout(hardware.zoomTimer);
      apply();
    } else {
      hardware.zoomTimer ??= setTimeout(apply, zoomInterval);
    }
  }

  function clearCorners() {
    if (!cornerFrame) return;
    cornerFrame = null;
    overlayContext?.clearRect(0, 0, overlay.width, overlay.height);
  }
  function drawCorners() {
    if (!cornerFrame || !overlayContext) return;
    const {width, height, cards} = cornerFrame;
    if (overlay.width !== width || overlay.height !== height) {
      overlay.width = width; overlay.height = height;
    } else overlayContext.clearRect(0, 0, width, height);
    const ctx = overlayContext;
    ctx.lineJoin = ctx.lineCap = 'round';
    for (const confirmed of [false, true]) {
      ctx.beginPath();
      const length = confirmed ? .42 : .23;
      for (const {number, points} of cards) {
        if (Boolean(cardConfirmations.get(number)?.confirmed) !== confirmed) continue;
        for (let i = 0; i < points.length; i++) {
          const [x, y] = points[i], [ax, ay] = points[(i + 3) % 4], [bx, by] = points[(i + 1) % 4];
          ctx.moveTo((x + (ax - x) * length) * width, (y + (ay - y) * length) * height);
          ctx.lineTo(x * width, y * height);
          ctx.lineTo((x + (bx - x) * length) * width, (y + (by - y) * length) * height);
        }
      }
      ctx.strokeStyle = '#162d40'; ctx.lineWidth = 5; ctx.stroke();
      ctx.strokeStyle = confirmed ? '#a4ffd3' : '#fff'; ctx.lineWidth = 2.5; ctx.stroke();
    }
  }
  function markConfirmed(command) {
    if (command.action !== 'answer' || roundKey(command) !== captureKey || !commandMatchesState(command)) return;
    const card = cardConfirmations.get(command.payload.cardNumber);
    if (card?.id !== command.id) return;
    card.confirmed = true;
    if (card.buzzed) return;
    card.buzzed = true;
    if (scanner.running && connected && !document.hidden && !reducedMotion.matches) {
      try { navigator.vibrate?.(15); } catch { /* Haptics are optional. */ }
    }
  }

  async function tunePreviewSender(sender, track) {
    try {
      const parameters = sender.getParameters();
      if (!parameters.encodings?.length) return;
      const {width = 640, height = 360} = track.getSettings();
      const scale = Math.max(1, Math.max(width, height) / 640, Math.min(width, height) / 360);
      for (const encoding of parameters.encodings) {
        encoding.scaleResolutionDownBy = scale;
        encoding.maxFramerate = 15;
        encoding.maxBitrate = 450000;
      }
      await sender.setParameters(parameters);
    } catch { /* Optional sender limits never interrupt the camera preview. */ }
  }
  function releasePreview() {
    const peer = previewPeer;
    previewPeer = null;
    previewVisible = widePreview = false;
    $('on-board').hidden = true;
    peer?.close();
  }
  function viewMatchesRound(peer) {
    const view=peer?.view;
    return Boolean(view && connected && !disposed && !document.hidden && state && !state.ended &&
      state.sourceId===pair?.pairId && state.roundStatus==='collecting' && state.roundId===view.round &&
      (state.generation===view.generation || state.questionType==='multiple' && state.generation>view.generation));
  }
  function updatePreviewTrack() {
    const peer=previewPeer;
    if (!peer?.follow) return;
    const currentTrack=scanner.stream?.getVideoTracks()[0];
    // Hold the already authorized view during a short signaling outage. New views need fresh classroom state.
    const keepTrack=reconnectTimer && peer.videoKey===peer.view?.view && peer.sentTrack===currentTrack;
    const track=scanner.running && peer.view?.visible && (viewMatchesRound(peer) || keepTrack) ? currentTrack : null;
    const key=track ? peer.view.view : '';
    if (peer.videoKey===key && peer.sentTrack===track) return;
    peer.videoKey=key; peer.sentTrack=track;
    peer.sentEmptyCorners=false;
    previewVisible=false; $('on-board').hidden=true;
    peer.videoSender.replaceTrack(track).then(()=>{
      if (previewPeer!==peer || peer.videoKey!==key || peer.sentTrack!==track || !track) return;
      void tunePreviewSender(peer.videoSender, track);
      previewVisible=true; $('on-board').hidden=false;
      peer.send(JSON.stringify({live:key}));
    }).catch(()=>peer.close());
  }
  async function connectPreview(signal) {
    if (!signal?.offer || signal.id === previewPeer?.id || !scanner.running || !connected ||
        document.hidden || disposed || state?.sourceId !== pair?.pairId || state?.roundStatus !== 'collecting') return;
    if (performance.now() < previewRetryAt) return;
    releasePreview();
    const path = '/api/card-quiz/pairs/' + encodeURIComponent(pair.pairId) + '/preview';
    let peer;
    const failed = () => {
      previewRetryAt = performance.now() + 3000;
      setText('preview-status','白板取景重连中，仍可收卡。');
    };
    try {
      const track = scanner.stream?.getVideoTracks()[0];
      peer = new CardQuizPreview.Peer(signal.id, {
        gatherAll: previewRetryAt > 0,
        onOpen: () => {
          if (previewPeer === peer) { previewRetryAt=0; setText('preview-status',''); }
        },
        onMessage: value => {
          if (previewPeer !== peer) return;
          if (scan && peer.videoSender && value === 'follow-rounds?') {
            peer.send('follow-rounds');
          } else if (scan && peer.videoSender && value === 'rest') {
            peer.follow=true; peer.view=null;
            stopCamera(true); show();
          } else if (scan && peer.videoSender && typeof value==='string' && value.length<=1024 && value[0]==='{') {
            let view;
            try { view=JSON.parse(value); } catch { return; }
            if (typeof view.view!=='string' || !view.view || typeof view.round!=='string' ||
                !Number.isSafeInteger(view.generation) || typeof view.visible!=='boolean') return;
            peer.follow=true; peer.view=view;
            peer.send(JSON.stringify({seen:view.view}));
            updatePreviewTrack();
            if (followRounds && viewMatchesRound(peer)) void openCamera(true);
          } else if (value === 'wide') widePreview = true;
          else if (value === 'show' || value === 'hide') {
            if (peer.follow) return;
            const visible = value === 'show';
            if (visible === previewVisible) return;
            previewVisible = visible;
            peer.sentEmptyCorners = false;
            $('on-board').hidden = !visible;
            if (peer.videoSender) peer.videoSender.replaceTrack(visible ? track : null).then(() => {
              if (track && peer.videoSender.track === track && previewPeer === peer && previewVisible)
                void tunePreviewSender(peer.videoSender, track);
            }).catch(() => peer.close());
          }
          else if (value === 'stop') { stopCamera(); show(); }
        },
        onClose: () => {
          if (previewPeer !== peer) return;
          releasePreview();
          if (scanner.running) failed();
        }
      }, signal.iceServers || []);
      previewPeer = peer;
      const answer = await peer.describe('answer',signal.offer,track);
      if (previewPeer === peer) await api(path,{id:signal.id,answer});
    } catch {
      if (peer && previewPeer === peer) peer.close();
      else if (!peer) failed();
    }
  }
  function setText(id, message) {
    const element = $(id);
    if (element.textContent !== message) element.textContent = message;
  }
  function feedback(message, kind = '') {
    setText('feedback', message);
    $('feedback').className = ('feedback ' + kind).trim();
  }
  function sendPreview(canvas, markers) {
    const peer = previewPeer;
    const sending = previewVisible && peer?.channel?.readyState === 'open' && !peer.channel.bufferedAmount;
    const showing = scanner.running && connected && !document.hidden;
    if (showing || sending && peer.videoSender) {
      const unit = (value, size) => Math.max(0, Math.min(1, Math.round(10000 * value / size) / 10000));
      const cards = [];
      for (const {id, corners: points} of markers) {
        if (points?.length !== 4 || !points.every(p => Number.isFinite(p?.x) && Number.isFinite(p?.y))) continue;
        cards.push({number: id + 1, points: points.map(p => [unit(p.x, canvas.width), unit(p.y, canvas.height)])});
        if (cards.length === 157) break;
      }
      if (showing && cards.length) {
        const scale = Math.min(1, 720 / Math.max(canvas.width, canvas.height));
        cornerFrame = {width: Math.max(1, Math.round(canvas.width * scale)), height: Math.max(1, Math.round(canvas.height * scale)), cards};
        drawCorners();
      } else clearCorners();
      if (sending && peer.videoSender && (cards.length || !peer.sentEmptyCorners)) {
        peer.sentEmptyCorners = !cards.length;
        peer.send(JSON.stringify({corners: cards.map(card => card.points)}));
      }
    }
    if (sending && !peer.videoSender) {
      const frame = previewFrame(canvas,markers,widePreview);
      if (frame) peer.send(frame);
    }
  }
  const scanner = new CardQuizScanner({
    video: $('camera'),
    waitForFrames: true,
    onPreview: sendPreview,
    onRead: read => captureKey === roundKey(state)
      ? send('answer', {...read, ...(state?.questionType === 'multiple' ? {targetOption: state.activeOption} : {})})
      : Promise.reject(new Error('本轮已变化，请重新举卡。')),
    onStatus: ({kind, message}) => {
      if(kind==='error' && !scanner.running) followRounds=false;
      if (kind !== 'ready') clearCorners();
      $('camera-status').dataset.kind = kind;
      setText('camera-status', kind === 'ready' ? '' : message);
      show();
    }
  });
  const entryQuery=new URLSearchParams(location.search);
  const entrySchool=entryQuery.get('school')?.trim().toLowerCase() || '';
  let initialCode=entryQuery.get('code')||'';
  const linkedSchool = entrySchool || (initialCode ? 'mas22' : '');
  let staffSchool = linkedSchool;
  function savedPair() {
    try { return JSON.parse(sessionStorage.getItem(pairStorage)); } catch { return null; }
  }
  function remember(value) {
    try {
      if (value) sessionStorage.setItem(pairStorage, JSON.stringify(value));
      else sessionStorage.removeItem(pairStorage);
      return true;
    } catch { return false; }
  }
  async function api(path,body,timeout=15000){
    const headers=body?{'Content-Type':'application/json'}:{};
    if(scan) {
      headers['X-ICeClass-Scanner']=scan.key;
      if (scan.school) path += (path.includes('?') ? '&' : '?') + new URLSearchParams({school:scan.school});
    }
    else {
      if (body) headers['X-CSRF-Token']=user?.csrfToken||'';
      if (staffSchool && path.startsWith('/api/card-quiz/')) headers['X-ICeClass-School']=staffSchool;
    }
    const abort = new AbortController(), timer = setTimeout(() => abort.abort(),timeout);
    try {
      const response=await fetch(path,{method:body?'POST':'GET',headers,body:body?JSON.stringify(body):undefined,
        credentials:scan?'omit':'same-origin',redirect:'error',cache:'no-store',signal:abort.signal});
      const value=await response.json().catch(()=>({}));
      if (!response.ok) {
        const error = new Error(value.error || '连接未完成，请重试。');
        error.status = response.status;
        error.code = value.code;
        if (response.status === 429) error.retryAfter = response.headers.get('Retry-After');
        throw error;
      }
      return value;
    } finally { clearTimeout(timer); }
  }
  function retryDelay(header, attempts) {
    const value = header?.trim();
    const seconds = value && /^\d+$/.test(value);
    const delay = seconds ? Number(value) * 1000 : value ? Date.parse(value) - Date.now() : NaN;
    return Number.isFinite(delay) ? Math.max(1000, delay) : Math.min(30000, 1200 * 2 ** Math.min(attempts, 5));
  }
  function showProgress(multiple, inRound) {
    const perOption = multiple && inRound;
    const received = perOption ? state.optionReceived || 0 : state.received;
    const expected = state.expected;
    const label = perOption ? '本项已收' : multiple && !state.noCardPolicy ? '整题完成' : '已收';
    const ring = $('progress-ring');
    const scanned = state.participantCount !== undefined;
    ring.hidden = !state.questionId || !scanned && !expected;
    ring.classList.toggle('three-digits', expected >= 100);
    ring.setAttribute('role', scanned ? 'status' : 'progressbar');
    ring.setAttribute('aria-label', scanned ? label + ' ' + received + ' 人' : label);
    if (scanned) {
      for (const attribute of ['aria-valuemin','aria-valuemax','aria-valuenow','aria-valuetext']) ring.removeAttribute(attribute);
    } else {
      ring.setAttribute('aria-valuemin', '0');
      ring.setAttribute('aria-valuemax', expected || 1);
      ring.setAttribute('aria-valuenow', received);
      ring.setAttribute('aria-valuetext', received + ' / ' + expected + ' 人');
    }
    setText('received', String(received));
    setText('expected', scanned ? ' 人' : ' / ' + expected);
    setText('ring-label', !scanned && !multiple && inRound && expected && received === expected ? '已收齐' : label);
    const arc = $('progress-arc');
    arc.toggleAttribute('hidden', scanned || !received || !expected);
    arc.setAttribute('stroke-dashoffset', expected ? 100 * (1 - received / expected) : 100);

    const sealed = state.roundStatus === 'closed' && state.noCardPolicy === 'abstain';
    const notes = [];
    if (scanned && state.questionNumber > 1) notes.push('本节已参与 ' + state.participantCount + ' 人');
    if (scanned && !state.participantCount) notes.push(sealed ? '本轮未收到卡' : '等待举卡');
    else if (!expected) notes.push('全员免答');
    else if (expected > received && (sealed || (inRound && (scanned || !perOption)))) {
      notes.push((sealed ? '弃权 ' : '待收 ') + (expected - received) + ' 人');
    }
    $('capture-progress').hidden = !state.questionId || !notes.length;
    setText('capture-progress', notes.join(' · '));
    $('multi-progress').hidden = !perOption || !expected;
    setText('multi-progress', perOption ? (state.noCardPolicy === 'abstain' ? '本题已举卡 ' : '整题完成 ') + state.received + (scanned ? ' 人' : ' / ' + expected) : '');
  }

  function showEditor(multiple, editable) {
    $('next-type').disabled = $('next').disabled = !editable;
    $('next-count').disabled = !editable || $('next-type').value === 'boolean';
    $('reveal').disabled = $('question-edit').disabled = !editable || !state.questionId;
    $('edit-value').disabled = $('edit-field').disabled = $('edit-reset').disabled = $('question-edit').disabled;
    if (editQuestionId !== state.questionId) {
      editQuestionId = state.questionId;
      resetEdit();
    }
    const field = $('edit-field').value;
    const multiEdit = multiple && field === 'answer';
    $('edit-multiple-answer').hidden = !multiEdit;
    $('edit-value-label').hidden = multiEdit;
    setText('edit-hint', field === 'tags' ? '知识点用逗号分隔，留空清除' :
      field === 'text' ? '题干，留空清除' : '答案 A-' + letters[state.optionCount - 1] + '，留空清除');
    const options = $('edit-multiple-options');
    if (multiEdit && options.children.length !== state.optionCount) {
      options.innerHTML = [...letters.slice(0, state.optionCount)].map(letter =>
        `<label><input type="checkbox" value="${letter}"><span>${letter}</span></label>`).join('');
    }
    options.querySelectorAll('input').forEach(input => { input.disabled = $('question-edit').disabled; });
  }

  function show() {
    if (showFrame) { cancelAnimationFrame(showFrame); showFrame = 0; }
    $('login').hidden = Boolean(scan || user);
    $('pairing').hidden = Boolean(scan || !user || pair);
    $('capture').hidden = !pair;
    $('round').hidden = !state;
    $('account').hidden = !user || Boolean(pair);
    setText('account', user?.displayName || user?.username || '');
    $('pair-school-code').hidden = !staffSchool;
    setText('pair-school-code', staffSchool ? '学校编码 ' + staffSchool : '');
    $('change-school').hidden = Boolean(linkedSchool || scan || !user || pair);
    $('change-school').disabled = controlBusy;
    $('login-school-code').hidden = !staffSchool;
    setText('login-school-code', staffSchool ? '学校编码 ' + staffSchool : '');
    $('login-school-field').hidden = Boolean(staffSchool);
    $('login-school').required = !staffSchool;
    $('connection').hidden = !pair;
    $('login-form').querySelector('[type=submit]').disabled = controlBusy || !staffSchool && !$('login-school').value;
    $('pair-form').querySelector('button').disabled = controlBusy;
    if (!state) {
      captureKey = '';
      cardConfirmations.clear();
      void updateWakeLock(false);
      setText('connection', failures ? '正在重连' : waitingOffline ? '白板离线' : '正在连接白板');
      setText('disconnect', '断开手机');
      $('stop').hidden = $('stop').disabled = true;
      $('round-tools').hidden = true;
      $('courseware').open = $('question-settings').open = false;
      return;
    }

    const selected = state.source === 'phone' && state.sourceId === pair?.pairId;
    const own = connected && selected && !state.ended;
    const collecting = own && state.roundStatus === 'collecting';
    const reconnecting = Boolean(reconnectTimer && selected && !state.ended);
    const canShowCamera = (own || reconnecting) && state.roundStatus === 'collecting';
    if (!scanner.running && previewPeer && !(previewPeer.follow && (own || reconnecting))) releasePreview();
    const paused = state.roundStatus === 'paused';
    const between = !state.roundId || state.roundStatus === 'closed';
    const inRound = !between && !state.ended;
    const multiple = state.questionType === 'multiple';
    const active = state.activeOption || 'A';
    const nextOption = letters.slice(0, state.optionCount)[letters.indexOf(active) + 1];
    const nextKey = roundKey(state);
    const multiRound = scan && canShowCamera && multiple ? state.roundId : '';
    const sameMultiRound = Boolean(multiRound && multiRound === collectingMultiRound);
    const held = captureKey !== nextKey && sameMultiRound && scanner.running ? scanner.cardsInView() : null;
    if (captureKey !== nextKey || !canShowCamera) {
      if (!sameMultiRound && (cameraOpening || scanner.running)) stopCamera(own);
      setText('camera-status', '');
    }
    if (captureKey !== nextKey) {
      cardConfirmations.clear();
      clearCorners();
    }
    if (wakeAfterVisibility !== nextKey || connected && !collecting) wakeAfterVisibility = '';
    collectingMultiRound = multiRound;
    captureKey = nextKey;

    const awaitingBoard = !selected && failures === 0 && !document.hidden;
    const connection = state.ended ? '已结课' : reconnecting ? '正在重连' : awaitingBoard ? (scan ? '正在连接白板' : '请在白板确认') : !connected ? '白板离线' :
      collecting ? '正在收答' : paused ? '已暂停' : state.roundId ? '已封存' : '已连接';
    setText('connection', connection);
    $('connection').dataset.state = collecting ? 'live' : !own && !state.ended ? 'waiting' : 'idle';
    setText('disconnect', state.ended && !scan ? '连接下一堂课' : '断开手机');
    setText('class-name', [state.className, subjects[state.subjectId] || state.subjectId].filter(Boolean).join(' · '));
    setText('question-number', state.questionId ? '第 ' + state.questionNumber + ' 题' : '尚未出题');
    setText('question-type', !state.questionId ? '' : multiple ? (scan && inRound ? '多选 · 收 ' + active + ' 项' : '多选') : state.questionType === 'boolean' ? '判断' : '单选 A-' + letters[state.optionCount - 1]);
    showProgress(multiple, inRound);

    $('multi-capture').hidden = Boolean(scan) || !multiple || !inRound;
    $('multi-option').disabled = Boolean(scan) || !collecting || controlBusy;
    for (const button of $('multi-option').querySelectorAll('button')) {
      button.hidden = letters.indexOf(button.value) >= state.optionCount;
      button.setAttribute('aria-pressed', String(button.value === active));
    }
    const guide = $('card-guide');
    guide.hidden = !inRound || !(multiple || state.questionType === 'boolean');
    if (!guide.hidden) {
      setText('card-a', multiple ? '选' : '对');
      const raised = multiple && state.noCardPolicy === 'abstain';
      setText('guide-label', raised ? '选才举卡' : '字母朝上');
      setText('card-b', multiple ? (raised ? '改为不选' : '不选') : '错');
      guide.setAttribute('aria-label', raised ? '选才举卡，A 朝上。改为不选时举 B。' : multiple ? 'A 朝上表示选，B 朝上表示不选' : 'A 朝上表示正确，B 朝上表示错误');
    }

    $('start').hidden = Boolean(scan) || !own || !state.questionId || state.roundStatus === 'collecting';
    $('start').disabled = Boolean(scan) || !own || (!between && !paused) || controlBusy || !state.questionId;
    setText('start', paused ? '恢复本轮' : state.roundId ? '重新收答' : '开始收答');
    $('camera-panel').hidden = !canShowCamera;
    $('camera').hidden = !canShowCamera || (!cameraOpening && !scanner.running);
    $('camera-idle').hidden = scanner.running || cameraOpening;
    $('viewfinder').classList.toggle('is-live', scanner.running);
    showHardware();
    void updateWakeLock(canShowCamera && !disposed && !document.hidden && (scanner.running || wakeAfterVisibility === nextKey));
    $('camera-toggle').hidden = !canShowCamera;
    $('camera-toggle').disabled = controlBusy || !collecting && !(reconnecting && (cameraOpening || scanner.running));
    setText('camera-toggle', scanner.running ? '关闭相机' : cameraOpening ? '取消开启' : '开启相机');
    $('camera-toggle').classList.toggle('primary', collecting && !scanner.running && !cameraOpening);
    const canAdvance = !scan && collecting && multiple && Boolean(nextOption);
    $('multi-next').hidden = !canAdvance;
    $('multi-next').disabled = !canAdvance || controlBusy;
    if (canAdvance) setText('multi-next', '下一项 ' + nextOption);
    $('multi-next').classList.toggle('primary', canAdvance && scanner.running);
    const stop = $('stop');
    if (canAdvance && stop.parentElement !== $('link-actions')) $('link-actions').prepend(stop);
    if (!canAdvance && stop.parentElement !== $('round-actions')) $('round-actions').append(stop);
    $('stop').hidden = Boolean(scan) || !own || between;
    $('stop').disabled = Boolean(scan) || !own || between || controlBusy;
    setText('stop', canAdvance ? '提前封存' : '结束收答');
    $('stop').classList.toggle('primary', collecting && scanner.running && !canAdvance);

    const submission = $('submission-status');
    submission.dataset.kind = uncertain ? 'warning' : '';
    const receipts = [];
    if (pending.size) receipts.push(pending.size + ' 条待白板确认');
    if (uncertain) receipts.push(uncertain + ' 条未确认，请核对白板');
    setText('submission-status', receipts.join(' · '));
    $('round-tools').hidden = Boolean(scan) || !between || !own;
    $('question-settings').hidden = !state.questionId;
    if (!between || state.ended) $('courseware').open = $('question-settings').open = false;
    if (!scan) showEditor(multiple, own && between && !controlBusy);
    scanner.reset(nextKey, multiple ? 2 : state.optionCount);
    if (held) scanner.waitForNewPresentation(held);
    scanner.setReading(collecting);
    updatePreviewTrack();
    drawCorners();
  }
  let showFrame = 0;
  function queueShow() {
    if (!showFrame && !disposed) showFrame = requestAnimationFrame(() => { showFrame = 0; show(); });
  }
  function clearReconnect(){
    clearTimeout(reconnectTimer);
    reconnectTimer=undefined;
  }
  function interrupted(message){
    connected=false;
    clearCorners();
    if (scan && !document.hidden && state?.source==='phone' && state.sourceId===pair?.pairId && !state.ended &&
        (cameraOpening || scanner.running || followRounds)) {
      reconnectTimer ??= setTimeout(()=>{
        stopCamera();show();
        feedback('连接尚未恢复。恢复后请点“开启相机”。','warning transport');
      },reconnectGrace);
    } else stopCamera();
    feedback(message,reconnectTimer?'warning transport':'error transport');
    show();
  }
  function stopCamera(keepFollowing=false){
    if (keepFollowing && followRounds && scanner.running) cardsBeforePause=scanner.cardsInView();
    if (!keepFollowing) {
      clearReconnect();
      followRounds=false;
      cardsBeforePause=null;
      collectingMultiRound='';
    }
    ++cameraIntent;
    wakeAfterVisibility = '';
    void updateWakeLock(false);
    clearCorners();
    if (!keepFollowing || !previewPeer?.follow) {
      if (!keepFollowing && previewPeer?.follow) previewPeer.send('camera-off');
      releasePreview();
    }
    previewRetryAt = 0; setText('preview-status','');
    cameraOpening=false;
    scanner.stop();
    showHardware();
    updatePreviewTrack();
    $('camera-status').textContent='';
  }
  async function openCamera(automatic=false){
    if(cameraOpening||scanner.running||!connected||document.hidden||state?.roundStatus!=='collecting')return;
    if (scan?.openOnConnect) { scan.openOnConnect=false; remember(scan); }
    if (cardsBeforePause) {
      scanner.waitForNewPresentation(cardsBeforePause);
      cardsBeforePause=null;
    }
    const intent=++cameraIntent;
    cameraOpening=true;
    $('camera-status').dataset.kind='starting';
    setText('camera-status','请允许相机访问…');
    show();
    const preview=$('camera'), viewport=window.visualViewport;
    const bottom=viewport?viewport.offsetTop+viewport.height:window.innerHeight;
    if(preview.getBoundingClientRect().top>=bottom)preview.scrollIntoView({block:'nearest'});
    try{
      await scanner.start();
      if(intent===cameraIntent && scanner.running) followRounds=Boolean(scan);
    }
    catch(error){
      if(intent!==cameraIntent)return;
      followRounds=false;
      let message=error.message||'相机未能打开，请重试。';
      if(error.name==='NotAllowedError'||error.name==='SecurityError')
        message=automatic ? '点“开启相机”，并允许访问相机。' : '相机权限未开启，请在浏览器的网站设置中允许相机后重试。';
      else if(error.name==='NotSupportedError')message='当前浏览器无法访问相机，请用系统浏览器打开扫码页。';
      else if(error.name==='NotFoundError')message='没有找到摄像头，请检查设备后重试。';
      else if(error.name==='NotReadableError')message='相机暂时无法读取，请关闭其他使用相机的应用后重试。';
      $('camera-status').dataset.kind='error';
      setText('camera-status', message);
    }finally{
      if(intent===cameraIntent){cameraOpening=false;show();}
    }
  }
  function settle(id,value){
    const item=pending.get(id);if(!item)return;
    if(value.status==='confirmed'){
      pending.delete(id);item.resolve(value.result||value);
      if(value.result?.state&&(!state||value.result.state.seq>=state.seq))state=value.result.state;
      markConfirmed(item.command);
      if(item.command.action==='edit_question')feedback('本题已保存。');
      else if(item.command.action==='reveal')feedback('已标记讲解。');
    }else if(value.status==='rejected'){
      pending.delete(id);item.reject(new Error(value.error||'白板拒绝了这次操作。'));feedback(value.error||'操作被拒绝，请核对题目。','error');
    }
    queueShow();
  }
  function unconfirmed(id,message){
    const item=pending.get(id);if(!item)return;
    pending.delete(id);uncertain++;stopCamera();item.reject(new Error(message));feedback(message,'warning');
  }
  function clearPending(message){for(const id of [...pending.keys()])unconfirmed(id,message);}
  function resumeConnection() {
    if (disposed || document.hidden) return;
    if (pair) void poll();
    else if (scan?.invite) void claimScan();
  }
  function schedule(){
    clearTimeout(pollTimer);
    if (!disposed && !document.hidden && (pair || scan?.invite) && !(scan && state?.ended && !pending.size)) {
      const interval = reconnectTimer ? 1200 : Math.min(15000, 1200 * 2 ** failures);
      pollTimer = setTimeout(resumeConnection, Math.min(maxTimerDelay, Math.max(interval, pollRetryAt - Date.now())));
    }
  }
  function leavePair() {
    pair=state=null; connected=false; failures=0; waitingOffline=false;
    postRetryAt = pollRetryAt = pollRetries = 0;
    if (scan) scan={mode:'scan'};
    remember(scan);
  }
  async function poll(){
    if(polling||!pair||disposed||document.hidden)return;
    const startedAt = Date.now();
    if (startedAt < pollRetryAt) { schedule(); return; }
    const currentPair = pair, pairId = pair.pairId;
    polling = true;
    try{
      const query = new URLSearchParams();
      const queried = [...pending.values()].filter(item => item.phase === 'pending' || item.phase === 'unknown')
        .sort((a, b) => a.lastReceiptPoll - b.lastReceiptPoll).slice(0, maxReceiptIds);
      for (const {command} of queried) query.append('commandId', command.id);
      if (scanner.running || scan?.openOnConnect || followRounds) query.set('preview', previewPeer?.id || 'open');
      const search = query.toString();
      const path = '/api/card-quiz/pairs/' + encodeURIComponent(pairId);
      const value = await api(search ? path + '?' + search : path, undefined, pollTimeout);
      if(pair!==currentPair||disposed)return;
      pollRetryAt = pollRetries = 0;
      if (scan && value.state === null) {
        connected=false; failures=0; state=null; waitingOffline=value.boardOnline===false;
        stopCamera();
        feedback(waitingOffline ? '请确认白板联网，并保持扫码圆环打开。' : '',waitingOffline?'warning transport':'');
        rejectStaleQueued();
        show(); return;
      }
      if(!value.state || !Number.isSafeInteger(value.state.seq) || typeof value.connected!=='boolean')
        throw new Error('未收到白板状态。');
      // A throttled POST can resume only after a poll started past its cooldown has checked the round.
      if (postRetryAt && startedAt >= postRetryAt) postRetryAt = 0;
      clearReconnect();
      if(!state||value.state.seq>=state.seq)state=value.state;
      connected=value.connected&&!document.hidden;failures=0;
      if($('feedback').classList.contains('transport') && (connected || state.sourceId!==pairId))feedback('');
      const receipts = new Map((value.receipts || []).map(receipt => [receipt.id, receipt]));
      ++receiptPoll;
      for (const item of queried) {
        const {id} = item.command;
        if (pending.get(id) !== item) continue;
        item.lastReceiptPoll = receiptPoll;
        const receipt = receipts.get(id);
        if (receipt?.status === 'pending') {
          item.phase = 'pending';
          item.missing = 0;
        } else if (receipt) settle(id, receipt);
        else if (item.phase === 'unknown') item.missing++;
        if (item.missing >= 2 || Date.now() - item.sentAt > 60000)
          unconfirmed(id, '操作状态尚未确认，请在白板核对后继续；本手机不会自动重发。');
      }
      rejectStaleQueued();
      if(!value.connected)stopCamera();
      show();
      pumpCommands();
      const autoOpen=(scan?.openOnConnect || followRounds) && connected && state.sourceId===pairId &&
        state.roundStatus==='collecting' && !state.ended && (!previewPeer?.follow || viewMatchesRound(previewPeer));
      const opening=autoOpen && !scanner.running ? openCamera(true) : null;
      const acceptOffer=()=>{
        if (!scanner.running || !connected || pair?.pairId!==pairId || state?.generation!==value.state.generation ||
            state.roundId!==value.state.roundId || state.sourceId!==pairId || state.roundStatus!=='collecting') return;
        if (previewPeer && value.preview?.id !== previewPeer.id && (value.preview || previewPeer.channel?.readyState !== 'open')) releasePreview();
        if (value.preview) void connectPreview(value.preview);
      };
      if (opening) void opening.then(acceptOffer); else acceptOffer();
    }catch(error){
      if(pair!==currentPair||disposed)return;
      if (error.status === 429) {
        pollRetryAt = Date.now() + retryDelay(error.retryAfter, pollRetries++);
        return;
      }
      failures=Math.min(failures+1,4);
      if(error.code==='school_changed' || [401,403,404,410].includes(error.status)){
        stopCamera();
        clearPending('连接已失效，未确认的作答请在白板核对。');
        if(error.status===401 || error.code==='school_changed')user=null;
        leavePair();
        show();
        feedback(scan ? '连接已结束。'+rescan : error.message,'error');
      } else if (!document.hidden) interrupted(scan ? '连接暂时中断，正在重试…' : error.status ? error.message : '网络中断。恢复连接后请核对白板人数。');
    }finally{polling=false;schedule();}
  }
  function commandMatchesState(command) {
    return state && !state.ended && state.source === 'phone' && state.sourceId === pair?.pairId && command.sourceId === state.sourceId &&
      command.sessionId === state.sessionId && command.questionId === state.questionId &&
      command.roundId === state.roundId && command.generation === state.generation &&
      (command.action !== 'answer' || state.roundStatus === 'collecting' &&
        (state.questionType !== 'multiple' || command.payload.targetOption === state.activeOption));
  }
  function rejectStaleQueued() {
    for (const {command, phase} of pending.values()) {
      if (phase === 'queued' && !commandMatchesState(command))
        settle(command.id, {status: 'rejected', error: '题目或收答项已变化，排队操作未发送。请在白板核对。'});
    }
  }
  function pumpCommands() {
    if (disposed || document.hidden || !connected || navigator.onLine === false) return;
    rejectStaleQueued();
    if (postRetryAt) return;
    const preceding = new Set();
    for (const item of pending.values()) {
      if (posting >= maxPosts) break;
      if (item.phase === 'pending' || item.cardKey && preceding.has(item.cardKey)) continue;
      // Preserve the order of changed answers for a single card until the earlier POST is registered.
      if (item.cardKey) preceding.add(item.cardKey);
      if (item.phase !== 'queued') continue;
      item.phase = 'posting';
      item.sentAt = Date.now();
      posting++;
      void postCommand(item);
    }
  }
  async function postCommand(item) {
    const {command} = item, {id} = command;
    try {
      const value = await api('/api/card-quiz/pairs/' + encodeURIComponent(command.sourceId) + '/commands', command);
      if (pending.get(id) !== item) return;
      if (value.status === 'confirmed') settle(id, {status: 'confirmed', result: value});
      else if (value.status === 'rejected') settle(id, value);
      else if (value.status === 'pending') item.phase = 'pending';
      else throw new Error('发送回执未能读取。');
    } catch (error) {
      if (pending.get(id) !== item) return;
      if (error.status === 429) {
        item.phase = 'queued';
        postRetryAt = Math.max(postRetryAt, Date.now() + retryDelay(error.retryAfter, item.retries++));
        if (!commandMatchesState(command)) rejectStaleQueued();
      } else if (error.status && error.status !== 408 && error.status < 500) {
        settle(id, {status: 'rejected', error: error.message});
      } else {
        item.phase = 'unknown';
        if (connected) interrupted('发送尚未确认，请在连接恢复后核对白板。');
      }
    } finally {
      posting--;
      pumpCommands();
    }
  }
  function send(action,payload={},context){
    if(scan && action!=='answer')return Promise.reject(new Error('请在白板操作课堂。'));
    if(!pair||!state||!connected||state.sourceId!==pair.pairId||state.ended)return Promise.reject(new Error('白板尚未连接或采集来源已变化。'));
    if(action==='answer' && state.roundStatus!=='collecting')return Promise.reject(new Error('本轮已停止收答。'));
    if(pending.size>=128)return Promise.reject(new Error('待确认队列已满，请等待白板保存。'));
    if(context&&Object.keys(context).some(key=>context[key]!==state[key]))return Promise.reject(new Error('题目或版本已变化，草稿已保留。请核对后清空重填。'));
    const command={id:crypto.randomUUID(),sessionId:state.sessionId,questionId:state.questionId,roundId:state.roundId,generation:state.generation,sourceId:state.sourceId,action,payload};
    const cardKey = action === 'answer' ? roundKey(command) + '/' + payload.cardNumber : '';
    if (cardKey) {
      const previous = cardConfirmations.get(payload.cardNumber);
      cardConfirmations.set(payload.cardNumber, {id: command.id, confirmed: false, buzzed: previous?.buzzed});
    }
    const result = new Promise((resolve, reject) => pending.set(command.id, {
      command, resolve, reject, cardKey, phase: 'queued', retries: 0, lastReceiptPoll: 0, missing: 0
    }));
    pumpCommands();
    queueShow();
    return result;
  }
  async function claim(){
    try {
      pair=await api('/api/card-quiz/pair',{code:$('code').value.trim().toUpperCase()});
    } catch (error) {
      if (error.status === 401 || error.code === 'school_changed') user = null;
      throw error;
    }
    pair.school = staffSchool;
    remember(pair);state=null;connected=false;uncertain=0;feedback('');show();await poll();
  }
  async function claimScan() {
    if (claimingScan || !scan?.invite || disposed || document.hidden) return;
    if (Date.now() < pollRetryAt) { schedule(); return; }
    const current=scan;
    claimingScan=true;
    try {
      const result=await api('/api/card-quiz/scan',{invite:scan.invite});
      if (disposed || scan!==current) return;
      if (!result.pairId || result.mode!=='scan') {
        leavePair(); feedback('扫码入口未就绪，请在白板重新打开手机扫码。','error'); show(); return;
      }
      scan.pairId=result.pairId;
      pair=scan;
      remember(scan); failures=0; pollRetryAt=pollRetries=0; feedback(''); show();
      await poll();
    } catch (error) {
      if (disposed || scan!==current) return;
      if (error.status === 429) {
        pollRetryAt = Date.now() + retryDelay(error.retryAfter, pollRetries++);
      } else if (error.status>=400 && error.status<500) {
        leavePair(); feedback(error.message,'error');
      } else {
        failures=Math.min(failures+1,4);
        feedback('连接中断，正在重试…','warning transport');
      }
      show(); schedule();
    } finally { claimingScan=false; }
  }
  async function control(task) {
    if (controlBusy) return;
    const trigger = document.activeElement;
    controlBusy = true;
    feedback('');
    show();
    try { await task(); }
    catch (error) { feedback(error.message, 'error'); }
    finally {
      controlBusy = false;
      show();
      if (trigger && trigger !== document.body && document.activeElement === document.body && !document.hidden) {
        const target = [trigger, $('camera-toggle'), $('start'), $('courseware').querySelector('summary'),
          $('disconnect'), $('code'), $('username')].find(el => el.getClientRects().length && !el.matches(':disabled'));
        target?.focus({preventScroll:true});
      }
    }
  }
  async function loadLoginSchools() {
    const select = $('login-school'), retry = $('retry-schools');
    retry.hidden = true;
    select.disabled = true;
    select.replaceChildren(new Option('正在读取学校…', ''));
    try {
      const {schools} = await api('/api/schools');
      select.replaceChildren(new Option('请选择学校', ''), ...schools.map(({name, code}) => new Option(`${name}（${code}）`, code)));
      select.value = schools.length === 1 ? schools[0].code : '';
      select.disabled = false;
    } catch (error) {
      select.replaceChildren(new Option('学校名单未能载入', ''));
      retry.hidden = false;
      feedback(error.message, 'error');
    }
  }
  $('retry-schools').onclick = () => void control(loadLoginSchools);
  $('login-school').onchange = show;
  $('change-school').onclick = () => void control(async () => {
    staffSchool = ''; user = null;
    show(); await loadLoginSchools();
    $('login-school').focus();
  });
  $('login-form').onsubmit = event => {
    event.preventDefault();
    void control(async () => {
      const schoolCode = staffSchool || $('login-school').value;
      if (!schoolCode) return;
      const value = await api('/api/auth/login', {
        username:$('username').value, password:$('password').value, schoolCode
      });
      $('password').value = '';
      user = value.user;
      staffSchool = user.school?.code || schoolCode;
      show();
      if (initialCode) { initialCode = ''; await claim(); }
    });
  };
  $('pair-form').onsubmit=event=>{event.preventDefault();void control(claim);};
  $('start').onclick=()=>void control(async()=>{const intent=++cameraIntent,pairId=pair.pairId,questionId=state.questionId;await send(state.roundStatus==='paused'?'resume_round':'start_round');if(intent===cameraIntent&&!disposed&&!document.hidden&&connected&&pair?.pairId===pairId&&state.questionId===questionId&&state.sourceId===pairId&&state.roundStatus==='collecting')void openCamera();});
  $('stop').onclick=()=>{stopCamera();void control(()=>send('end_round'));};
  $('camera-toggle').onclick=()=>{
    if(cameraOpening||scanner.running){stopCamera();show();}
    else void openCamera();
  };
  $('camera-torch').onclick = () => changeHardware('torch', !(cameraHardware?.wanted?.torch ?? cameraHardware?.values?.torch));
  $('camera-zoom').oninput = event => changeZoom(event.target.valueAsNumber);
  $('camera-zoom').onchange = event => changeZoom(event.target.valueAsNumber, true);
  function switchMultiOption(option){
    if(!option||option===state?.activeOption||controlBusy)return;
    stopCamera();void control(()=>send('set_multi_option',{option}));
  }
  $('multi-option').onclick=event=>switchMultiOption(event.target.closest('button')?.value);
  $('multi-next').onclick=()=>switchMultiOption(letters[letters.indexOf(state?.activeOption)+1]);
  $('next-type').onchange=show;
  $('next').onclick=()=>void control(async()=>{
    await send('add_question',{type:$('next-type').value,options:$('next-type').value==='boolean'?['正确','错误']:Array(Number($('next-count').value)).fill('')});
    $('courseware').open=false;
  });
  $('reveal').onclick=()=>void control(()=>send('reveal',{external:true}));
  const resetEdit=()=>{editContext=null;$('edit-value').value='';$('edit-multiple-options').querySelectorAll('input').forEach(input=>input.checked=false);};
  const captureEdit=()=>{if(!editContext&&state)editContext={sessionId:state.sessionId,questionId:state.questionId,seq:state.seq,generation:state.generation,sourceId:state.sourceId};};
  $('edit-reset').onclick=()=>{
    resetEdit();
    ($('edit-multiple-answer').hidden?$('edit-value'):$('edit-multiple-options').querySelector('input'))?.focus();
  };
  $('edit-field').onchange=()=>{resetEdit();captureEdit();show();};
  $('edit-value').onfocus=captureEdit;
  $('edit-value').oninput=captureEdit;
  $('edit-multiple-options').onchange=()=>{captureEdit();$('edit-value').value=[...$('edit-multiple-options').querySelectorAll('input:checked')].map(input=>input.value).join('');};
  $('question-form').onsubmit=event=>{event.preventDefault();void control(async()=>{
    const context=editContext||{sessionId:state.sessionId,questionId:state.questionId,seq:state.seq,generation:state.generation,sourceId:state.sourceId};
    const payload={expectedSeq:context.seq},field=$('edit-field').value,value=$('edit-value').value;
    if(field==='answer')payload.answer=value.trim().toUpperCase()||null;
    else if(field==='tags')payload.tags=[...new Set(value.split(/[,，]/).map(t=>t.trim()).filter(Boolean))];
    else payload.text=value;
    await send('edit_question',payload,context);resetEdit();
  });};
  $('disconnect').onclick=()=>{
    const checkBoard=pending.size>0||uncertain>0;
    const usingPhone=state&&!state.ended&&state.sourceId===pair?.pairId;
    stopCamera();clearTimeout(pollTimer);clearPending('未确认的操作请在白板核对。');
    leavePair();resetEdit();show();
    feedback(checkBoard?'已断开，未确认的操作请在白板核对。':usingPhone?'已断开。继续收答请在白板换回本机。':scan?rescan:'',checkBoard?'warning':'');
  };
  document.addEventListener('click', requestWakeLock);
  document.addEventListener('keydown', requestWakeLock);
  document.addEventListener('visibilitychange', () => {
    if (!document.hidden) { resumeConnection(); return; }
    const resumeWake = scanner.running ? captureKey : wakeAfterVisibility;
    stopCamera();
    wakeAfterVisibility = resumeWake;
    connected = false;
    clearTimeout(pollTimer);
    show();
  });
  window.addEventListener('offline', () => {
    if (pair && connected && !document.hidden) interrupted('连接暂时中断，正在重试…');
  });
  window.addEventListener('online',resumeConnection);
  window.addEventListener('pagehide',()=>{disposed=true;stopCamera();clearTimeout(pollTimer);clearPending('页面已离开，未确认操作请在白板核对。');});
  window.addEventListener('pageshow',event=>{if(event.persisted){disposed=false;resumeConnection();}});
  window.addEventListener('hashchange',()=>{
    if(new URLSearchParams(location.hash.slice(1)).has('scan'))location.reload();
  });
  (async()=>{try{
    const invite=new URLSearchParams(location.hash.slice(1)).get('scan');
    const saved=savedPair();
    const manual=entryQuery.get('manual')==='1';
    if(invite!==null || (!initialCode && !manual && (saved?.mode==='scan' || !saved?.pairId))){
      scan=saved?.mode==='scan' ? saved : {mode:'scan'};
      if(invite!==null && (!invite || invite!==scan.invite || entrySchool!==(scan.school||''))){
        scan={mode:'scan', ...(entrySchool?{school:entrySchool}:{})};
        if (/^[A-Za-z0-9_-]{32}$/.test(invite)) {
          const bytes=crypto.getRandomValues(new Uint8Array(32));
          scan.invite=invite;
          scan.key=Array.from(bytes,b=>b.toString(16).padStart(2,'0')).join('');
          scan.openOnConnect=true;
        }
      }
      if(remember(scan) && invite!==null)history.replaceState(null,'',location.pathname);
      pair=scan.pairId ? scan : null;
      show();
      feedback(pair ? '' : scan.invite ? '正在连接白板…' : rescan);
      resumeConnection();
      return;
    }
    if(initialCode){
      $('code').value=initialCode;remember(null);
      const query = new URLSearchParams({manual:'1', school:staffSchool});
      history.replaceState(null,'',location.pathname + '?' + query);
    }
    if (!staffSchool && saved?.mode !== 'scan') staffSchool = saved?.school || '';
    const value = await api('/api/session');
    user = value.authenticated && (!staffSchool || (value.user.school?.code || 'mas22') === staffSchool) ? value.user : null;
    if (user) staffSchool ||= user.school?.code || 'mas22';
    show();
    feedback('');
    if (!user) {
      if (!staffSchool) { await loadLoginSchools(); show(); }
      return;
    }
    if(initialCode){
      initialCode='';await claim();return;
    }
    pair = saved?.mode !== 'scan' && (!saved?.school || saved.school === staffSchool) ? saved : null;
    if(pair){show();await poll();}
  }catch(error){show();feedback(error.message,'error');}})();
})();
