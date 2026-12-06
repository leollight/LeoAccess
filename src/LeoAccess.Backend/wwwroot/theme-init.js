(function () {
  var theme = 'dark';
  try {
    var stored = window.localStorage.getItem('leoaccess-theme');
    if (stored === 'light' || stored === 'dark') theme = stored;
  } catch (error) {
    theme = 'dark';
  }

  document.documentElement.dataset.theme = theme;
  document.documentElement.style.colorScheme = theme;

  var meta = document.querySelector('meta[name="theme-color"]');
  if (meta) meta.setAttribute('content', theme === 'dark' ? '#03070f' : '#eef7ff');
})();
