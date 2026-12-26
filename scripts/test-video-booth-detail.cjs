'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { test, before, after } = require('node:test');
const { chromium } = require('playwright');

const site = path.resolve(__dirname, '../plugins/VideoBooth/Site');
let browser, page;
const unexpected = [];
before(async () => {
  const assets = new Map(['answer-detail.js', 'managed-review.js', 'answer-tools.js'].map(file =>
    ['http://127.0.0.1/assets/' + file, fs.readFileSync(path.join(site, file), 'utf8')]));
  browser = await chromium.launch({ channel: 'msedge', headless: true });
  page = await browser.newPage({ serviceWorkers: 'block' });
  page.on('pageerror', error => unexpected.push(error.message));
  await page.route('**/*', route => {
    const url = route.request().url();
    if (url === 'http://127.0.0.1/') return route.fulfill({ contentType: 'text/html', body: '<!doctype html>' });
    if (assets.has(url)) return route.fulfill({ contentType: 'text/javascript', body: assets.get(url) });
    unexpected.push('unexpected request');
    return route.abort();
  });
  await page.goto('http://127.0.0.1/');
  await page.evaluate(async () => {
    const { createAnswerDetail } = await import('/assets/answer-detail.js');
    function paper(width, height, color = '#fff') {
      const canvas = document.createElement('canvas');
      canvas.width = width;
      canvas.height = height;
      const ctx = canvas.getContext('2d', { willReadFrequently: true });
      ctx.fillStyle = color;
      ctx.fillRect(0, 0, width, height);
      return ctx;
    }
    function rules(ctx) {
      ctx.fillStyle = '#aac5df';
      for (let y = 10; y < ctx.canvas.height; y += 31) ctx.fillRect(0, y, ctx.canvas.width, 2);
    }
    function noise(ctx, color = false) {
      const image = ctx.createImageData(ctx.canvas.width, ctx.canvas.height);
      let seed = 93;
      for (let i = 0; i < image.data.length; i += 4) {
        seed = (Math.imul(1664525, seed) + 1013904223) >>> 0;
        image.data[i] = seed >>> 24;
        image.data[i + 1] = color ? (seed >>> 16) & 255 : seed >>> 24;
        image.data[i + 2] = color ? (seed >>> 8) & 255 : seed >>> 24;
        image.data[i + 3] = 255;
      }
      ctx.putImageData(image, 0, 0);
    }
    // Unequal runs of curves, crosses, short signs and dots. Independent of installed fonts.
    function writing(ctx, x, y, columns, rows, color = '#262331', degrees = 0, scale = 1) {
      ctx.save();
      ctx.translate(x, y);
      ctx.rotate(degrees * Math.PI / 180);
      ctx.scale(scale, scale);
      ctx.strokeStyle = ctx.fillStyle = color;
      ctx.lineWidth = 2.3;
      ctx.lineCap = 'round';
      for (let row = 0; row < rows; row++) {
        for (let col = 0; col < columns - row % 3; col++) {
          const a = col * 22 + (row % 2) * 3, b = row * 29 + (col * 7 + row) % 3;
          ctx.beginPath();
          switch ((row * 7 + col) % 4) {
            case 0:
              ctx.moveTo(a, b + 2);
              ctx.bezierCurveTo(a + 9, b - 8, a + 18, b + 11, a + 6, b + 13);
              ctx.lineTo(a + 2, b + 12);
              break;
            case 1:
              ctx.moveTo(a + 1, b); ctx.lineTo(a + 11, b + 13);
              ctx.moveTo(a + 12, b + 1); ctx.lineTo(a, b + 11);
              break;
            case 2:
              ctx.moveTo(a, b + 4); ctx.lineTo(a + 12, b + 3);
              ctx.moveTo(a + 1, b + 9); ctx.lineTo(a + 12, b + 9);
              break;
            default:
              ctx.moveTo(a, b + 4); ctx.lineTo(a + 7, b); ctx.lineTo(a + 6, b + 13);
              ctx.fillRect(a + 13, b + 11, 3, 3);
          }
          ctx.stroke();
        }
      }
      ctx.restore();
    }
    // Check the synchronous boundary before allowing the browser to decode the JPEG.
    async function decodeDetail(detail) {
      if (!detail || typeof detail.then === 'function') throw new Error('expected synchronous JPEG detail');
      if (Object.keys(detail).sort().join(',') !== 'dataUrl,height,width' ||
          ![detail.width, detail.height].every(n => Number.isInteger(n) && n > 0 && n <= 1280) ||
          !detail.dataUrl.startsWith('data:image/jpeg;base64,')) throw new Error('invalid JPEG envelope');
      const bytes = atob(detail.dataUrl.split(',')[1]);
      if (bytes.length > 128 * 1024 || !bytes.startsWith('\xff\xd8\xff') || !bytes.endsWith('\xff\xd9'))
        throw new Error('invalid JPEG payload or size');
      const image = new Image();
      image.src = detail.dataUrl;
      await image.decode();
      const w = image.naturalWidth, h = image.naturalHeight;
      if (w !== detail.width || h !== detail.height) throw new Error('size mismatch');
      const output = paper(w, h);
      output.drawImage(image, 0, 0);
      const pixels = output.getImageData(0, 0, w, h).data;
      return { w, h, pixels, bytes: bytes.length };
    }
    async function inspect(ctx, focus) {
      const { w, h, pixels, bytes } = await decodeDetail(createAnswerDetail(ctx.canvas, focus));
      const red = { x: 0, y: 0, count: 0 }, blue = { x: 0, y: 0, count: 0 };
      const corners = [0, 0, 0, 0];
      let dark = 0;
      const levels = new Uint32Array(256);
      for (let i = 0; i < pixels.length; i += 4) {
        const r = pixels[i], g = pixels[i + 1], b = pixels[i + 2];
        const x = (i / 4) % w, y = Math.floor(i / 4 / w);
        levels[g]++;
        if (g < 120) dark++;
        if (g < 120 && Math.min(x, w - 1 - x) < w * .18 && Math.min(y, h - 1 - y) < h * .08)
          corners[Number(x > w / 2) + 2 * Number(y > h / 2)]++;
        const mark = r > g + 66 && r > b + 66 ? red : b > g + 66 && b > r + 66 ? blue : null;
        if (mark) { mark.count++; mark.x += x; mark.y += y; }
      }
      for (const mark of [red, blue]) {
        if (mark.count) { mark.x /= mark.count; mark.y /= mark.count; }
      }
      const level = q => {
        let sum = 0;
        return levels.findIndex(n => (sum += n) >= q * w * h);
      };
      return { w, h, bytes, red, blue, corners, dark, contrast: level(.75) - level(.02) };
    }
    Object.assign(window, { paper, rules, noise, writing, inspect, decodeDetail, createAnswerDetail });
  });
});
after(async () => {
  try {
    if (page) assert.deepEqual(await page.evaluate(async () => [
      localStorage.length, sessionStorage.length, (await indexedDB.databases()).length, (await caches.keys()).length
    ]), [0, 0, 0, 0]);
    assert.deepEqual(unexpected, []);
  } finally { await browser?.close(); }
});

