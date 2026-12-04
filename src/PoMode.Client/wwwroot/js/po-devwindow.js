// po-devwindow.js — PoMode's developer window opener (this repo owns it).
// The first Tab of a page view, pressed while nothing has focus, opens a separate developer
// window (/po-dev.html) with live diagnostics and stats. Every later Tab moves focus as normal,
// so keyboard navigation keeps working. The page also collects the stats that window
// reads through window.opener: frame rate, errors, long tasks, navigations.
(function () {
  if (window.__poStats) return;
  var stats = window.__poStats = {
    startedAt: Date.now(), fps: 0, errors: [], longTasks: 0, navigations: 0,
    lastRoute: location.pathname
  };

  function pushError(msg) {
    stats.errors.push({ at: new Date().toISOString(), msg: String(msg).slice(0, 300) });
    if (stats.errors.length > 50) stats.errors.shift();
  }
  window.addEventListener('error', function (e) { pushError(e.message || 'error'); });
  window.addEventListener('unhandledrejection', function (e) {
    pushError('Unhandled promise: ' + (e.reason && e.reason.message || e.reason));
  });

  // Frame rate is sampled ONLY while the developer window is actually open (no idle 60 FPS loop).
  var frames = 0, last = 0, rafRunning = false;
  function tick(now) {
    if (!devWin || devWin.closed) { rafRunning = false; stats.fps = 0; return; }
    frames++;
    if (now - last >= 1000) { stats.fps = Math.round(frames * 1000 / (now - last)); frames = 0; last = now; }
    requestAnimationFrame(tick);
  }
  function ensureFpsSampler() {
    if (rafRunning) return;
    rafRunning = true;
    frames = 0;
    last = performance.now();
    requestAnimationFrame(tick);
  }

  try {
    new PerformanceObserver(function (list) { stats.longTasks += list.getEntries().length; })
      .observe({ type: 'longtask', buffered: true });
  } catch (_) { /* longtask is Chromium-only */ }

  // The Tab gesture fires once per page view. After that, Tab with nothing focused moves into
  // the page as usual, so a keyboard-only visitor is never trapped behind the dev window.
  // Hook history navigation rather than polling location.pathname on a permanent timer.
  var tabUsed = false;
  function noteNavigation() {
    if (location.pathname !== stats.lastRoute) {
      stats.lastRoute = location.pathname;
      stats.navigations++;
      tabUsed = false;
    }
  }
  var origPush = history.pushState;
  var origReplace = history.replaceState;
  history.pushState = function () { var r = origPush.apply(this, arguments); noteNavigation(); return r; };
  history.replaceState = function () { var r = origReplace.apply(this, arguments); noteNavigation(); return r; };
  window.addEventListener('popstate', noteNavigation);

  var devWin = null;
  function openDevWindow() {
    if (devWin && !devWin.closed) { devWin.focus(); ensureFpsSampler(); return true; }
    devWin = window.open('/po-dev.html', 'po-dev', 'popup,width=560,height=820');
    if (devWin) ensureFpsSampler();
    return !!devWin;
  }
  window.poOpenDevWindow = openDevWindow;

  document.addEventListener('keydown', function (e) {
    if (e.key !== 'Tab' || e.shiftKey || e.ctrlKey || e.altKey || e.metaKey || e.repeat) return;
    if (tabUsed) return;
    var a = document.activeElement;
    var nothingFocused = !a || a === document.body || a === document.documentElement;
    if (!nothingFocused) return;
    tabUsed = true;
    if (openDevWindow()) {
      e.preventDefault();
      // The Tab still lands where it would have: on the page's first stop ("Skip to content"), so a
      // keyboard visitor who closes the window carries on from there rather than from nowhere.
      var first = document.querySelector('.skip-link, a[href], button, input, [tabindex="0"]');
      if (first) first.focus();
    }
  }, true);
})();
