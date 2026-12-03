(() => {
  'use strict';
  // Lucide pin / x icons, ISC. Source files and notice: assets/icons, assets/licenses.
  const pinIcon = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M12 17v5"/><path d="M9 10.76a2 2 0 0 1-1.11 1.79l-1.78.9A2 2 0 0 0 5 15.24V16a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-.76a2 2 0 0 0-1.11-1.79l-1.78-.9A2 2 0 0 1 15 10.76V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1z"/></svg>';
  const hideIcon = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" aria-hidden="true"><path d="M18 6 6 18M6 6l12 12"/></svg>';
  window.createReadingPanelPins = ({ onToggle, onHide }) => {
    // v1 saved every mode, including untouched false defaults, so those values
    // cannot identify a deliberate choice. Start the new pinned default once;
    // subsequent unpin/hide choices are preserved in v2.
    const key = 'reading_panel_pins_v2', modes = ['classic', 'carving', 'particle', 'rocket'];
    let stored; try { stored = JSON.parse(localStorage.getItem(key)); } catch {}
    const pins = Object.fromEntries(modes.map(mode => [mode, stored?.[mode] !== false]));
    const buttons = new Set();
    const save = () => { try { localStorage.setItem(key, JSON.stringify(pins)); } catch {} };
    function sync() {
      for (const { button, mode } of buttons) {
        const pinned = pins[mode];
        button.setAttribute('aria-pressed', String(pinned));
        button.setAttribute('aria-label', pinned ? '取消固定操作面板' : '固定操作面板');
        button.title = pinned ? '已固定 · 点击恢复自动隐藏' : '固定操作面板';
      }
    }
    function hide(mode) { pins[mode] = false; save(); sync(); onHide(mode); }
    return {
      isPinned: mode => pins[mode] === true,
      hide,
      attach(mode, heading, existingHide) {
        const doc = heading.ownerDocument;
        const actions = doc.createElement('div'); actions.className = 'panel-heading-actions';
        const button = doc.createElement('button'); button.type = 'button'; button.className = 'panel-icon-button panel-pin';
        button.dataset.pinMode = mode; button.innerHTML = pinIcon;
        button.addEventListener('click', () => { pins[mode] = !pins[mode]; save(); sync(); onToggle(mode, pins[mode]); });
        const close = existingHide || doc.createElement('button'); close.type = 'button'; close.classList.add('panel-icon-button');
        close.innerHTML = hideIcon; close.setAttribute('aria-label', '隐藏操作面板'); close.title = '隐藏操作面板';
        close.addEventListener('click', () => { close.blur(); hide(mode); });
        actions.append(button, close); heading.append(actions);
        const entry = { mode, button }; buttons.add(entry); sync();
        return { dispose() { buttons.delete(entry); actions.remove(); } };
      }
    };
  };
})();