test('a detached leading minus must not turn −11 into 11', async t => {
  const { plain, signed, thick } = await page.evaluate(async () => {
    const ctx = paper(640, 360);
    ctx.fillStyle = '#202020';
    for (const x of [100, 124]) ctx.fillRect(x, 100, 3, 40);
    async function measure(thickness = 3) {
      const { w, h, pixels } = await decodeDetail(createAnswerDetail(ctx.canvas));
      const dark = (x, y) => x >= 0 && x < w && y >= 0 && y < h && pixels[4 * (y * w + x)] < 120;
      const stems = [];
      for (let x = 0; x < w; x++) {
        let length = 0;
        for (let y = 0; y < h; y++) {
          length = dark(x, y) ? length + 1 : 0;
          if (length === 40) stems.push({ x, y: y - 39 });
        }
      }
      const first = stems[0];
      if (!first || !stems.some(p => p.x === first.x + 24)) throw new Error('lost one of the two digits');
      let sign = 0;
      for (let x = first.x - 35; x < first.x - 13; x++)
        for (let y = first.y + 18; y < first.y + 18 + thickness; y++) if (dark(x, y)) sign++;
      return { w, h, sign, leftMargin: first.x - 35 };
    }
    const plain = await measure();
    ctx.fillRect(65, 118, 22, 3);
    const signed = await measure();
    ctx.fillRect(65, 118, 22, 8);
    return { plain, signed, thick: await measure(8) };
  });
  t.diagnostic(JSON.stringify({ plain, signed, thick }));
  assert.equal(plain.sign, 0);
  assert.ok(signed.sign >= 64 && signed.leftMargin >= 2, 'retain the 22×3 sign and white space to its left');
  assert.ok(thick.sign >= 172 && thick.leftMargin >= 2, 'a marker stroke wider than the pencil sampling distance');
});

