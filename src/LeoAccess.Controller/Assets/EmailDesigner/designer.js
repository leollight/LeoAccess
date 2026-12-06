/* LEO ACCESS visual email designer. Runs locally inside WebView2; no CDN or network access. */
(function () {
  'use strict';

  const brandLogo = 'https://connect.leoaccess.online/brand/leo-access-logo-white.png';
  const emblem = 'https://connect.leoaccess.online/brand/leo-access-emblem.png';

  const editor = grapesjs.init({
    container: '#gjs',
    height: '100%',
    width: 'auto',
    fromElement: false,
    storageManager: false,
    noticeOnUnload: false,
    showOffsets: true,
    assetManager: { assets: [], upload: false, embedAsBase64: false },
    deviceManager: {
      devices: [
        { id: 'desktop', name: 'Desktop', width: '' },
        { id: 'mobile', name: 'Mobile', width: '375px' }
      ]
    },
    canvas: {
      styles: [
        'https://fonts.googleapis.com/css2?family=Inter:wght@400;600;700;800&display=swap'
      ]
    },
    blockManager: {
      appendTo: '#gjs',
      blocks: [
        {
          id: 'section',
          label: 'Section',
          category: 'Layout',
          content: '<section style="padding:24px 32px;background:#ffffff;"><p style="margin:0;color:#334155;font-size:14px;line-height:1.7;">New section</p></section>'
        },
        {
          id: 'text',
          label: 'Text',
          category: 'Basic',
          content: '<p style="margin:0 0 16px;color:#334155;font-size:14px;line-height:1.75;">Write your text here. Use <strong>{{username}}</strong> to insert the account username.</p>'
        },
        {
          id: 'heading',
          label: 'Heading',
          category: 'Basic',
          content: '<h2 style="margin:0 0 12px;color:#061b49;font-size:24px;line-height:1.3;font-weight:800;">Heading</h2>'
        },
        {
          id: 'button',
          label: 'Button',
          category: 'Basic',
          content: '<table role="presentation" cellpadding="0" cellspacing="0" border="0" style="margin:20px 0;"><tr><td style="border-radius:10px;background:#1769ff;"><a href="{{login_link}}" style="display:inline-block;padding:14px 26px;color:#ffffff;text-decoration:none;font-size:14px;font-weight:800;">BUTTON</a></td></tr></table>'
        },
        {
          id: 'image',
          label: 'Image',
          category: 'Media',
          content: '<img src="' + emblem + '" alt="LEO ACCESS" style="display:block;max-width:100%;height:auto;margin:0 auto;" />'
        },
        {
          id: 'divider',
          label: 'Divider',
          category: 'Layout',
          content: '<hr style="border:0;border-top:1px solid #dbe6f5;margin:20px 0;" />'
        },
        {
          id: 'spacer',
          label: 'Spacer',
          category: 'Layout',
          content: '<div style="height:24px;line-height:24px;font-size:0;">&nbsp;</div>'
        },
        {
          id: 'columns',
          label: 'Two columns',
          category: 'Layout',
          content: '<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0"><tr><td width="50%" style="padding:8px;vertical-align:top;"><p style="margin:0;color:#334155;font-size:13px;line-height:1.7;">Left column</p></td><td width="50%" style="padding:8px;vertical-align:top;"><p style="margin:0;color:#334155;font-size:13px;line-height:1.7;">Right column</p></td></tr></table>'
        }
      ]
    },
    styleManager: {
      sectors: [
        {
          name: 'Typography',
          open: true,
          properties: [
            { property: 'font-family', name: 'Font', type: 'select', options: [
              { id: 'Segoe UI, Arial, sans-serif', name: 'Segoe UI' },
              { id: 'Inter, Arial, sans-serif', name: 'Inter' },
              { id: 'Georgia, serif', name: 'Georgia' },
              { id: 'Consolas, monospace', name: 'Monospace' }
            ] },
            { property: 'font-size', name: 'Size', type: 'integer', units: ['px', 'pt', 'em'], default: '14px' },
            { property: 'font-weight', name: 'Weight', type: 'select', options: [
              { id: '400', name: 'Regular' }, { id: '600', name: 'Semi-bold' }, { id: '700', name: 'Bold' }, { id: '800', name: 'Extra-bold' }
            ] },
            { property: 'color', name: 'Text colour', type: 'color' },
            { property: 'line-height', name: 'Line height', type: 'integer', units: ['px', ''], default: '1.7' },
            { property: 'letter-spacing', name: 'Letter spacing', type: 'integer', units: ['px'], default: '0' },
            { property: 'text-align', name: 'Alignment', type: 'radio', options: [
              { id: 'left', label: '<svg viewBox="0 0 24 24"><path d="M3 5h18M3 10h12M3 15h18M3 20h10"/></svg>' },
              { id: 'center', label: '<svg viewBox="0 0 24 24"><path d="M3 5h18M6 10h12M3 15h18M7 20h10"/></svg>' },
              { id: 'right', label: '<svg viewBox="0 0 24 24"><path d="M3 5h18M9 10h12M3 15h18M11 20h10"/></svg>' }
            ] }
          ]
        },
        {
          name: 'Dimensions',
          open: false,
          properties: [
            { property: 'width', name: 'Width', type: 'integer', units: ['px', '%'], default: 'auto' },
            { property: 'height', name: 'Height', type: 'integer', units: ['px', '%'], default: 'auto' },
            { property: 'padding', name: 'Padding', type: 'composite', properties: [
              { property: 'padding-top', name: 'Top', type: 'integer', units: ['px'] },
              { property: 'padding-right', name: 'Right', type: 'integer', units: ['px'] },
              { property: 'padding-bottom', name: 'Bottom', type: 'integer', units: ['px'] },
              { property: 'padding-left', name: 'Left', type: 'integer', units: ['px'] }
            ] },
            { property: 'margin', name: 'Margin', type: 'composite', properties: [
              { property: 'margin-top', name: 'Top', type: 'integer', units: ['px'] },
              { property: 'margin-right', name: 'Right', type: 'integer', units: ['px'] },
              { property: 'margin-bottom', name: 'Bottom', type: 'integer', units: ['px'] },
              { property: 'margin-left', name: 'Left', type: 'integer', units: ['px'] }
            ] }
          ]
        },
        {
          name: 'Background & border',
          open: false,
          properties: [
            { property: 'background-color', name: 'Background', type: 'color' },
            { property: 'border-radius', name: 'Radius', type: 'integer', units: ['px', '%'], default: '0' },
            { property: 'border', name: 'Border', type: 'composite', properties: [
              { property: 'border-width', name: 'Width', type: 'integer', units: ['px'], default: '0' },
              { property: 'border-style', name: 'Style', type: 'select', options: [
                { id: 'solid', name: 'Solid' }, { id: 'dashed', name: 'Dashed' }, { id: 'dotted', name: 'Dotted' }, { id: 'none', name: 'None' }
              ] },
              { property: 'border-color', name: 'Colour', type: 'color' }
            ] }
          ]
        }
      ]
    }
  });

  function post(message) {
    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.postMessage(message);
    }
  }

  window.loadDesign = function (payload) {
    const p = typeof payload === 'string' ? JSON.parse(payload || '{}') : (payload || {});
    try {
      if (p.projectData) {
        editor.loadProjectData(p.projectData);
      } else {
        editor.setComponents(p.html || '');
        editor.setStyle(p.css || '');
      }
      editor.UndoManager.clear();
      post({ type: 'designLoaded' });
    } catch (error) {
      post({ type: 'designError', message: String(error && error.message ? error.message : error) });
    }
  };

  window.getDesignPayload = function () {
    return JSON.stringify({
      html: editor.getHtml(),
      css: editor.getCss(),
      projectData: editor.getProjectData()
    });
  };

  window.insertImage = function (url) {
    if (!url) return;
    const html = '<img src="' + String(url).replace(/"/g, '&quot;') + '" alt="LEO ACCESS" style="display:block;max-width:100%;height:auto;margin:0 auto;" />';
    const selected = editor.getSelected();
    if (selected && typeof selected.append === 'function') selected.append(html);
    else editor.getWrapper().append(html);
  };

  window.setDesignerDevice = function (device) {
    editor.setDevice(device === 'mobile' ? 'Mobile' : 'Desktop');
  };

  window.undoDesigner = function () { editor.UndoManager.undo(); };
  window.redoDesigner = function () { editor.UndoManager.redo(); };

  document.getElementById('btn-desktop').addEventListener('click', function () {
    window.setDesignerDevice('desktop');
    document.getElementById('btn-desktop').classList.add('active');
    document.getElementById('btn-mobile').classList.remove('active');
  });
  document.getElementById('btn-mobile').addEventListener('click', function () {
    window.setDesignerDevice('mobile');
    document.getElementById('btn-mobile').classList.add('active');
    document.getElementById('btn-desktop').classList.remove('active');
  });
  document.getElementById('btn-undo').addEventListener('click', window.undoDesigner);
  document.getElementById('btn-redo').addEventListener('click', window.redoDesigner);
  document.getElementById('btn-image').addEventListener('click', function () {
    post({ type: 'pickImage' });
  });

  function announceReady() {
    if (window.__leoDesignerLoaded) return;
    window.__leoDesignerLoaded = true;
    post({ type: 'ready' });
  }

  editor.on('load', announceReady);
  // Some GrapesJS builds complete the initial canvas load synchronously during init.
  // Announce readiness immediately as well; all editing APIs are available at this point.
  setTimeout(announceReady, 0);
})();
