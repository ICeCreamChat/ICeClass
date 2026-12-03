// 古诗词正文采用统编高中语文必修上、下册常用字词版本。
// 分段用于课堂点选；序文与诗歌正文分开，不要求教师输入。
window.ReadingPoems = [
  { id: 'duangexing', book: 'upper', title: '短歌行', author: '曹操', sections: [
    ['对酒当歌', '对酒当歌，人生几何！\n譬如朝露，去日苦多。\n慨当以慷，忧思难忘。\n何以解忧？唯有杜康。'],
    ['青青子衿', '青青子衿，悠悠我心。\n但为君故，沉吟至今。\n呦呦鹿鸣，食野之苹。\n我有嘉宾，鼓瑟吹笙。'],
    ['明明如月', '明明如月，何时可掇？\n忧从中来，不可断绝。\n越陌度阡，枉用相存。\n契阔谈讌，心念旧恩。'],
    ['月明星稀', '月明星稀，乌鹊南飞。\n绕树三匝，何枝可依？\n山不厌高，海不厌深。\n周公吐哺，天下归心。']
  ] },
  { id: 'guiyuantianju', book: 'upper', title: '归园田居（其一）', author: '陶渊明', sections: [
    ['少无适俗韵', '少无适俗韵，性本爱丘山。\n误落尘网中，一去三十年。\n羁鸟恋旧林，池鱼思故渊。\n开荒南野际，守拙归园田。'],
    ['方宅十余亩', '方宅十余亩，草屋八九间。\n榆柳荫后檐，桃李罗堂前。\n暧暧远人村，依依墟里烟。\n狗吠深巷中，鸡鸣桑树颠。'],
    ['户庭无尘杂', '户庭无尘杂，虚室有余闲。\n久在樊笼里，复得返自然。']
  ] },
  { id: 'mengyou', book: 'upper', title: '梦游天姥吟留别', author: '李白', sections: [
    ['天姥连天', '海客谈瀛洲，烟涛微茫信难求；\n越人语天姥，云霞明灭或可睹。\n天姥连天向天横，势拔五岳掩赤城。\n天台四万八千丈，对此欲倒东南倾。'],
    ['月夜入梦', '我欲因之梦吴越，一夜飞度镜湖月。\n湖月照我影，送我至剡溪。\n谢公宿处今尚在，渌水荡漾清猿啼。\n脚著谢公屐，身登青云梯。\n半壁见海日，空中闻天鸡。'],
    ['洞天石扉', '千岩万转路不定，迷花倚石忽已暝。\n熊咆龙吟殷岩泉，栗深林兮惊层巅。\n云青青兮欲雨，水澹澹兮生烟。\n列缺霹雳，丘峦崩摧。\n洞天石扉，訇然中开。'],
    ['仙境惊醒', '青冥浩荡不见底，日月照耀金银台。\n霓为衣兮风为马，云之君兮纷纷而来下。\n虎鼓瑟兮鸾回车，仙之人兮列如麻。\n忽魂悸以魄动，恍惊起而长嗟。\n惟觉时之枕席，失向来之烟霞。'],
    ['安能摧眉折腰', '世间行乐亦如此，古来万事东流水。\n别君去兮何时还？且放白鹿青崖间，须行即骑访名山。\n安能摧眉折腰事权贵，使我不得开心颜！']
  ] },
  { id: 'denggao', book: 'upper', title: '登高', author: '杜甫', sections: [
    ['全文', '风急天高猿啸哀，渚清沙白鸟飞回。\n无边落木萧萧下，不尽长江滚滚来。\n万里悲秋常作客，百年多病独登台。\n艰难苦恨繁霜鬓，潦倒新停浊酒杯。']
  ] },
  { id: 'pipaxing', book: 'upper', title: '琵琶行并序', author: '白居易', sections: [
    ['江头送客', '浔阳江头夜送客，枫叶荻花秋瑟瑟。\n主人下马客在船，举酒欲饮无管弦。\n醉不成欢惨将别，别时茫茫江浸月。\n忽闻水上琵琶声，主人忘归客不发。\n寻声暗问弹者谁？琵琶声停欲语迟。\n移船相近邀相见，添酒回灯重开宴。\n千呼万唤始出来，犹抱琵琶半遮面。'],
    ['琵琶声起', '转轴拨弦三两声，未成曲调先有情。\n弦弦掩抑声声思，似诉平生不得志。\n低眉信手续续弹，说尽心中无限事。\n轻拢慢捻抹复挑，初为《霓裳》后《六幺》。\n大弦嘈嘈如急雨，小弦切切如私语。\n嘈嘈切切错杂弹，大珠小珠落玉盘。'],
    ['此时无声胜有声', '间关莺语花底滑，幽咽泉流冰下难。\n冰泉冷涩弦凝绝，凝绝不通声暂歇。\n别有幽愁暗恨生，此时无声胜有声。\n银瓶乍破水浆迸，铁骑突出刀枪鸣。\n曲终收拨当心画，四弦一声如裂帛。\n东船西舫悄无言，唯见江心秋月白。'],
    ['自叙身世', '沉吟放拨插弦中，整顿衣裳起敛容。\n自言本是京城女，家在虾蟆陵下住。\n十三学得琵琶成，名属教坊第一部。\n曲罢曾教善才服，妆成每被秋娘妒。\n五陵年少争缠头，一曲红绡不知数。\n钿头银篦击节碎，血色罗裙翻酒污。\n今年欢笑复明年，秋月春风等闲度。'],
    ['梦啼妆泪', '弟走从军阿姨死，暮去朝来颜色故。\n门前冷落鞍马稀，老大嫁作商人妇。\n商人重利轻别离，前月浮梁买茶去。\n去来江口守空船，绕船月明江水寒。\n夜深忽梦少年事，梦啼妆泪红阑干。'],
    ['同是天涯沦落人', '我闻琵琶已叹息，又闻此语重唧唧。\n同是天涯沦落人，相逢何必曾相识！\n我从去年辞帝京，谪居卧病浔阳城。\n浔阳地僻无音乐，终岁不闻丝竹声。\n住近湓江地低湿，黄芦苦竹绕宅生。\n其间旦暮闻何物？杜鹃啼血猿哀鸣。\n春江花朝秋月夜，往往取酒还独倾。\n岂无山歌与村笛？呕哑嘲哳难为听。\n今夜闻君琵琶语，如听仙乐耳暂明。\n莫辞更坐弹一曲，为君翻作《琵琶行》。'],
    ['江州司马青衫湿', '感我此言良久立，却坐促弦弦转急。\n凄凄不似向前声，满座重闻皆掩泣。\n座中泣下谁最多？江州司马青衫湿。']
  ], preface: '元和十年，予左迁九江郡司马。\n明年秋，送客湓浦口，闻舟中夜弹琵琶者。\n听其音，铮铮然有京都声。\n问其人，本长安倡女，尝学琵琶于穆、曹二善才。\n年长色衰，委身为贾人妇。\n遂命酒，使快弹数曲。\n曲罢悯然，自叙少小时欢乐事，今漂沦憔悴，转徙于江湖间。\n予出官二年，恬然自安，感斯人言，是夕始觉有迁谪意。\n因为长句，歌以赠之，凡六百一十六言，命曰《琵琶行》。' },
  { id: 'chibihuai', book: 'upper', title: '念奴娇·赤壁怀古', author: '苏轼', sections: [
    ['上阕', '大江东去，浪淘尽，千古风流人物。\n故垒西边，人道是，三国周郎赤壁。\n乱石穿空，惊涛拍岸，卷起千堆雪。\n江山如画，一时多少豪杰。'],
    ['下阕', '遥想公瑾当年，小乔初嫁了，雄姿英发。\n羽扇纶巾，谈笑间，樯橹灰飞烟灭。\n故国神游，多情应笑我，早生华发。\n人生如梦，一尊还酹江月。']
  ] },
  { id: 'yongyule', book: 'upper', title: '永遇乐·京口北固亭怀古', author: '辛弃疾', sections: [
    ['上阕', '千古江山，英雄无觅，孙仲谋处。\n舞榭歌台，风流总被，雨打风吹去。\n斜阳草树，寻常巷陌，人道寄奴曾住。\n想当年，金戈铁马，气吞万里如虎。'],
    ['下阕', '元嘉草草，封狼居胥，赢得仓皇北顾。\n四十三年，望中犹记，烽火扬州路。\n可堪回首，佛狸祠下，一片神鸦社鼓。\n凭谁问，廉颇老矣，尚能饭否？']
  ] },
  { id: 'shengshengman', book: 'upper', title: '声声慢（寻寻觅觅）', author: '李清照', sections: [
    ['上阕', '寻寻觅觅，冷冷清清，凄凄惨惨戚戚。\n乍暖还寒时候，最难将息。\n三杯两盏淡酒，怎敌他、晚来风急！\n雁过也，正伤心，却是旧时相识。'],
    ['下阕', '满地黄花堆积，憔悴损，如今有谁堪摘？\n守着窗儿，独自怎生得黑！\n梧桐更兼细雨，到黄昏、点点滴滴。\n这次第，怎一个愁字了得！']
  ] },
  { id: 'jingnv', book: 'upper', title: '静女', author: '《诗经·邶风》', sections: [
    ['全文', '静女其姝，俟我于城隅。\n爱而不见，搔首踟蹰。\n静女其娈，贻我彤管。\n彤管有炜，说怿女美。\n自牧归荑，洵美且异。\n匪女之为美，美人之贻。']
  ] },
  { id: 'shejiang', book: 'upper', title: '涉江采芙蓉', author: '《古诗十九首》', sections: [
    ['全文', '涉江采芙蓉，兰泽多芳草。\n采之欲遗谁？所思在远道。\n还顾望旧乡，长路漫浩浩。\n同心而离居，忧伤以终老。']
  ] },
  { id: 'yumeiren', book: 'upper', title: '虞美人（春花秋月何时了）', author: '李煜', sections: [
    ['上阕', '春花秋月何时了？往事知多少。\n小楼昨夜又东风，故国不堪回首月明中。'],
    ['下阕', '雕栏玉砌应犹在，只是朱颜改。\n问君能有几多愁？恰似一江春水向东流。']
  ] },
  { id: 'queqiaoxian', book: 'upper', title: '鹊桥仙（纤云弄巧）', author: '秦观', sections: [
    ['上阕', '纤云弄巧，飞星传恨，银汉迢迢暗度。\n金风玉露一相逢，便胜却人间无数。'],
    ['下阕', '柔情似水，佳期如梦，忍顾鹊桥归路。\n两情若是久长时，又岂在朝朝暮暮。']
  ] },
  { id: 'dengyueyang', book: 'lower', title: '登岳阳楼', author: '杜甫', sections: [
    ['全文', '昔闻洞庭水，今上岳阳楼。\n吴楚东南坼，乾坤日夜浮。\n亲朋无一字，老病有孤舟。\n戎马关山北，凭轩涕泗流。']
  ] },
  { id: 'guizhixiang', book: 'lower', title: '桂枝香·金陵怀古', author: '王安石', sections: [
    ['上阕', '登临送目，正故国晚秋，天气初肃。\n千里澄江似练，翠峰如簇。\n归帆去棹残阳里，背西风，酒旗斜矗。\n彩舟云淡，星河鹭起，画图难足。'],
    ['下阕', '念往昔，繁华竞逐，叹门外楼头，悲恨相续。\n千古凭高对此，漫嗟荣辱。\n六朝旧事随流水，但寒烟衰草凝绿。\n至今商女，时时犹唱，后庭遗曲。']
  ] },
  { id: 'guodongting', book: 'lower', title: '念奴娇·过洞庭', author: '张孝祥', sections: [
    ['上阕', '洞庭青草，近中秋，更无一点风色。\n玉鉴琼田三万顷，着我扁舟一叶。\n素月分辉，明河共影，表里俱澄澈。\n悠然心会，妙处难与君说。'],
    ['下阕', '应念岭海经年，孤光自照，肝肺皆冰雪。\n短发萧骚襟袖冷，稳泛沧浪空阔。\n尽挹西江，细斟北斗，万象为宾客。\n扣舷独啸，不知今夕何夕。']
  ] },
  { id: 'youyuan', book: 'lower', title: '游园（皂罗袍）', author: '汤显祖', note: '《牡丹亭》戏曲选段', sections: [
    ['全文', '原来姹紫嫣红开遍，似这般都付与断井颓垣。\n良辰美景奈何天，赏心乐事谁家院！\n朝飞暮卷，云霞翠轩；\n雨丝风片，烟波画船。\n锦屏人忒看的这韶光贱！']
  ] }
];