test('thin pencil operators on both sides and a tall plus keep their full strokes', async t => {
  const result = await page.evaluate(async () => {
    async function measure(plus) {
      const ctx = paper(640, 360);
      ctx.fillStyle = '#202020';
      for (const x of [100, 124]) ctx.fillRect(x, 100, 3, 40);
      if (plus) {
        ctx.fillRect(75, 77, 3, 86);
        ctx.fillRect(65, 118, 22, 3);
      } else {
        ctx.fillStyle = '#cdcdcd';
        ctx.fillRect(65, 118, 22, 1);
        for (const y of [117, 121]) ctx.fillRect(142, y, 22, 1);
      }
      const { w, h, pixels } = await decodeDetail(createAnswerDetail(ctx.canvas));
      let tall = 0, bars = 0;
      for (let x = 0; x < w; x++) {
        let run = 0;
        for (let y = 0; y < h; y++) {
          run = pixels[4 * (y * w + x)] < 120 ? run + 1 : 0;
          tall = Math.max(tall, run);
        }
      }
      for (let y = 0; y < h; y++) {
        let run = 0;
        for (let x = 0; x < w; x++) {
          run = pixels[4 * (y * w + x)] < 230 ? run + 1 : 0;
          if (run === 21) bars++;
        }
      }
      return { w, h, tall, bars };
    }
    return { pencil: await measure(false), plus: await measure(true) };
  });
  t.diagnostic(JSON.stringify(result));
  assert.equal(result.pencil.tall, 40);
  assert.equal(result.pencil.bars, 3, 'one minus and both strokes of the equals sign');
  assert.equal(result.plus.tall, 86, 'a single crossing on a tall plus is not a grid');
  assert.equal(result.plus.bars, 3);
});

test('a finite dark empty table cannot displace a faint x=1', async t => {
  const results = await page.evaluate(async () => {
    async function measure(equation, rows, { otherWork, step = 30, line = 2, offset = 0 } = {}) {
      const ctx = paper(640, 360);
      if (equation) {
        ctx.fillStyle = '#cdcdcd';
        for (let i = 0; i < 22; i++) {
          ctx.fillRect(97 + i, 60 + i, 3, 3);
          ctx.fillRect(118 - i, 60 + i, 3, 3);
        }
        for (const y of [67, 75]) ctx.fillRect(131, y, 19, 2);
        ctx.fillRect(162, 60, 3, 24);
      }
      if (rows) {
        ctx.save();
        ctx.translate(offset, offset);
        ctx.fillStyle = '#404040';
        for (let x = 280; x <= 560; x += 35) ctx.fillRect(x, 150, line, rows * step + line);
        for (let i = 0; i <= rows; i++) ctx.fillRect(280, 150 + i * step, 280 + line, line);
        ctx.restore();
      }
      if (otherWork) {
        ctx.save();
        ctx.rotate(.096);
        ctx.fillStyle = '#bac8d9';
        for (let y = 102; y < 360; y += 18) ctx.fillRect(0, y, 700, 1);
        ctx.restore();
        ctx.fillStyle = '#202020';
        for (const x of [420, 444]) ctx.fillRect(x, 220, 3, 40);
      }
      const detail = createAnswerDetail(ctx.canvas);
      if (detail === null) return null;
      const { w, h, pixels } = await decodeDetail(detail);
      // Match the two diagonals, both equals bars and the vertical one in
      // the decoded JPEG. Table corners alone must not satisfy this test.
      const pen = (x, y) => pixels[(y * w + x) * 4] < 230;
      let found = false;
      for (let y = 0; !found && y <= h - 24; y++) {
        for (let x = 0; x <= w - 68; x++) {
          if (![2, 6, 14, 20].every(i => pen(x + i + 1, y + i + 1) &&
              pen(x + 22 - i, y + i + 1) && pen(x + 66, y + i))) continue;
          if ([36, 43, 51].every(i => pen(x + i, y + 7) && pen(x + i, y + 15))) { found = true; break; }
        }
      }
      return { w, h, found };
    }
    return {
      equation: await measure(true, 0), table: await measure(false, 5), both: await measure(true, 5),
      singleRow: await measure(false, 1), shortRow: await measure(false, 1, { step: 12 }),
      subpixel: await measure(false, 3, { offset: .5 }), thin: await measure(false, 1, { offset: .5, line: 1 }),
      pencilAndGrid: await measure(true, 3, { offset: .5 }), mixed: await measure(true, 0, { otherWork: true })
    };
  });
  t.diagnostic(JSON.stringify(results));
  assert.ok(results.equation?.found, 'recognizable low-contrast control');
  assert.ok(results.both === null || results.both.found, 'must retain the equation or omit the detail');
  for (const key of ['table', 'singleRow', 'shortRow', 'subpixel', 'thin'])
    assert.equal(results[key], null, key + ' grid endpoints are not writing');
  assert.ok(results.pencilAndGrid === null || results.pencilAndGrid.found, 'antialiased grid must not displace pencil');
  assert.ok(results.mixed === null || results.mixed.found, 'dark writing must not silence remote pencil on ruled paper');
});

