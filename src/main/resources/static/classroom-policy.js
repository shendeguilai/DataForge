(() => {
  'use strict';
  const labels = {OFF:'不限制', ALLOW:'白名单', BLOCK:'黑名单', INHERIT:'继承教室'};
  const connections = {UNPAIRED:'未配对', OFFLINE:'离线', AWAITING_CLIENT:'等待策略客户端',
    POLICY_OFFLINE:'策略连接离线', ONLINE:'在线'};
  const receipts = {APPLIED:'已应用', PENDING:'待确认', UNMANAGED:'本机未启用管控',
    UNSUPPORTED:'客户端不支持', CONFLICT:'存在冲突', FAILED:'应用失败', PARTIAL:'部分应用'};
  const configured = {apps:'已写入，待 Windows 确认', web:'已写入，待浏览器验证'};
  const pageSize = 30;

  window.ClassroomPolicyUI = ({api, tag, stamp, roomPath, adminPath}) => {
    const el = id => document.getElementById(id);
    const dialog = el('policyDialog');
    let scope, data, inventory, inventoryKey, editor, timer, request = 0;
    let inventoryLimit = pageSize, optionsLimit = pageSize;

    function notice(text) {
      el('policyNotice').textContent = text;
      el('policyNotice').hidden = !text;
    }
    function closeEdit() {
      editor = null;
      el('policyForm').hidden = true;
      el('policyForm').reset();
      el('policyAppOptions').replaceChildren();
    }
    function close() {
      ++request;
      clearTimeout(timer);
      scope = data = inventory = inventoryKey = null;
      closeEdit();
      for (const id of ['inventoryTable','currentPolicy','policyStatuses']) el(id).replaceChildren();
      if (dialog.open) dialog.close();
    }
    function open(room, seatId, admin) {
      close();
      scope = {room, seatId, admin};
      el('policyTitle').textContent = room.name + ' · 软件与使用策略';
      el('inventorySearch').value = '';
      inventoryLimit = pageSize;
      el('policyContent').hidden = true;
      notice('正在读取教室策略…');
      dialog.showModal();
      refresh();
    }
    function seat() { return data?.seats.find(row => row.id === scope.seatId); }
    function paired(row) { return row.connection !== 'UNPAIRED'; }
    function number(value) { return value + ' 号'; }
    function table(headings, rows) {
      const result = tag('table');
      const head = result.createTHead().insertRow();
      for (const label of headings) {
        const cell = tag('th',label); cell.scope = 'col'; head.append(cell);
      }
      const body = result.createTBody();
      for (const row of rows) {
        const tr = body.insertRow();
        for (const value of row) {
          const td = tr.insertCell();
          if (value instanceof Node) td.append(value);
          else td.textContent = value;
        }
      }
      return result;
    }
    function searchable(app, value) {
      return [app.name, app.publisher, app.version || '', ...(app.installations || []).map(x => x.version)]
        .some(field => field.toLocaleLowerCase().includes(value));
    }
    function renderInventory() {
      const selected = seat();
      const rows = selected ? inventory?.apps : inventory?.software;
      const scanned = selected ? Boolean(inventory?.inventoryAt) : data.seats.some(row => row.inventoryAt);
      const scopeText = selected
        ? (inventory?.inventoryAt ? '最近盘点 ' + stamp(inventory.inventoryAt) : (paired(selected) ? '等待设备首次盘点' : '此座位尚未配对'))
        : data.seats.filter(row => row.inventoryAt).length + ' / ' + data.seats.filter(paired).length + ' 台已上报盘点';
      el('inventoryInfo').textContent = scopeText;
      const canScan = scope.admin && (selected ? paired(selected) : data.seats.some(paired));
      el('scanInventory').hidden = !canScan;
      const target = el('inventoryTable');
      const filter = el('inventorySearch').value.trim().toLocaleLowerCase();
      const filtered = rows?.filter(app => searchable(app,filter)) || [];
      el('moreInventory').hidden = filtered.length <= inventoryLimit;
      if (!filtered.length) {
        target.replaceChildren(tag('p', !inventory ? '正在读取盘点…' : rows?.length ? '没有匹配的软件。'
          : scanned ? '最新盘点没有软件条目。' : '暂无盘点。','cr-muted'));
        return;
      }
      const displayed = filtered.slice(0,inventoryLimit);
      target.replaceChildren(selected
        ? table(['软件','版本','发行商','管控能力'], displayed.map(app => [app.name, app.version || '—', app.publisher || '—',
          app.controllable ? '可管控' : '仅盘点']))
        : table(['软件','发行商','安装座位','可管控座位'], displayed.map(app => [app.name, app.publisher || '—',
          app.installations.length + ' 台 · ' + app.installations.map(i => number(i.seat)).join('、'),
          app.installations.filter(i => i.controllable).map(i => number(i.seat)).join('、') || '—'])));
    }
    function appNames() {
      return new Map((inventory?.apps || inventory?.software || []).map(app => [app.id, app]));
    }
    function softwareLabel(app, id) { return app?.name || '未在最新清单中 · ' + id.slice(0,10); }
    function targetDescription() {
      const selected = seat();
      if (selected) return number(selected.number) + '座位 · ' + connections[selected.connection];
      const targets = data.seats.filter(paired);
      const defaults = key => targets.filter(row => !row.overrides[key]).map(row => number(row.number)).join('、') || '暂无';
      return '教室默认 · 已配对 ' + targets.length + ' 台。软件继承座位 ' + defaults('apps') + '。网站继承座位 ' + defaults('web') + '。';
    }
    function ruleView(title, rule, inheritance, apps) {
      const block = tag('section', undefined, 'cr-policy-rule');
      block.append(tag('h4',title),tag('p',labels[rule.mode] + (inheritance ? ' · ' + inheritance : '')));
      if (rule.mode === 'ALLOW' && rule.entries.length === 0)
        block.append(tag('p',apps ? '名单为空，保留 Windows 必要组件、受管浏览器与 DataForge 客户端。'
          : '名单为空，保留 DataForge 课堂服务器访问。','cr-muted'));
      if (rule.mode === 'BLOCK' && rule.entries.length === 0) block.append(tag('p','名单为空。','cr-muted'));
      if (rule.entries.length) {
        const list = tag('ul');
        const names = apps ? appNames() : null;
        for (const entry of rule.entries) {
          const item = tag('li',apps ? softwareLabel(names.get(entry),entry) : entry);
          if (apps) item.title = entry;
          list.append(item);
        }
        block.append(list);
      }
      return block;
    }
    function renderPolicy() {
      const selected = seat();
      const rules = selected?.effective || data.defaults;
      el('policyTargets').textContent = targetDescription();
      el('policyPublishTargets').textContent = targetDescription();
      el('editPolicy').hidden = !scope.admin || Boolean(editor);
      el('editPolicy').disabled = !inventory;
      el('currentPolicy').replaceChildren(
        ruleView('软件',rules.apps,selected && (selected.overrides.apps ? '座位覆盖' : '继承教室'),true),
        ruleView('网站',rules.web,selected && (selected.overrides.web ? '座位覆盖' : '继承教室'),false));
    }
    function resultLabel(row, key) {
      const status = row.report?.[key + 'Status'];
      let receipt = status === 'CONFIGURED' ? configured[key] : (receipts[status] || '待确认');
      if (!paired(row)) receipt = '等待配对';
      else if (row.connection !== 'ONLINE' && status) receipt = '上次回执 · ' + receipt;
      return labels[row.effective[key].mode] + ' · ' + receipt;
    }
    function renderStatuses() {
      const rows = seat() ? [seat()] : data.seats;
      el('policyStatuses').replaceChildren(table(['座位','连接状态','软件','网站','最近回执'], rows.map(row => {
        const link = tag('button', number(row.number), 'cr-policy-link');
        link.type = 'button';
        link.onclick = () => changeScope(row.id);
        const contact = tag('div',connections[row.connection]);
        if (row.lastContact) contact.append(tag('small','最后联系 ' + stamp(row.lastContact)));
        if (row.scanRequested) contact.append(tag('small','等待重新盘点'));
        const report = tag('div',row.reportAt ? stamp(row.reportAt) : '—');
        if (row.report?.detail) report.append(tag('small',row.report.detail));
        return [link,contact,resultLabel(row,'apps'),resultLabel(row,'web'),report];
      })));
    }
    function fillScope() {
      const select = el('policyScope');
      const key = JSON.stringify(data.seats.map(row => [row.id,row.number,paired(row)]));
      if (select.dataset.key !== key) {
        select.dataset.key = key;
        select.replaceChildren(new Option('整个教室',''), ...data.seats.map(row =>
          new Option(number(row.number) + '座位' + (paired(row) ? '' : ' · 未配对'),row.id)));
      }
      select.value = scope.seatId || '';
    }
    async function refresh() {
      if (!scope || !dialog.open) return;
      const sequence = ++request;
      const base = roomPath + '/' + scope.room.id;
      clearTimeout(timer);
      try {
        const next = await api(base + '/policy');
        if (sequence !== request) return;
        data = next;
        fillScope(); renderStatuses(); renderPolicy(); renderInventory();
        el('policyContent').hidden = false;
        if (el('policyNotice').textContent === '正在读取教室策略…') notice('');
        const selected = seat();
        const key = JSON.stringify((selected ? [selected] : data.seats).map(row => [row.id,paired(row),row.inventoryAt]));
        if (key !== inventoryKey) {
          const list = await api(base + '/inventory' + (selected ? '?seatId=' + encodeURIComponent(selected.id) : ''));
          if (sequence !== request) return;
          inventory = list;
          inventoryKey = key;
          renderInventory(); renderPolicy();
          if (editor) renderAppOptions();
        }
      } catch (e) {
        if (sequence !== request) return;
        closeEdit();
        data = inventory = inventoryKey = null;
        el('policyContent').hidden = true;
        for (const id of ['inventoryTable','currentPolicy','policyStatuses']) el(id).replaceChildren();
        notice('无法读取使用策略。' + e.message);
      } finally {
        if (sequence === request && !document.hidden) timer = setTimeout(refresh,4000);
      }
    }
    function changeScope(seatId) {
      if (!scope || scope.seatId === seatId) return;
      scope = {...scope, seatId};
      inventory = inventoryKey = null;
      el('inventorySearch').value = '';
      inventoryLimit = pageSize;
      closeEdit(); notice('');
      fillScope(); renderPolicy(); renderInventory(); renderStatuses();
      refresh();
    }
    function modeOptions(id, value, inherit) {
      const select = el(id);
      const modes = inherit ? ['INHERIT','OFF','ALLOW','BLOCK'] : ['OFF','ALLOW','BLOCK'];
      select.replaceChildren(...modes.map(mode => new Option(labels[mode],mode)));
      select.value = value || 'INHERIT';
    }
    function renderAppOptions() {
      if (!editor) return;
      const names = appNames();
      const filter = el('policyAppSearch').value.trim().toLocaleLowerCase();
      const available = Array.from(names.values()).filter(app => app.controllable || app.installations?.some(i => i.controllable));
      const availableIds = new Set(available.map(app => app.id));
      const retained = Array.from(editor.selected).filter(id => !availableIds.has(id));
      const rows = [...retained.map(id => ({id, label:softwareLabel(names.get(id),id) + ' · 仅保留现有规则'})),
        ...available.filter(app => searchable(app,filter)).map(app => ({id:app.id,
          label:app.name + (app.publisher ? ' · ' + app.publisher : '')}))];
      const choices = rows.slice(0,optionsLimit).map(row => {
        const label = tag('label'), box = tag('input');
        box.type = 'checkbox'; box.checked = editor.selected.has(row.id);
        box.disabled = !box.checked && retained.includes(row.id);
        box.onchange = () => {
          if (box.checked) editor.selected.add(row.id); else editor.selected.delete(row.id);
          updateAppCount();
          if (retained.includes(row.id)) renderAppOptions();
        };
        label.append(box,tag('span',row.label)); return label;
      });
      el('policyAppOptions').replaceChildren(...(choices.length ? choices :
        [tag('p',filter ? '没有匹配的可管控软件。' : '最新盘点暂无可管控软件。','cr-muted')]));
      el('morePolicyApps').hidden = rows.length <= optionsLimit;
      updateAppCount();
    }
    function updateAppCount() { el('selectedAppCount').textContent = '已选择 ' + editor.selected.size + ' 项'; }
    function toggleEntries() {
      el('appPolicyEntries').hidden = !['ALLOW','BLOCK'].includes(el('appPolicyMode').value);
      el('webPolicyEntries').hidden = !['ALLOW','BLOCK'].includes(el('webPolicyMode').value);
    }
    function handle(fn) {
      return async event => {
        event.preventDefault();
        const button = event.submitter || event.currentTarget;
        if (button.disabled) return;
        const origin = scope;
        button.disabled = true;
        try { await fn(origin); }
        catch (error) { if (scope === origin) notice(error.message); }
        finally { button.disabled = false; }
      };
    }
    function rule(mode, entries) { return mode === 'INHERIT' ? null : {mode,entries:mode === 'OFF' ? [] : entries}; }

    el('policyScope').onchange = event => changeScope(event.target.value || null);
    el('inventorySearch').oninput = () => { inventoryLimit = pageSize; renderInventory(); };
    el('moreInventory').onclick = () => { inventoryLimit += pageSize; renderInventory(); };
    el('policyAppSearch').oninput = () => { optionsLimit = pageSize; renderAppOptions(); };
    el('morePolicyApps').onclick = () => { optionsLimit += pageSize; renderAppOptions(); };
    el('appPolicyMode').onchange = el('webPolicyMode').onchange = toggleEntries;
    el('scanInventory').onclick = handle(async origin => {
      const result = await api(adminPath + '/' + origin.room.id + '/inventory/scan','POST',
        origin.seatId ? {seatId:origin.seatId} : {});
      if (scope !== origin) return;
      notice('已请求 ' + result.count + ' 台设备重新盘点。');
      await refresh();
    });
    el('editPolicy').onclick = () => {
      const selected = seat();
      const existing = selected ? selected.overrides : data.defaults;
      editor = {selected:new Set(existing.apps?.entries || [])};
      modeOptions('appPolicyMode',existing.apps?.mode,selected);
      modeOptions('webPolicyMode',existing.web?.mode,selected);
      el('policyDomains').value = (existing.web?.entries || []).join('\n');
      el('policyAppSearch').value = '';
      optionsLimit = pageSize;
      el('editPolicy').hidden = true;
      el('policyForm').hidden = false;
      toggleEntries(); renderAppOptions();
      el('appPolicyMode').focus();
    };
    el('cancelPolicyEdit').onclick = () => {closeEdit(); renderPolicy(); el('editPolicy').focus();};
    el('policyForm').onsubmit = handle(async origin => {
      const route = adminPath + '/' + origin.room.id + (origin.seatId ? '/seats/' + origin.seatId : '') + '/policy';
      await api(route,'PUT',{apps:rule(el('appPolicyMode').value,Array.from(editor.selected)),
        web:rule(el('webPolicyMode').value,el('policyDomains').value.split(/[\s,，;；]+/u).filter(Boolean))});
      if (scope !== origin) return;
      closeEdit();
      notice('已发布使用策略。设备应用情况请查看回执。');
      await refresh();
    });
    dialog.addEventListener('close', () => { if (!dialog.open) close(); });
    document.addEventListener('visibilitychange', () => {
      if (document.hidden) { ++request; clearTimeout(timer); }
      else refresh();
    });
    return {open,close};
  };
})();
