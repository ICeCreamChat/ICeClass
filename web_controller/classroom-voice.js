window.ICeClassVoiceInbox = function createClassroomVoice(deps) {
  'use strict';
  const {state, api, viewVisible, listFeedback, el, formatTime, renderEmpty, actionButton, toast, sessionEnding} = deps;
  const $ = id => document.getElementById(id);
  const owner = state.user;
  const active = () => state.user === owner && !sessionEnding() && !state.sessionExpired;
  let voiceClassLoaded = null, loading = null;

  function classroomVoiceInUse() {
    const list = $("classroomVoiceContainer");
    return [...list.querySelectorAll('audio')].some(audio => !audio.paused) || list.querySelector('[data-voice-playing][aria-busy="true"]') || list.contains(document.activeElement);
  }

  async function loadClassroomVoice({background = false} = {}) {
    if (!active() || !owner?.permissions.receiveClassroomVoice) return;
    const classId = $("classroomVoiceClass").value;
    if (loading?.classId === classId || (background && (loading || classroomVoiceInUse()))) return;
    // Keep mutations completed during this read, without retaining IDs across refreshes.
    const request = {classId, removed: new Set(), played: new Set()};
    const container = $("classroomVoiceContainer"), refresh = $("refreshClassroomVoice");
    loading = request;
    container.setAttribute("aria-busy", "true");
    refresh.setAttribute("aria-disabled", "true");
    if (voiceClassLoaded !== classId) {
      voiceClassLoaded = null; state.classroomVoice = [];
      window.ICeClassUI.preserveFocus(container, () => {
        container.querySelectorAll('audio').forEach(releaseClassroomVoiceAudio);
        container.replaceChildren();
      }, () => $("classroomVoiceClass"));
    }
    if (!background) listFeedback("voiceFeedback", voiceClassLoaded === classId ? "" : "正在载入语音留言…");
    const current = () => request === loading && classId === $("classroomVoiceClass").value && active();
    try {
      const data = await api("/api/classroom-voice" + (classId ? "?classId=" + encodeURIComponent(classId) : ""));
      if (!current() || (background && (!viewVisible('classroom-voice') || classroomVoiceInUse()))) return;
      const messages = (data.messages || []).filter(item => !request.removed.has(item.id));
      for (const item of messages) if (request.played.has(item.id)) item.played_by_me = true;
      const changed = voiceClassLoaded !== classId || JSON.stringify(state.classroomVoice) !== JSON.stringify(messages);
      voiceClassLoaded = classId;
      listFeedback("voiceFeedback"); refresh.querySelector("span").textContent = "刷新";
      if (changed || !container.childElementCount) {
        state.classroomVoice = messages;
        renderClassroomVoice();
      }
    } catch (error) {
      if (!current()) return;
      listFeedback("voiceFeedback", "语音留言载入失败。" + (voiceClassLoaded === classId ? "已保留上次读取的结果。" : "") + " " + error.message);
      refresh.querySelector("span").textContent = "重试";
    } finally {
      if (request === loading) {
        loading = null; container.setAttribute("aria-busy", "false"); refresh.removeAttribute("aria-disabled");
      }
    }
  }

  const pendingVoiceAudio = new WeakMap();
  // Per session: a promise while the receipt is in flight, null after a failed attempt.
  const voiceReceipts = new Map();
  function releaseClassroomVoiceAudio(audio) {
    pendingVoiceAudio.get(audio)?.abort();
    audio.pause();
    const source = audio.getAttribute("src");
    if (source?.startsWith("blob:")) URL.revokeObjectURL(source);
    audio.removeAttribute("src"); audio.load();
  }
  const clearVoicePlayers = () => $("classroomVoiceContainer").querySelectorAll("audio").forEach(releaseClassroomVoiceAudio);

  function renderClassroomVoice() {
    const container = $("classroomVoiceContainer");
    window.ICeClassUI.preserveFocus(container, () => renderVoiceItems(container), () => $("refreshClassroomVoice"));
  }

  function renderVoiceItems(container) {
    container.querySelectorAll("audio").forEach(releaseClassroomVoiceAudio);
    container.replaceChildren();
    if (!state.classroomVoice.length) return renderEmpty(container, "暂无语音留言", "mic");
    for (const item of state.classroomVoice) {
      const node = el("article", "classroom-voice-item");
      const identity = el("div", "wb-voice-identity"), details = el("div");
      details.append(el("h3", "", item.class_name));
      details.append(el("p", "", `${((item.audio_duration_ms || 0) / 1000).toFixed(1)} 秒 · ${formatTime(item.created_at)}`));
      identity.append(window.ICeClassUI.iconNode("mic"), details);
      node.append(identity);
      const player = el("div", "classroom-voice-player");
      const play = el("button", "btn primary");
      const playLabel = el("span", "", "播放语音");
      play.append(window.ICeClassUI.iconNode("play"), playLabel);
      play.type = "button";
      play.dataset.voicePlaying = item.id;
      if (item.played_by_me) voiceReceipts.delete(item.id);
      const status = el("span", "hint", item.played_by_me || voiceReceipts.has(item.id) ? "已播放" : "尚未播放");
      status.setAttribute("role", "status");
      const audio = document.createElement("audio");
      audio.controls = true; audio.preload = "none"; audio.className = "hidden";
      const receipt = el("div", "classroom-voice-receipt");
      const receiptStatus = el("span", "hint");
      receiptStatus.setAttribute("role", "status");
      const retry = actionButton("重试同步已听", confirmPlay);
      receipt.append(receiptStatus, retry);
      receipt.hidden = !voiceReceipts.has(item.id);
      const unsynced = "声音已播放，已听状态未同步。";
      if (!receipt.hidden) receiptStatus.textContent = unsynced;
      let confirmingPlay = false;
      const currentVoice = () => node.isConnected && active();
      async function confirmPlay() {
        if (item.played_by_me || confirmingPlay || !currentVoice()) return;
        confirmingPlay = true;
        retry.setAttribute("aria-disabled", "true");
        if (!receipt.hidden) receiptStatus.textContent = "正在同步已听状态…";
        const pending = voiceReceipts.get(item.id) || api("/api/classroom-voice/" + encodeURIComponent(item.id) + "/played", {method: "POST"});
        voiceReceipts.set(item.id, pending);
        try {
          await pending;
          loading?.played.add(item.id);
          if (voiceReceipts.get(item.id) === pending) voiceReceipts.delete(item.id);
          if (!currentVoice()) return;
          item.played_by_me = true;
          if (!receipt.hidden) {
            receiptStatus.textContent = "已听状态已同步";
            if (document.activeElement === retry) play.focus();
            retry.hidden = true;
          }
        } catch {
          if (voiceReceipts.get(item.id) === pending) voiceReceipts.set(item.id, null);
          if (!currentVoice()) return;
          receipt.hidden = false;
          receiptStatus.textContent = unsynced;
        } finally {
          confirmingPlay = false;
          retry.removeAttribute("aria-disabled");
        }
      }
      audio.addEventListener("playing", confirmPlay);
      play.addEventListener("click", async () => {
        if (pendingVoiceAudio.has(audio) || !currentVoice()) return;
        const controller = new AbortController();
        pendingVoiceAudio.set(audio, controller);
        play.setAttribute("aria-busy", "true"); play.setAttribute("aria-disabled", "true");
        playLabel.textContent = "正在加载…";
        status.textContent = "正在加载语音…";
        try {
          if (!audio.hasAttribute("src")) {
            const blob = await api(item.audio_url, {cache:"no-store", signal:controller.signal, read:response => response.blob()});
            if (!currentVoice() || controller.signal.aborted) return;
            audio.src = URL.createObjectURL(blob);
            audio.classList.remove("hidden");
          } else audio.currentTime = 0;
          await audio.play();
          playLabel.textContent = "重新播放";
          status.textContent = "正在播放";
        } catch (error) {
          const cancelled = controller.signal.aborted;
          releaseClassroomVoiceAudio(audio); audio.classList.add("hidden");
          playLabel.textContent = "播放语音";
          status.textContent = cancelled ? "尚未播放" : error.name === "TimeoutError" ? "语音载入超时，请重试。" :
            [404, 410].includes(error.status) ? "录音已不可用，请刷新列表。" : error.message || "播放失败，请重试。";
        } finally {
          pendingVoiceAudio.delete(audio);
          play.removeAttribute("aria-busy"); play.removeAttribute("aria-disabled");
        }
      });
      audio.addEventListener("ended", () => { playLabel.textContent = "重新播放"; status.textContent = "播放完成"; });
      const actions = el("div", "classroom-voice-actions");
      const deleteButton = actionButton("删除留言", () => deleteClassroomVoice(item, currentVoice));
      deleteButton.classList.add("danger"); deleteButton.dataset.voiceDelete = item.id;
      actions.append(play, deleteButton);
      player.append(actions, status, audio, receipt);
      node.append(player);
      container.append(node);
      if (voiceReceipts.get(item.id)) void confirmPlay();
    }
  }

  async function deleteClassroomVoice(item, currentVoice) {
    if (!currentVoice() || !await window.ICeClassUI.ask({title:'删除语音留言？', message:`将删除 ${item.class_name} 的这条学生语音留言。删除后无法恢复。`, acceptLabel:'删除留言', danger:true}) || !currentVoice()) return;
    try {
      await api(`/api/classroom-voice/${encodeURIComponent(item.id)}`, { method: "DELETE" });
      if (!active()) return;
      loading?.removed.add(item.id);
      voiceReceipts.delete(item.id);
      if (!state.classroomVoice.some(message => message.id === item.id)) return;
      state.classroomVoice = state.classroomVoice.filter(message => message.id !== item.id);
      // A refresh may have replaced this row while the delete was in flight.
      // Leave other players, their downloads and their receipt controls intact.
      const container = $("classroomVoiceContainer");
      const row = container.querySelector(`[data-voice-delete="${CSS.escape(item.id)}"]`)?.closest(".classroom-voice-item");
      if (!row || !state.classroomVoice.length) renderClassroomVoice();
      else window.ICeClassUI.preserveFocus(container, () => {
        row.querySelectorAll("audio").forEach(releaseClassroomVoiceAudio);
        row.remove();
      }, () => $("refreshClassroomVoice"));
      toast("语音留言已删除");
    } catch (error) { if (currentVoice()) toast(error.message); }
  }

  function pause() {
    $("classroomVoiceContainer").querySelectorAll("audio").forEach(audio => {
      pendingVoiceAudio.get(audio)?.abort();
      audio.pause();
    });
  }

  function dispose() {
    loading = null;
    voiceReceipts.clear();
    clearVoicePlayers();
    state.classroomVoice = [];
    $("classroomVoiceContainer").replaceChildren();
    $("classroomVoiceContainer").setAttribute("aria-busy", "false");
    $("refreshClassroomVoice").removeAttribute("aria-disabled");
    listFeedback("voiceFeedback");
  }

  return {load: loadClassroomVoice, inUse: classroomVoiceInUse, pause, clearVoicePlayers, dispose};
};