test('small writing on ruled paper keeps detached superscript, decimal, ink and margins', async () => {
  const d = await page.evaluate(() => {
    const ctx = paper(1920, 1920);
    rules(ctx);
    writing(ctx, 1415, 1510, 10, 3);
    ctx.fillStyle = '#cf1822'; ctx.fillRect(1405, 1498, 6, 7);
    ctx.fillStyle = '#1027c8'; ctx.fillRect(1630, 1590, 5, 5);
    return inspect(ctx);
  });
  assert.ok(d.dark > 800 && d.red.count > 5 && d.blue.count > 5, JSON.stringify(d));
  assert.ok(d.red.x > 3 && d.red.y > 3 && d.blue.x < d.w - 4 && d.blue.y < d.h - 4);
  assert.ok(d.blue.x - d.red.x > .48 * d.w && d.blue.y - d.red.y > .36 * d.h, JSON.stringify(d));
  assert.ok(Math.abs((d.blue.x - d.red.x) / (d.blue.y - d.red.y) - 2.47) < .12, 'undistorted');
});

test('focus wins over adjacent work, preserves the selected edges and leaves the input untouched', async () => {
  const d = await page.evaluate(async () => {
    const ctx = paper(900, 600);
    writing(ctx, 20, 40, 23, 18, '#e20e0e');
    const focus = Object.freeze({ x: 585, y: 420, width: 315, height: 180 });
    ctx.fillStyle = 'red'; ctx.fillRect(582, 400, 3, 200);
    writing(ctx, 636, 460, 10, 3, '#0c2bab');
    ctx.fillStyle = '#121212';
    for (const x of [585, 892]) for (const y of [420, 592]) ctx.fillRect(x, y, 8, 8);
    ctx.translate(40, -20);
    ctx.globalAlpha = .5;
    const original = ctx.getImageData(0, 0, 900, 600).data;
    const result = await inspect(ctx, focus);
    const after = ctx.getImageData(0, 0, 900, 600).data;
    if (ctx.canvas.width !== 900 || ctx.canvas.height !== 600 || ctx.getTransform().e !== 40 ||
        ctx.globalAlpha !== .5 || original.some((v, i) => v !== after[i])) throw new Error('mutated input');
    return result;
  });
  assert.ok(d.red.count === 0 && d.blue.count > 500 && d.corners.every(n => n >= 20), JSON.stringify(d));
  assert.ok(Math.abs(d.w - d.h * 1.75) < 2, 'keeps complete selection at the original aspect ratio');
});

