'use strict';

let serial = 0;
module.exports = function requestId() {
  return 'mp-' + Date.now().toString(36) + '-' + (++serial).toString(36) + '-' + Math.random().toString(36).slice(2, 12);
};
