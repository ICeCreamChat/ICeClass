(function (root, factory) {
  if (typeof module === 'object' && module.exports) {
    module.exports = factory(require('./cards.js'), require('./qr-code.js'), require('../assets/html-escape.js'));
  } else root.CardQuizPrintCard = factory(root.CardQuizCards, root.CardQuizQr, root.ICeClassEscapeHtml);
})(globalThis, function (cards, qr, esc) {
  'use strict';

  const officialOrigin = 'https://iceclass.icecreamchat.top';
  const portalImages = new Map();
  const paperSchool = 'maslg';

  function studentOrigin(origin) {
    const explicit = origin !== undefined;
    const source = explicit ? origin : typeof window === 'undefined' ? '' : window.location.origin;
    try {
      const url = new URL(source);
      if (['http:', 'https:'].includes(url.protocol) && !url.username && !url.password && url.pathname === '/' && !url.search && !url.hash) {
        const loopback = /^(?:localhost\.?|127(?:\.\d+){3}|\[::1\])$/.test(url.hostname);
        return explicit || !loopback ? url.origin : officialOrigin;
      }
    } catch { /* Non-URL browser origins use the printable default. */ }
    if (explicit) throw new Error('学生入口需要有效的 HTTP 或 HTTPS 站点地址。');
    return officialOrigin;
  }

  function portal(numberCard, schoolCode, origin) {
    const code = String(schoolCode || '').trim().toLowerCase();
    const school = /^[a-z0-9]{1,24}$/.test(code) && code !== 'mas22' ? code : '';
    const address = origin + '/student';
    const url = address + (school ? '?school=' + school : '');
    if (!portalImages.has(url)) portalImages.set(url, 'data:image/svg+xml,' + encodeURIComponent(qr.svg(url)));
    return `<a class="card-portal" target="_blank" rel="noopener" href="${esc(url)}">
      <span class="card-portal-copy${school ? ' card-portal-school' : ''}"><strong>扫码查看我的AI课后报告</strong>
        <span>${numberCard ? '查看本卡最近一节课堂的作答和知识点' : '查看本人的作答、错题和知识点'}</span>
        <span class="card-url" title="${esc(address)}">${esc(address.replace(/^https?:\/\//, ''))}</span>
        ${school ? `<span class="card-school-code">学校编码 ${school}</span>` : ''}
        ${origin === officialOrigin ? '<span>备案号　皖ICP备2025106471号</span>' : ''}</span>
      <img width="119" height="119" src="${esc(portalImages.get(url))}" alt="学生入口二维码"></a>`;
  }

  function sheet(number, className, credentials, label, numberCard, schoolCode, origin) {
    return `<article class="card-sheet" aria-label="${esc(label)}">
      <div class="card-login">${credentials}${portal(numberCard, schoolCode, origin)}</div>
      <header class="card-caption">
        <strong class="card-brand">ICeClass <span>班班课堂</span></strong>
        <span class="card-class${className.length > 35 ? ' card-long-class' : ''}">${esc(className)}</span>
        <div class="card-number"><span>卡号</span><strong>${String(number).padStart(2, '0')}</strong></div>
      </header>
      ${cards.svg(number)}
      <footer class="card-instructions" aria-label="纸卡使用说明">
        <div class="card-guide">
          <div><strong>图案朝镜头，捏白边举稳</strong>
            <p><b>单选</b> 所选字母朝上　　<b>判断</b> A 对，B 错</p>
            <p><b>多选</b> 只在选中项举 A，改为不选举 B</p>
            <p class="card-note">整题未举记弃权，免答另计。</p></div>
          <div class="card-report"><strong>教师查看本班课后数据</strong>
            <p>ICeClass 教师端 · 纸卡答题 · 课堂报告</p>
            ${origin === officialOrigin ? '<p>微信小程序「班伴班班」可逐题查看全班作答</p><p class="card-note">管局备案中，上线后开放</p>' : ''}</div>
        </div>
        <div class="card-rights"><p><b>本纸卡版式著作权归许斌所有。</b> 获授权学校的师生可为本班教学打印、补印。</p>
          <p>未经书面许可，不得销售或公开分发本纸卡版式。侵权必究。</p></div>
      </footer></article>`;
  }

  function asset(name, alt = '') {
    return '<img src="icons/' + name + '" alt="' + esc(alt) + '">';
  }

  function newSheet(card, blankPassword, origin) {
    const {cardNumber: number, username, className, schoolName, schoolCode, numberCard} = card;
    const title = [schoolName, className].filter(Boolean).join(' · ') || '通用纸卡';
    const credentials = username ? `<div class="card-credentials-v2">
      <div>${asset('card-id.png')}<b>登录号</b><strong class="card-login-number">${esc(username)}</strong></div>
      <div>${asset('card-lock.png')}<b>密　码</b><strong class="card-password${blankPassword ? ' card-password-blank' : ''}">${blankPassword ? '' : esc(card.password)}</strong></div>
      <p>纸卡查报告专用，登录连续输入数字</p>
    </div>` : '';
    const gesture = (file, text) => '<span class="card-gesture-item">' + asset(file) + '<span>' + text + '</span></span>';
    const group = (label, ...items) => '<div><b>' + label + '</b><span class="card-gesture-items">' + items.join('') + '</span></div>';
    const gestures = group('举卡', gesture('gesture-hold.png', '捏白边 · 朝镜头')) +
      group('单选', gesture('gesture-single.png', '所选朝上')) +
      group('判断', gesture('gesture-a.png', '对'), gesture('gesture-b.png', '错')) +
      group('多选 · 逐项', gesture('gesture-a.png', '选中'), gesture('gesture-down.png', '不选'), gesture('gesture-b.png', '取消'));
    const titleSize = title.length > 72 ? ' card-title-small' : title.length > 48 ? ' card-title-medium' : '';
    return `<article class="card-sheet card-sheet-v2" aria-label="${esc(title)}，卡号 ${number}">
      <div class="card-login">
        ${credentials}
        ${username ? '<div class="card-fold-v2">' + asset('card-fold-v2.png') + '<b>沿虚线向后折</b><span>举卡遮住密码</span></div>' : ''}
        ${portal(numberCard, schoolCode, origin)}
      </div>
      <header class="card-caption">
        <strong class="card-brand">ICeClass <span>纸卡答题</span></strong>
        <span class="card-class${titleSize}">${esc(title)}</span>
        <div class="card-number"><span>卡号</span><strong>${String(number).padStart(2, '0')}</strong></div>
      </header>
      ${cards.svg(number)}
      <footer class="card-instructions" aria-label="纸卡使用说明">
        <div class="card-guide-v2">
          <div class="card-gestures"><div class="card-gesture-groups">${gestures}</div><p>换项放下 · 整题未举算弃权</p></div>
          <div class="card-mini"><div><strong>教师查看本班课后数据</strong>
            <p>教师端 · 纸卡答题 · 课堂报告</p>${origin === officialOrigin ? '<p>微信扫一扫，打开「班伴班班」</p><p>皖ICP备2025106471号-2X</p>' : ''}
          </div>${origin === officialOrigin ? asset('banban-miniprogram.jpg', '「班伴班班」微信小程序码') : ''}</div>
        </div>
        <div class="card-rights"><p><b>本纸卡版式著作权归许斌所有。</b>获授权学校的师生可为本班教学打印、补印。</p>
          <p>未经书面许可，不得销售或公开分发本纸卡版式。侵权必究。</p></div>
      </footer>
    </article>`;
  }

  function render(card, {blankPassword = false, origin} = {}) {
    if (!cards || !qr) throw new Error('纸卡打印资源未能载入，请检查连接后重试。');
    const updated = card?.schoolCode === paperSchool;
    if (!card || !Number.isInteger(card.cardNumber) || card.cardNumber < 1 || card.cardNumber > cards.capacity ||
        !(updated ? /^[0-9]{7,10}$/ : /^[0-9]+$/).test(card.username) ||
        !(updated && blankPassword ? card.password === '' : /^[0-9]{6}$/.test(card.password)) || !card.className) {
      throw new Error('纸卡信息不完整，请重新准备打印。');
    }
    const prefix = updated ? '(?:[0-9]{2}1[0-9]{3}|[0-9]{4}1[0-9]{2})' : '[0-9]{2}1[0-9]{3}';
    if (card.numberCard && !new RegExp('^' + prefix + String(card.cardNumber).padStart(2, '0') + '$').test(card.username)) {
      throw new Error('通用卡登录编号与当前卡号不符，请重新核对发放编号。');
    }
    const deployment = studentOrigin(origin);
    if (updated) return newSheet(card, blankPassword, deployment);
    const credentials = `<div class="card-account"><div class="card-credentials">
      <div>学生编号<strong>${esc(card.username)}</strong></div>
      <div>登录密码<strong class="card-password">${esc(card.password)}</strong></div></div>
      <div class="card-fold"><img src="icons/card-fold.png" alt="" width="53" height="40">沿虚线向后折，举卡时遮住密码</div></div>`;
    return sheet(card.cardNumber, card.className + (card.numberCard ? ' · 按号发卡' : ''), credentials, '编号 ' + card.username + '，卡号 ' + card.cardNumber, card.numberCard, card.schoolCode, deployment);
  }

  function renderPublic(number, {schoolName, schoolCode, className, origin} = {}) {
    const deployment = studentOrigin(origin);
    if (schoolCode === paperSchool) return newSheet({cardNumber: number, schoolName, schoolCode, className, numberCard: true}, false, deployment);
    return sheet(number, '通用纸卡', '', '通用纸卡 ' + number, false, schoolCode, deployment);
  }

  function renderBatch(batch, options) {
    return [...batch].sort((a, b) => a.cardNumber - b.cardNumber).map(card => render(card, options)).join('');
  }

  async function waitForResources(container) {
    const results = await Promise.allSettled([
      container.ownerDocument.fonts.ready,
      ...Array.from(container.querySelectorAll('img'), async image => {
        await image.decode();
        if (!(image.naturalWidth > 0)) throw new Error('空白打印图片');
      })
    ]);
    if (results.some(result => result.status === 'rejected')) {
      throw new Error('纸卡字体或图片未能载入，请检查连接后重试打印。');
    }
  }
  return {render, renderPublic, renderBatch, waitForResources, available: Boolean(cards && qr)};
});