for (const angle of [-7, 9]) {
  test('aligns rows at ' + angle + ' degrees while retaining both colored endpoints', async t => {
    const d = await page.evaluate(angle => {
      const ctx = paper(1280, 900);
      ctx.translate(165, 205);
      ctx.rotate(angle * Math.PI / 180);
      writing(ctx, 0, 0, 24, 9, '#141924', 0, 1.8);
      ctx.fillStyle = '#dc1021'; ctx.fillRect(-18, 183, 14, 14);
      ctx.fillStyle = '#1423ce'; ctx.fillRect(953, 183, 14, 14);
      return inspect(ctx);
    }, angle);
    assert.ok(d.red.count > 20 && d.blue.count > 20 && d.blue.x - d.red.x > d.w * .56, JSON.stringify(d));
    const residual = Math.atan2(d.blue.y - d.red.y, d.blue.x - d.red.x) * 180 / Math.PI;
    t.diagnostic('residual angle ' + residual.toFixed(2) + '°');
    assert.ok(Math.abs(residual) < 1.6);
  });
}

test('increases faint full-page pen contrast without erasing the paper tone', async t => {
  const d = await page.evaluate(() => {
    const ctx = paper(960, 690, '#e4e4e4');
    writing(ctx, 20, 20, 28, 15, '#bcbcbc', 0, 1.5);
    return inspect(ctx);
  });
  t.diagnostic('2nd–75th percentile green channel contrast ' + d.contrast + ' (input 40)');
  assert.ok(d.contrast >= 52 && d.dark === 0, JSON.stringify(d));
  assert.ok(Math.abs(d.w / d.h - 960 / 690) < .02);
});

test('skips blank, ruled-only, very noisy, already clear large work and blank focus', async () => {
  assert.deepEqual(await page.evaluate(() => {
    const ctx = paper(960, 640);
    const checks = [];
    const check = (label, focus) => { if (createAnswerDetail(ctx.canvas, focus) !== null) checks.push(label); };
    check('white');
    rules(ctx);
    check('ruled');
    ctx.fillStyle = '#282828';
    ctx.fillRect(0, 0, 960, 640);
    check('dark');
    noise(ctx);
    check('noise');
    check('noise in focus', { x: 10, y: 10, width: 240, height: 176 });
    ctx.fillStyle = 'white'; ctx.fillRect(0, 0, 960, 640);
    writing(ctx, 16, 14, 28, 14, '#111', 0, 1.5);
    check('already clear');
    ctx.fillRect(0, 0, 350, 640);
    check('blank selection', { x: 0, y: 0, width: 350, height: 640 });
    return checks;
  }), []);
});

test('bad inputs, unsupported canvas and unavailable JPEG encoder fail closed', async () => {
  assert.deepEqual(await page.evaluate(() => {
    const ctx = paper(640, 480);
    writing(ctx, 38, 25, 9, 3);
    const rect = { x: 0, y: 0, width: 300, height: 180 };
    const bad = [false, {}, { ...rect, x: -1 }, { ...rect, x: .5 }, { ...rect, width: '180' },
      { ...rect, y: 301 }, { ...rect, width: 641 }, { ...rect, height: 0 }, { ...rect, y: NaN }];
    const results = bad.map(focus => createAnswerDetail(ctx.canvas, focus));
    const wide = paper(1921, 280), tall = paper(350, 1921);
    for (const large of [wide, tall]) writing(large, 20, 20, 10, 4, '#000', 0, 1.4);
    for (const source of [null, {}, new Image(), document.createElement('canvas'), wide.canvas, tall.canvas])
      results.push(createAnswerDetail(source));
    const read = CanvasRenderingContext2D.prototype.getImageData;
    try {
      CanvasRenderingContext2D.prototype.getImageData = () => { throw new DOMException('denied', 'SecurityError'); };
      results.push(createAnswerDetail(ctx.canvas, rect));
    } finally { CanvasRenderingContext2D.prototype.getImageData = read; }
    const encode = HTMLCanvasElement.prototype.toDataURL;
    try {
      HTMLCanvasElement.prototype.toDataURL = () => { throw new DOMException('readback denied'); };
      results.push(createAnswerDetail(ctx.canvas, rect));
      HTMLCanvasElement.prototype.toDataURL = () => 'data:image/png;base64,AAAA';
      results.push(createAnswerDetail(ctx.canvas, rect));
      HTMLCanvasElement.prototype.toDataURL = () => 'data:image/jpeg;base64,';
      results.push(createAnswerDetail(ctx.canvas, rect));
    } finally { HTMLCanvasElement.prototype.toDataURL = encode; }
    return results.flatMap((result, i) => result === null ? [] : [i]);
  }), []);
});

