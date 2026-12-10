'use strict';

const assert = require('node:assert/strict');
const test = require('node:test');
const subjects = require('../miniprogram/teacher/lib/paper-subjects');
const requestId = require('../miniprogram/teacher/lib/request-id');

test('paper subject options have distinct API identifiers and readable labels', () => {
  const ids = subjects.map(([id]) => id);
  assert.equal(new Set(ids).size, ids.length);
  for (const [id, label] of subjects) {
    assert.match(id, /^[a-z]+(?:-[a-z]+)*$/);
    assert.match(label, /\p{Script=Han}/u);
  }
  assert.equal(Object.fromEntries(subjects).math, '数学');
  assert.ok(ids.includes('information-technology'));
  assert.ok(ids.includes('technology-engineering'));
});

test('request IDs have the mini program prefix and are unique in a single clock tick', t => {
  // Identical time and random samples exercise the per-process sequence.
  t.mock.method(Date, 'now', () => 1000);
  t.mock.method(Math, 'random', () => 0.5);
  const ids = Array.from({ length: 80 }, () => requestId());
  assert.equal(new Set(ids).size, ids.length);
  for (const id of ids) assert.match(id, /^mp-rs-[a-z0-9]+-[a-z0-9]+$/);
});
