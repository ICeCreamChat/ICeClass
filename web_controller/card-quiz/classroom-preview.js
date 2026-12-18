/* Keep camera signalling, track ownership and folded state local to one classroom. */
'use strict';
window.CardQuizClassroomPreview = function ({session, previewScope, canFollow, scanner, pendingLens, native, liveVideo, renderWheel}) {
  let previewPeer = null, previewSetup = null, phoneLens = null, foldedPreview = '', nextPeerAt = 0, unsupportedScope = '';
  function closePreviewPeer() {
    const peer = previewPeer;
    previewPeer = null; previewSetup = null;
    peer?.close();
  }
  function cameraPreview() {
    const scope = previewScope(), s = session(), phone = s?.source === 'phone';
    const peer = previewPeer;
    const samePhone = phone && canFollow() &&
      peer?.sessionId === s.id && peer.sourceId === s.sourceId;
    if (previewSetup?.scope !== scope) previewSetup = null;
    if (peer && (!samePhone || peer.scope !== scope)) {
      if (!samePhone || !peer.follow) closePreviewPeer();
      else {
        clearTimeout(peer.viewTimer);
        peer.scope = scope; peer.liveKey = ''; peer.viewSent = '';
        if (!scope) peer.send('rest');
      }
    }
    if (phoneLens?.scope !== scope) phoneLens = null;
    if (!scope) { foldedPreview = ''; return null; }
    let key;
    if (phone) {
      if (typeof RTCPeerConnection !== 'function' || scope === unsupportedScope) return null;
      phoneLens ??= {scope,key:scope+'/'+crypto.randomUUID(),hidden:false};
      if (phoneLens.hidden) return null;
      key = phoneLens.key;
      if (peer?.follow && samePhone) {
        const visible = foldedPreview !== key, stamp = key + '/' + visible;
        if (peer.viewSent !== stamp) {
          peer.viewSent = stamp; peer.liveKey = '';
          peer.send(JSON.stringify({view:key,round:s.currentRoundId,generation:s.generation,visible}));
          clearTimeout(peer.viewTimer);
          peer.viewTimer=setTimeout(()=>peer.close(),CardQuizPreview.channelTimeout);
        }
      }
    } else {
      if (!scanner.running && !(scanner.starting && pendingLens())) { foldedPreview = ''; return null; }
      key = scope + '/board-' + scanner.opening;
    }
    return {key,phone,folded:foldedPreview === key};
  }
  function postPreview(view,frame) {
    if (view && !view.folded && CardQuizPreview.validFrame(frame))
      native?.postMessage({type:'preview-frame',key:view.key,frame});
  }
  function previewSignal() {
    const scope = previewScope();
    if (!scope || session().source !== 'phone' || typeof RTCPeerConnection !== 'function' || scope === unsupportedScope) return;
    if (!previewPeer && performance.now() >= nextPeerAt) {
      if (previewSetup?.scope !== scope) previewSetup = {scope, id:crypto.randomUUID()};
      return {id:previewSetup.id, prepare:true};
    }
    if (!previewPeer?.offer) return;
    // Carry the existing connection's offer when the board authorizes the next option.
    return {id:previewPeer.id, ...(previewPeer.offeredGeneration===session().generation ? {} : {offer:previewPeer.offer}), answered:Boolean(previewPeer.pc.remoteDescription)};
  }
  function openPreviewPeer({id, scope}, iceServers, video) {
    let peer;
    try {
      peer = new CardQuizPreview.Peer(id, {
        gatherAll: nextPeerAt > 0 && !phoneLens?.hidden,
        onOpen: () => {
          if (previewPeer !== peer || previewScope() !== scope) return peer.close();
          nextPeerAt = 0;
          if (phoneLens?.hidden) phoneLens = null;
          const view = cameraPreview();
          if (video) peer.send('follow-rounds?');
          peer.send('wide'); peer.send(view?.folded ? 'hide' : 'show'); renderWheel();
        },
        onTrack: track => {
          if (previewPeer !== peer) return;
          peer.track = track; renderWheel();
        },
        onMessage: frame => {
          if (previewPeer !== peer) return;
          if (frame === 'follow-rounds' && video) { peer.follow = true; renderWheel(); return; }
          if (!peer.scope || previewScope() !== peer.scope) return;
          if (frame === 'camera-off') {
            if (phoneLens) phoneLens.hidden = true;
            renderWheel(); return;
          }
          if (CardQuizPreview.validFrame(frame)) postPreview(cameraPreview(),frame);
          else if (typeof frame === 'string' && frame.length <= 65536 && frame[0] === '{') {
            try {
              const message = JSON.parse(frame);
              if (peer.follow && message.seen && message.seen === phoneLens?.key) clearTimeout(peer.viewTimer);
              else if (peer.follow && message.live && message.live === phoneLens?.key && !phoneLens.hidden && foldedPreview !== message.live) {
                peer.liveKey = message.live; renderWheel();
              } else if (message.corners) liveVideo.markers(message.corners);
            } catch { /* Ignore incomplete overlays. */ }
          }
        },
        onClose: () => {
          clearTimeout(peer.viewTimer);
          if (previewPeer !== peer) return;
          if (phoneLens?.scope === peer.scope && !phoneLens.hidden && foldedPreview !== phoneLens.key) phoneLens = null;
          previewPeer = null; nextPeerAt = performance.now()+1500; renderWheel();
        }
      }, iceServers);
      peer.scope = scope; peer.sessionId = session().id; peer.sourceId = session().sourceId; previewPeer = peer;
      void peer.describe('offer',undefined,video).then(sdp => { peer.offer = sdp; }).catch(() => peer.close());
    } catch { nextPeerAt = performance.now()+5000; }
  }
  function acceptPreview(signal, sent, generation) {
    if (sent?.prepare) {
      if (sent.id !== previewSetup?.id || previewSetup.scope !== previewScope() || signal?.preparing) return;
      // Older schools reply with needOffer or no preview capability. Try the original LAN offer.
      openPreviewPeer(previewSetup, signal?.iceServers || [], signal?.video === true);
      previewSetup = null;
      return;
    }
    const peer = previewPeer;
    if (!peer || !sent || peer.id !== sent.id || peer.scope !== previewScope()) return;
    if (signal === undefined) { unsupportedScope = peer.scope; closePreviewPeer(); renderWheel(); return; }
    if (signal?.id !== peer.id) return;
    if (signal.needOffer) peer.offeredGeneration = null;
    else if (sent.offer) peer.offeredGeneration = generation;
    if (signal.answer && !peer.applying && !peer.pc.remoteDescription) {
      peer.applying = true;
      void peer.pc.setRemoteDescription({type:'answer',sdp:signal.answer})
        .then(() => peer.waitForChannel()).catch(() => peer.close());
    }
  }

  function fold(key, folded) {
    foldedPreview = folded ? key : '';
    if (!previewPeer?.follow) previewPeer?.send(foldedPreview ? 'hide' : 'show');
    renderWheel();
  }
  function stopPhone() {
    if (previewPeer?.channel?.readyState !== 'open' || !phoneLens) return false;
    phoneLens.hidden = true;
    previewPeer.send('stop');
    renderWheel();
    return true;
  }
  function display(view) {
    if (!view || view.folded) {
      liveVideo.set(null, null);
      return;
    }
    const track = view.phone ? (!previewPeer?.follow || previewPeer.liveKey === view.key ? previewPeer?.track : null) :
      scanner.stream?.getVideoTracks()[0];
    liveVideo.set(view.key, track);
  }
  return {
    view:cameraPreview, signal:previewSignal, accept:acceptPreview, display, fold, stopPhone,
    close() { closePreviewPeer(); foldedPreview = ''; }
  };
};