test('1920 square dense selection stays within the JPEG and synchronous work budgets', async t => {
  const { size, times } = await page.evaluate(async () => {
    const ctx = paper(1920, 1920);
    writing(ctx, 50, 50, 55, 41, '#172435', 0, 1.5);
    const focus = { x: 20, y: 20, width: 1880, height: 1880 };
    const size = await inspect(ctx, focus);
    const times = [];
    for (let i = 0; i < 7; i++) {
      const start = performance.now();
      const detail = createAnswerDetail(ctx.canvas, focus);
      times.push(performance.now() - start);
      if (!detail) throw new Error('intermittent fallback');
    }
    return { size, times: times.map(n => Math.round(n * 10) / 10).sort((a, b) => a - b) };
  });
  t.diagnostic(JSON.stringify({ edge: browser.version(), width: size.w, height: size.h, bytes: size.bytes, ms: times }));
  assert.ok(size.w === size.h && size.w >= 640 && size.dark > 10000);
  assert.ok(times[3] < 150 && times[6] < 600, 'bounded on a busy build machine');
});

test('sloping paper rules and a margin line do not hide a tiny answer or become an answer', async () => {
  const d = await page.evaluate(() => {
    const ctx = paper(1440, 1080, '#fffef5');
    ctx.save();
    ctx.translate(0, -120);
    ctx.rotate(.086);
    ctx.fillStyle = '#abbdd6';
    for (let y = -80; y < 1200; y += 36) ctx.fillRect(-20, y, 1600, 2);
    ctx.fillStyle = '#d5a4a4';
    ctx.fillRect(106, -60, 3, 1300);
    ctx.restore();
    if (createAnswerDetail(ctx.canvas) !== null) throw new Error('mistook paper for work');
    writing(ctx, 893, 313, 9, 3, '#19379c', 5, 1.1);
    return inspect(ctx);
  });
  assert.ok(d.blue.count > 600 && d.w < 540 && d.h < 360, JSON.stringify(d));
});

test('a notebook gutter on a darker desk does not hide two short lines of work', async () => {
  const results = await page.evaluate(async () => {
    async function notebook(mirror, writingOnPage) {
      const ctx = paper(1280, 720, '#b9b19e');
      ctx.save();
      if (mirror) { ctx.translate(1280, 0); ctx.scale(-1, 1); }
      ctx.scale(2, 2);
      ctx.fillStyle = '#908980';
      ctx.beginPath();
      ctx.moveTo(0, 0); ctx.lineTo(154, 0); ctx.lineTo(130, 360); ctx.lineTo(0, 360); ctx.fill();
      for (let y = 0; y < 360; y++) {
        const x = 154 - y / 15;
        ctx.fillStyle = '#787268';
        ctx.fillRect(x - 3, y, 4, 1);
        // Small creases along a binding, between surfaces of different brightness.
        if (y % 19 < 5) { ctx.fillStyle = '#605b52'; ctx.fillRect(x - 3, y, 4, 1); }
      }
      ctx.save(); ctx.translate(155, 0); ctx.rotate(-.052);
      ctx.fillStyle = '#517b64';
      for (let y = 12; y < 408; y += 21) ctx.fillRect(0, y, 525, 1.4);
      ctx.restore();
      if (writingOnPage) {
        writing(ctx, 372, 148, 10, 1, '#1d3198', -4, .56);
        writing(ctx, 432, 204, 5, 1, '#921c25', -3, .58);
      }
      ctx.restore();
      return writingOnPage ? await inspect(ctx) : createAnswerDetail(ctx.canvas) === null;
    }
    return [await notebook(false, false), await notebook(false, true), await notebook(true, true)];
  });
  assert.equal(results[0], true, 'do not turn an empty binding into a writing example');
  for (const d of results.slice(1)) {
    assert.ok(d.w < 640 && d.h < 420 && d.red.count > 12 && d.blue.count > 40, JSON.stringify(d));
    assert.ok(d.red.y > d.blue.y && d.red.y < d.h - 3 && d.blue.y > 3, 'keep both lines in order');
  }
});

