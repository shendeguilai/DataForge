(() => {
  'use strict';
  const el = id => document.getElementById(id);
  const adminPath = '/api/admin/classrooms';
  const roomPath = '/api/classroom/rooms';
  const cards = new Map();
  const labels = {PENDING:'等待学生确认', SHARING:'正在共享', DECLINED:'学生已拒绝', ENDED:'共享已结束',
    INTERRUPTED:'共享已中断', EXPIRED:'本次邀请或共享已到期', REVOKED:'授权已撤销', MOVED:'设备已调座'};
  let admin = false, rooms = [], selected = null, detail, revision = 0, device, refreshTimer;
  function tag(name, text, style) {
    const node = document.createElement(name);
    if (text !== undefined) node.textContent = text;
    if (style) node.className = style;
    return node;
  }
  function message(text) { el('message').textContent = text; el('message').hidden = !text; }
  function action(fn) {
    return async event => {
      const button = event?.submitter || event?.currentTarget;
      if (button?.disabled) return;
      if (button) button.disabled = true;
      try { await fn(event); }
      catch (e) {
        if (el('deviceDialog').open) el('deviceMessage').textContent = e.message;
        else window.DataForgeUI.toast(e.message, {variant:'error'});
      } finally { if (button?.isConnected) button.disabled = false; }
    };
  }
  async function api(path, method = 'GET', data) {
    const options = {method, cache:'no-store', signal:AbortSignal.timeout(10000)};
    if (data !== undefined) { options.headers = {'Content-Type':'application/json'}; options.body = JSON.stringify(data); }
    const result = await fetch(path, options);
    if (!result.ok) {
      const body = await result.json().catch(() => ({}));
      throw new Error(body.error || ('请求未成功（' + result.status + '）'));
    }
    return result.status === 204 ? null : result.json();
  }
  const clock = ms => ms ? new Date(ms).toLocaleTimeString('zh-CN',{hour12:false}) : '—';
  const stamp = ms => ms ? new Date(ms).toLocaleString('zh-CN',{hour12:false}) : '—';
  const usage = window.ClassroomPolicyUI({api,tag,stamp,roomPath,adminPath});
  function clearFrame(card) {
    card.key = '';
    clearTimeout(card.expiry);
    if (card.url) URL.revokeObjectURL(card.url);
    card.url = null;
    card.img.removeAttribute('src');
    card.img.hidden = true;
    card.caption.hidden = false;
  }
  function resetCards() {
    for (const card of cards.values()) clearFrame(card);
    cards.clear();
    el('seats').replaceChildren();
  }
  function choose(id) {
    selected = id; detail = null;
    usage.close();
    resetCards(); el('roomBody').hidden = true;
    el('history').replaceChildren(); el('roomAdmin').open = false;
    if (el('deviceDialog').open) el('deviceDialog').close();
    refresh();
  }
  function drawRooms() {
    const buttons = rooms.map(room => {
      const button = tag('button', room.name, 'cr-room-choice');
      button.type = 'button';
      button.dataset.room = room.id;
      button.setAttribute('aria-pressed', String(room.id === selected));
      button.append(tag('span', room.online + '/' + room.capacity));
      button.onclick = () => choose(room.id);
      return button;
    });
    const active = document.activeElement?.dataset.room;
    el('roomList').replaceChildren(...buttons);
    if (active) buttons.find(b => b.dataset.room === active)?.focus({preventScroll:true});
    el('totals').textContent = rooms.length + ' 间教室 · ' + rooms.reduce((n,r) => n+r.online,0) + ' 台在线';
    el('adminTools').hidden = !admin;
  }
  function newCard(id) {
    const node = tag('article', undefined, 'cr-seat'), header = tag('header'), thumb = tag('div', undefined,'cr-thumb');
    const title = tag('strong'), status = tag('span', undefined,'cr-status'), img = tag('img'), caption = tag('span');
    img.alt = '本次课堂共享的最新画面'; img.hidden = true;
    const meta = tag('p', undefined,'cr-meta'), footer = tag('footer'), invite = tag('button'), manage = tag('button','设备管理');
    const policies = tag('button','软件与策略');
    policies.onclick = () => usage.open(detail.room,id,admin);
    thumb.append(img,caption); header.append(title,status); footer.append(invite,policies,manage); node.append(header,thumb,meta,footer);
    const card = {node,title,status,img,caption,meta,invite,manage,policies,seat:null,key:''};
    invite.onclick = action(async () => {
      const s = card.seat;
      if (s.visit && (s.mine || admin)) await api(roomPath+'/'+selected+'/finish','POST',{seatId:id});
      else {
        const result = await api(roomPath+'/'+selected+'/invite','POST',{seatId:id});
        message(result.count ? '已发出邀请，等待学生确认。' : '这台电脑暂时无法接收邀请。');
      }
      await refresh();
    });
    manage.onclick = action(() => openDevice(card.seat));
    el('seats').append(node);
    cards.set(id,card);
    return card;
  }
  async function loadFrame(card, seat, serverTime) {
    if (!seat.mine || !seat.frameAt || document.hidden) { clearFrame(card); return; }
    const key = seat.visit + '/' + seat.frameAt;
    if (card.key === key) return;
    clearFrame(card);
    const life = 30000 - (serverTime-seat.frameAt);
    if (life <= 0) return;
    card.key = key;
    card.expiry = setTimeout(() => clearFrame(card), life);
    try {
      const res = await fetch('/api/classroom/seats/'+seat.id+'/frame?visit='+encodeURIComponent(seat.visit),
        {cache:'no-store',signal:AbortSignal.timeout(8000)});
      if (!res.ok || res.status===204) throw new Error();
      const blob = await res.blob();
      if (card.key !== key || !card.node.isConnected || document.hidden) return;
      card.url = URL.createObjectURL(blob); card.img.src = card.url;
      card.img.hidden = false; card.caption.hidden = true;
    } catch { if (card.key === key) clearFrame(card); }
  }
  function drawDetail(data) {
    detail = data;
    el('roomBody').hidden = false; el('emptyState').hidden = true;
    el('roomTitle').textContent = data.room.name;
    el('roomCount').textContent = data.room.online + ' 台在线，共 ' + data.room.capacity + ' 个座位';
    el('roomAdmin').hidden = !admin;
    for (const s of data.seats) {
      const c = cards.get(s.id) || newCard(s.id);
      c.seat = s;
      c.title.textContent = String(s.number).padStart(2,'0') + ' 号';
      c.status.textContent = s.online ? '● 在线' : s.paired ? '离线' : '未绑定';
      c.status.classList.toggle('online',s.online);
      c.caption.textContent = labels[s.state] || (s.desktopReady ? '尚未共享' : s.online ? '等待学生端登录' : '暂无画面');
      c.meta.textContent = s.lastSeen ? '最后联系 ' + clock(s.lastSeen) : '尚无联系记录';
      c.invite.textContent = s.visit ? (s.mine || admin ? '结束预览' : '其他教师正在使用') : '邀请预览';
      c.invite.disabled = s.visit ? !(s.mine || admin) : !s.desktopReady;
      c.manage.hidden = !admin;
      c.policies.hidden = !s.paired;
      loadFrame(c,s,data.serverTime);
    }
    if (admin) {
      const teacherKey = JSON.stringify(data.room.teachers);
      if (el('teachers').dataset.key !== selected+teacherKey) {
        el('teachers').dataset.key = selected+teacherKey;
        el('teachers').replaceChildren(...data.room.teachers.map(name => {
          const li = tag('li',name), remove = tag('button','撤销');
          remove.onclick = action(async () => {
            await api(adminPath+'/'+selected+'/teachers/'+encodeURIComponent(name),'DELETE'); await refresh();
          });
          li.append(remove); return li;
        }));
      }
    }
  }
  async function refresh() {
    const request = ++revision;
    clearTimeout(refreshTimer);
    try {
      const dashboard = await api(roomPath);
      if (request !== revision) return;
      rooms = dashboard.rooms; admin = dashboard.admin;
      if (!rooms.some(r => r.id === selected)) { selected = rooms[0]?.id || null; usage.close(); resetCards(); detail = null; }
      drawRooms();
      if (selected) {
        const state = await api(roomPath+'/'+selected);
        if (request === revision) drawDetail(state);
      } else {
        el('roomBody').hidden = true; el('emptyState').hidden = false;
        el('emptyState').textContent = admin ? '新建教室后，即可为学生机分配座位。' : '当前账号尚未分配教室。';
      }
    } catch (e) {
      if (request !== revision) return;
      resetCards(); detail = null; el('roomBody').hidden = true; el('emptyState').hidden = false;
      el('roomList').replaceChildren(); el('adminTools').hidden = true;
      el('emptyState').textContent = '无法读取教室状态。'+e.message;
      if (el('deviceDialog').open) el('deviceDialog').close();
      usage.close();
    } finally { if (request === revision && !document.hidden) refreshTimer = setTimeout(refresh,4000); }
  }
  async function openDevice(seat) {
    const originRoom = selected;
    device = seat;
    el('deviceTitle').textContent = detail.room.name+' · '+seat.number+' 号座位';
    el('deviceInfo').textContent = seat.paired ? '已配对 · 客户端 '+(seat.version || '等待首次上报') : '等待设备配对';
    el('deviceMessage').textContent = ''; el('pairResult').hidden = true;
    el('issueCode').hidden = seat.paired; el('unlink').hidden = !seat.paired; el('moveForm').hidden = !seat.paired;
    el('destination').replaceChildren(); el('deviceDialog').showModal();
    if (!seat.paired) return;
    const details = await Promise.all(rooms.map(r => api(roomPath+'/'+r.id)));
    if (!el('deviceDialog').open || device !== seat || selected !== originRoom) return;
    for (const d of details) for (const s of d.seats.filter(s => !s.paired)) {
      el('destination').add(new Option(d.room.name+' · '+s.number+' 号',s.id));
    }
    el('moveForm').hidden = el('destination').options.length===0;
  }
  el('issueCode').onclick = action(async () => {
    const result = await api(adminPath+'/seats/'+device.id+'/code','POST');
    const code = el('pairResult'); code.textContent = result.code+'（有效至 '+clock(result.expiresAt)+'）'; code.hidden = false;
  });
  el('unlink').onclick = action(async () => {
    if (!confirm('解除绑定将立即结束该设备的共享，并撤销它的凭据。继续吗？')) return;
    await api(adminPath+'/seats/'+device.id+'/device','DELETE'); el('deviceDialog').close(); await refresh();
  });
  el('moveForm').onsubmit = action(async event => {
    event.preventDefault();
    await api(adminPath+'/seats/'+device.id+'/move','POST',{target:el('destination').value});
    el('deviceDialog').close(); await refresh();
  });
  el('inviteRoom').onclick = action(async () => {
    const result = await api(roomPath+'/'+selected+'/invite','POST',{});
    message('已向 '+result.count+' 台可用学生机发出邀请。'); await refresh();
  });
  el('endLesson').onclick = action(async () => { await api(roomPath+'/'+selected+'/finish','POST',{}); await refresh(); });
  el('openPolicies').onclick = () => usage.open(detail.room,null,admin);
  el('createRoom').onclick = () => el('createDialog').showModal();
  document.querySelectorAll('[data-close]').forEach(b => b.onclick = () => b.closest('dialog').close());
  el('createForm').onsubmit = action(async event => {
    event.preventDefault();
    const result = await api(adminPath,'POST',{name:el('roomName').value,capacity:Number(el('capacity').value)});
    el('createDialog').close(); el('createForm').reset(); choose(result.id);
  });
  el('grantForm').onsubmit = action(async event => {
    event.preventDefault();
    await api(adminPath+'/'+selected+'/teachers','PUT',{username:el('teacherName').value});
    el('grantForm').reset(); await refresh();
  });
  el('showHistory').onclick = action(async () => {
    const id = selected, rows = await api(adminPath+'/'+id+'/history');
    if (id !== selected) return;
    const list = tag('ol');
    for (const row of rows) list.append(tag('li',row.teacher+' · '+row.seat+' 号 · '+stamp(row.requestedAt)+' 邀请 · '+
      (row.acceptedAt ? clock(row.acceptedAt)+' 开始 · ' : '')+(labels[row.outcome] || '服务已重启')+(row.endedAt ? ' '+clock(row.endedAt) : '')));
    el('history').replaceChildren(rows.length ? list : tag('p','暂无查看记录'));
  });
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) { ++revision; clearTimeout(refreshTimer); for (const card of cards.values()) clearFrame(card); }
    else refresh();
  });
  window.addEventListener('pagehide', () => { usage.close(); resetCards(); });
  refresh();
})();