(() => {
  'use strict';
  const $ = id => document.getElementById(id);
  const clamp = (value, min, max) => Math.max(min, Math.min(max, value));
  const isHan = char => /\p{Script=Han}/u.test(char);
  const NS = 'http://www.w3.org/2000/svg';
  // Give quiet, slow reading useful slider space while retaining saved speeds.
  const SPEEDS = [.01, .02, .03, .04, .05, .08, .1, .15, .2, .25, .3, .4, .5, .6, .75, 1, 1.25, 1.5, 1.75, 2, 2.25, 2.5, 2.75, 3, 3.25, 3.5, 3.75, 4];
  const MIN_SPEED = SPEEDS[0], MAX_SPEED = SPEEDS[SPEEDS.length - 1];
  const MIN_THRESHOLD = 5, MAX_THRESHOLD = 90, DEFAULT_THRESHOLD = 30;
  const REFERENCE_STROKES = 6;
  const speedIndex = value => SPEEDS.reduce((nearest, speed, index) => Math.abs(speed - value) < Math.abs(SPEEDS[nearest] - value) ? index : nearest, 0);
  const normalizeSpeed = value => SPEEDS[speedIndex(Number.isFinite(value) ? value : 1)];
  const normalizeThreshold = value => Number.isFinite(value) ? clamp(Math.round(value), MIN_THRESHOLD, MAX_THRESHOLD) : DEFAULT_THRESHOLD;

  // Use the same 0–100 frequency-energy scale as the rabbit mode. The teacher
  // threshold controls whether to advance; the speed multiplier controls pace.
  class ReadingSoundSpeed {
    constructor() { this.reset(); }
    reset() { this.level = 0; }
    static relativeVolume(spectrum) {
      if (!spectrum?.length) return 0;
      let sum = 0; for (const value of spectrum) sum += value;
      return clamp(sum / spectrum.length / 80 * 100, 0, 100);
    }
    update(level, dt, relativeVolume = 0, threshold = DEFAULT_THRESHOLD) {
      const input = Number.isFinite(level) ? clamp(level, 0, 1) : 0;
      if (input <= .003 || !Number.isFinite(relativeVolume) || relativeVolume < normalizeThreshold(threshold)) { this.reset(); return 0; }
      const response = input > this.level ? 140 : 240;
      this.level += (input - this.level) * (1 - Math.exp(-clamp(dt, 0, 100) / response));
      const energy = Math.log1p(Math.max(0, this.level - .003) / .012);
      // Loudness adds a gentle, bounded boost, rather than letting a shout
      // send several characters past at an unreadable pace. It never freezes.
      return 4 * (1 - Math.exp(-energy / 1.4));
    }
  }
  window.ReadingSoundSpeed = ReadingSoundSpeed;

  window.createReadingCarving = host => {
    const poems = window.ReadingPoems;
    let characters;
    const validPoem = id => poems.some(p => p.id === id);
    let stored;
    try { stored = JSON.parse(localStorage.getItem('reading_carving_v1')); } catch {}
    stored = stored && typeof stored === 'object' ? stored : {};
    const fallback = validPoem(stored.poem) ? stored.poem : 'denggao';
    const seen = new Set();
    let items = (Array.isArray(stored.items) ? stored.items : [{ poem: fallback, section: stored.section || 'all' }])
      .filter(item => item && validPoem(item.poem) && !seen.has(item.poem) && seen.add(item.poem))
      .map(item => ({ poem: item.poem, section: typeof item.section === 'string' ? item.section : 'all' }));
    const selection = stored.selection === 'multiple' ? 'multiple' : 'single';
    if (selection === 'single') items = [items[0] || { poem: fallback, section: 'all' }];
    const config = { items, selection, loop: stored.loop === true, speedMultiplier: normalizeSpeed(stored.speedMultiplier), threshold: normalizeThreshold(stored.threshold),
      preview: validPoem(stored.preview) ? stored.preview : items[0]?.poem || fallback };
    const poem = (id = config.preview) => poems.find(p => p.id === id);
    let book = poem().book, phase = 'inactive', epoch = 0, timer = null, audio = null;
    let activeStroke = null, soundSpeed = 0, lastSample = 0, pendingNext = null;
    let relativeVolume = 0, displayedVolume = 0, lastVolumePaint = 0;
    let playlist = [], playlistIndex = 0, readingRun = 0;
    let tokens = [], pages = [], cells = new Map(), headingCells = new Map(), pageIndex = 0, cursor = 0, glyphSize = 64;
    let totalStrokes = 0, completedStrokes = 0;
    const speedSettings = [...document.querySelectorAll('[data-carving-speed-settings]')];
    for (const group of speedSettings) {
      const editor = group.querySelector('.carving-speed-editor');
      editor.append($('carving-speed-template').content.cloneNode(true));
      const slider = editor.querySelector('[data-carving-speed-slider]');
      slider.id = `${editor.id}-slider`;
      slider.max = SPEEDS.length - 1;
      editor.querySelector('[data-carving-speed-label]').htmlFor = slider.id;
      editor.querySelector('[data-carving-speed-value]').setAttribute('for', slider.id);
      const threshold = editor.querySelector('[data-carving-threshold-slider]');
      threshold.id = `${editor.id}-threshold`;
      editor.querySelector('[data-carving-threshold-label]').htmlFor = threshold.id;
      editor.querySelector('[data-carving-threshold-value]').setAttribute('for', threshold.id);
      editor.querySelector('[data-carving-volume-reading]').hidden = editor.id !== 'reading-speed-editor';
    }
    function paintVolume(force = false) {
      const now = performance.now();
      if (!force && (now - lastVolumePaint < 120 || $('classic-view').dataset.panelVisible !== 'true')) return;
      lastVolumePaint = now;
      for (const group of speedSettings) {
        if (!force && group.closest('#carving-setup')) continue;
        const meter = group.querySelector('[data-carving-volume-meter]'), value = Math.floor(displayedVolume);
        meter.setAttribute('aria-valuenow', value);
        meter.setAttribute('aria-valuetext', `相对声量 ${value}，门槛 ${config.threshold}`);
        const label = group.querySelector('[data-carving-volume-value]');
        if (label.textContent !== String(value)) label.textContent = value;
        group.querySelector('[data-carving-volume-fill]').style.transform = `scaleX(${displayedVolume / 100})`;
        group.querySelector('[data-carving-volume-reading]').dataset.reached = String(relativeVolume >= config.threshold);
      }
    }
    function syncSpeedControls() {
      for (const group of speedSettings) {
        const speed = config.speedMultiplier, index = speedIndex(speed), text = `${speed}×`;
        group.querySelector('[data-carving-speed-summary]').textContent = text;
        group.querySelector('[data-carving-speed-value]').textContent = text;
        group.style.setProperty('--speed-fill', `${index / (SPEEDS.length - 1) * 100}%`);
        const slider = group.querySelector('[data-carving-speed-slider]');
        slider.value = index; slider.setAttribute('aria-valuetext', `${speed} 倍`);
        const busy = ['opening', 'reconnecting'].includes(phase);
        const threshold = group.querySelector('[data-carving-threshold-slider]');
        threshold.value = config.threshold; threshold.disabled = busy;
        threshold.setAttribute('aria-valuetext', `相对声量 ${config.threshold}`);
        group.querySelector('[data-carving-threshold-value]').textContent = config.threshold;
        group.querySelector('[data-carving-threshold-summary]').textContent = config.threshold;
        group.style.setProperty('--threshold-fill', `${(config.threshold - MIN_THRESHOLD) / (MAX_THRESHOLD - MIN_THRESHOLD) * 100}%`);
        group.querySelector('[data-carving-volume-marker]').style.left = `${config.threshold}%`;
        group.querySelectorAll('[data-carving-threshold-step]').forEach(button => { button.disabled = busy || (Number(button.dataset.carvingThresholdStep) < 0 ? config.threshold <= MIN_THRESHOLD : config.threshold >= MAX_THRESHOLD); });
        slider.disabled = busy;
        group.querySelector('[data-carving-speed-toggle]').disabled = busy;
        group.querySelectorAll('[data-carving-speed-step]').forEach(button => { button.disabled = busy || (Number(button.dataset.carvingSpeedStep) < 0 ? speed <= MIN_SPEED : speed >= MAX_SPEED); });
      }
      paintVolume(true);
    }
    function changeSpeed(value) {
      if (!['setup', 'running', 'paused', 'result'].includes(phase)) return;
      const previous = config.speedMultiplier;
      config.speedMultiplier = normalizeSpeed(value); syncSpeedControls(); save();
      if (phase === 'running') setSpeed(soundSpeed * config.speedMultiplier / previous);
      if (phase !== 'setup') host.onAttention();
    }
    function changeThreshold(value) {
      if (!['setup', 'running', 'paused', 'result'].includes(phase)) return;
      config.threshold = normalizeThreshold(value); syncSpeedControls(); save();
      if (phase === 'running' && relativeVolume < config.threshold) { audio?.speed.reset(); setSpeed(0); }
      if (phase !== 'setup') host.onAttention();
    }
    function contentOf(item) {
      const current = poem(item.poem), section = item.section || 'all';
      if (section === 'preface' && current.preface) return { label: '序文', text: current.preface };
      const index = Number(section.replace(/^s/, ''));
      if (/^s\d+$/.test(section) && current.sections[index]) return { label: current.sections[index][0], text: current.sections[index][1] };
      item.section = 'all';
      return { label: current.preface ? '诗歌正文' : '全篇', text: current.sections.map(s => s[1]).join('\n') };
    }
    function save() { try { localStorage.setItem('reading_carving_v1', JSON.stringify(config)); } catch {} }
    function errorAt(id, text = '') {
      $(id).textContent = text; $(id).hidden = !text;
      if (id === 'reading-error' && text) host.onAttention();
    }
    function permissionHint(error) { return `${host.microphoneReason(error)}。请允许麦克风访问并检查设备连接，再点原来的按钮重试。`; }
    function setupBusy(busy) {
      document.querySelectorAll('#carving-setup button, #carving-setup input').forEach(control => { control.disabled = busy; });
      $('start-carving').disabled = busy || !config.items.length;
      $('start-carving').textContent = phase === 'opening' ? '正在连接麦克风…' : '开始点亮';
      if (!busy && !config.items.some(item => item.poem === config.preview)) {
        $('section-choices').querySelectorAll('button').forEach(button => { button.disabled = true; });
      }
      syncSpeedControls();
    }
    function selectPoem(id) {
      if (phase !== 'setup') return;
      if (config.selection === 'single') config.items = [config.items.find(item => item.poem === id) || { poem: id, section: 'all' }];
      else {
        const found = config.items.findIndex(item => item.poem === id);
        if (found < 0) config.items.push({ poem: id, section: 'all' });
        else config.items.splice(found, 1);
      }
      config.preview = config.items.some(item => item.poem === id) ? id : config.items.at(-1)?.poem || id;
      renderSetup(); save();
    }
    function renderSetup() {
      const focused = document.activeElement;
      const current = poem(), item = config.items.find(item => item.poem === current.id);
      const selected = contentOf(item || { poem: current.id, section: 'all' });
      $('selected-title').textContent = current.title;
      $('selected-author').textContent = current.author + (current.note ? ` · ${current.note}` : '');
      document.querySelectorAll('[data-selection]').forEach(button => button.setAttribute('aria-pressed', String(button.dataset.selection === config.selection)));
      document.querySelectorAll('[data-book]').forEach(button => button.setAttribute('aria-pressed', String(button.dataset.book === book)));
      $('poem-list').replaceChildren(...poems.filter(p => p.book === book).map(p => {
        const button = document.createElement('button'); button.type = 'button'; button.className = 'poem-option';
        button.id = `carving-poem-${p.id}`;
        button.setAttribute('aria-pressed', String(config.items.some(item => item.poem === p.id)));
        const title = document.createElement('strong'), author = document.createElement('small');
        title.textContent = p.title; author.textContent = p.author; button.append(title, author);
        button.addEventListener('click', () => selectPoem(p.id)); return button;
      }));
      const ranges = [['all', current.preface ? '诗歌正文' : '全篇']];
      if (current.sections.length > 1) current.sections.forEach((s, i) => ranges.push([`s${i}`, s[0]]));
      if (current.preface) ranges.push(['preface', '序文']);
      $('section-choices').replaceChildren(...ranges.map(([value, label]) => {
        const button = document.createElement('button'); button.type = 'button'; button.textContent = label;
        button.id = `carving-section-${value}`;
        button.setAttribute('aria-pressed', String((item?.section || 'all') === value));
        button.addEventListener('click', () => { if (phase === 'setup' && item) { item.section = value; renderSetup(); save(); } });
        return button;
      }));
      $('selected-poems').replaceChildren(...config.items.map((item, index) => {
        const button = document.createElement('button'); button.type = 'button'; button.textContent = `${index + 1}. ${poem(item.poem).title}`;
        button.id = `carving-selected-${item.poem}`;
        button.setAttribute('aria-pressed', String(item.poem === current.id));
        button.addEventListener('click', () => { config.preview = item.poem; book = poem().book; renderSetup(); save(); });
        return button;
      }));
      $('poem-preview').textContent = selected.text;
      $('carving-estimate').textContent = config.items.length ? `已选 ${config.items.length} 首，按上面的顺序点亮。` : '点选左边的诗文后即可开始。';
      $('loop-carving').setAttribute('aria-pressed', String(config.loop));
      $('loop-note').textContent = config.loop ? (config.items.length <= 1 ? '本篇点亮后，从头再来一遍。' : '全部点亮后，回到第一首重新点亮。') : '所选诗文全部点亮后结束。';
      setupBusy(false);
      if (focused?.id && !focused.isConnected) $(focused.id)?.focus({ preventScroll: true });
    }
    function stopAudio() {
      const old = audio; audio = null;
      old?.source.disconnect(); old?.stream.getTracks().forEach(track => track.stop());
      old?.context.close().catch(() => {}); host.release();
      relativeVolume = displayedVolume = 0; paintVolume(true);
    }
    async function connectAudio(token) {
      const stream = await host.capture({ audio: { echoCancellation: false, noiseSuppression: false, autoGainControl: false } });
      if (token !== epoch) { stream.getTracks().forEach(track => track.stop()); throw new DOMException('cancelled', 'AbortError'); }
      const context = new (window.AudioContext || window.webkitAudioContext)();
      const source = context.createMediaStreamSource(stream), analyser = context.createAnalyser();
      analyser.fftSize = 2048; source.connect(analyser);
      // Match the rabbit's spectrum analyser without changing the RMS input
      // used for the existing continuous engraving-speed curve.
      const volumeAnalyser = context.createAnalyser(); volumeAnalyser.fftSize = 256; source.connect(volumeAnalyser);
      const connection = { stream, context, source, analyser, volumeAnalyser, spectrum: new Uint8Array(volumeAnalyser.frequencyBinCount), buffer: new Float32Array(analyser.fftSize), speed: new ReadingSoundSpeed() };
      audio = connection; await context.resume();
      if (token !== epoch) { source.disconnect(); stream.getTracks().forEach(track => track.stop()); context.close().catch(() => {}); throw new DOMException('cancelled', 'AbortError'); }
      stream.getAudioTracks().forEach(track => track.addEventListener('ended', () => {
        if (token !== epoch || phase !== 'running') return;
        pause(); errorAt('reading-error', '麦克风已断开。请检查连接后点“继续”。');
      }));
    }
    function getLevel() {
      if (!audio || audio.context.state !== 'running' || !audio.stream.active) return 0;
      audio.analyser.getFloatTimeDomainData(audio.buffer);
      let sum = 0; for (const sample of audio.buffer) sum += sample * sample;
      return Math.sqrt(sum / audio.buffer.length);
    }
    function getRelativeVolume() {
      if (!audio || audio.context.state !== 'running' || !audio.stream.active) return 0;
      audio.volumeAnalyser.getByteFrequencyData(audio.spectrum);
      return ReadingSoundSpeed.relativeVolume(audio.spectrum);
    }
    function stopStroke(preserve = false) {
      if (activeStroke) {
        if (preserve) activeStroke.node.partial = clamp(Number(activeStroke.animation.currentTime) / 1000, 0, 1);
        activeStroke.animation.cancel(); activeStroke = null;
      }
      soundSpeed = 0;
    }
    function leave() {
      ++epoch; phase = 'inactive'; cancelAnimationFrame(timer); timer = null; pendingNext = null;
      stopStroke(); stopAudio(); tokens = []; pages = []; cells.clear(); headingCells.clear();
      $('carving-board').replaceChildren(); $('stone-title').replaceChildren(); $('stone-author').replaceChildren();
      for (const group of speedSettings) {
        const editor = group.querySelector('.carving-speed-editor'), expanded = editor.id === 'reading-speed-editor';
        editor.hidden = !expanded; group.querySelector('[data-carving-speed-toggle]').setAttribute('aria-expanded', String(expanded));
      }
    }
    function mount() {
      leave(); phase = 'setup'; $('carving-setup').hidden = false; $('carving-reading').hidden = true;
      errorAt('carving-error'); errorAt('reading-error'); renderSetup(); save(); host.onSetup();
    }
    function createTokens(current, text) {
      tokens = [];
      for (const [role, value] of [['title', current.title], ['author', current.author], ['body', text]]) {
        for (const char of value) tokens.push({ char, role, index: tokens.length, han: isHan(char), newline: char === '\n', done: 0, partial: 0, page: 0 });
      }
      const missing = tokens.filter(node => node.han && !characters[node.char]);
      if (missing.length) throw new Error(`字形素材不完整：${[...new Set(missing.map(n => n.char))].join('')}`);
      totalStrokes = tokens.reduce((sum, node) => sum + (node.han ? characters[node.char].strokes.length : 0), 0);
      completedStrokes = cursor = 0;
    }
    function paginate() {
      const board = $('carving-board'), css = getComputedStyle(board), box = board.getBoundingClientRect();
      const width = box.width - parseFloat(css.paddingLeft) - parseFloat(css.paddingRight) - 2;
      const height = box.height - parseFloat(css.paddingTop) - parseFloat(css.paddingBottom) - 2;
      const preferredSize = parseFloat(css.getPropertyValue('--preferred-glyph-size')) || 74;
      const columns = clamp(Math.round(width / (width < 600 ? 45 : preferredSize) * 2) / 2, 4.5, 18);
      const gap = parseFloat(css.rowGap) || 12, rowLimit = clamp(Math.floor((height + gap) / (width < 600 ? 65 : 112)), 1, 5);
      const lines = []; let row = [], units = 0;
      const pushRow = () => { if (row.length) lines.push(row); row = []; units = 0; };
      const appendClause = clause => {
        const length = clause.reduce((sum, node) => sum + (node.han ? 1 : .5), 0);
        if (row.length && units + length > columns + .5) pushRow();
        for (const node of clause) {
          const unit = node.han ? 1 : .5;
          if (row.length && node.han && units + unit > columns) pushRow();
          row.push(node); units += unit;
        }
      };
      let clause = [];
      for (const node of tokens.filter(node => node.role === 'body')) {
        if (node.newline) { appendClause(clause); clause = []; pushRow(); continue; }
        clause.push(node); if (/[，。！？；、：]/u.test(node.char)) { appendClause(clause); clause = []; }
      }
      appendClause(clause); pushRow(); pages = [];
      for (let i = 0; i < lines.length; i += rowLimit) pages.push(lines.slice(i, i + rowLimit));
      pages.forEach((page, index) => page.flat().forEach(node => { node.page = index; }));
      const maxUnits = Math.max(1, ...lines.map(line => line.reduce((sum, node) => sum + (node.han ? 1 : .5), 0)));
      const pageRows = Math.max(1, ...pages.map(page => page.length));
      glyphSize = Math.max(12, Math.floor(Math.min(120, width / maxUnits, (height - (pageRows - 1) * gap) / pageRows)));
      board.style.setProperty('--glyph-size', `${glyphSize}px`);
      const target = tokens[Math.min(cursor, tokens.length - 1)];
      drawHeading();
      drawPage(phase === 'result' ? Math.min(pageIndex, pages.length - 1) : target?.page || 0);
    }
    function sizeGlyph(svg, size = glyphSize) {
      svg.setAttribute('viewBox', `0 0 ${size} ${size}`);
      const inset = Math.min(4, size * .06), scale = (size - 2 * inset) / 1024;
      svg.querySelector(':scope > g').setAttribute('transform', `translate(${inset} ${size - inset - 124 * scale}) scale(${scale} ${-scale})`);
    }
    function svgNode(tag, attrs = {}) {
      const el = document.createElementNS(NS, tag);
      for (const [name, value] of Object.entries(attrs)) el.setAttribute(name, value);
      return el;
    }
    function revealPath(svg, node, portion) {
      const data = characters[node.char], points = data.medians[node.done].map(point => [...point]);
      const extend = (end, toward) => { const dx = end[0] - toward[0], dy = end[1] - toward[1], length = Math.hypot(dx, dy) || 1; return [end[0] + dx * 100 / length, end[1] + dy * 100 / length]; };
      const first = extend(points[0], points[1]), last = extend(points.at(-1), points.at(-2));
      points.unshift(first); points.push(last);
      const id = `stone-stroke-${epoch}-${node.index}-${node.done}`;
      const defs = svgNode('defs'), clip = svgNode('clipPath', { id });
      clip.append(svgNode('path', { d: data.strokes[node.done] })); defs.append(clip); svg.prepend(defs);
      const path = svgNode('path', { d: points.map((p, i) => `${i ? 'L' : 'M'} ${p[0]} ${p[1]}`).join(' '),
        'clip-path': `url(#${id})`, fill: 'none', stroke: 'url(#stone-gold-paint)', 'stroke-width': 200, 'stroke-linecap': 'round', 'stroke-linejoin': 'miter' });
      svg.querySelector(':scope > g').append(path);
      const length = path.getTotalLength();
      path.style.strokeDasharray = `${length} ${length}`; path.style.strokeDashoffset = String(length * (1 - portion));
      return { path, length };
    }
    function staticGlyph(node, outline = false, size = glyphSize) {
      const svg = svgNode('svg', { 'aria-hidden': true, class: outline ? 'carved-outline' : 'carved-gold' });
      const group = svgNode('g', { fill: outline ? '#0b0b0b' : 'url(#stone-gold-paint)' });
      for (const path of characters[node.char].strokes.slice(0, outline ? undefined : node.done)) group.append(svgNode('path', { d: path }));
      svg.append(group); sizeGlyph(svg, size);
      if (!outline && node.partial > 0 && node.done < characters[node.char].strokes.length) revealPath(svg, node, node.partial);
      return svg;
    }
    function punctuationVisible(node) {
      let prev = node.index - 1; while (prev >= 0 && tokens[prev].role === node.role && !tokens[prev].han) --prev;
      return prev >= 0 && tokens[prev].role === node.role && tokens[prev].done === characters[tokens[prev].char].strokes.length;
    }
    function drawCell(node, size) {
      let cell;
      if (node === activeStroke?.node && phase !== 'result') {
        cell = activeStroke.holder;
        cell.querySelector('.carved-outline').replaceWith(staticGlyph(node, true, size));
        sizeGlyph(activeStroke.svg, size);
      } else {
        cell = document.createElement('span'); cell.className = node.han ? 'carved-glyph' : 'carved-punctuation';
        if (node.han) {
          const ink = document.createElement('span'); ink.className = 'carved-ink'; ink.dataset.index = node.index;
          if (node.done || node.partial) ink.append(staticGlyph(node, false, size));
          cell.append(staticGlyph(node, true, size), ink);
        } else { cell.dataset.char = node.char; cell.classList.toggle('is-lit', punctuationVisible(node)); }
      }
      cell.dataset.index = node.index; cell.dataset.role = node.role; cell.dataset.glyphSize = size;
      return cell;
    }
    function drawHeading() {
      headingCells = new Map();
      for (const [role, id] of [['title', 'stone-title'], ['author', 'stone-author']]) {
        const container = $(id), nodes = tokens.filter(node => node.role === role);
        const units = nodes.reduce((sum, node) => sum + (node.han ? 1 : .5), 0);
        const css = getComputedStyle(container), gap = role === 'title' ? 1 : 2;
        const size = Math.max(12, Math.min(parseFloat(css.fontSize), (container.clientWidth - gap * Math.max(0, nodes.length - 1)) / Math.max(1, units)));
        const label = document.createElement('span'); label.className = 'sr-only'; label.textContent = nodes.map(node => node.char).join('');
        const row = document.createElement('span'); row.className = 'carved-heading-line'; row.setAttribute('aria-hidden', 'true');
        row.style.setProperty('--glyph-size', `${size}px`); row.style.gap = `${gap}px`;
        for (const node of nodes) { const cell = drawCell(node, size); headingCells.set(node.index, cell); row.append(cell); }
        container.replaceChildren(label, row);
      }
    }
    function drawPage(index) {
      pageIndex = clamp(index, 0, Math.max(0, pages.length - 1)); cells = new Map();
      const fragment = document.createDocumentFragment();
      for (const line of pages[pageIndex] || []) {
        const row = document.createElement('div'); row.className = 'carved-line';
        for (const node of line) {
          const cell = drawCell(node, glyphSize); cells.set(node.index, cell); row.append(cell);
        }
        fragment.append(row);
      }
      $('carving-board').replaceChildren(fragment);
      $('board-page').textContent = `${pageIndex + 1} / ${pages.length} 页`;
      $('carving-prev').disabled = pageIndex === 0; $('carving-next').disabled = pageIndex >= pages.length - 1;
    }
    function setSpeed(speed) {
      soundSpeed = speed;
      if (!activeStroke) return;
      const animation = activeStroke.animation;
      if (speed <= 0) { if (animation.playState !== 'paused') animation.pause(); }
      else {
        // Allocate the same nominal time to a whole character, irrespective
        // of how many strokes it has. Keep 1000 ms as each stroke's timeline
        // so partial-stroke preservation remains independent of the pace.
        animation.playbackRate = speed * characters[activeStroke.node.char].strokes.length / REFERENCE_STROKES;
        if (animation.playState === 'paused') animation.play();
      }
    }
    function loadPoem(index) {
      stopStroke(); pendingNext = null; playlistIndex = index;
      const item = playlist[index], current = poem(item.poem), selected = contentOf(item);
      createTokens(current, selected.text);
      $('reading-title').textContent = current.title;
      $('reading-author').textContent = current.author;
      $('board-range').textContent = `${playlist.length > 1 ? `第 ${index + 1} / ${playlist.length} 首 · ` : ''}${selected.label}`;
      $('reading-status').textContent = '声量达到门槛才点亮，低于门槛停笔。';
      $('board-note').textContent = ''; paginate();
    }
    function completePoem() {
      window.ReadingIntegration.completed('poems', `${poem(playlist[playlistIndex].poem).title} · ${contentOf(playlist[playlistIndex]).label}`);
      const next = playlistIndex + 1;
      if (next >= playlist.length && !config.loop) { finish(false); return; }
      pendingNext = { index: next % playlist.length, wait: 1600 };
      $('reading-status').textContent = playlist.length === 1 ? '本篇已点亮，声量达标后再来一遍。' : '本篇已点亮，声量达标后进入下一首。';
    }
    function advance(token) {
      if (activeStroke || pendingNext || phase !== 'running' || soundSpeed <= 0 || token !== epoch) return;
      while (cursor < tokens.length && !tokens[cursor].han) ++cursor;
      if (cursor >= tokens.length) return;
      const node = tokens[cursor], data = characters[node.char];
      if (node.role === 'body' && node.page !== pageIndex) drawPage(node.page);
      const holder = (node.role === 'body' ? cells : headingCells).get(node.index);
      const ink = holder.querySelector('.carved-ink'), svg = staticGlyph(node, false, Number(holder.dataset.glyphSize));
      ink.replaceChildren(svg);
      const { path, length } = revealPath(svg, node, 0);
      path.dataset.activeStroke = String(node.done);
      const animation = path.animate([{ strokeDashoffset: String(length) }, { strokeDashoffset: '0' }], { duration: 1000, easing: 'linear', fill: 'forwards' });
      animation.pause();
      const own = { node, holder, svg, animation }; activeStroke = own; setSpeed(soundSpeed);
      animation.finished.then(() => {
        if (token !== epoch || activeStroke !== own || !['running', 'paused', 'reconnecting'].includes(phase)) return;
        ++node.done; node.partial = 0; ++completedStrokes; activeStroke = null;
        ink.replaceChildren(staticGlyph(node, false, Number(holder.dataset.glyphSize))); animation.cancel();
        if (node.done >= data.strokes.length) {
          ink.classList.add('just-lit'); ++cursor;
          for (const [index, cell] of [...headingCells, ...cells]) if (!tokens[index].han) cell.classList.toggle('is-lit', punctuationVisible(tokens[index]));
        }
        if (completedStrokes >= totalStrokes) completePoem();
      }).catch(error => {
        if (error.name === 'AbortError' || token !== epoch) return;
        pause(); errorAt('reading-error', '点亮暂时中断。请返回设置后再试一次。');
      });
    }
    function tick(token) {
      if (token !== epoch || phase !== 'running') return;
      const now = performance.now(), dt = clamp(now - lastSample, 0, 100); lastSample = now;
      const ready = !document.hidden && audio?.context.state === 'running' && audio.stream.active;
      relativeVolume = ready ? getRelativeVolume() : 0;
      // Match the rabbit meter's 120 ms smoothing; only the display eases.
      // The sound threshold still stops the active stroke immediately.
      displayedVolume += (relativeVolume - displayedVolume) * (1 - Math.exp(-dt / 120));
      if (Math.abs(relativeVolume - displayedVolume) < .05) displayedVolume = relativeVolume;
      const speed = ready ? audio.speed.update(getLevel(), dt, relativeVolume, config.threshold) * config.speedMultiplier : 0;
      paintVolume();
      if (pendingNext) {
        pendingNext.wait -= dt;
        if (pendingNext.wait <= 0 && speed > 0) loadPoem(pendingNext.index);
      }
      setSpeed(speed); advance(token);
      if (phase === 'running') timer = requestAnimationFrame(() => tick(token));
    }
    async function start() {
      if (!['setup', 'result'].includes(phase) || !config.items.length) return;
      if (phase === 'result') mount();
      ++readingRun; phase = 'opening'; const token = ++epoch; setupBusy(true); errorAt('carving-error');
      try {
        const fullscreen = host.enterFullscreen();
        playlist = config.items.map(item => ({ ...item }));
        await fullscreen; if (token !== epoch) return;
        try { characters ||= await window.ReadingAssets.json('characters.json'); }
        catch (error) { throw new Error('字形素材：' + error.message); }
        if (token !== epoch) return;
        await connectAudio(token); if (token !== epoch) return;
        phase = 'running'; $('carving-setup').hidden = true; $('carving-reading').hidden = false;
        $('live-actions').hidden = false; $('result-actions').hidden = true; $('result-pagination').hidden = true;
        $('pause-carving').textContent = '暂停'; $('pause-carving').disabled = false;
        errorAt('reading-error'); syncSpeedControls(); host.onReading(); loadPoem(0); save(); lastSample = performance.now(); tick(token);
      } catch (error) {
        if (token !== epoch) return;
        stopAudio(); phase = 'setup'; $('carving-setup').hidden = false; $('carving-reading').hidden = true; renderSetup();
        errorAt('carving-error', error.message.startsWith('字形素材') ? error.message : permissionHint(error)); host.onSetup(); host.onAttention();
      }
    }
    function pause() {
      if (phase !== 'running') return;
      phase = 'paused'; cancelAnimationFrame(timer); setSpeed(0); stopAudio();
      $('pause-carving').textContent = '继续'; $('reading-status').textContent = '已暂停。';
    }
    async function resume() {
      if (phase !== 'paused') return;
      phase = 'reconnecting'; const token = epoch;
      syncSpeedControls();
      $('pause-carving').disabled = true; errorAt('reading-error'); $('reading-status').textContent = '正在连接麦克风…';
      try {
        await connectAudio(token); if (token !== epoch) return;
        phase = 'running'; lastSample = performance.now();
        syncSpeedControls();
        $('pause-carving').disabled = false; $('pause-carving').textContent = '暂停';
        $('reading-status').textContent = '声量达到门槛才点亮，低于门槛停笔。'; host.onReading(); tick(token);
      } catch (error) {
        if (token !== epoch) return;
        stopAudio(); phase = 'paused'; syncSpeedControls(); $('pause-carving').disabled = false;
        $('reading-status').textContent = '已暂停'; errorAt('reading-error', permissionHint(error));
      }
    }
    function finish(manual = true) {
      if (!['running', 'paused', 'reconnecting'].includes(phase)) return;
      ++epoch; phase = 'result'; cancelAnimationFrame(timer); pendingNext = null; stopStroke(true); stopAudio();
      const count = tokens.filter(n => n.han && n.done >= characters[n.char].strokes.length).length, all = tokens.filter(n => n.han).length;
      $('reading-status').textContent = manual ? '本轮已结束。' : '所选诗文已全部点亮。';
      $('board-note').textContent = `本篇已点亮 ${count} / ${all} 字。`;
      $('live-actions').hidden = true; $('result-actions').hidden = false; $('result-pagination').hidden = false;
      errorAt('reading-error'); syncSpeedControls(); drawHeading(); drawPage(pageIndex); host.onResult();
    }
    document.querySelectorAll('[data-selection]').forEach(button => button.addEventListener('click', () => {
      if (phase !== 'setup') return;
      config.selection = button.dataset.selection;
      if (config.selection === 'single') config.items = [config.items.find(item => item.poem === config.preview) || config.items[0] || { poem: config.preview, section: 'all' }];
      config.preview = config.items[0]?.poem || config.preview; renderSetup(); save();
    }));
    document.querySelectorAll('[data-book]').forEach(button => button.addEventListener('click', () => {
      if (phase !== 'setup') return; book = button.dataset.book;
      if (config.selection === 'single' && poem().book !== book) { config.preview = poems.find(p => p.book === book).id; config.items = [{ poem: config.preview, section: 'all' }]; }
      renderSetup(); save();
    }));
    for (const group of speedSettings) {
      group.querySelector('[data-carving-speed-toggle]').addEventListener('click', event => {
        if (!['setup', 'running', 'paused', 'result'].includes(phase)) return;
        const editor = group.querySelector('.carving-speed-editor');
        editor.hidden = !editor.hidden; event.currentTarget.setAttribute('aria-expanded', String(!editor.hidden));
        if (phase !== 'setup') host.onAttention();
      });
      group.querySelector('[data-carving-speed-slider]').addEventListener('input', event => changeSpeed(SPEEDS[Number(event.target.value)]));
      group.querySelector('[data-carving-threshold-slider]').addEventListener('input', event => changeThreshold(Number(event.target.value)));
      group.querySelectorAll('[data-carving-threshold-step]').forEach(button => button.addEventListener('click', () => changeThreshold(config.threshold + Number(button.dataset.carvingThresholdStep))));
      group.querySelectorAll('[data-carving-speed-step]').forEach(button => button.addEventListener('click', () => changeSpeed(SPEEDS[clamp(speedIndex(config.speedMultiplier) + Number(button.dataset.carvingSpeedStep), 0, SPEEDS.length - 1)])));
    }
    $('loop-carving').addEventListener('click', () => { if (phase === 'setup') { config.loop = !config.loop; renderSetup(); save(); } });
    $('start-carving').addEventListener('click', start);
    $('pause-carving').addEventListener('click', () => { if (phase === 'running') pause(); else resume(); });
    $('finish-carving').addEventListener('click', () => finish(true));
    $('repeat-carving').addEventListener('click', start); $('change-poem').addEventListener('click', mount);
    $('carving-prev').addEventListener('click', () => { if (phase === 'result') drawPage(pageIndex - 1); });
    $('carving-next').addEventListener('click', () => { if (phase === 'result') drawPage(pageIndex + 1); });
    // The teacher panel gets its own space. Reflow for both panel visibility
    // and viewport changes while retaining the active stroke and its playhead.
    new ResizeObserver(() => {
      if (['running', 'paused', 'reconnecting', 'result'].includes(phase)) paginate();
    }).observe($('carving-board'));
    document.addEventListener('visibilitychange', () => {
      if (phase !== 'running') return;
      setSpeed(0); audio?.speed.reset(); cancelAnimationFrame(timer); lastSample = performance.now();
      if (!document.hidden) tick(epoch);
    });
    return { mount, leave, getState() {
      return { mode: 'carving', run: readingRun, active: phase === 'running', volume: getRelativeVolume() };
    } };
  };
})();