test('a change of lighting is not a crease and must not erase an adjacent pencil mark', async () => {
  const width = await page.evaluate(() => {
    const ctx = paper(640, 360, '#fcfcfc');
    ctx.fillStyle = '#c0c0c0'; ctx.fillRect(0, 0, 92, 360);
    ctx.fillStyle = '#b5b5b5';
    for (const x of [96, 101]) ctx.fillRect(x, 130, 2, 21);
    writing(ctx, 424, 135, 7, 2);
    return createAnswerDetail(ctx.canvas)?.width;
  });
  assert.ok(width == null || width >= 450, 'include the pencil marks or defer to the original page');
});

test('two short rows of faint strokes beside a lighting boundary are not a book binding', async () => {
  const widths = await page.evaluate(() => [false, true].flatMap(mirror => [2, 3].map(rows => {
    const ctx = paper(640, 360, '#fcfcfc');
    if (mirror) { ctx.translate(640, 0); ctx.scale(-1, 1); }
    ctx.fillStyle = '#c0c0c0'; ctx.fillRect(0, 0, 92, 360);
    ctx.fillStyle = '#b5b5b5';
    for (let row = 0; row < rows; row++)
      for (const x of [96, 101]) ctx.fillRect(x, 130 + 24 * row, 2, 21);
    writing(ctx, 424, 135, 7, 2);
    return createAnswerDetail(ctx.canvas)?.width ?? null;
  })));
  assert.ok(widths.every(w => w == null || w >= 450), JSON.stringify(widths));
});

test('isolated dust does not displace thin pencil under uneven illumination', async () => {
  const d = await page.evaluate(() => {
    const ctx = paper(1920, 1080);
    const light = ctx.createLinearGradient(0, 0, 1920, 0);
    light.addColorStop(0, '#bababa');
    light.addColorStop(1, '#ffffff');
    ctx.fillStyle = light; ctx.fillRect(0, 0, 1920, 1080);
    ctx.fillStyle = '#151515';
    ctx.fillRect(53, 42, 4, 4);
    ctx.fillRect(1834, 703, 3, 3);
    writing(ctx, 1340, 715, 10, 3, '#cecece');
    return inspect(ctx);
  });
  assert.ok(d.w < 500 && d.h < 300 && d.contrast > 54, JSON.stringify(d));
});

test('extreme noise, an empty grid and a lone paper edge do not generate a detail', async () => {
  const unexpected = await page.evaluate(() => {
    const ctx = paper(1920, 1920);
    const labels = [];
    function check(label, focus) { if (createAnswerDetail(ctx.canvas, focus) !== null) labels.push(label); }
    noise(ctx);
    check('noise');
    noise(ctx, true);
    check('color noise');
    check('color noise in selection', { x: 10, y: 10, width: 1900, height: 1900 });
    ctx.fillStyle = '#f9f9f9'; ctx.fillRect(0, 0, 1920, 1920);
    ctx.fillStyle = '#444'; ctx.fillRect(0, 0, 173, 1920);
    check('edge');
    ctx.fillStyle = '#b1c3df';
    for (let x = 191; x < 1920; x += 31) ctx.fillRect(x, 0, 1.8, 1920);
    rules(ctx);
    check('grid');
    return labels;
  });
  assert.deepEqual(unexpected, []);
});

test('a rotated portrait selection includes all four corners and excludes surrounding red', async () => {
  const d = await page.evaluate(() => {
    const ctx = paper(1320, 1920, '#e00000');
    const rect = { x: 219, y: 121, width: 883, height: 1647 };
    ctx.fillStyle = '#fff'; ctx.fillRect(219, 121, 883, 1647);
    writing(ctx, 325, 253, 16, 23, '#163499', 5, 1.9);
    ctx.fillStyle = '#063acd';
    for (const x of [219, 1072]) for (const y of [121, 1738]) ctx.fillRect(x, y, 30, 30);
    return inspect(ctx, rect);
  });
  assert.ok(d.blue.count > 3000 && d.red.count < 4, JSON.stringify(d));
  assert.ok(d.corners.every(n => n > 40), JSON.stringify(d));
  assert.ok(Math.abs(d.w / d.h - .596) < .015, JSON.stringify(d));
});

