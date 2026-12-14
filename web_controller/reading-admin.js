(() => {
  'use strict';
  const $ = id => document.getElementById(id);
  let initialized = false, config = null, report = null, settingsDirty = false, boundClasses = new Set(), reportGeneration = 0;
  let settingsRevision, editorRevision;
  let saving = false;
  const draftLabel = '早读规则', ui = window.ICeClassUI;
  let reportRequest = null, reportQuery = '', rankingSignature = '', dailySignature = '', reportOverview = '';
  let controlsRequest = null, renderedControlClass = '', controlsSignature = '', optionsSignature = '', overviewSignature = '';
  let controlBusy = false, devicesById = new Map();
  const visible = view => !document.hidden && !$(`view-${view}`).classList.contains('hidden');
  const selectedGrades = new Set();
  async function canLeave() {
    if (!await ui.confirmLeave('离开早读统计', {only:draftLabel})) return false;
    if (settingsDirty && config) { settingsDirty = false; renderSettings(true); }
    return true;
  }
  const gradeOf = room => window.ICeClass.readingGrade(room);
  const api = (...args) => window.ICeClass.api(...args);
  const error = e => window.ICeClass.toast(e.message);
  const today = () => new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Shanghai', year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date());
  const duration = seconds => `${Math.floor(seconds / 60)} 分 ${seconds % 60} 秒`;
  const clock = minutes => minutes === 1440 ? '24:00' : `${Math.floor(minutes / 60)}`.padStart(2, '0') + ':' + `${minutes % 60}`.padStart(2, '0');
  const completed = c => [['carrots', '颗萝卜'], ['poems', '篇诗词'], ['badges', '次徽章'], ['launches', '次发射'], ['energy', '格能量']].filter(([k]) => c[k]).map(([k, label]) => c[k] + label).join('、') || '—';
  const minute = text => { const parts = text.split(':').map(Number); return parts[0] * 60 + parts[1]; };
  function node(tag, text, cls) { const n = document.createElement(tag); if (text !== undefined) n.textContent = text; if (cls) n.className = cls; return n; }
  function table(headers, rows, { id, label = '统计明细，可左右滚动' } = {}) {
    const wrap = node('div', undefined, 'table-wrap'), t = document.createElement('table');
    if (id) wrap.id = id;
    wrap.tabIndex = 0; wrap.setAttribute('role', 'region');
    wrap.setAttribute('aria-label', label);
    const head = t.createTHead().insertRow(); headers.forEach(h => { const th = node('th', h); th.scope = 'col'; head.append(th); });
    const body = t.createTBody(); rows.forEach(values => { const row = body.insertRow(); values.forEach(v => row.insertCell().append(v instanceof Node ? v : document.createTextNode(v ?? '—'))); });
    wrap.append(t); return wrap;
  }
  function query() {
    const params = new URLSearchParams({ start: $('readingStart').value, end: $('readingEnd').value, classId: $('readingClass').value });
    if (selectedGrades.size) params.set('grades', [...selectedGrades].join(','));
    return params;
  }
  function addPeriod(value = { weekdays: [1, 2, 3, 4, 5], start: 440, end: 470 }) {
    const row = node('div', undefined, 'reading-period'), days = node('div', undefined, 'reading-days');
    ['一', '二', '三', '四', '五', '六', '日'].forEach((label, i) => {
      const item = node('label'), input = document.createElement('input'); input.type = 'checkbox'; input.value = i + 1; input.checked = value.weekdays.includes(i + 1);
      item.append(input, document.createTextNode('周' + label)); days.append(item);
    });
    const start = document.createElement('input'), end = document.createElement('input');
    start.type = end.type = 'time'; start.required = end.required = true;
    start.value = clock(value.start); end.value = clock(value.end === 1440 ? 0 : value.end);
    start.setAttribute('aria-label', '早读开始时间'); end.setAttribute('aria-label', '早读结束时间');
    end.title = '结束时间 00:00 表示当天结束（24:00）';
    const remove = node('button', '删除时段', 'btn'); remove.type = 'button'; remove.onclick = () => { row.remove(); settingsDirty = true; };
    row.append(days, start, node('span', '至'), end, remove); $('readingPeriods').append(row);
  }
  async function loadSettings(refreshEditor = false, discardDraft = false) {
    if (!['superadmin', 'principal'].includes(window.ICeClass.state.user.role)) return;
    const data = await api('/api/reading/settings');
    config = data.config;
    settingsRevision = data.revision;
    if (discardDraft) settingsDirty = false;
    renderSettings(refreshEditor);
  }
  function renderSettings(refreshEditor) {
    $('readingRuleStatus').textContent = config.enabled ? `已启用统计 · 声量门槛 ${config.threshold} · ${config.periods.length} 个时段 · 北京时间 · 晨读提醒${config.reminderEnabled !== false ? '已开启' : '已关闭'}` : '尚未启用统计。管理员保存统计时段后，各班活动自动计入。';
    $('readingRuleStatus').dataset.enabled = String(config.enabled);
    if (!refreshEditor || settingsDirty) return;
    editorRevision = settingsRevision;
    $('reloadReadingSettings').hidden = true;
    $('readingSettingsError').textContent = '';
    $('readingEnabled').checked = config.enabled; $('readingThreshold').value = config.threshold; $('readingPeriods').replaceChildren(); config.periods.forEach(addPeriod);
    $('readingReminderEnabled').checked = config.reminderEnabled !== false;
  }
  async function saveSettings(event) {
    event?.preventDefault();
    if (saving) return false;
    const form = $('readingSettingsForm');
    const feedback = $('readingSettingsError');
    feedback.textContent = '';
    if (!form.checkValidity()) {
      feedback.textContent = '请检查早读门槛和时段。';
      if (event) { form.closest('details').open = true; form.reportValidity(); }
      return false;
    }
    const num = id => Number($(id).value);
    const value = { revision: editorRevision, enabled: $('readingEnabled').checked, reminderEnabled: $('readingReminderEnabled').checked, threshold: num('readingThreshold'), periods: [...$('readingPeriods').children].map(row => {
      const times = row.querySelectorAll('input[type=time]'); return { weekdays: [...row.querySelectorAll('input[type=checkbox]:checked')].map(n => Number(n.value)), start: minute(times[0].value), end: minute(times[1].value) || 1440 };
    }) };
    const controls = [...form.elements].map(control => [control, control.disabled]);
    saving = true; controls.forEach(([control]) => { control.disabled = true; });
    try {
      const data = await api('/api/reading/settings', { method: 'PUT', body: JSON.stringify(value) });
      config = data.config; settingsRevision = data.revision; settingsDirty = false; renderSettings(true);
      window.ICeClass.toast('早读规则已保存，教室端将在 15 秒内同步。'); return true;
    } catch (e) {
      if (e.data?.code === 'revision_conflict') $('reloadReadingSettings').hidden = false;
      feedback.textContent = e.message || '保存失败，请重试。'; return false;
    } finally { saving = false; controls.forEach(([control, disabled]) => { control.disabled = disabled; }); }
  }
  async function reloadSettings() {
    if (saving || !await ui.ask({title:'重新载入早读规则？', message:'重新载入会放弃未保存的修改。', acceptLabel:'重新载入'})) return;
    const reload = $('reloadReadingSettings'), submit = $('readingSettingsForm').querySelector('[type="submit"]');
    saving = reload.disabled = submit.disabled = true;
    try { await loadSettings(true, true); }
    catch (e) { $('readingSettingsError').textContent = e.message; }
    finally { saving = reload.disabled = submit.disabled = false; }
    if (reload.hidden) submit.focus();
  }
  async function loadReport() {
    const key = query().toString();
    if (reportRequest?.key === key) return reportRequest.promise;
    const promise = fetchReport(key);
    reportRequest = {key, promise};
    try { return await promise; }
    finally { if (reportRequest?.promise === promise) reportRequest = null; }
  }
  async function fetchReport(key) {
    const request = ++reportGeneration;
    $('readingOverview').setAttribute('aria-busy', 'true');
    $('readingRanking').setAttribute('aria-busy', 'true');
    let data;
    try { data = await api('/api/reading/report?' + key); }
    catch (e) {
      if (request === reportGeneration) {
        $('readingOverview').setAttribute('aria-busy', 'false');
        $('readingRanking').setAttribute('aria-busy', 'false');
        $('readingReportStatus').textContent = report ? '刷新失败，当前为上次查询的记录。请重试。' : '暂时无法读取成绩，请点击“查询”重试。';
        if (!report) $('readingRanking').replaceChildren(node('div', '成绩暂时无法读取，请重新查询。', 'empty'));
      }
      throw e;
    }
    if (request !== reportGeneration) return;
    $('readingOverview').setAttribute('aria-busy', 'false');
    const sameQuery = reportQuery === key;
    reportQuery = key;
    report = data;
    const scope = report.grades?.join('、') || '全部年级';
    const status = $('readingReportStatus');
    const checked = `${scope} · ${report.start} - ${report.end} · 更新于 ` + new Intl.DateTimeFormat('zh-CN',{timeZone:'Asia/Shanghai',hour:'2-digit',minute:'2-digit'}).format(new Date());
    if (status.textContent !== checked) status.textContent = checked;
    // The rank shows the sync state, which can stay unchanged across sync timestamps.
    const nextRanking = JSON.stringify([report.start, report.end, report.grades,
      report.rows.map(({ sync, enabled, ...row }) => [row, sync?.state]),
      report.daily.map(row => [row.className, row.day, row.effectiveSeconds])]);
    const nextDaily = JSON.stringify(report.daily);
    if (nextRanking !== rankingSignature) {
      rankingSignature = nextRanking;
      renderOverview(scope);
      window.ICeClassRanking.render(report, sameQuery);
    } else $('readingRanking').setAttribute('aria-busy', 'false');
    if (nextDaily !== dailySignature) {
      dailySignature = nextDaily;
      const root = $('readingDaily'), previous = $('readingDailyScroll');
      const scrollLeft = sameQuery ? previous?.scrollLeft ?? 0 : 0;
      const details = report.daily.length ? table(['日期', '班级', '使用次数', '运行时长', '有效发声', '完成量'],
        report.daily.map(r => [r.day, r.className, `${r.sessions} 次`, duration(r.activeSeconds), duration(r.effectiveSeconds), completed(r.completed)]),
        { id: 'readingDailyScroll' }) : node('div', '所选日期还没有早读记录。', 'empty');
      ui.preserveFocus(root, () => { root.replaceChildren(details); details.scrollLeft = scrollLeft; },
        () => root.closest('details').querySelector('summary'));
    }
    void window.ICeClassCalendar?.refresh();
  }
  function renderOverview(scope) {
    const title = (report.grades?.length ? scope : '') + '班级排行榜';
    if ($('rankingTitle').textContent !== title) $('rankingTitle').textContent = title;
    const used = report.rows.filter(r => r.activeSeconds > 0), total = report.rows.reduce((sum, r) => sum + r.effectiveSeconds, 0);
    const sessions = used.reduce((sum, r) => sum + r.sessions, 0);
    const signature = JSON.stringify([total, used.length, report.rows.length, sessions]);
    if (signature === reportOverview) return;
    reportOverview = signature;
    $('readingOverview').replaceChildren();
    const symbols = ['M5 12h2l3-7 4 14 3-7h2', 'M4 4h6v6H4zM14 4h6v6h-6zM4 14h6v6H4zM14 14h6v6h-6z', 'M6 5v14l12-7z'];
    [['有效发声总时长', duration(total)], ['使用班级 / 总班级', `${used.length} / ${report.rows.length}`], ['使用次数', sessions]].forEach(([label, value], i) => {
      const item = node('div', undefined, 'metric'), heading = node('div',undefined,'metric-heading'), symbol = node('span',undefined,'metric-symbol');
      const svg = document.createElementNS('http://www.w3.org/2000/svg','svg'), path = document.createElementNS(svg.namespaceURI,'path'); svg.setAttribute('viewBox','0 0 24 24'); svg.setAttribute('aria-hidden','true'); path.setAttribute('d',symbols[i]); svg.append(path); symbol.append(svg);
      heading.append(node('span',label),symbol); const strong = node('strong');
      String(value).split(/(分|秒|\/)/).filter(Boolean).forEach(part => strong.append(node(/^(分|秒|\/)$/.test(part)?'small':'span',part.trim())));
      item.append(heading, strong); $('readingOverview').append(item);
    });
  }
  async function exportReport() {
    const button = $('readingExport'), params = query(); params.set('format', 'xlsx');
    button.disabled = true; button.textContent = '正在导出…';
    try {
      const blob = await api('/api/reading/export?' + params, {read:response => response.blob()});
      window.ICeClass.download(blob, `ICeClass 班伴-早读-${params.get('grades')?.replaceAll(',', '·') || '全部年级'}-${params.get('start')}-${params.get('end')}.xlsx`);
    } catch (e) { error(e); }
    finally { button.disabled = false; button.textContent = '导出 XLSX'; }
  }
  async function loadControls() {
    if (controlsRequest) return controlsRequest;
    controlsRequest = fetchControls();
    try { return await controlsRequest; }
    finally { controlsRequest = null; }
  }
  async function fetchControls() {
    const data = await api('/api/classroom-controls');
    const devices = data.devices, online = devices.filter(d => d.online);
    const onlineClasses = new Set(online.map(d => d.class_id));
    const enabledClasses = new Set(devices.filter(d => Number(d.enabled) === 1).map(d => d.class_id));
    const available = window.ICeClass.state.classes.filter(c => Number(c.enabled) === 1 && enabledClasses.has(c.id));
    boundClasses = new Set(available.map(c => c.id));
    devicesById = new Map(devices.map(d => [d.id, d]));
    const select = $('controlClass');
    const options = available.map(c => [c.id, c.name + (onlineClasses.has(c.id) ? ' · 在线' : ' · 离线')]);
    const nextOptions = JSON.stringify(options);
    if (nextOptions !== optionsSignature) {
      optionsSignature = nextOptions;
      const previous = select.value;
      select.replaceChildren(new Option('请选择已绑定班级', ''));
      if (available.length) select.append(new Option('全部已绑定班级', 'all'));
      select.append(...options.map(([id, name]) => new Option(name, id)));
      if ([...select.options].some(option => option.value === previous)) select.value = previous;
    }
    const nextOverview = JSON.stringify([available.length, online.length, devices.length]);
    if (nextOverview !== overviewSignature) {
      overviewSignature = nextOverview;
      $('controlOverview').innerHTML = [ui.metric('已绑定班级', available.length, 'grid'),
        ui.metric('在线设备', `${online.length} / ${devices.length}`, 'monitor')].join('');
    }
    updateControlActions();
    const selected = select.value;
    const rows = devices.filter(d => !selected || selected === 'all' || d.class_id === selected).map(deviceRow);
    const signature = JSON.stringify(rows);
    const sameClass = renderedControlClass === selected;
    renderedControlClass = selected;
    if (signature === controlsSignature && sameClass) return;
    controlsSignature = signature;
    renderControlDevices(rows, sameClass);
  }
  const volumeText = volume => volume === null ? '—' : volume + '%';
  function deviceRow(d) {
    const state = !d.enabled ? '已停用' : !d.capabilities.includes('volume') ? '需安装 ICeClass 班伴 · 教室端 2.0.0' : d.command_error && d.command_id === d.desired_command ? d.command_error
      : d.desired_volume === null ? '尚未设置' : !d.online ? '待上线应用' : d.command_id !== d.desired_command ? '等待教室确认'
      : d.actual_volume === null ? '无法读取当前音量' : d.actual_volume !== d.desired_volume ? '当前音量已变化' : '已应用';
    return { id: d.id, name: `${d.class_name} / ${d.name}`, computer: d.computer_name || '等待电脑上报', code: d.device_code,
      addresses: (d.local_addresses || []).join('、') || '局域网地址尚未上报', note: d.binding_note, verified: Boolean(d.verified_at),
      count: d.class_device_count > 1 ? d.class_device_count : 0, online: d.online,
      actual: volumeText(d.actual_volume), desired: volumeText(d.desired_volume), state: state + ' · ' + (d.receiver_version || '版本未上报') };
  }
  function renderControlDevices(rows, sameClass) {
    const badge = (text, cls, glyph) => {
      const element = node('span', undefined, 'status ' + cls);
      element.append(ui.iconNode(glyph), text);
      return element;
    };
    const root = $('controlDevices'), previous = $('controlDeviceScroll');
    const scrollLeft = sameClass ? previous?.scrollLeft ?? 0 : 0;
    const content = rows.length ? table(['班级 / 电脑', '绑定核实', '在线状态', '当前音量', '管理员设置', '应用状态', '操作'], rows.map(row => {
      const identity = node('div', undefined, 'device-detail');
      identity.append(node('strong', row.name), node('span', row.computer), node('span', row.code, 'device-code'), node('span', row.addresses));
      if (row.note) identity.append(node('span', row.note));
      const verification = node('div', undefined, 'device-detail');
      verification.append(badge(row.verified ? '已核实' : '待核实', row.verified ? 'enabled' : 'sent', row.verified ? 'check' : 'clock'));
      if (row.count) verification.append(node('span', `同班 ${row.count} 台 · 请核对`));
      const manage = node('button', '核实 / 改绑', 'btn');
      manage.type = 'button'; manage.dataset.deviceId = row.id;
      manage.onclick = () => window.ICeClassAdmin.openDevice(devicesById.get(row.id));
      return [identity, verification, badge(row.online ? '在线' : '离线', row.online ? 'enabled' : 'offline', row.online ? 'check' : 'monitor'), row.actual, row.desired, row.state, manage];
    }), { id: 'controlDeviceScroll', label: '教室设备状态，可左右滚动' }) : node('div', '所选班级还没有绑定教室设备。', 'empty');
    content.querySelector('table')?.classList.add('control-device-table');
    ui.preserveFocus(root, () => { root.replaceChildren(content); content.scrollLeft = scrollLeft; },
      () => $('controlDeviceScroll') || $('controlClass'));
  }
  function updateControlActions() {
    document.querySelectorAll('.control-actions button').forEach(button => {
      const disabled = controlBusy || !boundClasses.size;
      if (button.disabled !== disabled) button.disabled = disabled;
    });
  }
  function resetControlRetry() {
    $('controlRetry').hidden = true;
    $('controlRetry').onclick = null;
  }
  async function control(action, volume, retryIds = null) {
    if (controlBusy) return;
    const selected = $('controlClass').value;
    if (!selected) return window.ICeClass.toast('请先选择操作班级。');
    if (action === 'set_volume' && (!Number.isInteger(volume) || volume < 0 || volume > 100)) return window.ICeClass.toast('音量需要在 0 至 100 之间。');
    const owner = window.ICeClass.state.user;
    const classes = window.ICeClass.state.classes.filter(c => (!retryIds || retryIds.has(c.id)) && boundClasses.has(c.id) && Number(c.enabled) === 1 && (selected === 'all' || c.id === selected));
    if (!classes.length) return window.ICeClass.toast('该班级没有启用的已绑定设备，请刷新后重试。');
    controlBusy = true; updateControlActions();
    resetControlRetry();
    $('controlClass').disabled = $('controlVolume').disabled = true;
    $('controlMessage').textContent = '正在等待 ' + classes.length + ' 个班级的结果…';
    try {
      const results = await Promise.allSettled(classes.map(async c => api('/api/classes/' + encodeURIComponent(c.id) + '/control',
        { method: 'POST', body: JSON.stringify({ action, volume }) })));
      if (window.ICeClass.state.user !== owner) return;
      const failed = [], unknown = [], offline = [];
      let delivered = 0, saved = 0;
      results.forEach((result, i) => {
        const c = classes[i];
        if (result.status === 'rejected') {
          const status = result.reason?.status;
          if (status >= 400 && status < 500 && status !== 408) failed.push(c);
          else unknown.push(c.name);
        } else {
          delivered += result.value.delivered;
          if (result.value.saved) saved++;
          if (!result.value.delivered) offline.push(c.name);
        }
      });
      const message = [action === 'set_volume' ? saved + ' 个班级已保存 ' + volume + '% 音量' : '打开早读',
        '已发往 ' + delivered + ' 台在线教室端，实际应用请查看下方状态。'];
      if (offline.length) message.push((action === 'set_volume' ? '待上线应用：' : '未投递：') + offline.join('、'));
      if (failed.length) message.push('失败：' + failed.map(c => c.name).join('、'));
      if (unknown.length) message.push('结果待核对，请勿重复发送：' + unknown.join('、'));
      $('controlMessage').textContent = message.join(' ');
      const targets = new Set(failed.map(c => c.id));
      if (action === 'open_reading') results.forEach((r, i) => {
        if (r.status === 'fulfilled' && !r.value.delivered) targets.add(classes[i].id);
      });
      if (targets.size && selected === $('controlClass').value) {
        const retry = $('controlRetry');
        retry.hidden = false;
        retry.textContent = '仅重试失败或未投递的 ' + targets.size + ' 个班级';
        retry.onclick = () => {
          if (window.ICeClass.state.user === owner && $('controlClass').value === selected) void control(action, volume, targets);
        };
      }
      void loadControls().catch(error);
    } finally {
      controlBusy = false;
      $('controlClass').disabled = $('controlVolume').disabled = false;
      updateControlActions();
    }
  }
  function syncClasses() {
    const reading = $('readingClass').value, control = $('controlClass').value;
    $('readingClass').replaceChildren(new Option(selectedGrades.size ? '所选年级全部班级' : '全部获授权班级', ''));
    window.ICeClass.state.classes.filter(c => !selectedGrades.size || selectedGrades.has(gradeOf(c))).forEach(c => { $('readingClass').append(new Option(c.name, c.id)); });
    if ([...$('readingClass').options].some(o => o.value === reading)) $('readingClass').value = reading;
    if ([...$('controlClass').options].some(o => o.value === control)) $('controlClass').value = control;
    document.querySelector('[data-reading-grade="其他"]').classList.toggle('hidden', !window.ICeClass.state.classes.some(c => gradeOf(c) === '其他') && !selectedGrades.has('其他'));
    window.ICeClassCalendar?.syncClasses();
  }
  function initialize() {
    if (initialized || !window.ICeClass?.state.user) return;
    initialized = true;
    $('readingStart').value = $('readingEnd').value = today();
    syncClasses();
    $('readingSettingsForm').addEventListener('input', () => { settingsDirty = true; });
    $('readingSettingsForm').addEventListener('submit', saveSettings);
    $('reloadReadingSettings').addEventListener('click', reloadSettings);
    $('readingAddPeriod').onclick = () => { addPeriod(); settingsDirty = true; };
    $('readingRefresh').onclick = () => loadReport().catch(error);
    $('readingClass').onchange = () => loadReport().catch(error);
    $('readingGradeFilter').onclick = event => {
      const grade = event.target.closest('[data-reading-grade]')?.dataset.readingGrade;
      if (!grade) return;
      if (grade === 'all') selectedGrades.clear();
      else if (selectedGrades.has(grade)) selectedGrades.delete(grade);
      else selectedGrades.add(grade);
      if (selectedGrades.size === 4) selectedGrades.clear();
      $('readingGradeFilter').querySelectorAll('button').forEach(button => button.setAttribute('aria-pressed', String(button.dataset.readingGrade === 'all' ? !selectedGrades.size : selectedGrades.has(button.dataset.readingGrade))));
      $('readingGradeScope').textContent = selectedGrades.size ? '已选年级：' + [...selectedGrades].join('、') : '全部年级';
      $('readingClass').value = '';
      syncClasses();
      void loadReport().catch(error);
    };
    $('readingToday').onclick = () => { $('readingStart').value = $('readingEnd').value = today(); $('readingToday').classList.add('active');$('readingWeek').classList.remove('active'); void loadReport().catch(error); };
    $('readingWeek').onclick = () => { const now = new Date(today() + 'T00:00:00Z'); now.setUTCDate(now.getUTCDate() - ((now.getUTCDay() + 6) % 7)); $('readingStart').value = now.toISOString().slice(0, 10); $('readingEnd').value = today(); $('readingWeek').classList.add('active');$('readingToday').classList.remove('active'); void loadReport().catch(error); };
    ['readingStart','readingEnd'].forEach(id=>$(id).onchange=()=>{$('readingToday').classList.remove('active');$('readingWeek').classList.remove('active');});
    $('readingExport').onclick = exportReport;
    $('controlApply').onclick = () => void control('set_volume', Number($('controlVolume').value));
    $('control30').onclick = () => { $('controlVolume').value = 30; void control('set_volume', 30); };
    $('control50').onclick = () => { $('controlVolume').value = 50; void control('set_volume', 50); };
    $('controlOpenReading').onclick = () => void control('open_reading');
    $('controlRefresh').onclick = () => loadControls().catch(error);
    $('controlClass').onchange = () => { resetControlRetry(); loadControls().catch(error); };
    $('controlVolume').oninput = resetControlRetry;
    $('mainNav').addEventListener('click', e => {
      const view = e.target.closest('[data-view]')?.dataset.view;
      if (view === 'reading' || view === 'controls') syncClasses();
      if (view === 'reading') { void loadReport().catch(error); void loadSettings(true).catch(error); }
      if (view === 'controls') void loadControls().catch(error);
    });
    void loadSettings(true).catch(error);
    void loadReport().catch(error);
    setInterval(() => { if (visible('reading') && !reportRequest) void loadReport().catch(() => {}); }, 15000);
    setInterval(() => { if (visible('controls') && !controlsRequest) void loadControls().catch(() => {}); }, 5000);
    document.addEventListener('visibilitychange', () => {
      if (visible('reading')) void loadReport().catch(() => {});
      if (visible('controls')) void loadControls().catch(() => {});
    });
  }
  window.addEventListener('iceclass-ready', initialize);
  ui.registerDraft(draftLabel, () => ({dirty:settingsDirty, busy:saving}));
  window.ICeClassReadingAdmin = {canLeave, async saveBeforeLeave() {
    return await saveSettings() ? '' : $('readingSettingsError').textContent || '早读规则正在保存，请稍候。';
  }};
  window.addEventListener('iceclass-classes-changed', () => {syncClasses();void loadReport().catch(error);void loadControls().catch(error);});
  initialize();
})();
