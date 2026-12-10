(() => {
  'use strict';
  const $ = id => document.getElementById(id);
  const labels = {principal: '校长', director: '主任', grade_leader: '年级部', teacher: '班主任', subject_teacher: '任课老师'};
  const roles = ['principal', 'director', 'grade_leader', 'teacher', 'subject_teacher'];
  const hasRole = (user, role) => user.role === role || role === 'subject_teacher' && user.role === 'teacher' && !!user.teachingClasses?.length;
  const filters = {role: 'all', page: 1};
  const pageSize = 12;
  const menu = $('userActionsPopover');
  let context;
  let menuTrigger;
  function node(tag, text, cls) {
    const item = document.createElement(tag);
    if (text !== undefined) item.textContent = text;
    if (cls) item.className = cls;
    return item;
  }
  const highSchoolGrades = ['高一', '高二', '高三'];
  const ungraded = '\u0001';
  let gradesByClass;
  function classGrade(room) {
    if (room.managedGrade !== undefined) return room.managedGrade;
    const legacy = window.ICeClass.classGrade(room.name);
    return room.grade || (legacy === '其他' ? null : legacy);
  }
  function grade(room) {
    if (!room) return null;
    if (gradesByClass.has(room.id)) return gradesByClass.get(room.id);
    return classGrade(room);
  }
  const sortGrade = name => highSchoolGrades.includes(name) ? highSchoolGrades.indexOf(name) : name ? 3 : 4;
  function scope(user) {
    if (user.role === 'principal') return ['全校管理', ''];
    if (user.role === 'director') return ['有年级的班级', ''];
    if (user.role === 'grade_leader') return [user.grade ? user.grade + '全部班级' : '待分配年级', ''];
    const heads = (user.headClasses || []).map(c => c.name).join('、');
    const teaching = (user.teachingClasses || []).map(c => c.name).join('、');
    return user.role === 'teacher' ? [heads ? '带班：' + heads : '待分配带班班级', teaching ? '任教：' + teaching : '']
      : [teaching ? '任教：' + teaching : '待分配任教班级', ''];
  }
  function matchesGrade(user, selected) {
    if (!selected) return true;
    if (user.role === 'principal') return true;
    if (user.role === 'director') return selected !== ungraded;
    if (user.role === 'grade_leader') return user.grade === selected;
    return (user.classes || []).some(c => (grade(c) || ungraded) === selected);
  }
  function isUnassigned(user) {
    return user.role === 'teacher' && !user.headClasses?.length
      || user.role === 'subject_teacher' && !user.teachingClasses?.length
      || user.role === 'grade_leader' && !user.grade;
  }
  function button(text, handler, cls = 'btn') {
    const item = node('button', text, cls); item.type = 'button'; item.onclick = handler; return item;
  }
  function closeMenu(returnFocus = false) {
    if (!menuTrigger) return;
    const trigger = menuTrigger;
    menuTrigger = null;
    menu.hidden = true;
    trigger.setAttribute('aria-expanded', 'false');
    if (returnFocus && trigger.isConnected) trigger.focus({preventScroll:true});
  }
  function more(user, anchor, last = false, toggle = true) {
    const alreadyOpen = menuTrigger === anchor;
    closeMenu();
    if (alreadyOpen && toggle) { anchor.focus({preventScroll:true}); return; }
    menuTrigger = anchor;
    menu.setAttribute('aria-label', user.display_name + '的账号操作');
    menu.replaceChildren(node('span', user.display_name + '的账号', 'user-menu-title'));
    for (const [label, action, danger] of [
      ['重置密码', () => context.onPassword(user)],
      [Number(user.enabled) === 1 ? '停用账号' : '启用账号', () => context.onToggle(user)],
      ['删除账号', () => context.onDelete(user), true]
    ]) {
      const item = button(label, () => { closeMenu(true); action(); }, 'btn' + (danger ? ' danger' : ''));
      item.setAttribute('role', 'menuitem');
      item.tabIndex = -1;
      menu.append(item);
    }
    menu.hidden = false;
    const box = anchor.getBoundingClientRect(), menuBox = menu.getBoundingClientRect();
    menu.style.left = Math.max(8, Math.min(innerWidth - menuBox.width - 8, box.right - menuBox.width)) + 'px';
    menu.style.top = (box.bottom + menuBox.height + 8 <= innerHeight ? box.bottom + 6 : Math.max(8, box.top - menuBox.height - 6)) + 'px';
    anchor.setAttribute('aria-expanded', 'true');
    window.ICeClassUI.focusMenu(menu, last);
  }
  function draw() {
    if (!context) return;
    closeMenu(menu.contains(document.activeElement));
    const container = $('teachersContainer');
    window.ICeClassUI.preserveFocus(container, drawRows, () => $('userSearch'));
  }
  function drawRows() {
    const users = context.teachers;
    const tabs = $('userRoleTabs');
    const visibleRoles = roles.filter(role => users.some(user => hasRole(user, role)) || context.user.permissions?.assignableRoles?.includes(role));
    if (filters.role !== 'all' && !visibleRoles.includes(filters.role)) filters.role = 'all';
    const existingTabs = new Map([...tabs.children].map(tab => [tab.dataset.roleFilter, tab]));
    for (const [role, tab] of existingTabs) if (role !== 'all' && !visibleRoles.includes(role)) tab.remove();
    for (const role of ['all', ...visibleRoles]) {
      const count = role === 'all' ? users.length : users.filter(u => hasRole(u, role)).length;
      let tab = existingTabs.get(role);
      if (!tab) {
        tab = button(role === 'all' ? '全部用户' : labels[role], () => { filters.role = role; filters.page = 1; draw(); }, 'user-role-tab');
        tab.dataset.roleFilter = role;
        tab.append(node('span', '', 'user-tab-count')); tabs.append(tab);
      }
      const badge = tab.querySelector('.user-tab-count');
      if (badge.textContent !== String(count)) badge.textContent = String(count);
      tab.setAttribute('aria-pressed', String(filters.role === role));
    }
    const keyword = $('userSearch').value.trim().toLocaleLowerCase();
    const selectedGrade = $('userGradeFilter').value, status = $('userStatusFilter').value;
    const result = users.filter(u => (filters.role === 'all' || hasRole(u, filters.role))
      && (!keyword || [u.display_name, u.username, ...roles.filter(role => hasRole(u, role)).map(role => labels[role]), ...scope(u)].some(v => v.toLocaleLowerCase().includes(keyword)))
      && matchesGrade(u, selectedGrade)
      && (status === 'all' || status === 'unassigned' && isUnassigned(u) || status === 'enabled' && Number(u.enabled) === 1 || status === 'disabled' && Number(u.enabled) !== 1))
      .sort((a, b) => roles.indexOf(a.role) - roles.indexOf(b.role) || Number(isUnassigned(b)) - Number(isUnassigned(a)) || sortGrade(a.grade || grade(a.classes?.[0])) - sortGrade(b.grade || grade(b.classes?.[0])) || scope(a)[0].localeCompare(scope(b)[0], 'zh-CN', {numeric: true}) || a.display_name.localeCompare(b.display_name, 'zh-CN'));
    const pages = Math.max(1, Math.ceil(result.length / pageSize)); filters.page = Math.min(filters.page, pages);
    $('userResultCount').textContent = `共 ${result.length} 位用户`;
    $('userUnassigned').textContent = `待分配 ${users.filter(isUnassigned).length}`;
    $('userUnassigned').hidden = !users.some(isUnassigned);
    $('userPageLabel').textContent = `${filters.page} / ${pages}`;
    $('userPrevPage').disabled = filters.page === 1; $('userNextPage').disabled = filters.page === pages;
    $('userPagination').hidden = !result.length;
    const container = $('teachersContainer'); container.replaceChildren();
    if (!result.length) {
      const empty = node('div', undefined, 'empty wb-empty');
      empty.append(window.ICeClassUI.iconNode(users.length ? 'search' : 'user'));
      empty.append(node('strong', users.length ? '没有符合条件的用户' : '还没有用户账号'));
      if (users.length) empty.append(button('清除筛选', reset)); container.append(empty); return;
    }
    const table = node('table', undefined, 'users-table'), head = table.createTHead().insertRow();
    for (const label of ['用户', '身份', '管理范围', '状态', '操作']) { const th = node('th', label); th.scope = 'col'; head.append(th); }
    const body = table.createTBody();
    for (const user of result.slice((filters.page - 1) * pageSize, filters.page * pageSize)) {
      const row = body.insertRow(), identity = node('div', undefined, 'user-identity');
      identity.append(node('span', [...user.display_name][0] || '师', 'user-list-avatar'));
      const name = node('div'); name.append(node('strong', user.display_name), node('small', user.username)); identity.append(name); row.insertCell().append(identity);
      const badges = node('div', undefined, 'user-role-badges');
      for (const role of roles.filter(role => hasRole(user, role))) badges.append(node('span', labels[role], 'user-role-badge role-' + role));
      row.insertCell().append(badges);
      const range = row.insertCell(), [title, hint] = scope(user); range.className = 'user-scope';
      range.append(node('span', title, isUnassigned(user) ? 'user-unassigned' : ''));
      if (hint) range.append(node('small', hint));
      const enabled = Number(user.enabled) === 1, connection = node('span', undefined, 'status ' + (enabled ? 'enabled' : 'disabled'));
      connection.append(window.ICeClassUI.iconNode(enabled ? 'check' : 'close'), enabled ? '启用' : '已停用');
      row.insertCell().append(connection);
      const actions = node('div', undefined, 'user-row-actions');
      if (user.canManage) {
        const edit = button('编辑权限', () => context.onEdit(user), 'btn user-edit');
        edit.dataset.userEdit = user.id; actions.append(edit);
        const moreButton = button('更多', () => more(user, moreButton)); moreButton.setAttribute('aria-label', user.display_name + '的更多操作'); moreButton.setAttribute('aria-haspopup', 'menu');
        moreButton.dataset.userAction = user.id;
        moreButton.addEventListener('keydown', event => {
          if (!['ArrowDown','ArrowUp'].includes(event.key)) return;
          event.preventDefault(); more(user, moreButton, event.key === 'ArrowUp', false);
        });
        moreButton.setAttribute('aria-controls', 'userActionsPopover'); moreButton.setAttribute('aria-expanded', 'false'); actions.append(moreButton);
      } else actions.append(node('span', '当前账号', 'hint'));
      row.insertCell().append(actions);
    }
    const wrap = node('div', undefined, 'table-wrap users-table-wrap'); wrap.tabIndex = 0;
    wrap.setAttribute('role', 'region'); wrap.setAttribute('aria-label', '用户列表，可左右滚动'); wrap.append(table); container.append(wrap);
  }
  function reset() { filters.role = 'all'; filters.page = 1; $('userSearch').value = ''; $('userGradeFilter').value = ''; $('userStatusFilter').value = 'all'; draw(); }
  for (const id of ['userSearch', 'userGradeFilter', 'userStatusFilter']) $(id).addEventListener(id === 'userSearch' ? 'input' : 'change', () => { filters.page = 1; draw(); });
  $('userUnassigned').onclick = () => { $('userStatusFilter').value = 'unassigned'; filters.role = 'all'; filters.page = 1; draw(); };
  $('userClearFilters').onclick = reset;
  $('userPrevPage').onclick = () => { filters.page--; draw(); };
  $('userNextPage').onclick = () => { filters.page++; draw(); };
  window.ICeClassUI.menuKeys(menu, closeMenu);
  const dismissMenu = () => closeMenu(menu.contains(document.activeElement));
  function dismissOutside(event) {
    if (menuTrigger && !menu.contains(event.target) && !menuTrigger.contains(event.target)) closeMenu();
  }
  document.addEventListener('pointerdown', dismissOutside, true);
  document.addEventListener('focusin', dismissOutside, true);
  window.addEventListener('resize', dismissMenu);
  window.addEventListener('scroll', event => { if (!menu.contains(event.target)) dismissMenu(); }, true);
  for (const event of ['iceclass-view-changed', 'iceclass-logout', 'iceclass-session-expired', 'pagehide']) {
    window.addEventListener(event, () => closeMenu());
  }
  window.ICeClassUsers = {render(value) {
    context = value;
    gradesByClass = new Map(value.classes.map(room => [room.id, classGrade(room)]));
    const filter = $('userGradeFilter'), selected = filter.value;
    const grades = [...new Set([...gradesByClass.values(), ...value.teachers.map(user => user.grade)].filter(Boolean))];
    const options = [new Option('全部年级', ''), ...grades.map(name => new Option(name))];
    if ([...gradesByClass.values()].includes(null)) options.push(new Option('无年级', ungraded));
    filter.replaceChildren(...options);
    filter.value = [...filter.options].some(option => option.value === selected) ? selected : '';
    draw();
  }};
  window.dispatchEvent(new Event('iceclass-users-ready'));
})();
