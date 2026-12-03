(() => {
  'use strict';

  const entities = {'&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'};

  // Text-only callers can leave quotes unchanged.
  function escapeHtml(value, context) {
    const characters = context === 'text' ? /[&<>]/g : /[&<>"']/g;
    return String(value ?? '').replace(characters, char => entities[char]);
  }

  if (typeof module === 'object' && module.exports) module.exports = escapeHtml;
  else window.ICeClassEscapeHtml = escapeHtml;
})();
