/* LEO ACCESS direct-edit email designer. Runs locally inside WebView2. */
(function () {
  'use strict';

  const frame = document.getElementById('email-frame');
  const placeholderPattern = /\{\{\s*([a-zA-Z0-9_]+)\s*\}\}/g;
  let editorDocument = null;
  let editorWindow = null;
  let editorCss = '';
  let readyAnnounced = false;
  let currentVariables = {};
  let savedRange = null;

  function post(message) {
    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.postMessage(message);
    }
  }

  function escapeHtml(value) {
    return String(value ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;')
      .replace(/'/g, '&#39;');
  }

  function sampleFor(name) {
    const value = currentVariables[name] ?? currentVariables[name.toLowerCase()];
    return value === undefined || value === null || value === '' ? '{{' + name + '}}' : String(value);
  }

  function replaceTextTokens(root) {
    if (!root) return;
    const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
    const textNodes = [];
    while (walker.nextNode()) textNodes.push(walker.currentNode);

    for (const node of textNodes) {
      const parent = node.parentElement;
      if (!parent || /^(SCRIPT|STYLE|TEXTAREA|OPTION)$/i.test(parent.tagName)) continue;
      const text = node.nodeValue || '';
      if (!placeholderPattern.test(text)) {
        placeholderPattern.lastIndex = 0;
        continue;
      }
      placeholderPattern.lastIndex = 0;
      const fragment = document.createDocumentFragment();
      let cursor = 0;
      let match;
      while ((match = placeholderPattern.exec(text)) !== null) {
        if (match.index > cursor)
          fragment.appendChild(document.createTextNode(text.slice(cursor, match.index)));
        const token = '{{' + match[1] + '}}';
        const span = document.createElement('span');
        span.className = 'leo-token';
        span.setAttribute('data-token', token);
        span.setAttribute('contenteditable', 'false');
        span.textContent = sampleFor(match[1]);
        fragment.appendChild(span);
        cursor = match.index + match[0].length;
      }
      if (cursor < text.length)
        fragment.appendChild(document.createTextNode(text.slice(cursor)));
      node.parentNode.replaceChild(fragment, node);
    }
  }

  function restoreTokens(root) {
    if (!root) return '';
    const clone = root.cloneNode(true);
    clone.querySelectorAll('span.leo-token[data-token]').forEach(span => {
      span.replaceWith(document.createTextNode(span.getAttribute('data-token') || ''));
    });
    return clone.innerHTML;
  }

  function documentHtml() {
    const meta = '<meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">';
    const base = '<base target="_blank">';
    const editorStyles = `
      html, body { margin: 0; padding: 0; }
      body { background: #eaf1fb; color: #0b1b33; min-height: 100vh; }
      body[contenteditable="true"] { outline: none; }
      .leo-token { display: inline-block; padding: 0 3px; border-radius: 3px; background: #e8f0ff; color: #123bce; font-weight: 600; cursor: default; }
      a { cursor: pointer; }
    `;
    return '<!DOCTYPE html><html><head>' + meta + base +
      '<style>' + editorCss + '</style><style>' + editorStyles + '</style></head><body contenteditable="true">' +
      (window.__leoDesignerBody || '') + '</body></html>';
  }

  function selectedRange() {
    if (!editorWindow) return null;
    const selection = editorWindow.getSelection();
    return selection && selection.rangeCount > 0 ? selection.getRangeAt(0) : null;
  }

  function applyInlineStyle(property, value) {
    const liveRange = selectedRange();
    const range = liveRange && !liveRange.collapsed ? liveRange : savedRange;
    if (!range || range.collapsed || !editorDocument) return;
    const span = editorDocument.createElement('span');
    span.style[property] = value;
    try {
      const fragment = range.extractContents();
      span.appendChild(fragment);
      range.insertNode(span);
      const selection = editorWindow.getSelection();
      selection.removeAllRanges();
      const next = editorDocument.createRange();
      next.selectNodeContents(span);
      selection.addRange(next);
    } catch {
      // Selection may cross table boundaries; the native command below remains available for bold/italic.
    }
  }

  function runCommand(command, value) {
    if (!editorWindow || !editorDocument) return;
    editorWindow.focus();
    if (savedRange && editorWindow.getSelection()?.rangeCount === 0) {
      try {
        const selection = editorWindow.getSelection();
        selection?.removeAllRanges();
        selection?.addRange(savedRange);
      } catch {
        savedRange = null;
      }
    }
    editorDocument.execCommand('styleWithCSS', false, true);
    editorDocument.execCommand(command, false, value || null);
  }

  function bindToolbar() {
    const bind = (id, handler) => {
      const element = document.getElementById(id);
      if (!element) return;
      if (element.tagName === 'BUTTON') {
        element.addEventListener('mousedown', event => event.preventDefault());
      }
      element.addEventListener('click', handler);
      element.addEventListener('change', handler);
    };

    bind('btn-bold', () => runCommand('bold'));
    bind('btn-italic', () => runCommand('italic'));
    bind('btn-underline', () => runCommand('underline'));
    bind('btn-left', () => runCommand('justifyLeft'));
    bind('btn-center', () => runCommand('justifyCenter'));
    bind('btn-right', () => runCommand('justifyRight'));
    bind('font-family', event => applyInlineStyle('fontFamily', event.target.value));
    bind('font-size', event => applyInlineStyle('fontSize', event.target.value));
    bind('text-color', event => applyInlineStyle('color', event.target.value));
    bind('paragraph-format', event => runCommand('formatBlock', '<' + event.target.value + '>'));
  }

  function announceReady() {
    if (readyAnnounced) return;
    readyAnnounced = true;
    post({ type: 'ready' });
  }

  frame.addEventListener('load', function () {
    savedRange = null;
    editorDocument = frame.contentDocument;
    editorWindow = frame.contentWindow;
    if (!editorDocument) return;
    const body = editorDocument.body;
    replaceTextTokens(body);
    body.addEventListener('input', () => {
      // Keep the parent from treating the iframe as unloaded while the user types.
    });
    editorDocument.addEventListener('selectionchange', () => {
      const range = selectedRange();
      if (range && !range.collapsed) {
        try { savedRange = range.cloneRange(); } catch { savedRange = null; }
      }
      const active = Boolean(range && !range.collapsed);
      document.getElementById('btn-bold')?.classList.toggle('active', active && editorDocument.queryCommandState('bold'));
      document.getElementById('btn-italic')?.classList.toggle('active', active && editorDocument.queryCommandState('italic'));
      document.getElementById('btn-underline')?.classList.toggle('active', active && editorDocument.queryCommandState('underline'));
    });
    post({ type: 'designLoaded' });
    announceReady();
  });

  window.loadDesign = function (payload) {
    try {
      savedRange = null;
      const p = typeof payload === 'string' ? JSON.parse(payload || '{}') : (payload || {});
      editorCss = p.css || '';
      currentVariables = p.variables || {};
      const html = p.html || '';
      window.__leoDesignerBody = html;
      // Reset the token regex state before the iframe walks the document.
      placeholderPattern.lastIndex = 0;
      readyAnnounced = false;
      frame.srcdoc = documentHtml();
    } catch (error) {
      post({ type: 'designError', message: String(error && error.message ? error.message : error) });
    }
  };

  window.getDesignPayload = function () {
    const html = restoreTokens(editorDocument?.body);
    return JSON.stringify({
      html,
      css: editorCss,
      projectData: null
    });
  };

  bindToolbar();
  announceReady();
})();
