(() => {
  'use strict';
  const $ = id => document.getElementById(id);
  const host = window.parent.ReadingRocketBridge, requester = window.frameElement;
  const mainVideo = $('main-video'), finalVideo = $('final-video'), dashboard = $('dashboard');
  const modal = $('settings-modal'), startOverlay = $('start-overlay'), pauseButton = $('pause-btn');
  const clamp = (value, min, max) => Math.max(min, Math.min(max, value));
  const storageKey = 'reading_rocket_v1';
  let stored;
  try { stored = JSON.parse(localStorage.getItem(storageKey)); } catch {}
  const durations = [30, 60, 120], oldDurations = [8, 16, 32];
  const savedDuration = oldDurations.includes(stored?.duration)
    ? durations[oldDurations.indexOf(stored.duration)] : stored?.duration;
  const config = {
    threshold: Number.isFinite(stored?.threshold) ? clamp(Math.round(stored.threshold), 5, 90) : 30,
    duration: durations.includes(savedDuration) ? savedDuration : 60,
    targetCount: Number.isFinite(stored?.targetCount) ? clamp(Math.round(stored.targetCount), 1, 180) : 10
  };
  // Carry the teacher's chosen pace into the slower classroom timings once.
  if (oldDurations.includes(stored?.duration)) {
    try { localStorage.setItem(storageKey, JSON.stringify(config)); } catch {}
  }
  let readingRun = 0;
  let phase = 'ready', charge = 0, cellProgress = 0, audio = null, epoch = 0, disposed = false;
  let timer = null, toastTimer = null, lastSample = 0, lastPaint = 0, smoothVolume = 0;
  let signalOn = false, riseSince = null, quietSince = null;
  const playPromises = new WeakMap();
  let soundOn = false, settingsOpen = false, pointerInside = false, hiddenLaunch = false;
  const icon = '<svg class="carrot-mark rocket-mark" viewBox="0 0 32 32" aria-hidden="true"><path d="m11 23 5 8 5-8" fill="#f3ac48"/><path d="M10 23V12c0-5 3-9 6-11 3 2 6 6 6 11v11Z" fill="#fffdf7" stroke="#55736b" stroke-width="1.6"/><path d="m10 16-5 8 5-2m12-6 5 8-5-2" fill="#76988d" stroke="#55736b" stroke-width="1.4"/><circle cx="16" cy="12" r="3" fill="#b2d5dc" stroke="#55736b" stroke-width="1.3"/><path d="M11 7h10m-11 13h12" stroke="#dc9c52" stroke-width="2"/></svg>';
  document.querySelector('.dash-title').innerHTML = icon + '<span>火箭升空</span>';
  startOverlay.querySelector('h1').textContent = '火箭升空';
  startOverlay.querySelector('p').textContent = '一起朗读，为火箭积蓄升空的能量。';
  $('big-start-btn').textContent = '开始蓄能';
  const welcome = document.createElement('div'); welcome.className = 'welcome-card';
  welcome.innerHTML = '<div class="welcome-emblem">' + icon + '</div>';
  while (startOverlay.firstChild) welcome.append(startOverlay.firstChild);
  const footnote = document.createElement('small'); footnote.className = 'welcome-footnote';
  footnote.textContent = '点击开始，自动全屏并连接麦克风。首次使用请允许麦克风。';
  welcome.append(footnote); startOverlay.append(welcome);
  $('db-val').parentElement.firstChild.textContent = '相对声量：';
  $('progress-val').parentElement.firstChild.textContent = '当前能量格：';
  document.querySelectorAll('.stat-label').forEach((label, index) => { label.textContent = index ? '发射目标 / 格' : '已蓄能 / 格'; });
  $('audio-btn').textContent = '开启音效'; pauseButton.textContent = '暂停';
  $('settings-btn').textContent = '设置'; $('fullscreen-btn').textContent = '全屏';
  modal.querySelector('h2').textContent = '火箭升空设置';
  const labels = modal.querySelectorAll('.slider-group > label');
  labels[0].firstChild.textContent = '声音门槛：'; labels[0].htmlFor = 'input-threshold';
  labels[1].textContent = '每格能量的蓄能时长';
  labels[2].firstChild.textContent = '发射所需能量：'; labels[2].lastChild.textContent = ' 格'; labels[2].htmlFor = 'input-target';
  $('input-threshold').nextElementSibling.textContent = '相对数值，会随麦克风与摆放位置变化；短暂停顿不会立刻停住。';
  $('input-target').nextElementSibling.textContent = '蓄满目标能量后，自动点火并播放完整升空片段。';
  $('speed-warning').hidden = true;
  $('save-settings-btn').textContent = '保存并继续';
  $('copyright-container').replaceChildren(); $('copyright-container').hidden = true;
  modal.setAttribute('role', 'dialog'); modal.setAttribute('aria-modal', 'true'); modal.setAttribute('aria-label', '火箭升空设置');
  modal.inert = true; modal.setAttribute('aria-hidden', 'true');
  $('settlement-text').setAttribute('role', 'status');
  for (const [index, value] of durations.entries()) {
    const input = document.querySelector(`input[name="duration"][value="${oldDurations[index]}"]`);
    input.value = value;
    input.nextElementSibling.textContent = `${['快速', '普通', '慢速'][index]} · ${value} 秒`;
  }
  const paceNote = document.createElement('div'); paceNote.className = 'help';
  paceNote.textContent = '时间越长，蓄能越慢。声音达标后按设定速度推进。';
  labels[1].closest('.slider-group').append(paceNote);
  for (const id of ['input-threshold', 'input-target']) {
    const input = $(id), wrapper = document.createElement('div'); wrapper.className = 'slider-stepper';
    input.before(wrapper); wrapper.append(input);
    for (const step of [-1, 1]) {
      const button = document.createElement('button'); button.type = 'button'; button.className = 'step-button'; button.textContent = step < 0 ? '−' : '＋';
      button.setAttribute('aria-label', `${step < 0 ? '减少' : '增加'}${id === 'input-threshold' ? '声音门槛' : '目标能量'}`);
      button.addEventListener('click', () => { input.value = clamp(Number(input.value) + step, Number(input.min), Number(input.max)); input.dispatchEvent(new Event('input', { bubbles: true })); });
      if (step < 0) wrapper.prepend(button); else wrapper.append(button);
    }
  }
  const reveal = document.createElement('button'); reveal.id = 'rocket-reveal'; reveal.type = 'button'; reveal.setAttribute('aria-label', '显示火箭操作'); document.body.append(reveal);
  function resetSignal() { signalOn = false; riseSince = quietSince = null; }
  function isLaunch() { return ['launching', 'launch-paused', 'complete'].includes(phase); }
  function activeVideo() { return isLaunch() ? finalVideo : mainVideo; }
  function paintState() {
    document.body.dataset.phase = phase;
    $('pulled-num').textContent = charge; $('target-num-display').textContent = config.targetCount;
    const progress = isLaunch() ? 1 : cellProgress;
    document.body.dataset.progress = progress.toFixed(6);
    $('progress-val').textContent = Math.floor(progress * 100) + '%';
    $('progress-fill').style.width = '100%'; $('progress-fill').style.transform = `scaleX(${progress})`;
    $('vol-bar').style.width = '100%'; $('vol-bar').style.transform = `scaleX(${smoothVolume / 100})`;
    $('db-val').textContent = Math.round(smoothVolume); $('vol-line').style.left = config.threshold + '%';
    pauseButton.dataset.paused = String(['paused', 'launch-paused'].includes(phase));
    pauseButton.textContent = phase === 'complete' ? '再来一轮' : ['paused', 'launch-paused'].includes(phase) ? '继续' : '暂停';
    pauseButton.disabled = phase === 'opening';
    $('big-start-btn').disabled = phase === 'opening';
    $('big-start-btn').textContent = phase === 'opening' ? '正在准备…' : '开始蓄能';
    $('status-label').textContent = {
      ready: '准备发射', opening: '正在准备', paused: '已暂停', 'launch-paused': '已暂停', launching: '点火升空', complete: '升空成功'
    }[phase] || (settingsOpen ? '设置中' : signalOn ? '朗读蓄能中' : '等待朗读');
    syncControls();
  }
  function toast(text) {
    $('settlement-text').textContent = text; $('settlement-text').classList.add('is-visible');
    clearTimeout(toastTimer); toastTimer = setTimeout(() => $('settlement-text').classList.remove('is-visible'), 2600);
  }
  function stopAudio() {
    const old = audio; audio = null;
    old?.source.disconnect(); old?.stream.getTracks().forEach(track => track.stop()); old?.context.close().catch(() => {});
    host.release(requester); smoothVolume = 0; resetSignal();
  }
  async function connectAudio(token) {
    const stream = await host.capture({ audio: { echoCancellation: false, noiseSuppression: false, autoGainControl: false } }, requester);
    if (disposed || token !== epoch) { stream.getTracks().forEach(track => track.stop()); throw new DOMException('cancelled', 'AbortError'); }
    let context, source;
    try {
      context = new (window.AudioContext || window.webkitAudioContext)(); source = context.createMediaStreamSource(stream);
      const analyser = context.createAnalyser(); analyser.fftSize = 256; analyser.minDecibels = -100; analyser.maxDecibels = -30; analyser.smoothingTimeConstant = .8;
      source.connect(analyser); audio = { stream, context, source, analyser, spectrum: new Uint8Array(analyser.frequencyBinCount) };
      await context.resume(); if (disposed || token !== epoch) throw new DOMException('cancelled', 'AbortError');
      stream.getAudioTracks().forEach(track => track.addEventListener('ended', () => {
        if (token !== epoch || phase !== 'running') return;
        pause(); host.fail('麦克风已断开。请检查连接后点“继续”。', requester);
      }));
    } catch (error) {
      source?.disconnect(); stream.getTracks().forEach(track => track.stop()); context?.close().catch(() => {});
      if (audio?.context === context) audio = null; throw error;
    }
  }
  const mediaWaits = new Set();
  function waitForMedia(video) {
    if (video.readyState >= 2 && !video.error) return Promise.resolve();
    return new Promise((resolve, reject) => {
      const timeout = setTimeout(() => finish(new Error('video-timeout')), 12000);
      function ready() { if (video.readyState >= 2) finish(); }
      function failed() { if (video.dataset.failed === 'true') finish(new Error('video-unavailable')); }
      function cancel() { finish(new DOMException('cancelled', 'AbortError')); }
      function finish(error) {
        clearTimeout(timeout); video.removeEventListener('loadeddata', ready); video.removeEventListener('canplay', ready); video.removeEventListener('error', failed); mediaWaits.delete(cancel);
        if (error) reject(error); else resolve();
      }
      mediaWaits.add(cancel); video.addEventListener('loadeddata', ready); video.addEventListener('canplay', ready); video.addEventListener('error', failed);
      if (video.dataset.failed === 'true') failed();
    });
  }
  function safePlay(video) {
    if (video.readyState < 2 || video.seeking || video.error || !video.paused || playPromises.has(video)) return;
    const opening = video.play(); playPromises.set(video, opening);
    opening?.catch(error => {
      if (disposed || error.name === 'AbortError') return;
      if (phase === 'running' || phase === 'launching') pause();
      host.fail('视频暂时无法播放，请点“继续”重试。', requester);
    }).finally(() => { if (playPromises.get(video) === opening) playPromises.delete(video); });
  }
  async function start(resuming = false) {
    if (disposed || !['ready', 'paused', 'complete'].includes(phase)) return;
    const previousPhase = phase, token = ++epoch;
    phase = 'opening'; paintState(); host.clearMessage();
    try {
      await host.enterFullscreen(); if (disposed || token !== epoch) return;
      await Promise.all([connectAudio(token), waitForMedia(mainVideo), waitForMedia(finalVideo)]);
      if (disposed || token !== epoch) return;
      if (!resuming) { ++readingRun; charge = 0; cellProgress = 0; mainVideo.currentTime = 0; finalVideo.pause(); finalVideo.currentTime = 0; }
      mainVideo.style.display = 'block'; finalVideo.style.display = 'none';
      startOverlay.style.display = 'none'; dashboard.style.display = 'flex';
      phase = 'running'; lastSample = performance.now(); lastPaint = 0; resetSignal();
      host.clearMessage(); paintState(); timer = requestAnimationFrame(tick);
    } catch (error) {
      if (disposed || token !== epoch) return;
      ++epoch; stopAudio(); phase = previousPhase; paintState();
      if (error.message?.startsWith('video-')) host.fail('火箭视频未能加载。请检查 rocket.mp4 和 rocket-final.mp4 后重新开始活动。', requester);
      else if (['NotAllowedError', 'PermissionDeniedError'].includes(error.name)) host.fail(`未获麦克风权限。请在 Edge 允许使用麦克风，再点“${previousPhase === 'paused' ? '继续' : '开始蓄能'}”重试。`, requester);
      else if (previousPhase === 'paused') host.fail('麦克风未能连接。请检查连接与权限后点“继续”。', requester);
      else host.fail('麦克风未能连接。请检查连接与浏览器权限，再点“开始蓄能”重试。', requester);
    }
  }
  function launch() {
    if (phase !== 'running') return;
    mainVideo.pause(); cancelAnimationFrame(timer); timer = null; ++epoch; stopAudio();
    window.parent.ReadingIntegration.completed('launches', '火箭发射');
    phase = 'launching'; mainVideo.style.display = 'none'; finalVideo.style.display = 'block'; finalVideo.currentTime = 0;
    finalVideo.muted = !soundOn; finalVideo.playbackRate = 1;
    paintState(); toast('能量已满，向星空出发！'); safePlay(finalVideo);
  }
  function completeCharge() {
    if (phase !== 'running' || settingsOpen || document.hidden) return;
    ++charge; window.parent.ReadingIntegration.completed('energy', '能量格');
    if (charge >= config.targetCount) { launch(); return; }
    cellProgress = 0; paintState(); toast(`已蓄满 ${charge} 格能量，继续朗读。`);
  }
  function tick(now) {
    if (disposed || phase !== 'running') return;
    timer = requestAnimationFrame(tick);
    if (now - lastSample < 1000 / 30) return;
    const dt = Math.min(100, now - lastSample); lastSample = now;
    let volume = 0;
    if (!document.hidden && audio?.context.state === 'running') {
      audio.analyser.getByteFrequencyData(audio.spectrum);
      let sum = 0; for (const n of audio.spectrum) sum += n;
      volume = Math.min(100, sum / audio.spectrum.length / 80 * 100);
    }
    smoothVolume += (volume - smoothVolume) * (1 - Math.exp(-dt / 120));
    if (document.hidden || settingsOpen || !audio?.stream.active) { resetSignal(); mainVideo.pause(); }
    else {
      if (charge >= config.targetCount) { launch(); return; }
      if (signalOn) {
        riseSince = null;
        if (smoothVolume < Math.max(0, config.threshold - 4)) { quietSince ??= now; if (now - quietSince >= 650) { signalOn = false; quietSince = null; } }
        else quietSince = null;
      } else {
        quietSince = null;
        if (smoothVolume >= config.threshold) { riseSince ??= now; if (now - riseSince >= 120) { signalOn = true; riseSince = null; } }
        else riseSince = null;
      }
      if (signalOn) {
        // A 24 fps clip stretched to 60 seconds presents only 4 fps. Keep
        // preparation motion at native speed; time each energy cell separately.
        cellProgress = Math.min(1, cellProgress + dt / (config.duration * 1000));
        if (cellProgress >= 1) completeCharge();
        else safePlay(mainVideo);
      } else mainVideo.pause();
    }
    if (now - lastPaint >= 125) { lastPaint = now; paintState(); }
  }
  function pause() {
    if (!['running', 'launching'].includes(phase)) return;
    const launching = phase === 'launching'; activeVideo().pause();
    phase = launching ? 'launch-paused' : 'paused';
    cancelAnimationFrame(timer); timer = null; ++epoch; stopAudio(); paintState();
  }
  function togglePause() {
    if (phase === 'complete') start();
    else if (phase === 'paused') start(true);
    else if (phase === 'launch-paused') { phase = 'launching'; paintState(); if (!document.hidden) safePlay(finalVideo); }
    else pause();
  }
  function updatePinned() {
    const focus = dashboard.contains(document.activeElement) && document.activeElement.matches(':focus-visible');
    document.body.dataset.controlsPinned = String(settingsOpen || pointerInside || focus);
  }
  function syncControls() {
    const immersive = window.parent.ReadingDesktop?.isFullscreen() ?? Boolean(window.parent.document.fullscreenElement);
    const visible = window.parent.document.getElementById('classic-view').dataset.panelVisible === 'true';
    if (!visible) { pointerInside = false; updatePinned(); }
    document.body.dataset.immersive = String(immersive);
    document.body.dataset.controlsVisible = String(visible); dashboard.inert = !visible; dashboard.setAttribute('aria-hidden', String(!visible));
    $('fullscreen-btn').textContent = immersive ? '退出全屏' : '全屏';
    reveal.hidden = document.body.dataset.panelManaged === 'true' || visible || ['ready', 'opening'].includes(phase);
  }
  function openSettings() {
    if (phase === 'opening') return;
    settingsOpen = true; resetSignal(); activeVideo().pause();
    $('input-threshold').value = config.threshold; $('set-threshold-val').textContent = config.threshold;
    $('input-target').value = config.targetCount; $('set-target-val').textContent = config.targetCount;
    document.querySelector(`input[name="duration"][value="${config.duration}"]`).checked = true;
    modal.classList.add('visible'); modal.inert = false; modal.setAttribute('aria-hidden', 'false'); updatePinned();
    host.controls('mouse', true); $('input-threshold').focus(); paintState();
  }
  function saveSettings() {
    if (!settingsOpen) return;
    config.threshold = Number($('input-threshold').value); config.targetCount = Number($('input-target').value);
    config.duration = Number(document.querySelector('input[name="duration"]:checked').value);
    try { localStorage.setItem(storageKey, JSON.stringify(config)); } catch {}
    settingsOpen = false; modal.classList.remove('visible'); modal.inert = true; modal.setAttribute('aria-hidden', 'true');
    if (phase === 'launching' && !document.hidden) safePlay(finalVideo);
    $('settings-btn').focus(); updatePinned(); paintState(); host.hideControls();
  }
  $('big-start-btn').addEventListener('click', () => start()); pauseButton.addEventListener('click', togglePause);
  $('settings-btn').addEventListener('click', openSettings); $('save-settings-btn').addEventListener('click', saveSettings);
  $('fullscreen-btn').addEventListener('click', () => host.fullscreen());
  $('audio-btn').addEventListener('click', () => {
    soundOn = !soundOn; mainVideo.muted = finalVideo.muted = !soundOn;
    $('audio-btn').textContent = soundOn ? '关闭音效' : '开启音效'; $('audio-btn').classList.toggle('on', soundOn); $('audio-btn').setAttribute('aria-pressed', String(soundOn));
  });
  $('audio-btn').setAttribute('aria-pressed', 'false'); mainVideo.muted = finalVideo.muted = true;
  mainVideo.loop = true; mainVideo.playbackRate = 1;
  for (const [id, valueId] of [['input-threshold', 'set-threshold-val'], ['input-target', 'set-target-val']]) $(id).addEventListener('input', () => { $(valueId).textContent = $(id).value; });
  finalVideo.addEventListener('canplay', () => { if (phase === 'launching' && !settingsOpen && !document.hidden) safePlay(finalVideo); });
  finalVideo.addEventListener('seeked', () => { if (phase === 'launching' && !settingsOpen && !document.hidden) safePlay(finalVideo); });
  finalVideo.addEventListener('ended', () => {
    if (!['launching', 'launch-paused'].includes(phase)) return;
    phase = 'complete'; paintState(); toast('升空成功，每一声朗读都算数。');
  });
  for (const video of [mainVideo, finalVideo]) {
    let fallback = false;
    video.addEventListener('error', () => {
      if (disposed) return;
      if (!fallback) { fallback = true; video.src = video === mainVideo ? 'rocket.mp4' : 'rocket-final.mp4'; video.load(); return; }
      video.dataset.failed = 'true'; pause(); host.fail('火箭视频未找到。请检查 rocket.mp4 和 rocket-final.mp4 后重新开始活动。', requester);
    });
  }
  reveal.addEventListener('pointermove', event => { if (event.pointerType !== 'touch') host.controls(event.pointerType); });
  reveal.addEventListener('pointerdown', event => { event.preventDefault(); host.controls(event.pointerType); });
  reveal.addEventListener('focus', () => { if (reveal.matches(':focus-visible')) { host.controls('keyboard', true); pauseButton.focus(); } });
  dashboard.addEventListener('pointermove', event => { if (event.pointerType !== 'touch') { pointerInside = true; updatePinned(); host.controls(event.pointerType, true); } });
  dashboard.addEventListener('pointerleave', () => { pointerInside = false; updatePinned(); host.hideControls(); });
  dashboard.addEventListener('pointerdown', event => { if (event.pointerType === 'touch') host.controls('touch'); });
  dashboard.addEventListener('focusin', updatePinned); dashboard.addEventListener('focusout', () => { setTimeout(() => { updatePinned(); host.hideControls(); }, 0); });
  document.addEventListener('keydown', event => {
    if (event.key === 'Escape') { event.preventDefault(); if (settingsOpen) saveSettings(); else host.exitFullscreen(); }
    if (event.code === 'Space' && !['INPUT', 'BUTTON'].includes(event.target.tagName) && !settingsOpen) { event.preventDefault(); togglePause(); }
    if (event.key === 'Tab' && settingsOpen) {
      const elements = [...modal.querySelectorAll('button,input')].filter(el => !el.disabled), first = elements[0], last = elements.at(-1);
      if (event.shiftKey && document.activeElement === first) { event.preventDefault(); last.focus(); }
      else if (!event.shiftKey && document.activeElement === last) { event.preventDefault(); first.focus(); }
    }
  });
  document.addEventListener('visibilitychange', () => {
    resetSignal();
    if (document.hidden) { mainVideo.pause(); hiddenLaunch = phase === 'launching' && !finalVideo.paused; finalVideo.pause(); }
    else if (hiddenLaunch && phase === 'launching' && !settingsOpen) { hiddenLaunch = false; safePlay(finalVideo); }
  });
  const controlObserver = new MutationObserver(syncControls);
  controlObserver.observe(window.parent.document.getElementById('classic-view'), { attributes: true, attributeFilter: ['data-panel-visible', 'class'] });
  window.disposeReadingRocket = () => {
    if (disposed) return;
    disposed = true; ++epoch; cancelAnimationFrame(timer); clearTimeout(toastTimer); controlObserver.disconnect();
    for (const cancel of [...mediaWaits]) cancel();
    mainVideo.pause(); finalVideo.pause(); stopAudio();
  };
  window.addEventListener('pagehide', window.disposeReadingRocket);
  paintState(); syncControls();
  window.ReadingMonitor = { getState() {
    const targetLabel = document.getElementById('target-num-display');
    if (targetLabel) targetLabel.textContent = config.targetCount;
    const thresholdLine = document.getElementById('vol-line');
    if (thresholdLine) thresholdLine.style.left = config.threshold + '%';
    // Keep statistics polling separate from the settings dialog's draft.

    return { mode: 'rocket', run: readingRun, active: phase === 'running' && !settingsOpen, volume: smoothVolume };
  } };
})();
