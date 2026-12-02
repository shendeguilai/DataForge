(() => {
  'use strict';
  const el = id => document.getElementById(id);
  const ticket = location.hash.slice(1);
  history.replaceState(null, '', location.pathname);
  let phase = 'loading', stream, publisher, offer, timer, expiry;
  const video = el('preview');
  async function api(path, key, method = 'POST', body, keepalive = false) {
    const headers = {Authorization: 'Bearer ' + key};
    if (body) headers['Content-Type'] = 'image/jpeg';
    const response = await fetch('/api/classroom/share/' + path, {
      method, headers, body, keepalive, credentials:'omit', cache:'no-store', redirect:'error',
      signal: keepalive ? undefined : AbortSignal.timeout(8000)
    });
    if (!response.ok) throw new Error('本次共享已结束或连接已中断');
    return response.status === 204 ? null : response.json();
  }
  function show(message) { el('invitation').textContent = message; }
  function finish(message) {
    const before = phase;
    phase = 'ended';
    clearTimeout(timer); clearTimeout(expiry);
    if (stream) stream.getTracks().forEach(track => track.stop());
    stream = null;
    video.srcObject = null;
    for (const id of ['accept','decline','stop','sharingHelp','preview']) el(id).hidden = true;
    show(message);
    if (publisher) {
      api('stop', publisher, 'POST', undefined, true).catch(() => {});
      publisher = null;
    } else if (offer && before !== 'ended') {
      api('decline', ticket, 'POST', undefined, true).catch(() => {});
    }
  }
  async function thumbnail() {
    if (!video.videoWidth || !video.videoHeight) throw new Error('未收到共享画面');
    const canvas = document.createElement('canvas');
    let scale = Math.min(1, 960 / Math.max(video.videoWidth, video.videoHeight));
    let blob;
    do {
      canvas.width = Math.max(1, Math.round(video.videoWidth * scale));
      canvas.height = Math.max(1, Math.round(video.videoHeight * scale));
      canvas.getContext('2d').drawImage(video, 0, 0, canvas.width, canvas.height);
      blob = await new Promise(resolve => canvas.toBlob(resolve, 'image/jpeg', 0.65));
      scale *= 0.72;
    } while (blob && blob.size > 40 * 1024 && canvas.width > 160);
    if (!blob || blob.size > 128 * 1024) throw new Error('无法生成预览图');
    return blob;
  }
  async function sendFrame() {
    try {
      const blob = await thumbnail();
      if (phase !== 'sharing') return;
      await api('frame', publisher, 'POST', blob);
      if (phase === 'sharing') timer = setTimeout(sendFrame, 10000);
    } catch { if (phase === 'sharing') finish('共享已结束，画面传输已停止。'); }
  }
  el('accept').onclick = async () => {
    if (phase !== 'pending') return;
    phase = 'choosing';
    el('accept').disabled = true;
    try {
      const chosen = await navigator.mediaDevices.getDisplayMedia({video:true, audio:false});
      if (phase !== 'choosing') { chosen.getTracks().forEach(track => track.stop()); return; }
      stream = chosen;
      const track = chosen.getVideoTracks()[0];
      track.onended = track.onmute = () => finish('窗口已关闭或共享已停止。');
      const {publisher: key, remainingMillis} = await api('accept', ticket);
      if (phase !== 'choosing') { await api('stop', key); return; }
      publisher = key;
      phase = 'sharing';
      clearTimeout(expiry);
      expiry = setTimeout(() => finish('本节课已结束。'), remainingMillis);
      el('accept').hidden = el('decline').hidden = true;
      el('stop').hidden = video.hidden = false;
      video.srcObject = chosen;
      show('正在与 ' + offer.teacher + ' 共享你选择的画面。');
      await video.play();
      if (phase === 'sharing') await sendFrame();
    } catch { if (phase !== 'ended') finish('本次共享未开启，或已结束。'); }
  };
  el('decline').onclick = () => finish('已拒绝本次课堂邀请。');
  el('stop').onclick = () => finish('你已结束屏幕共享。');
  window.addEventListener('pagehide', () => finish('共享页面已关闭。'));
  window.addEventListener('offline', () => finish('网络已中断，共享已停止。'));
  (async () => {
    if (!/^[A-Za-z0-9_-]{43}$/.test(ticket)) return finish('请从学生机的 DataForge 课堂邀请进入。');
    if (!navigator.mediaDevices?.getDisplayMedia) return finish('请使用支持屏幕共享的 Edge 或 Chrome，通过 HTTPS 打开邀请。');
    try {
      const data = await api('invitation', ticket, 'GET');
      if (phase === 'ended') return;
      if (data.state !== 'PENDING') return finish('这份邀请已经使用，请等待新的邀请。');
      offer = data;
      phase = 'pending';
      show(data.teacher + ' 邀请你共享屏幕 · ' + data.room + ' · ' + data.seat + ' 号座位');
      el('accept').hidden = el('decline').hidden = el('sharingHelp').hidden = false;
      expiry = setTimeout(() => finish('邀请已过期。'), Math.max(0, data.expiresAt - data.serverTime));
    } catch { finish('这份课堂邀请已经失效。'); }
  })();
})();
