'use strict';

const {test} = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const printPath = require.resolve('../web_controller/card-quiz/print-card.js');
const print = require(printPath);
const qr = require('../web_controller/card-quiz/qr-code.js');
const paper = {cardNumber: 1, className: 'Fixture class', schoolCode: 'maslg', username: '26110901', password: '123456'};
const official = 'https://iceclass.icecreamchat.top';

function browserPrint(origin) {
  const context = vm.createContext({
    URL, window: {location: {origin}},
    CardQuizCards: require('../web_controller/card-quiz/cards.js'),
    CardQuizQr: qr,
    ICeClassEscapeHtml: require('../web_controller/assets/html-escape.js'),
  });
  vm.runInContext(fs.readFileSync(printPath, 'utf8'), context);
  return context.CardQuizPrintCard;
}

function assertPortal(markup, origin, schoolCode) {
  const url = origin + '/student' + (schoolCode ? '?school=' + schoolCode : '');
  assert.equal(markup.match(/class="card-portal"[^>]+href="([^"]+)"/)[1], url);
  const image = markup.match(/src="data:image\/svg\+xml,([^"]+)"/)[1];
  assert.equal(decodeURIComponent(image), qr.svg(url));
}

test('card links and QR use the browser deployment and only the official origin shows official filings', () => {
  for (const origin of ['https://classroom.example.test:8443', 'http://192.168.4.5:8000', 'https://iceclass.icecreamchat.top.example.test', official]) {
    const printer = browserPrint(origin);
    const markup = printer.render(paper);
    assertPortal(markup, origin, 'maslg');
    assert.equal(markup.includes('皖ICP备2025106471号'), origin === official);
    assert.equal(markup.includes('banban-miniprogram.jpg'), origin === official);
    assertPortal(printer.renderPublic(1, {schoolCode: 'mashs3'}), origin, 'mashs3');
  }
});

test('non-browser and loopback prints use a usable default, with an explicit safe origin override', () => {
  for (const printer of [print, browserPrint('http://127.0.0.1:8000'), browserPrint('http://[::1]:8000')]) {
    assertPortal(printer.render(paper), official, 'maslg');
    assertPortal(printer.renderBatch([paper], {origin: 'http://localhost:8000'}), 'http://localhost:8000', 'maslg');
  }
  for (const origin of ['https://user@school.example.test', 'https://school.example.test/other', 'javascript:alert(1)']) {
    assert.throws(() => print.render(paper, {origin}), /学生入口/);
  }
});