(() => {
  'use strict';
  const $ = id => document.getElementById(id);
  const clamp = (n, lo, hi) => Math.max(lo, Math.min(hi, n));
  const SPEEDS = [.01, .02, .03, .04, .05, .08, .1, .15, .2, .25, .3, .4, .5, .6, .75, 1, 1.25, 1.5, 1.75, 2, 2.25, 2.5, 2.75, 3, 3.25, 3.5, 3.75, 4];
  const nearest = n => SPEEDS.reduce((a, v, i) => Math.abs(v - n) < Math.abs(SPEEDS[a] - n) ? i : a, 0);
  // One measure for both the visible meter and eligibility. No additional RMS
  // floor can reject a sound that the teacher sees above the selected threshold.
  class ParticleReadingDrive {
    constructor() { this.progress = 0; this.quiet(); }
    static relativeVolume(spectrum) {
      if (!spectrum.length) return 0;
      let sum = 0; for (const value of spectrum) sum += value;
      return clamp(sum / spectrum.length / 80 * 100, 0, 100);
    }
    quiet() { this.level = 0; this.volume = 0; this.rate = 0; }
    update(input, elapsed, threshold, speed) {
      const dt = clamp(Number.isFinite(elapsed) ? elapsed : 0, 0, 250);
      const raw = clamp(Number.isFinite(input) ? input : 0, 0, 100);
      this.level = raw === 0 ? 0 : this.level + (raw - this.level) * (1 - Math.exp(-dt / 65));
      this.volume = Math.round(this.level);
      this.rate = this.volume > 0 && this.volume >= threshold
        ? 1 + 2 * clamp((this.volume - threshold) / Math.max(1, 100 - threshold), 0, 1) : 0;
      this.progress = Math.min(1, this.progress + dt * this.rate * speed / 120000);
      return this.progress;
    }
  }
  window.ParticleReadingDrive = ParticleReadingDrive;
  window.createReadingParticles = host => {
    let stored, readingRun = 0;
    try { stored = JSON.parse(localStorage.getItem('reading_particles_v1')); } catch {}
    const config = {
      speed: Number.isFinite(stored?.speed) ? SPEEDS[nearest(stored.speed)] : 1,
      threshold: Number.isFinite(stored?.threshold) ? clamp(Math.round(stored.threshold), 5, 90) : 30
    };
    const drive = new ParticleReadingDrive();
    let phase = 'inactive', epoch = 0, audio = null, sculpture = null, preview = null, timer = null;
    let lastSample = 0, nextSample = 0, lastPaint = 0;
    const interval = 1000 / 30;
    const ui = Object.fromEntries(['particle-setup', 'particle-reading', 'particle-source', 'particle-canvas', 'particle-preparation-preview', 'particle-progress', 'particle-status', 'particle-accessible-result', 'particle-workspace', 'start-particle', 'pause-particle', 'particle-live-actions', 'particle-result-actions'].map(id => [id, $(id)]));
    const settings = [...document.querySelectorAll('[data-particle-speed-settings]')].map(group => {
      const editor = group.querySelector('.carving-speed-editor'), clone = $('carving-speed-template').content.cloneNode(true);
      for (const element of clone.querySelectorAll('*')) for (const attribute of [...element.attributes]) {
        if (!attribute.name.startsWith('data-carving-')) continue;
        element.setAttribute(attribute.name.replace('data-carving-', 'data-particle-'), attribute.value);
        element.removeAttribute(attribute.name);
      }
      editor.replaceChildren(clone);
      const names = ['speed-slider', 'speed-label', 'speed-value', 'speed-summary', 'speed-toggle', 'threshold-slider', 'threshold-label', 'threshold-value', 'threshold-summary', 'volume-reading', 'volume-meter', 'volume-value', 'volume-fill', 'volume-marker'];
      const refs = Object.fromEntries(names.map(name => [name, group.querySelector(`[data-particle-${name}]`)]));
      refs['speed-slider'].id = `${editor.id}-speed`; refs['speed-slider'].max = SPEEDS.length - 1;
      refs['threshold-slider'].id = `${editor.id}-threshold`;
      for (const name of ['speed', 'threshold']) {
        refs[`${name}-label`].htmlFor = refs[`${name}-slider`].id;
        refs[`${name}-value`].setAttribute('for', refs[`${name}-slider`].id);
      }
      refs['speed-label'].textContent = '汇聚速度';
      refs['volume-reading'].hidden = editor.id !== 'particle-reading-editor';
      refs['volume-meter'].setAttribute('aria-label', '当前相对声量');
      group.querySelector('.carving-threshold-settings > .settings-note').textContent = '达到门槛才汇聚，安静时保留进度。';
      const steps = [...group.querySelectorAll('[data-particle-speed-step]')];
      const thresholds = [...group.querySelectorAll('[data-particle-threshold-step]')];
      steps.forEach(button => button.setAttribute('aria-label', Number(button.dataset.particleSpeedStep) < 0 ? '减慢汇聚速度' : '加快汇聚速度'));
      return { group, editor, refs, steps, thresholds };
    });
    const save = () => { try { localStorage.setItem('reading_particles_v1', JSON.stringify(config)); } catch {} };
    function errorAt(id, text = '') {
      $(id).textContent = text; $(id).hidden = !text;
      if (text && id === 'particle-reading-error') host.onAttention();
    }
    function messageFor(error) {
      return error.particleVisual ? '浮雕画面暂时无法显示，请返回设置重试。'
        : `${host.microphoneReason(error)}。请允许麦克风访问并检查设备连接，再点原来的按钮重试。`;
    }
    function paint(force = false) {
      const now = performance.now();
      if (!force && now - lastPaint < 100) return;
      lastPaint = now;
      ui['particle-reading'].dataset.phase = phase;
      ui['particle-reading'].dataset.progress = drive.progress.toFixed(8);
      const percent = drive.progress >= 1 ? '100%' : `${(Math.floor(drive.progress * 1000) / 10).toFixed(1)}%`;
      if (ui['particle-progress'].textContent !== percent) ui['particle-progress'].textContent = percent;
      const status = phase === 'running' ? drive.rate > 0 ? '朗读声正在汇聚粒子。' : '等待朗读声，已汇聚部分会保留。' : null;
      if (status && ui['particle-status'].textContent !== status) ui['particle-status'].textContent = status;
      for (const { refs } of settings) {
        refs['volume-meter'].setAttribute('aria-valuenow', drive.volume);
        refs['volume-meter'].setAttribute('aria-valuetext', `相对声量 ${drive.volume}，门槛 ${config.threshold}`);
        refs['volume-value'].textContent = drive.volume;
        refs['volume-fill'].style.transform = `scaleX(${drive.volume / 100})`;
        refs['volume-reading'].dataset.reached = String(drive.volume > 0 && drive.volume >= config.threshold);
      }
    }
    function syncSettings() {
      const busy = phase === 'opening' || phase === 'reconnecting', index = nearest(config.speed);
      for (const { group, refs, steps, thresholds } of settings) {
        refs['speed-slider'].value = index; refs['speed-slider'].disabled = busy;
        refs['speed-slider'].setAttribute('aria-valuetext', `${config.speed} 倍`);
        refs['speed-summary'].textContent = refs['speed-value'].textContent = `${config.speed}×`;
        refs['threshold-slider'].value = config.threshold; refs['threshold-slider'].disabled = busy;
        refs['threshold-slider'].setAttribute('aria-valuetext', `相对声量 ${config.threshold}`);
        refs['threshold-summary'].textContent = refs['threshold-value'].textContent = config.threshold;
        refs['volume-marker'].style.left = `${config.threshold}%`;
        refs['speed-toggle'].disabled = busy;
        group.style.setProperty('--speed-fill', `${index / (SPEEDS.length - 1) * 100}%`);
        group.style.setProperty('--threshold-fill', `${(config.threshold - 5) / 85 * 100}%`);
        steps.forEach(b => { b.disabled = busy || (Number(b.dataset.particleSpeedStep) < 0 ? index === 0 : index === SPEEDS.length - 1); });
        thresholds.forEach(b => { b.disabled = busy || (Number(b.dataset.particleThresholdStep) < 0 ? config.threshold === 5 : config.threshold === 90); });
      }
      ui['start-particle'].disabled = busy; ui['start-particle'].textContent = phase === 'opening' ? '正在准备…' : '开始汇聚';
      ui['pause-particle'].disabled = busy; paint(true);
    }
    function configure(key, value) {
      if (!['setup', 'running', 'paused', 'result'].includes(phase)) return;
      config[key] = key === 'speed' ? SPEEDS[nearest(value)] : clamp(Math.round(value), 5, 90);
      if (key === 'threshold' && drive.volume < config.threshold) { drive.rate = 0; sculpture?.setProgress(drive.progress, 0); }
      save(); syncSettings(); if (phase !== 'setup') host.onAttention();
    }
    function stopAudio() {
      const old = audio; audio = null;
      if (old) {
        old.source.disconnect(); old.stream.getTracks().forEach(track => track.stop());
        old.context.close().catch(() => {});
      }
      host.release(); drive.quiet(); sculpture?.setProgress(drive.progress, 0); paint(true);
    }
    async function connectAudio(token) {
      const stream = await host.capture({ audio: { echoCancellation: false, noiseSuppression: false, autoGainControl: false } });
      if (token !== epoch) { stream.getTracks().forEach(track => track.stop()); throw new DOMException('cancelled', 'AbortError'); }
      let context, source;
      try {
        context = new (window.AudioContext || window.webkitAudioContext)();
        source = context.createMediaStreamSource(stream);
        const analyser = context.createAnalyser(); analyser.fftSize = 256; analyser.smoothingTimeConstant = .45;
        source.connect(analyser); await context.resume();
        if (token !== epoch) throw new DOMException('cancelled', 'AbortError');
        audio = { stream, context, source, analyser, spectrum: new Uint8Array(analyser.frequencyBinCount) };
        stream.getAudioTracks().forEach(track => track.addEventListener('ended', () => {
          if (token !== epoch || phase !== 'running') return;
          pause(); errorAt('particle-reading-error', '麦克风已断开，请检查连接后点“继续”。');
        }));
      } catch (error) {
        source?.disconnect(); stream.getTracks().forEach(track => track.stop()); context?.close().catch(() => {});
        throw error;
      }
    }
    async function ensureSculpture(token) {
      if (sculpture) return;
      try {
        await ui['particle-source'].decode(); if (token !== epoch) return;
        sculpture = window.createParticleRelief(ui['particle-canvas'], ui['particle-source'], error => {
          if (phase === 'running') pause();
          errorAt('particle-reading-error', '浮雕显示暂时中断，请返回设置后重试。');
        });
        sculpture.setProgress(drive.progress, 0);
      } catch (error) { error.particleVisual = true; throw error; }
    }
    function resetClock() { lastSample = performance.now(); nextSample = lastSample + interval; }
    function stopClock() { cancelAnimationFrame(timer); timer = null; lastSample = nextSample = 0; }
    function tick(token) {
      timer = null;
      if (token !== epoch || phase !== 'running' || document.hidden) return;
      const now = performance.now();
      if (now + .5 >= nextSample) {
        const elapsed = now - lastSample; lastSample = now;
        nextSample += interval * Math.max(1, Math.floor((now - nextSample) / interval) + 1);
        if (audio?.context.state === 'running' && audio.stream.active) {
          audio.analyser.getByteFrequencyData(audio.spectrum);
          drive.update(ParticleReadingDrive.relativeVolume(audio.spectrum), elapsed, config.threshold, config.speed);
        } else drive.quiet();
        sculpture?.setProgress(drive.progress, drive.rate / 3); paint();
        if (drive.progress >= 1) { finish(false); return; }
      }
      timer = requestAnimationFrame(() => tick(token));
    }
    document.addEventListener('visibilitychange', () => {
      if (phase !== 'running') return;
      stopClock(); drive.quiet(); sculpture?.setProgress(drive.progress, 0); paint(true);
      if (!document.hidden) { resetClock(); tick(epoch); }
    });
    function leave() {
      ++epoch; phase = 'inactive'; stopClock(); stopAudio();
      sculpture?.dispose(); sculpture = null; preview?.dispose(); preview = null; drive.progress = 0;
      ui['particle-setup'].hidden = ui['particle-reading'].hidden = true;
      ui['particle-accessible-result'].textContent = '';
      for (const setting of settings) {
        setting.editor.hidden = setting.editor.id === 'particle-setup-editor';
        setting.refs['speed-toggle'].setAttribute('aria-expanded', String(!setting.editor.hidden));
      }
      paint(true);
    }
    function mount() {
      leave(); phase = 'setup'; ui['particle-setup'].hidden = false;
      errorAt('particle-setup-error'); errorAt('particle-reading-error'); syncSettings(); host.onSetup();
      const token = epoch;
      ui['particle-source'].decode().then(() => {
        if (token === epoch && phase === 'setup' && !ui['particle-preparation-preview'].hidden) preview = window.createParticlePreview(ui['particle-preparation-preview'], ui['particle-source']);
      }).catch(() => {});
    }
    async function start() {
      if (!['setup', 'result'].includes(phase)) return;
      ++readingRun; const token = ++epoch; phase = 'opening'; stopClock(); stopAudio();
      drive.progress = 0; sculpture?.dispose(); sculpture = null; preview?.dispose(); preview = null;
      ui['particle-accessible-result'].textContent = '';
      ui['particle-workspace'].setAttribute('aria-label', '散开的蓝银色粒子随着朗读汇聚成徽章，最后燃起红橙与金色的粒子火焰。');
      errorAt('particle-setup-error'); errorAt('particle-reading-error'); syncSettings();
      try {
        await host.enterFullscreen(); if (token !== epoch) return;
        await connectAudio(token); if (token !== epoch) return;
        ui['particle-setup'].hidden = true; ui['particle-reading'].hidden = false;
        await ensureSculpture(token); if (token !== epoch) return;
        phase = 'running'; ui['particle-live-actions'].hidden = false; ui['particle-result-actions'].hidden = true;
        ui['pause-particle'].textContent = '暂停'; sculpture.setPaused(false); resetClock(); syncSettings(); host.onReading(); tick(token);
      } catch (error) {
        if (token !== epoch) return;
        stopAudio(); sculpture?.dispose(); sculpture = null; phase = 'setup';
        ui['particle-reading'].hidden = true; ui['particle-setup'].hidden = false;
        syncSettings(); host.onSetup(); errorAt('particle-setup-error', messageFor(error)); host.onAttention();
      }
    }
    function pause() {
      if (phase !== 'running') return;
      ++epoch; phase = 'paused'; stopClock(); stopAudio(); sculpture?.setPaused(true);
      ui['pause-particle'].textContent = '继续'; ui['particle-status'].textContent = '已暂停，汇聚进度已保留。'; syncSettings();
    }
    async function resume() {
      if (phase !== 'paused') return;
      const token = ++epoch; phase = 'reconnecting'; syncSettings(); errorAt('particle-reading-error');
      ui['particle-status'].textContent = '正在连接麦克风…';
      try {
        await host.enterFullscreen(); if (token !== epoch) return;
        await connectAudio(token); if (token !== epoch) return;
        await ensureSculpture(token); if (token !== epoch) return;
        phase = 'running'; sculpture.setPaused(false); resetClock(); ui['pause-particle'].textContent = '暂停'; syncSettings(); host.onReading(); tick(token);
      } catch (error) {
        if (token !== epoch) return;
        stopAudio(); phase = 'paused'; ui['particle-status'].textContent = '已暂停，汇聚进度已保留。'; syncSettings();
        errorAt('particle-reading-error', messageFor(error));
      }
    }
    function finish(manual = true) {
      if (!['running', 'paused', 'reconnecting'].includes(phase)) return;
      ++epoch; phase = 'result'; stopClock(); stopAudio();
      if (manual) sculpture?.setPaused(true);
      else {
        window.ReadingIntegration.completed('badges', '粒子徽章');
        drive.progress = 1; sculpture?.settle();
        ui['particle-accessible-result'].textContent = '徽章全部汇聚。立志，勤奋，质朴，文明。';
        ui['particle-workspace'].setAttribute('aria-label', '完整蓝银色粒子浮雕，红色火焰升起，底部浮现立志、勤奋、质朴、文明。');
      }
      ui['particle-status'].textContent = manual ? '本轮已结束，汇聚进度已保留。' : '星光汇成徽章，立志、勤奋、质朴、文明。';
      ui['particle-live-actions'].hidden = true; ui['particle-result-actions'].hidden = false;
      errorAt('particle-reading-error'); syncSettings(); host.onResult(manual);
    }
    for (const { editor, refs, steps, thresholds } of settings) {
      refs['speed-toggle'].addEventListener('click', () => {
        if (!['setup', 'running', 'paused', 'result'].includes(phase)) return;
        editor.hidden = !editor.hidden; refs['speed-toggle'].setAttribute('aria-expanded', String(!editor.hidden));
        if (phase !== 'setup') host.onAttention();
      });
      refs['speed-slider'].addEventListener('input', event => configure('speed', SPEEDS[Number(event.target.value)]));
      refs['threshold-slider'].addEventListener('input', event => configure('threshold', Number(event.target.value)));
      steps.forEach(b => b.addEventListener('click', () => configure('speed', SPEEDS[clamp(nearest(config.speed) + Number(b.dataset.particleSpeedStep), 0, SPEEDS.length - 1)])));
      thresholds.forEach(b => b.addEventListener('click', () => configure('threshold', config.threshold + Number(b.dataset.particleThresholdStep))));
    }
    ui['start-particle'].addEventListener('click', start);
    ui['pause-particle'].addEventListener('click', () => phase === 'running' ? pause() : resume());
    $('finish-particle').addEventListener('click', () => finish(true));
    $('repeat-particle').addEventListener('click', start); $('change-particle').addEventListener('click', mount);
    syncSettings(); return { mount, leave, getState() {
      let volume = 0;
      if (audio?.context.state === 'running' && audio.stream.active) {
        audio.analyser.getByteFrequencyData(audio.spectrum);
        volume = ParticleReadingDrive.relativeVolume(audio.spectrum);
      }
      return { mode: 'particle', run: readingRun, active: phase === 'running', volume };
    } };
  };
})();