test('synchronous frozen-canvas integration preserves the authoritative rotated PNG and old-host shape', async () => {
  const actual = await page.evaluate(async () => {
    const { reviewAnswer } = await import('/assets/answer-tools.js');
    const { captureFrame, frozenCanvas } = await import('/assets/managed-review.js');
    const ctx = paper(600, 800);
    // A 90° camera frame mirrored on its horizontal axis maps bottom right to top left.
    ctx.transform(0, -1, -1, 0, 600, 800);
    writing(ctx, 420, 380, 13, 3);
    const source = Object.assign(ctx.canvas, { videoWidth: 600, videoHeight: 800 });
    const frame = captureFrame(source, { lastFrameAt: performance.now(), rotation: 90, mirrored: true });
    const original = Object.freeze(frame).dataUrl;
    const selected = frozenCanvas(frame).getContext('2d').getImageData(400, 300, 400, 300).data;
    if (!selected.some(v => v < 100)) throw new Error('no pen in the oriented selection');
    const legacy = reviewAnswer(frame, false, null, []);
    const answer = reviewAnswer(frame, true, { x: 5000, y: 5000, width: 5000, height: 5000 }, []);
    const unavailable = reviewAnswer({ ...frame }, true, null, []);
    const { detail } = answer;
    return {
      focus: answer.focus, detail: detail && [detail.width, detail.height, detail.dataUrl.startsWith('data:image/jpeg;base64,')],
      intact: original === answer.dataUrl && original === legacy.dataUrl && original === frozenCanvas(frame).toDataURL(),
      unexpected: 'detail' in legacy || 'detail' in unavailable || 'comparisons' in answer
    };
  });
  assert.deepEqual(actual, {
    focus: { x: 400, y: 300, width: 400, height: 300 },
    detail: [400, 300, true], intact: true, unexpected: false
  });
});

test('conflicting row directions keep the selected geometry unchanged', async () => {
  const d = await page.evaluate(() => {
    const ctx = paper(1000, 700);
    writing(ctx, 95, 60, 24, 4, '#202020', 8, 1.5);
    writing(ctx, 95, 490, 24, 4, '#202020', -8, 1.5);
    return inspect(ctx, { x: 20, y: 20, width: 960, height: 660 });
  });
  assert.ok(d.dark > 8000 && Math.abs(d.w / d.h - 960 / 660) < .01, JSON.stringify(d));
});

test('one small line on plain paper near a corner keeps its leading sign', async () => {
  const d = await page.evaluate(() => {
    const ctx = paper(1920, 1080);
    writing(ctx, 33, 15, 8, 1);
    ctx.fillStyle = '#e01814'; ctx.fillRect(5, 21, 16, 3);
    return inspect(ctx);
  });
  assert.ok(d.red.count > 10 && d.dark > 280 && d.w < 400 && d.h < 150, JSON.stringify(d));
});

test('an over-budget encoding is reduced proportionally or dropped if the encoder stays over budget', async () => {
  const d = await page.evaluate(async () => {
    const ctx = paper(1120, 880);
    writing(ctx, 40, 40, 31, 18, '#141925', 0, 1.5);
    const rect = { x: 0, y: 0, width: 1100, height: 860 };
    const encode = HTMLCanvasElement.prototype.toDataURL;
    let oversized;
    try {
      // Use a real high-quality Edge JPEG to exercise the byte limit independently
      // of the browser's default compression and quality rounding.
      HTMLCanvasElement.prototype.toDataURL = function(...args) {
        if (oversized) return encode.apply(this, args);
        oversized = encode.call(this, 'image/jpeg', 1);
        return oversized;
      };
      const result = await inspect(ctx, rect);
      if (atob(oversized.split(',')[1]).length <= 128 * 1024) throw new Error('test JPEG too small');
      HTMLCanvasElement.prototype.toDataURL = () => oversized;
      if (createAnswerDetail(ctx.canvas, rect) !== null) throw new Error('oversize JPEG escaped');
      return result;
    } finally { HTMLCanvasElement.prototype.toDataURL = encode; }
  });
  assert.ok(d.dark > 1500 && Math.abs(d.w / d.h - 1100 / 860) < .01, JSON.stringify(d));
});