(() => {
  'use strict';
  const $ = id => document.getElementById(id);
  const pageNonce = document.currentScript.nonce;
  let frame = null, captureAttempt = 0, active = true, toolbarTimer = null, mode = 'home';
  let toolbarPointerType = 'mouse', panelPointerType = 'mouse', panelTimer = null;
  let framePanelCleanup = null, gameLoad = 0;
  const streams = new Set();
  const toolbar = document.querySelector('.classic-toolbar');
  const carvingControls = $('carving-controls');
  const particleControls = $('particle-controls');
  const panelPins = window.createReadingPanelPins({
    onToggle(key, pinned) {
      if (key !== mode) return;
      clearTimeout(panelTimer); setPanelVisible(true);
      if (!pinned) hidePanelLater();
    },
    onHide(key) { if (key === mode) { clearTimeout(panelTimer); setPanelVisible(false); } }
  });
  panelPins.attach('carving', carvingControls.querySelector('.carving-panel-heading'), $('hide-carving-controls'));
  panelPins.attach('particle', particleControls.querySelector('.carving-panel-heading'), $('hide-particle-controls'));
  const immersive = () => window.ReadingDesktop ? window.ReadingDesktop.isFullscreen() : Boolean(document.fullscreenElement);
  const readingActive = () => mode === 'carving' && !$('carving-reading').hidden || mode === 'particle' && !$('particle-reading').hidden;
  const currentControls = () => mode === 'particle' ? particleControls : carvingControls;
  function showMessage(message = '', kind = '') {
    $('classic-message').textContent = message;
    $('classic-message').hidden = !message;
    $('classic-message').dataset.kind = kind;
  }
  function releaseMicrophone() {
    ++captureAttempt;
    streams.forEach(stream => stream.getTracks().forEach(track => track.stop()));
    streams.clear(); showMessage();
  }
  function microphoneReason(error) {
    if (['NotAllowedError', 'PermissionDeniedError'].includes(error.name)) return '未获麦克风权限';
    if (['NotFoundError', 'DevicesNotFoundError'].includes(error.name)) return '没有找到麦克风';
    if (['NotReadableError', 'TrackStartError'].includes(error.name)) return '麦克风被其他程序占用或无法读取';
    if (error.message === 'timeout') return '麦克风连接超时';
    if (error.message === 'unavailable') return '浏览器暂不支持麦克风';
    return '麦克风未能连接';
  }
  async function captureMicrophone(constraints, owner = 'classic', requester = frame) {
    const attempt = ++captureAttempt;
    const framed = owner === 'classic' || owner === 'rocket';
    const startLabel = owner === 'rocket' ? '开始蓄能' : '开始拔萝卜';
    const valid = () => active && mode === owner && (!framed || requester?.isConnected && requester === frame);
    if (!valid()) throw new DOMException('cancelled', 'AbortError');
    if (framed) showMessage('正在连接麦克风…', 'pending');
    let expired = false, timeout;
    try {
      if (!navigator.mediaDevices?.getUserMedia) throw new Error('unavailable');
      // Every mode captures here so local files and srcdoc share one owner.
      const opening = navigator.mediaDevices.getUserMedia(constraints).then(stream => {
        if (expired || attempt !== captureAttempt || !valid()) {
          stream.getTracks().forEach(track => track.stop());
          throw new DOMException('cancelled', 'AbortError');
        }
        streams.add(stream);
        stream.getTracks().forEach(track => track.addEventListener('ended', () => {
          if (stream.getTracks().every(item => item.readyState === 'ended')) streams.delete(stream);
        }));
        return stream;
      });
      const stream = await Promise.race([
        opening,
        new Promise((_, reject) => { timeout = setTimeout(() => reject(new Error('timeout')), 12000); })
      ]);
      if (attempt === captureAttempt && framed) showMessage();
      return stream;
    } catch (error) {
      expired = true;
      if (attempt === captureAttempt && valid() && framed) {
        const reason = microphoneReason(error);
        const help = reason === '未获麦克风权限'
          ? `请允许麦克风访问（网页端可在地址栏设置权限），再点“${startLabel}”重试。`
          : reason === '麦克风连接超时'
            ? `请处理浏览器的麦克风提示，再点“${startLabel}”重试。`
            : `请检查麦克风连接及浏览器权限，再点“${startLabel}”重试。`;
        showMessage(`${reason}。${help}`, 'error');
      }
      throw error;
    } finally { clearTimeout(timeout); }
  }
  async function toggleFullscreen() {
    if (window.ReadingDesktop) return window.ReadingDesktop.toggleFullscreen();
    try {
      if (document.fullscreenElement) await document.exitFullscreen();
      else await document.documentElement.requestFullscreen?.();
    } catch {}
  }
  async function enterFullscreen() {
    if (window.ReadingDesktop) return window.ReadingDesktop.enterFullscreen();
    try { if (!document.fullscreenElement) await document.documentElement.requestFullscreen?.(); } catch {}
  }
  function exitFullscreen() {
    if (window.ReadingDesktop) return window.ReadingDesktop.exitFullscreen();
    if (document.fullscreenElement) document.exitFullscreen().catch(() => {});
  }
  window.ReadingClassicBridge = {
    capture: constraints => captureMicrophone(constraints), release: releaseMicrophone,
    fullscreen: toggleFullscreen, enterFullscreen, exitFullscreen,
    showFailure() {
      if (active && mode === 'classic' && $('classic-message').dataset.kind !== 'error') {
        showMessage('麦克风未能连接。请允许麦克风访问，再点“开始拔萝卜”重试。', 'error');
      }
    },
    showVideoFailure() {
      if (active && mode === 'classic') showMessage('兔子视频未找到。请检查素材文件后重新开始活动。', 'error');
    }
  };
  window.ReadingRocketBridge = {
    capture: (constraints, requester) => captureMicrophone(constraints, 'rocket', requester),
    release(requester) { if (mode === 'rocket' && requester === frame) releaseMicrophone(); },
    enterFullscreen, fullscreen: toggleFullscreen, exitFullscreen,
    clearMessage() { if (mode === 'rocket') showMessage(); },
    fail(message, requester) { if (mode === 'rocket' && requester === frame) { showMessage(message, 'error'); setToolbarVisible(true); setPanelVisible(true); } },
    controls(pointerType = 'mouse', hold = false) {
      if (mode !== 'rocket') return;
      panelPointerType = pointerType; setPanelVisible(true); clearTimeout(panelTimer);
      if (!hold) hidePanelLater(pointerType === 'touch' ? 4500 : 2200);
    },
    hideControls() { if (mode === 'rocket') hidePanelLater(); }
  };
  async function loadGame() {
    if (frame || !active || !['classic', 'rocket'].includes(mode)) return;
    const rocket = mode === 'rocket', selected = mode, attempt = ++gameLoad;
    showMessage('正在打开活动…', 'pending');
    let source;
    try { source = await window.ReadingAssets.text(rocket ? 'rocket.txt' : 'classic.txt'); }
    catch (error) {
      if (attempt === gameLoad && active && mode === selected) showMessage(error.message + ' 请重新开始活动。', 'error');
      return;
    }
    if (attempt !== gameLoad || !active || mode !== selected) return;
    showMessage();
    frame = document.createElement('iframe');
    frame.title = rocket ? '火箭升空' : '兔拔萝卜'; frame.allow = 'microphone; fullscreen; autoplay';
    frame.srcdoc = source.replaceAll('__CSP_NONCE__', pageNonce);
    const loadingFrame = frame;
    frame.addEventListener('load', () => { if (frame === loadingFrame) installFramePanel(loadingFrame, rocket ? 'rocket' : 'classic'); });
    $('classic-frame-holder').append(frame);
  }
  function installFramePanel(gameFrame, owner) {
    framePanelCleanup?.();
    const doc = gameFrame.contentDocument;
    window.ReadingDesktop?.attachFrameDocument(doc);
    const dashboard = doc.getElementById('dashboard');
    if (!dashboard) return;
    const heading = doc.createElement('div'); heading.className = 'reading-panel-heading';
    const label = doc.createElement('span'); label.textContent = '教师操作'; heading.append(label); dashboard.prepend(heading);
    const attachment = panelPins.attach(owner, heading);
    const reveal = doc.createElement('button'); reveal.id = 'reading-panel-reveal'; reveal.type = 'button'; reveal.setAttribute('aria-label', '显示操作面板'); doc.body.append(reveal);
    doc.body.dataset.panelManaged = 'true';
    function sync() {
      const visible = $('classic-view').dataset.panelVisible === 'true';
      doc.body.dataset.panelHidden = String(!visible); doc.body.dataset.panelImmersive = String(immersive());
      if (!visible) doc.body.dataset.panelEngaged = 'false';
      dashboard.inert = !visible; dashboard.setAttribute('aria-hidden', String(!visible));
      reveal.hidden = visible || dashboard.style.display === 'none' || !dashboard.style.display;
      const oldReveal = doc.getElementById('rocket-reveal'); if (oldReveal) oldReveal.hidden = true;
    }
    function show(event, hold = false) {
      panelPointerType = event?.pointerType || 'mouse'; setPanelVisible(true); clearTimeout(panelTimer);
      if (!hold) hidePanelLater(panelPointerType === 'touch' ? 4500 : 2200);
    }
    reveal.addEventListener('pointermove', event => { if (event.pointerType !== 'touch') show(event); });
    reveal.addEventListener('pointerdown', event => { event.preventDefault(); show(event); });
    reveal.addEventListener('focus', () => { if (reveal.matches(':focus-visible')) { show(); heading.querySelector('button').focus(); } });
    dashboard.addEventListener('pointermove', event => { if (event.pointerType !== 'touch') { doc.body.dataset.panelEngaged = 'true'; show(event, true); } });
    dashboard.addEventListener('pointerleave', () => { doc.body.dataset.panelEngaged = 'false'; hidePanelLater(); });
    dashboard.addEventListener('pointerdown', event => { if (event.pointerType === 'touch') show(event); });
    dashboard.addEventListener('focusout', () => hidePanelLater());
    const observer = new MutationObserver(sync);
    observer.observe($('classic-view'), { attributes: true, attributeFilter: ['data-panel-visible', 'class'] });
    observer.observe(dashboard, { attributes: true, attributeFilter: ['style'] });
    framePanelCleanup = () => { observer.disconnect(); attachment.dispose(); reveal.remove(); heading.remove(); framePanelCleanup = null; };
    sync();
  }
  // An obsolete iframe cannot capture for its replacement.
  window.captureClassicMicrophone = (constraints, requester) => captureMicrophone(constraints, 'classic', requester);
  function unloadGame() { ++gameLoad; framePanelCleanup?.(); frame?.contentWindow?.disposeReadingRocket?.(); releaseMicrophone(); frame?.remove(); frame = null; }
  const carving = window.createReadingCarving({
    capture: constraints => captureMicrophone(constraints, 'carving'), release: releaseMicrophone, microphoneReason,
    enterFullscreen,
    onReading: () => {
      $('exit-classic').textContent = '返回设置'; $('classic-view').classList.add('carving-active', 'reading-active');
      $('classic-reveal').hidden = false; clearTimeout(toolbarTimer); clearTimeout(panelTimer);
      setToolbarVisible(false); setPanelVisible(false);
    },
    onSetup: () => {
      $('classic-view').classList.remove('carving-active', 'reading-active');
      $('classic-reveal').hidden = !immersive();
      setToolbarVisible(true); setPanelVisible(true); hideToolbarLater(); hidePanelLater();
    },
    onAttention: () => { setToolbarVisible(true); setPanelVisible(true); hideToolbarLater(8000); hidePanelLater(8000); },
    onResult: () => { setToolbarVisible(true); setPanelVisible(true); hideToolbarLater(8000); hidePanelLater(8000); }
  });
  const particles = window.createReadingParticles({
    capture: constraints => captureMicrophone(constraints, 'particle'), release: releaseMicrophone, microphoneReason, enterFullscreen,
    onReading: () => {
      $('exit-classic').textContent = '返回设置'; $('classic-view').classList.add('particle-active', 'reading-active');
      $('classic-reveal').hidden = false; clearTimeout(toolbarTimer); clearTimeout(panelTimer);
      setToolbarVisible(false); setPanelVisible(false);
    },
    onSetup: () => {
      $('classic-view').classList.remove('particle-active', 'reading-active');
      $('classic-reveal').hidden = !immersive();
      setToolbarVisible(true); setPanelVisible(true); hideToolbarLater(); hidePanelLater();
    },
    onAttention: () => { setToolbarVisible(true); setPanelVisible(true); hideToolbarLater(8000); hidePanelLater(8000); },
    onResult: manual => {
      clearTimeout(toolbarTimer); clearTimeout(panelTimer);
      setToolbarVisible(Boolean(manual)); setPanelVisible(Boolean(manual));
      if (manual) { hideToolbarLater(8000); hidePanelLater(8000); }
    }
  });
  function selectMode(next) {
    unloadGame(); carving.leave(); particles.leave(); mode = next;
    $('classic-view').classList.remove('carving-active', 'particle-active', 'reading-active');
    $('classic-view').classList.toggle('rocket-active', next === 'rocket');
    $('home-view').hidden = next !== 'home';
    $('classic-frame-holder').hidden = !['classic', 'rocket'].includes(next);
    $('carving-setup').hidden = true; $('carving-reading').hidden = true;
    $('particle-setup').hidden = true; $('particle-reading').hidden = true;
    $('mode-label').textContent = { home: '选择陪伴方式', classic: '兔拔萝卜', carving: '诗词镌刻', particle: '粒子浮雕', rocket: '火箭升空' }[next];
    $('choose-mode').hidden = next === 'home'; $('exit-classic').hidden = next === 'home';
    $('exit-classic').textContent = ['carving', 'particle'].includes(next) ? '返回设置' : '返回开始';
    if (['classic', 'rocket'].includes(next)) loadGame();
    if (next === 'carving') carving.mount();
    if (next === 'particle') particles.mount();
    $('classic-reveal').hidden = !immersive();
    setToolbarVisible(true); setPanelVisible(true);
    hideToolbarLater(); hidePanelLater();
  }
  function returnToStart() {
    if (['classic', 'rocket'].includes(mode)) { unloadGame(); loadGame(); }
    else if (mode === 'carving') carving.mount();
    else if (mode === 'particle') particles.mount();
    setPanelVisible(true); hideToolbarLater(); hidePanelLater();
  }
  function setToolbarVisible(visible) {
    $('classic-view').dataset.toolbarVisible = String(visible);
    const hideTop = !visible && (immersive() || readingActive());
    toolbar.inert = hideTop;
    toolbar.setAttribute('aria-hidden', String(hideTop));
  }
  function setPanelVisible(visible) {
    if (!visible && panelPins.isPinned(mode)) visible = true;
    $('classic-view').dataset.panelVisible = String(visible);
    carvingControls.inert = !visible;
    carvingControls.setAttribute('aria-hidden', String(!visible));
    particleControls.inert = !visible;
    particleControls.setAttribute('aria-hidden', String(!visible));
  }
  function hideToolbarLater(delay = 2200) {
    clearTimeout(toolbarTimer);
    if (!immersive() && !readingActive()) return;
    toolbarTimer = setTimeout(() => {
      const keyboardFocus = toolbar.contains(document.activeElement) && document.activeElement.matches(':focus-visible');
      const hovering = toolbarPointerType !== 'touch' && toolbar.matches(':hover');
      if (keyboardFocus || hovering) return;
      setToolbarVisible(false);
    }, delay);
  }
  function hidePanelLater(delay = 2200) {
    clearTimeout(panelTimer);
    if (panelPins.isPinned(mode) || !['classic', 'carving', 'particle', 'rocket'].includes(mode)) return;
    if (!immersive() && !readingActive()) return;
    panelTimer = setTimeout(() => {
      const surface = readingActive() ? currentControls() : null;
      const keyboardFocus = surface?.contains(document.activeElement) && document.activeElement.matches(':focus-visible');
      const hovering = panelPointerType !== 'touch' && surface?.matches(':hover');
      const readingError = mode === 'particle' ? $('particle-reading-error') : $('reading-error');
      const rocketPinned = mode === 'rocket' && frame?.contentDocument?.body?.dataset.controlsPinned === 'true';
      const frameDoc = frame?.contentDocument;
      const frameEngaged = frameDoc?.body?.dataset.panelEngaged === 'true' || frameDoc?.activeElement?.matches(':focus-visible') && frameDoc?.getElementById('dashboard')?.contains(frameDoc.activeElement);
      const settingsOpen = frameDoc?.getElementById('settings-modal')?.classList.contains('visible');
      if (keyboardFocus || hovering || rocketPinned || frameEngaged || settingsOpen || panelPins.isPinned(mode) || readingActive() && !readingError.hidden) return;
      setPanelVisible(false);
    }, delay);
  }
  function revealToolbar(event) {
    if (!immersive() && !readingActive()) return;
    toolbarPointerType = event?.pointerType || 'mouse';
    setToolbarVisible(true);
    hideToolbarLater(event?.pointerType === 'touch' ? 4500 : 2200);
  }
  function revealPanel(event) {
    if (!readingActive()) return;
    panelPointerType = event?.pointerType || 'mouse';
    setPanelVisible(true); hidePanelLater(event?.pointerType === 'touch' ? 4500 : 2200);
  }
  function syncFullscreen() {
    const full = immersive();
    $('classic-view').classList.toggle('classic-immersive', full);
    clearTimeout(toolbarTimer); clearTimeout(panelTimer);
    setToolbarVisible(!full); setPanelVisible(!full);
    $('classic-reveal').hidden = !full && !readingActive();
    $('classic-fullscreen').textContent = full ? '退出全屏' : '全屏';
  }
  $('open-classic').addEventListener('click', () => selectMode('classic'));
  $('open-carving').addEventListener('click', () => selectMode('carving'));
  $('open-particle').addEventListener('click', () => selectMode('particle'));
  $('open-rocket').addEventListener('click', () => selectMode('rocket'));
  $('choose-mode').addEventListener('click', () => selectMode('home'));
  $('classic-fullscreen').addEventListener('click', toggleFullscreen);
  $('exit-classic').addEventListener('click', returnToStart);
  document.addEventListener('fullscreenchange', syncFullscreen);
  window.addEventListener('iceclass:fullscreenchange', syncFullscreen);
  window.addEventListener('iceclass:leave', () => { active = false; clearTimeout(toolbarTimer); clearTimeout(panelTimer); unloadGame(); carving.leave(); particles.leave(); });
  [toolbar, carvingControls, particleControls].forEach(surface => {
    const isTop = surface === toolbar, defer = isTop ? hideToolbarLater : hidePanelLater;
    surface.addEventListener('pointermove', event => { if (event.pointerType !== 'touch') {
      if (isTop) { toolbarPointerType = event.pointerType; clearTimeout(toolbarTimer); }
      else { panelPointerType = event.pointerType; clearTimeout(panelTimer); }
    } });
    surface.addEventListener('pointerleave', () => defer());
    surface.addEventListener('focusout', () => defer());
    surface.addEventListener('pointerdown', event => {
      if (isTop) toolbarPointerType = event.pointerType; else panelPointerType = event.pointerType;
      if (event.pointerType === 'touch') defer(4500);
    });
  });
  $('classic-reveal').addEventListener('pointermove', event => { if (event.pointerType !== 'touch') revealToolbar(event); });
  $('classic-reveal').addEventListener('pointerdown', event => { event.preventDefault(); revealToolbar(event); });
  $('classic-reveal').addEventListener('focus', () => {
    if ($('classic-reveal').matches(':focus-visible')) { revealToolbar(); $('classic-fullscreen').focus(); }
  });
  $('carving-reveal').addEventListener('pointermove', event => { if (event.pointerType !== 'touch') revealPanel(event); });
  $('carving-reveal').addEventListener('pointerdown', event => { event.preventDefault(); revealPanel(event); });
  $('carving-reveal').addEventListener('focus', () => {
    if ($('carving-reveal').matches(':focus-visible')) {
      revealPanel(); ($('result-actions').hidden ? $('pause-carving') : $('repeat-carving')).focus();
    }
  });
  $('particle-reveal').addEventListener('pointermove', event => { if (event.pointerType !== 'touch') revealPanel(event); });
  $('particle-reveal').addEventListener('pointerdown', event => { event.preventDefault(); revealPanel(event); });
  $('particle-reveal').addEventListener('focus', () => {
    if ($('particle-reveal').matches(':focus-visible')) {
      revealPanel(); ($('particle-result-actions').hidden ? $('pause-particle') : $('repeat-particle')).focus();
    }
  });
  document.addEventListener('keydown', event => { if (event.key === 'Escape') exitFullscreen(); });
  window.addEventListener('pagehide', () => { active = false; clearTimeout(toolbarTimer); clearTimeout(panelTimer); unloadGame(); carving.leave(); particles.leave(); });
  window.addEventListener('pageshow', event => { if (event.persisted) { active = true; selectMode('home'); syncFullscreen(); } });
  window.ReadingMonitor = { getState() {
    if (mode === 'carving') return carving.getState();
    if (mode === 'particle') return particles.getState();
    if (frame?.contentWindow?.ReadingMonitor) return frame.contentWindow.ReadingMonitor.getState();
    return { mode, active: false, volume: 0, run: 0 };
  } };
  // Keep the portable local helper alive while a classroom page is open.
  // It exits after all pages have been closed for ten minutes.
  if (location.origin === 'http://127.0.0.1:18787') {
    let heartbeat;
    const keepServer = () => fetch('/reading-health', { cache: 'no-store' }).catch(() => {});
    const startHeartbeat = () => { clearInterval(heartbeat); keepServer(); heartbeat = setInterval(keepServer, 60000); };
    window.addEventListener('pagehide', () => clearInterval(heartbeat));
    window.addEventListener('pageshow', startHeartbeat);
    startHeartbeat();
  }
  syncFullscreen();
})();
