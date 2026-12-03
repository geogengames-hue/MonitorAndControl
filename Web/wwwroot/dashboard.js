// State
let todayChart = null;
let historyChart = null;
let editingLimit = null;
let editingGroup = null;
let currentLimitGroups = [];
let currentGroupApps = [];
let currentDays = 7;
let historyRaw = [];
let historyFiltered = [];
let groupHistoryRaw = [];
let historyRange = { mode: 'days', days: 7, from: '', to: '' };
let alertEventSource = null;
let alertReconnectTimer = null;
let uiLanguage = localStorage.getItem('uiLanguage') || 'en';

let translations = {};

async function loadTranslations(language) {
  uiLanguage = language || localStorage.getItem('uiLanguage') || 'en';
  if (uiLanguage === 'en') {
    translations = {};
    localStorage.setItem('uiLanguage', uiLanguage);
    return;
  }

  try {
    const response = await fetch(`/i18n/${encodeURIComponent(uiLanguage)}.json`, { cache: 'no-cache' });
    if (!response.ok) throw new Error(`Missing translation file: ${uiLanguage}`);
    translations = await response.json();
  } catch (e) {
    console.error(e);
    translations = {};
    uiLanguage = 'en';
  }
  localStorage.setItem('uiLanguage', uiLanguage);
}

function t(key, vars) {
  let value = translations[key] || key;
  if (vars) Object.keys(vars).forEach(k => value = value.replace(`{${k}}`, vars[k]));
  return value;
}

function translateHealthStatus(value) {
  const raw = value || 'unknown';
  return t(raw) === raw ? raw : t(raw);
}

function applyTranslations(root = document.body) {
  document.title = t('Monitor & Control');
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
  const nodes = [];
  while (walker.nextNode()) nodes.push(walker.currentNode);
  nodes.forEach(node => {
    node._i18nSource ??= node.nodeValue.trim();
    const source = node._i18nSource;
    if (!source) return;
    const translated = t(source);
    node.nodeValue = node.nodeValue.replace(node.nodeValue.trim(), translated);
  });
  root.querySelectorAll?.('[placeholder]').forEach(el => {
    const source = el.dataset.i18nPlaceholder || el.getAttribute('placeholder');
    el.dataset.i18nPlaceholder = source;
    if (source) el.setAttribute('placeholder', t(source));
  });
  root.querySelectorAll?.('[title]').forEach(el => {
    const source = el.dataset.i18nTitle || el.getAttribute('title');
    el.dataset.i18nTitle = source;
    if (source) el.setAttribute('title', t(source));
  });
}

// Discover
document.getElementById('discover-scan').addEventListener('click', loadDiscover);

async function loadDiscover() {
  const el = document.getElementById('discover-results');
  el.innerHTML = `<p style="color:#888;text-align:center;padding:20px">${t('Scanning...')}</p>`;
  try {
    const [apps, processes] = await Promise.all([
      api('/api/discover'),
      api('/api/processes')
    ]);

    if (apps.length === 0 && processes.length === 0) {
      el.innerHTML = `<p style="color:#888;text-align:center;padding:20px">${t('No new apps found. Everything is already tracked.')}</p>`;
      return;
    }

    let html = `<h3 style="margin:10px 0">${t('Installed Games & Apps')}</h3>`;
    html += `<table><thead><tr><th>${t('App')}</th><th>${t('Process')}</th><th>${t('Source')}</th><th>${t('Actions')}</th></tr></thead><tbody>`;
    apps.forEach(a => {
      const displayName = a.displayName || a.processName.replace('.exe','');
      html += `<tr>
        <td><strong>${esc(displayName)}</strong></td>
        <td style="font-size:12px;color:#888">${esc(a.processName)}</td>
        <td style="font-size:12px">${esc(a.source)}</td>
        <td class="actions">
          <button title="${t("Track this app and set a daily limit for it.")}" onclick="addDiscoveredApp('${escAttr(a.processName)}','${escAttr(displayName)}')">${t('Add & Set Limit')}</button>
        </td>
      </tr>`;
    });
    html += '</tbody></table>';

    if (processes.length > 0) {
      html += `<h3 style="margin:15px 0 10px">${t('Currently Running (untracked)')}</h3>`;
      html += `<table><thead><tr><th>${t('Process')}</th><th>${t('Window Title')}</th><th>${t('Actions')}</th></tr></thead><tbody>`;
      processes.forEach(p => {
        // Use process name (not window title) as the app name - avoids storing
        // junk like "Loading..." or "War Thunder (DirectX 12, 64bit)" as the app name
        const appName = p.name.replace(/\.exe$/i, '');
        html += `<tr>
          <td style="font-size:12px;color:#888">${esc(p.name)}</td>
          <td>${esc(p.title)}</td>
          <td class="actions">
            <button title="${t("Track this running app without a limit.")}" onclick="addDiscoveredApp('${escAttr(p.name)}','${escAttr(appName)}')">${t('Track')}</button>
          </td>
        </tr>`;
      });
      html += '</tbody></table>';
    }

    el.innerHTML = html;
  } catch (e) {
    log(e);
    el.innerHTML = `<p style="color:#ff4444;text-align:center;padding:20px">${t('Scan failed. Try again.')}</p>`;
  }
}

async function addDiscoveredApp(procName, displayName) {
  try {
    // Register process -> name mapping so tracker recognizes it
    await api('/api/apps', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ processName: procName, appName: displayName })
    });
    // Add default limit for this app
    await api('/api/limits', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ appName: displayName, dailyMaxMinutes: 120, enabled: true })
    });
    alert(t('"{app}" is now tracked with 120 min daily limit.', { app: displayName }));
    loadDiscover();
    loadLimits();
  } catch (e) {
    log(e);
    alert(t('Failed to add app. Try again.'));
  }
}

function esc(s) { return s.replace(/[&<>"']/g, function(m) { return {'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":"&#39;"}[m]; }); }
function escAttr(s) { return s.replace(/'/g, "\\'").replace(/"/g, "&quot;"); }
function log(e) { console.error(e); document.getElementById('error-bar').classList.remove('hidden'); document.getElementById('error-bar').textContent = e.message || e; setTimeout(() => document.getElementById('error-bar').classList.add('hidden'), 8000); }

// Navigation
document.querySelectorAll('.sidebar nav a').forEach(a => {
  a.addEventListener('click', e => {
    e.preventDefault();
    document.querySelectorAll('.sidebar nav a').forEach(x => x.classList.remove('active'));
    a.classList.add('active');
    document.querySelectorAll('.view').forEach(v => v.classList.remove('active'));
    document.getElementById('view-' + a.dataset.view).classList.add('active');
    renderAccountBar();
    if (a.dataset.view === 'today') loadToday();
    if (a.dataset.view === 'history') loadHistory(currentDays);
    if (a.dataset.view === 'limits') loadLimits();
    if (a.dataset.view === 'screen-time') loadScreenTime();
    if (a.dataset.view === 'discover') loadDiscover();
    if (a.dataset.view === 'schedule') loadSchedule();
    if (a.dataset.view === 'logs') loadLogs();
    if (a.dataset.view === 'settings') loadSettings();
  });
});

let liveTimer = null;
let todayTimer = null;
let authPromptPromise = null;
let activeViewTimer = null;
let activeViewRefreshRunning = false;
let limitsUsageTimer = null;

// SSE alerts
function connectSSE() {
  if (alertEventSource) {
    alertEventSource.close();
    alertEventSource = null;
  }
  if (alertReconnectTimer) {
    clearTimeout(alertReconnectTimer);
    alertReconnectTimer = null;
  }
  const evtSource = new EventSource('/api/alerts/stream');
  alertEventSource = evtSource;
  evtSource.onmessage = e => {
    try { handleAlert(JSON.parse(e.data)); } catch (e) { log(e); }
  };
  evtSource.addEventListener('breach', e => {
    try { handleAlert(JSON.parse(e.data)); } catch (e) { log(e); }
  });
  evtSource.addEventListener('countdown', e => {
    try { handleAlert(JSON.parse(e.data)); } catch (e) { log(e); }
  });
  evtSource.addEventListener('killed', e => {
    try { handleAlert(JSON.parse(e.data)); } catch (e) { log(e); }
  });
  evtSource.addEventListener('schedule_kill', e => {
    try { handleAlert(JSON.parse(e.data)); } catch (e) { log(e); }
  });
  evtSource.onerror = () => {
    evtSource.close();
    if (alertEventSource === evtSource) alertEventSource = null;
    if (!alertReconnectTimer)
      alertReconnectTimer = setTimeout(connectSSE, 5000);
  };
}

function handleAlert(data) {
  const bar = document.getElementById('alert-bar');
  bar.classList.remove('hidden', 'countdown', 'success');
  if (data.type === 'breach') {
    bar.className = 'alert-bar countdown';
    bar.textContent = t('{app}: limit reached! Closing in {seconds}s', { app: data.appName, seconds: data.value });
  } else if (data.type === 'countdown') {
    bar.textContent = t('{app}: {seconds}s remaining', { app: bar.textContent.split(':')[0], seconds: data.value });
  } else if (data.type === 'killed') {
    bar.className = 'alert-bar success';
    bar.textContent = t('{app} was closed.', { app: data.appName });
    setTimeout(() => bar.classList.add('hidden'), 5000);
  } else if (data.type === 'schedule_kill') {
    bar.className = 'alert-bar countdown';
    bar.textContent = t('{app} closed by schedule rule.', { app: data.appName });
    setTimeout(() => bar.classList.add('hidden'), 5000);
  }
}

async function ensureSession() {
  if (authPromptPromise) return authPromptPromise;
  authPromptPromise = (async () => {
    const password = prompt(t('Admin password required'));
    if (!password) return false;
    const login = await fetch('/api/auth/login', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ password })
    });
    if (!login.ok) throw new Error(await login.text());
    await login.json();
    return true;
  })();
  try {
    return await authPromptPromise;
  } finally {
    authPromptPromise = null;
  }
}

async function api(url, opts) {
  opts = opts || {};
  opts.headers = opts.headers || {};
  opts.credentials = opts.credentials || 'same-origin';
  let r = await fetch(url, opts);
  if (r.status === 401 && await ensureSession())
    r = await fetch(url, opts);
  if (!r.ok) throw new Error(await r.text());
  return r.headers.get('content-type')?.includes('json') ? r.json() : r;
}

async function ensureAuthenticatedOnOpen() {
  const status = await fetch('/api/auth/status');
  if (!status.ok) return false;
  const authStatus = await status.json();
  if (!authStatus.passwordSet) return true;
  return true;
}

// The sidebar footer names the PC this dashboard belongs to (it says "Local device" until the name is known).
async function loadDeviceName() {
  try {
    const health = await api('/api/health');
    if (health.machine) document.getElementById('device-name').textContent = health.machine;
  } catch { /* keep the generic label */ }
}

async function startApp() {
  const ok = await ensureAuthenticatedOnOpen();
  if (!ok) {
    document.getElementById('error-bar').classList.remove('hidden');
    document.getElementById('error-bar').textContent = t('Admin password required');
    return;
  }
  if (!liveTimer) liveTimer = setInterval(loadLive, 2000);
  if (!todayTimer) todayTimer = setInterval(loadLiveToday, 5000);
  if (!activeViewTimer) activeViewTimer = setInterval(refreshActiveView, 10000);
  if (!limitsUsageTimer) limitsUsageTimer = setInterval(refreshVisibleLimitUsage, 2000);
  loadDeviceName();
  initViewAccount();
  loadLive();
  loadLiveTime();
  loadLiveToday();
  connectSSE();
  loadToday();
}

// ---- Which Windows account the usage and extra time on this dashboard refer to ('' = all accounts)
let viewSid = localStorage.getItem('viewAccount') || '';

function viewQuery() {
  return viewSid ? `?sid=${encodeURIComponent(viewSid)}` : '';
}

// With no account chosen, the busiest account's time is what a shared limit is compared with.
function usedSeconds(u) {
  return u.highestAccountSeconds ?? u.totalSeconds;
}

// The PC is "multi-user" when it has more than one standard (non-administrator) Windows account. Only then does the
// dashboard show the account bar, per-account overviews and per-account forms; with one account it stays uncluttered.
const ACCOUNT_VIEWS = ['live', 'today', 'history', 'limits', 'screen-time', 'schedule'];
// "All (sum)" only means something where numbers can be added up or time given to everyone; the other pages need one account.
const ALL_ACCOUNTS_VIEWS = ['today', 'history', 'limits'];

function isMultiUser() {
  return accountChoices.length > 1;
}

function accountInitial(name) {
  return (name || '?').trim().charAt(0).toUpperCase() || '?';
}

function accountAvatar(name) {
  const avatar = document.createElement('span');
  avatar.className = 'account-avatar';
  avatar.setAttribute('aria-hidden', 'true');
  avatar.textContent = accountInitial(name);
  return avatar;
}

// Called whenever the Windows account list has been (re)loaded.
function applyMultiUserMode() {
  document.body.classList.toggle('multi-user', isMultiUser());
  if (viewSid && !(isMultiUser() && accountChoices.some(a => a.sid === viewSid))) {
    viewSid = '';
    localStorage.setItem('viewAccount', '');
  }
  renderAccountBar();
}

function updateAccountBarVisibility() {
  document.getElementById('account-bar')?.classList.toggle('hidden', !isMultiUser() || !ACCOUNT_VIEWS.includes(getActiveViewName()));
  renderAccountOptions();
}

// The pages that hold an account's own options, as shortcuts under the account bar.
const ACCOUNT_OPTION_PAGES = [
  { view: 'screen-time', label: 'PC Time', hint: 'Daily allowance, bedtime, breaks and lock for this account.' },
  { view: 'limits', label: 'App Limits', hint: 'Limits, shared groups and extra time for this account.' },
  { view: 'schedule', label: 'Schedule', hint: 'Allowed hours for this account.' },
  { view: 'limits', label: 'Website Limits', hint: 'Blocked and limited websites for this account.', target: 'site-limits-table' }
];

function renderAccountOptions() {
  const box = document.getElementById('account-options');
  if (!box) return;
  box.replaceChildren();
  if (!isMultiUser()) return;
  const text = document.createElement('div');
  text.className = 'account-options-text';
  if (!viewSid) {
    text.textContent = t('Choose an account above to see and change its own options: PC time, app limits, schedule and website limits.');
    box.appendChild(text);
    return;
  }
  const name = accountLabel(viewSid);
  const title = document.createElement('strong');
  title.textContent = t('Options for {name}', { name });
  text.appendChild(title);
  const profile = typeof liveTimeData !== 'undefined' ? (liveTimeData?.profiles || []).find(p => p.userSid === viewSid) : null;
  const time = document.createElement('span');
  time.className = 'account-options-time';
  if (profile?.enabled) {
    time.textContent = profile.remainingSeconds <= 0
      ? t('PC time is used up today.')
      : t('{time} of PC time left today.', { time: screenDuration(profile.remainingSeconds) });
    time.classList.toggle('exceeded', profile.remainingSeconds <= 0);
  } else if (profile) time.textContent = t('No PC Time limit for this account.');
  if (time.textContent) text.appendChild(time);
  box.appendChild(text);
  const links = document.createElement('div');
  links.className = 'account-options-links';
  const active = getActiveViewName();
  ACCOUNT_OPTION_PAGES.forEach(page => {
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'account-option-link';
    button.textContent = t(page.label);
    button.title = t(page.hint);
    button.setAttribute('aria-current', String(!page.target && page.view === active));
    button.addEventListener('click', () => {
      document.querySelector(`.sidebar nav a[data-view="${page.view}"]`)?.click();
      if (page.target) setTimeout(() => document.getElementById(page.target)?.scrollIntoView({ behavior: 'smooth', block: 'start' }), 300);
    });
    links.appendChild(button);
  });
  box.appendChild(links);
}

// Add/edit forms for one account start on the account chosen in the bar (once per change, so a manual choice sticks).
const formAccountApplied = {};
function followViewAccount(select) {
  if (!select || formAccountApplied[select.id] === viewSid) return;
  if (viewSid && ![...select.options].some(o => o.value === viewSid)) return;
  select.value = viewSid;
  formAccountApplied[select.id] = viewSid;
}

function renderAccountBar() {
  const box = document.getElementById('account-chips');
  if (!box) return;
  const view = getActiveViewName();
  const needsAccount = isMultiUser() && ACCOUNT_VIEWS.includes(view) && !ALL_ACCOUNTS_VIEWS.includes(view);
  if (!viewSid && needsAccount) {
    setViewAccount(accountChoices[0].sid);
    return;
  }
  box.replaceChildren();
  const add = (sid, name) => {
    const chip = document.createElement('button');
    chip.type = 'button';
    chip.className = 'account-chip';
    chip.setAttribute('aria-pressed', String(viewSid === sid));
    if (sid) chip.appendChild(accountAvatar(name));
    chip.append(name);
    chip.addEventListener('click', () => setViewAccount(sid));
    box.appendChild(chip);
  };
  if (ALL_ACCOUNTS_VIEWS.includes(view)) add('', t('All (sum)'));
  accountChoices.forEach(a => add(a.sid, a.name));
  updateAccountBarVisibility();
  renderScopeNotes();
}

// One line under each page title saying whose numbers the page shows.
function renderScopeNotes() {
  const name = viewSid ? accountLabel(viewSid) : '';
  const set = (id, text) => { const el = document.getElementById(id); if (el) el.textContent = text; };
  set('today-scope', viewSid
    ? t('Showing {name} only. Click the account again, or choose All (sum) above, to add everyone up.', { name })
    : t('Showing every account added up. Choose an account above, or click one below, to see only its time.'));
  set('history-scope', viewSid
    ? t('Showing {name} only. Websites, shared groups and the hourly timeline still cover every account.', { name })
    : t('Showing every account added up. Choose an account above to see only its time.'));
  set('extend-target', viewSid
    ? t('Extra time goes to {name} only.', { name })
    : t('Extra time goes to every account. Choose an account above to give it to one account.'));
  set('limits-scope', viewSid
    ? t('Usage and extra time below are for {name}. Each shared limit counts that account\'s own time.', { name })
    : t('Showing the busiest account for each app. Choose an account above to see its own usage and to give it extra time.'));
}

function setViewAccount(sid) {
  if (sid === viewSid) return;
  viewSid = sid;
  localStorage.setItem('viewAccount', viewSid);
  renderAccountBar();
  ['group-account', 'schedule-account', 'site-account'].forEach(id => followViewAccount(document.getElementById(id)));
  if (getActiveViewName() === 'screen-time' && typeof loadScreenTime === 'function') loadScreenTime(true);
  loadLive();
  loadLiveToday();
  loadToday();
  refreshActiveView();
  if (typeof loadUserLimits === 'function') loadUserLimits(false);
  if (typeof loadSiteLimits === 'function' && getActiveViewName() === 'limits') loadSiteLimits();
  if (typeof loadLiveTime === 'function') loadLiveTime();
}

async function initViewAccount() {
  await loadAccountChoices();
  setInterval(loadAccountChoices, 60000);
}

function getActiveViewName() {
  return document.querySelector('.sidebar nav a.active')?.dataset.view || 'live';
}

function isEditingActiveView() {
  const active = document.activeElement;
  if (!active) return false;
  if (!['INPUT', 'SELECT', 'TEXTAREA'].includes(active.tagName)) return false;
  return !!active.closest('.view.active');
}

async function refreshActiveView() {
  if (document.hidden || activeViewRefreshRunning || isEditingActiveView()) return;
  activeViewRefreshRunning = true;
  try {
    const view = getActiveViewName();
    if (view === 'today') await loadToday();
    else if (view === 'history') await loadHistory(currentDays);
    else if (view === 'limits') await loadLimits();
    else if (view === 'schedule') await loadSchedule();
    else if (view === 'logs') await loadLogs(false);
    else if (view === 'settings') {
      await loadUpdateStatus();
      await loadHealth();
    }
  } finally {
    activeViewRefreshRunning = false;
  }
}

// Live
async function loadLive() {
  try {
    const data = await api('/api/live');
    // With one account chosen, the hero shows that account's own session (every signed-in account reports its state).
    const viewed = viewSid && viewSid !== data.accountSid ? (data.sessions || []).find(s => s.sid === viewSid) : null;
    const otherAccount = !!viewSid && viewSid !== data.accountSid;
    const shownName = viewSid ? accountLabel(viewSid) : data.account;
    const badge = document.getElementById('live-account');
    badge.replaceChildren();
    if (shownName) {
      badge.append(accountAvatar(shownName), shownName);
      badge.title = t('Account: {name}', { name: shownName });
    }
    renderLiveSessions(data);
    const stateText = { locked: t('Locked'), idle: t('Idle') };
    document.getElementById('live-app').textContent = otherAccount
      ? (!viewed ? t('Not signed in') : stateText[viewed.state] || viewed.app || '(idle)')
      : data.currentApp || '(idle)';
    document.getElementById('live-proc').textContent = otherAccount ? (viewed?.process || '') : data.currentProcess || '';
    const owner = document.getElementById('tracking-owner');
    owner.textContent = otherAccount ? t('These details are for {name}, the account that runs this dashboard.', { name: data.account }) : '';
    owner.classList.toggle('hidden', !otherAccount);
    const status = document.getElementById('enforcement-status');
    if (data.enforcementPaused) {
      const until = data.pausedUntil ? new Date(data.pausedUntil).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }) : '';
      status.textContent = until ? t('Enforcement paused until {time}', { time: until }) : t('Enforcement paused');
      status.classList.add('paused');
    } else {
      status.textContent = t('Enforcement active');
      status.classList.remove('paused');
    }
    renderTrackingDiagnostics(data);
  } catch (e) { log(e); }
}

// What the other signed-in Windows accounts are doing (the hero above shows the account this dashboard runs in)
function renderLiveSessions(data) {
  const box = document.getElementById('live-sessions');
  const shownSid = viewSid || data.accountSid;
  const others = (data.sessions || []).filter(s => s.sid !== shownSid);
  box.replaceChildren();
  if (others.length === 0) return;
  const states = { locked: t('Locked'), idle: t('Idle') };
  const head = document.createElement('span');
  head.textContent = t('Also signed in:');
  box.appendChild(head);
  others.forEach(s => {
    // A chip for an account the dashboard knows opens that account's view.
    const known = accountChoices.some(a => a.sid === s.sid);
    const chip = document.createElement(known ? 'button' : 'span');
    chip.className = 'live-session';
    chip.textContent = `${s.account}: ${states[s.state] || s.app || t('No tracked app')}`;
    if (known) {
      chip.type = 'button';
      chip.title = t('Show this account');
      chip.addEventListener('click', () => setViewAccount(s.sid));
    }
    box.appendChild(chip);
  });
}

function renderTrackingDiagnostics(data) {
  const summary = document.getElementById('tracking-summary');
  const container = document.getElementById('tracking-diagnostics');
  const idleSeconds = Math.max(0, Math.round(data.idleSeconds || 0));
  const idle = idleSeconds < 60 ? `${idleSeconds}s` : formatDuration(idleSeconds);
  const summaryText = data.trackingState === 'locked'
    ? t('Usage tracking paused: Windows is locked')
    : data.trackingState === 'idle'
      ? t('Usage tracking paused: user is idle ({time})', { time: idle })
      : data.pauseWhenIdle
        ? t('Usage tracking active (idle {time})', { time: idle })
        : t('Usage tracking active (idle pausing disabled)');
  summary.textContent = summaryText;
  summary.classList.toggle('paused', !!data.trackingSuspended);

  const diagnostics = data.diagnostics || [];
  const visible = diagnostics.filter(item => item.isRunning || item.isForeground);
  if (visible.length === 0) {
    container.innerHTML = `<p>${t('No configured tracked processes are running.')}</p>`;
    return;
  }
  const stateLabels = {
    foreground: t('Counted: foreground'),
    background: t('Counted: background'),
    running_not_counted: t('Not counted: background disabled'),
    locked: t('Paused: Windows locked'),
    idle: t('Paused: user idle'),
    not_running: t('Not running')
  };
  container.innerHTML = `<table><thead><tr><th>${t('App')}</th><th>${t('Process')}</th><th>${t('Reason')}</th></tr></thead><tbody>` +
    visible.map(item => `<tr>
      <td>${esc(item.appName)}</td>
      <td>${esc(item.processName)}</td>
      <td><span class="tracking-state state-${escAttr(item.state)}">${esc(stateLabels[item.state] || item.state)}</span></td>
    </tr>`).join('') + '</tbody></table>';
}

async function runQuickAction(action, payload, confirmText) {
  if (confirmText && !confirm(confirmText)) return;
  try {
    await api(`/api/actions/${action}`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: payload ? JSON.stringify(payload) : undefined
    });
    loadLive();
    loadLiveToday();
    loadToday();
  } catch (e) {
    log(e);
    alert(t('Action failed.'));
  }
}

// A box for any number of minutes next to the preset buttons; Enter or its button applies it.
function wireCustomMinutes(inputId, buttonId, apply) {
  const input = document.getElementById(inputId);
  const run = () => {
    const minutes = Math.floor(Number(input.value));
    if (!(minutes >= 1 && minutes <= 240)) {
      alert(t('Enter a time between 1 and 240 minutes.'));
      return;
    }
    input.value = '';
    apply(minutes);
  };
  document.getElementById(buttonId).addEventListener('click', run);
  input.addEventListener('keydown', e => { if (e.key === 'Enter') run(); });
}

[15, 30, 60].forEach(minutes =>
  document.getElementById(`action-pause-${minutes}`).addEventListener('click', () =>
    runQuickAction('pause', { minutes })));
document.getElementById('action-pause-bedtime').addEventListener('click', () =>
  runQuickAction('pause', { untilBedtime: true }));
wireCustomMinutes('action-pause-custom', 'action-pause-custom-go', minutes =>
  runQuickAction('pause', { minutes }));
document.getElementById('action-resume').addEventListener('click', () =>
  runQuickAction('resume'));
document.getElementById('action-reset-today').addEventListener('click', () =>
  runQuickAction('reset-today', null, t("Reset today's usage for all apps?")));
document.getElementById('action-block-all').addEventListener('click', () =>
  runQuickAction('block-all', null, t('Close all running tracked apps now?')));

[15, 30, 60].forEach(minutes =>
  document.getElementById(`quick-extend-${minutes}`).addEventListener('click', () => quickExtend(minutes)));
document.getElementById('quick-extend-bedtime').addEventListener('click', quickExtendUntilBedtime);
wireCustomMinutes('quick-extend-custom', 'quick-extend-custom-go', quickExtend);

async function quickExtend(minutes) {
  const appName = document.getElementById('quick-extend-app').value;
  if (!appName) {
    alert(t('Choose an app first.'));
    return;
  }
  await grantBonus(appName, minutes);
}

async function quickExtendUntilBedtime() {
  const appName = document.getElementById('quick-extend-app').value;
  if (!appName) {
    alert(t('Choose an app first.'));
    return;
  }
  try {
    await api('/api/bonus/until-bedtime', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ appName, userSid: viewSid })
    });
    loadLimits();
    loadLiveToday();
    loadToday();
  } catch (e) {
    log(e);
    alert(t('Failed to extend until bedtime.'));
  }
}

async function loadLiveToday() {
  try {
    const usage = await api('/api/usage/today' + viewQuery());
    const limits = await api('/api/limits');
    const bonuses = await api('/api/bonus/today' + viewQuery());
    const list = document.getElementById('live-today-list');
    list.innerHTML = '';
    if (usage.length === 0) {
      list.innerHTML = `<div class="live-app-item"><span class="name" style="color:#666">${t('No activity yet today')}</span></div>`;
      syncQuickExtendApps(limits, usage);
      return;
    }
    syncQuickExtendApps(limits, usage);
    usage.forEach(u => {
      const limit = limits.find(l => l.appName === u.appName);
      const bonus = bonuses.find(b => b.appName === u.appName)?.bonusMinutes || 0;
      const maxSecs = limit ? (limit.dailyMaxMinutes + bonus) * 60 : 0;
      const remaining = maxSecs > 0 ? maxSecs - usedSeconds(u) : 0;
      const cls = remaining <= 0 && maxSecs > 0 ? 'exceeded' :
                  remaining < 300 && maxSecs > 0 ? 'warning' : '';
      const item = document.createElement('div');
      item.className = `live-app-item ${cls}`;
      item.innerHTML = `
        <div>
          <div class="name">${esc(u.appName)}</div>
          ${limit ? `<div class="remaining">${remaining > 0 ? Math.floor(remaining / 60) + ' ' + t('m remaining') : t('Limit exceeded')}${bonus ? ` (+${bonus}m ${t('bonus')})` : ''}</div>` : ''}
        </div>
        <div class="time">${esc(u.durationFormatted)}</div>`;
      list.appendChild(item);
    });
  } catch (e) { log(e); }
}

function syncQuickExtendApps(limits, usage) {
  const select = document.getElementById('quick-extend-app');
  if (!select) return;
  const current = select.value;
  const apps = [...new Set([
    ...limits.map(l => l.appName),
    ...usage.map(u => u.appName)
  ])].filter(Boolean).sort();
  select.innerHTML = '<option value="">Choose app</option>' +
    apps.map(app => `<option value="${escAttr(app)}">${esc(app)}</option>`).join('');
  if (apps.includes(current)) select.value = current;
}

// Today
// Who used how much today: one card per Windows account (multi-user PCs only). Clicking a card shows just that account.
async function loadTodayAccounts() {
  const box = document.getElementById('today-accounts');
  if (!box || !isMultiUser()) return;
  try {
    const summaries = await api('/api/usage/accounts/today');
    box.replaceChildren();
    accountChoices.forEach(account => {
      const s = summaries.find(x => x.userSid === account.sid);
      const card = document.createElement('button');
      card.type = 'button';
      card.className = 'account-card';
      card.setAttribute('aria-pressed', String(viewSid === account.sid));
      card.title = t('Show only this account');
      const name = document.createElement('div');
      name.className = 'name';
      name.append(accountAvatar(account.name), account.name);
      const total = document.createElement('div');
      total.className = 'total';
      total.textContent = formatDuration(s?.totalSeconds || 0);
      const sub = document.createElement('div');
      sub.className = 'sub';
      sub.textContent = s ? t('Most used: {app} ({time})', { app: s.topApp, time: formatDuration(s.topAppSeconds) }) : t('No activity yet today');
      card.append(name, total, sub);
      card.addEventListener('click', () => setViewAccount(viewSid === account.sid ? '' : account.sid));
      box.appendChild(card);
    });
  } catch (e) { log(e); }
}

async function loadToday() {
  try {
    const [usage, groupUsage] = await Promise.all([
      api('/api/usage/today' + viewQuery()),
      api('/api/usage/groups/today'),
      loadTodayAccounts()
    ]);
    renderTodayChart(usage);
    const breakdown = document.getElementById('today-breakdown').checked;
    renderUsageTable('today-table', usage, false, breakdown);
    updateBreakdownNote('today-breakdown-note', usage, breakdown);
    renderGroupUsageTable('today-groups-table', groupUsage, false);
  } catch (e) { log(e); }
}

document.getElementById('today-breakdown').addEventListener('change', loadToday);

function renderTodayChart(usage) {
  const ctx = document.getElementById('today-chart').getContext('2d');
  if (todayChart) todayChart.destroy();
  const labels = usage.map(u => u.appName);
  const breakdown = document.getElementById('today-breakdown').checked;
  const colors = ['#f0a45d', '#69a7a0', '#cf766d', '#8caf72', '#a887b8', '#d2bc68', '#c08a62', '#7893ad'];
  const hasLegacy = usage.some(u => u.unclassifiedSeconds > 0);
  const datasets = breakdown
    ? [
        {
          label: t('Foreground'),
          data: usage.map(u => +(u.foregroundSeconds / 60).toFixed(1)),
          backgroundColor: '#f0a45d',
          borderRadius: 4
        },
        {
          label: t('Background'),
          data: usage.map(u => +(u.backgroundSeconds / 60).toFixed(1)),
          backgroundColor: '#75a99b',
          borderRadius: 4
        },
        ...(hasLegacy ? [{
          label: t('Legacy / unclassified'),
          data: usage.map(u => +(u.unclassifiedSeconds / 60).toFixed(1)),
          backgroundColor: '#777',
          borderRadius: 4
        }] : [])
      ]
    : [{
        label: t('Minutes'),
        data: usage.map(u => +(u.totalSeconds / 60).toFixed(1)),
        backgroundColor: labels.map((_, i) => colors[i % colors.length]),
        borderRadius: 6
      }];
  todayChart = new Chart(ctx, {
    type: 'bar',
    data: {
      labels,
      datasets
    },
    options: {
      responsive: true,
      maintainAspectRatio: false,
      animation: { duration: 700, easing: 'easeOutQuart' },
      plugins: { legend: { display: breakdown, labels: { color: '#7f8b85' } } },
      scales: {
        y: { stacked: breakdown, beginAtZero: true, ticks: { color: '#7f8b85' }, grid: { color: '#2b3531' } },
        x: { stacked: breakdown, ticks: { color: '#7f8b85' }, grid: { display: false } }
      }
    }
  });
}

// History
document.querySelectorAll('.history-range button').forEach(btn => {
  btn.addEventListener('click', () => {
    document.querySelectorAll('.history-range button').forEach(b => b.classList.remove('active'));
    btn.classList.add('active');
    currentDays = parseInt(btn.dataset.days);
    historyRange = { mode: 'days', days: currentDays, from: '', to: '' };
    loadHistory(currentDays);
  });
});

document.getElementById('history-apply').addEventListener('click', () => {
  const from = document.getElementById('history-from').value;
  const to = document.getElementById('history-to').value;
  if (!from || !to) {
    alert(t('Pick both start and end dates.'));
    return;
  }
  document.querySelectorAll('.history-range button').forEach(b => b.classList.remove('active'));
  historyRange = { mode: 'custom', days: currentDays, from, to };
  loadHistory(currentDays);
});

document.getElementById('history-app-filter').addEventListener('change', renderHistoryDashboard);
document.getElementById('history-day-filter').addEventListener('change', renderHistoryDashboard);
document.getElementById('history-chart-mode').addEventListener('change', renderHistoryDashboard);
document.getElementById('history-breakdown').addEventListener('change', renderHistoryDashboard);

document.getElementById('history-clear').addEventListener('click', async () => {
  if (!confirm(t('Clear all usage history? Limits, schedules, app mappings, and settings will stay.'))) return;
  try {
    await api('/api/usage/history', { method: 'DELETE' });
    loadHistory(currentDays);
    loadLiveToday();
  } catch (e) {
    log(e);
    alert(t('Failed to clear usage history.'));
  }
});

async function loadHistory(days) {
  try {
    const range = historyRange.mode === 'custom'
      ? `from=${encodeURIComponent(historyRange.from)}&to=${encodeURIComponent(historyRange.to)}`
      : `days=${days}`;
    const url = `/api/usage/history?${range}` + (viewSid ? `&sid=${encodeURIComponent(viewSid)}` : '');
    const groupUrl = historyRange.mode === 'custom'
      ? `/api/usage/groups/history?from=${encodeURIComponent(historyRange.from)}&to=${encodeURIComponent(historyRange.to)}`
      : `/api/usage/groups/history?days=${days}`;
    const [appUsage, groupUsage] = await Promise.all([api(url), api(groupUrl)]);
    historyRaw = appUsage
      .map(u => ({ ...u, date: formatDateOnly(u.date) }));
    groupHistoryRaw = groupUsage.map(u => ({ ...u, date: formatDateOnly(u.date) }));
    syncHistoryFilters();
    renderHistoryDashboard();
    loadWeeklyReport();
    loadTimeline();
    loadHistorySites(`/api/usage/sites/history?${range}`);
  } catch (e) { log(e); }
}

async function loadHistorySites(url) {
  const box = document.getElementById('history-sites');
  if (!box) return;
  try {
    const rows = await api(url);
    const totals = new Map();
    rows.forEach(r => totals.set(r.host, (totals.get(r.host) || 0) + r.seconds));
    const top = [...totals.entries()].sort((a, b) => b[1] - a[1]).slice(0, 10);
    const max = top[0]?.[1] || 1;
    box.innerHTML = top.length
      ? top.map(([host, seconds]) => historyBarRow(host.startsWith('(') ? t(host) : host, seconds, max)).join('')
      : `<p>${esc(t('No website time recorded yet. It appears after the browser has been used for a few minutes.'))}</p>`;
  } catch (e) { log(e); }
}

const TIMELINE_COLORS = ['#e8943a', '#4f9da6', '#9b72cf', '#d9576b', '#6fae5a', '#c9a227', '#5b7fd1', '#b8607f'];
function timelineColor(name) {
  let h = 0;
  for (const c of name) h = (h * 31 + c.charCodeAt(0)) >>> 0;
  return TIMELINE_COLORS[h % TIMELINE_COLORS.length];
}

async function loadTimeline() {
  const body = document.getElementById('timeline-body');
  const dateInput = document.getElementById('timeline-date');
  if (!body || !dateInput) return;
  if (!dateInput.value) {
    const now = new Date();
    dateInput.value = `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}-${String(now.getDate()).padStart(2, '0')}`;
  }
  try {
    const rows = await api('/api/activity/day?date=' + encodeURIComponent(dateInput.value));
    const byHour = new Map();
    rows.forEach(r => { if (!byHour.has(r.hour)) byHour.set(r.hour, []); byHour.get(r.hour).push(r); });
    if (!byHour.size) { body.innerHTML = `<p>${esc(t('No activity was recorded for this day.'))}</p>`; return; }
    const hours = [...byHour.keys()].sort((a, b) => a - b);
    body.innerHTML = hours.map(hour => {
      const items = byHour.get(hour);
      const apps = items.filter(i => i.kind === 'app').sort((a, b) => b.seconds - a.seconds);
      const sites = items.filter(i => i.kind === 'site').sort((a, b) => b.seconds - a.seconds);
      const total = apps.reduce((n, i) => n + i.seconds, 0);
      const segments = apps.map(i => `<div class="timeline-seg" title="${esc(i.name + ' - ' + formatDuration(i.seconds))}" style="width:${Math.min(100, i.seconds * 100 / 3600)}%;background:${timelineColor(i.name)}"></div>`).join('');
      const label = apps.slice(0, 3).map(i => `${esc(i.name)} ${esc(formatDuration(i.seconds))}`).join(', ');
      const webLabel = sites.slice(0, 3).map(i => `${esc(i.name.startsWith('(') ? t(i.name) : i.name)} ${esc(formatDuration(i.seconds))}`).join(', ');
      return `<div class="timeline-row">
        <span class="timeline-hour">${String(hour).padStart(2, '0')}:00</span>
        <div class="timeline-track">${segments}</div>
        <span class="timeline-text"><b>${esc(formatDuration(total))}</b> ${label}${webLabel ? `<br><small>${esc(t('Websites'))}: ${webLabel}</small>` : ''}</span>
      </div>`;
    }).join('');
  } catch (e) { log(e); }
}
document.getElementById('timeline-date')?.addEventListener('change', loadTimeline);

async function loadWeeklyReport() {
  const panel = document.getElementById('weekly-report');
  if (!panel) return;
  try {
    const data = await api('/api/report/weekly' + viewQuery());
    const change = data.changePercent == null
      ? t('no usage to compare with')
      : data.changePercent === 0 ? t('same as before') : (data.changePercent > 0 ? '+' : '') + data.changePercent + '%';
    document.getElementById('weekly-summary').textContent =
      t('Total {now} vs {before} ({change})', { now: formatDuration(data.thisWeekSeconds), before: formatDuration(data.lastWeekSeconds), change });
    const max = Math.max(1, ...data.days.map(d => Math.max(d.thisWeekSeconds, d.lastWeekSeconds)));
    const dayName = iso => new Date(iso + 'T12:00:00').toLocaleDateString(undefined, { weekday: 'short' });
    document.getElementById('weekly-days').innerHTML = data.days.map(d =>
      `<div class="weekly-day" title="${escAttr(d.date)}">
         <span class="weekly-label">${esc(dayName(d.date))}</span>
         <div class="weekly-bars">
           <div class="weekly-bar now" style="width:${Math.round(d.thisWeekSeconds * 100 / max)}%"></div>
           <div class="weekly-bar before" style="width:${Math.round(d.lastWeekSeconds * 100 / max)}%"></div>
         </div>
         <span class="weekly-value">${esc(formatDuration(d.thisWeekSeconds))} <small>${esc(formatDuration(d.lastWeekSeconds))}</small></span>
       </div>`).join('') +
      `<div class="weekly-legend"><span class="now"></span>${esc(t('This week'))} <span class="before"></span>${esc(t('Last week'))}</div>`;
    document.getElementById('weekly-apps').innerHTML = data.apps.length
      ? `<table><thead><tr><th>${esc(t('App'))}</th><th>${esc(t('This week'))}</th><th>${esc(t('Last week'))}</th><th>${esc(t('Change'))}</th></tr></thead><tbody>` +
        data.apps.map(a => {
          const pct = a.lastWeekSeconds > 0 ? Math.round((a.thisWeekSeconds - a.lastWeekSeconds) * 100 / a.lastWeekSeconds) : null;
          return `<tr><td>${esc(a.app)}</td><td>${esc(formatDuration(a.thisWeekSeconds))}</td><td>${esc(formatDuration(a.lastWeekSeconds))}</td><td>${pct == null ? esc(t('new')) : (pct > 0 ? '+' : '') + pct + '%'}</td></tr>`;
        }).join('') + '</tbody></table>'
      : `<p>${esc(t('No tracked usage in this period.'))}</p>`;
  } catch (e) { log(e); }
}

function formatDateOnly(value) {
  if (!value) return '-';
  return String(value).split('T')[0];
}

function syncHistoryFilters() {
  const appSelect = document.getElementById('history-app-filter');
  const daySelect = document.getElementById('history-day-filter');
  const currentApp = appSelect.value;
  const currentDay = daySelect.value;
  const apps = [...new Set(historyRaw.map(u => u.appName))].sort();
  const days = [...new Set([...historyRaw.map(u => u.date), ...groupHistoryRaw.map(u => u.date)])].sort().reverse();

  appSelect.innerHTML = `<option value="">${t('All apps')}</option>` +
    apps.map(app => `<option value="${escAttr(app)}">${esc(app)}</option>`).join('');
  daySelect.innerHTML = `<option value="">${t('All days')}</option>` +
    days.map(day => `<option value="${escAttr(day)}">${esc(day)}</option>`).join('');

  if (apps.includes(currentApp)) appSelect.value = currentApp;
  if (days.includes(currentDay)) daySelect.value = currentDay;
}

function renderHistoryDashboard() {
  const app = document.getElementById('history-app-filter').value;
  const day = document.getElementById('history-day-filter').value;
  historyFiltered = historyRaw.filter(u =>
    (!app || u.appName === app) &&
    (!day || u.date === day));

  const breakdown = document.getElementById('history-breakdown').checked;
  document.getElementById('history-chart-mode').disabled = breakdown;

  renderHistoryStats(historyFiltered);
  renderHistoryTopApps(historyFiltered);
  renderHistoryDayDetail(historyRaw, day);
  renderHistoryChart(historyFiltered);
  renderUsageTable('history-table', historyFiltered, true, breakdown);
  updateBreakdownNote('history-breakdown-note', historyFiltered, breakdown);
  renderGroupUsageTable('history-groups-table', groupHistoryRaw.filter(item => !day || item.date === day), true);
}

function renderGroupUsageTable(id, usage, includeDate) {
  const props = includeDate ? ['date', 'groupName', 'durationFormatted'] : ['groupName', 'durationFormatted'];
  const headers = includeDate ? [t('Date'), t('Group'), t('Shared Total')] : [t('Group'), t('Shared Total')];
  renderTable(id, usage, props, headers);
}

function renderUsageTable(id, usage, includeDate, breakdown) {
  const props = includeDate ? ['date', 'appName'] : ['appName'];
  const headers = includeDate ? [t('Date'), t('App')] : [t('App')];
  if (breakdown) {
    props.push('foregroundDurationFormatted', 'backgroundDurationFormatted');
    headers.push(t('Foreground'), t('Background'));
    if (usage.some(u => u.unclassifiedSeconds > 0)) {
      props.push('unclassifiedDurationFormatted');
      headers.push(t('Legacy'));
    }
  }
  props.push('durationFormatted');
  headers.push(t('Total'));
  renderTable(id, usage, props, headers);
}

function updateBreakdownNote(id, usage, breakdown) {
  const note = document.getElementById(id);
  const hasLegacy = breakdown && usage.some(u => u.unclassifiedSeconds > 0);
  note.classList.toggle('hidden', !hasLegacy);
  note.textContent = hasLegacy
    ? t('Legacy time was recorded before foreground/background breakdown tracking and cannot be classified.')
    : '';
}

function renderHistoryStats(usage) {
  const totalSeconds = usage.reduce((sum, u) => sum + u.totalSeconds, 0);
  const activeDays = new Set(usage.map(u => u.date)).size;
  const apps = new Set(usage.map(u => u.appName)).size;
  const byApp = groupSeconds(usage, 'appName');
  const top = Object.entries(byApp).sort((a, b) => b[1] - a[1])[0];
  const dailyAvg = activeDays ? Math.round(totalSeconds / activeDays) : 0;
  document.getElementById('history-stats').innerHTML = [
    statCard(t('Total Time'), formatDuration(totalSeconds), `${usage.length} ${t('records')}`),
    statCard(t('Daily Avg'), formatDuration(dailyAvg), `${activeDays || 0} ${t('active days')}`),
    statCard(t('Top App'), top ? esc(top[0]) : '-', top ? formatDuration(top[1]) : t('No usage')),
    statCard(t('Apps'), apps.toString(), t('in current filter'))
  ].join('');
}

function statCard(label, value, sub) {
  return `<div class="stat-card"><div class="label">${esc(label)}</div><div class="value">${value}</div><div class="sub">${esc(sub)}</div></div>`;
}

function renderHistoryTopApps(usage) {
  const byApp = groupSeconds(usage, 'appName');
  const rows = Object.entries(byApp).sort((a, b) => b[1] - a[1]).slice(0, 8);
  const max = rows[0]?.[1] || 1;
  document.getElementById('history-top-apps').innerHTML = rows.length
    ? rows.map(([name, seconds]) => historyBarRow(name, seconds, max)).join('')
    : `<p>${t('No usage for this filter.')}</p>`;
}

function renderHistoryDayDetail(allUsage, selectedDay) {
  const day = selectedDay || [...new Set(allUsage.map(u => u.date))].sort().reverse()[0];
  const rows = allUsage
    .filter(u => u.date === day)
    .sort((a, b) => b.totalSeconds - a.totalSeconds);
  const max = rows[0]?.totalSeconds || 1;
  document.getElementById('history-day-detail').innerHTML = rows.length
    ? `<p style="margin-top:0;color:#888">${esc(day)}</p>` + rows.slice(0, 8).map(u => historyBarRow(u.appName, u.totalSeconds, max)).join('')
    : `<p>${t('No day selected.')}</p>`;
}

function historyBarRow(name, seconds, max) {
  const pct = Math.max(2, Math.round((seconds / max) * 100));
  return `<div class="history-row">
    <div class="name">${esc(name)}</div>
    <div class="time">${formatDuration(seconds)}</div>
    <div class="bar-track"><div class="bar-fill" style="width:${pct}%"></div></div>
  </div>`;
}

function groupSeconds(usage, key) {
  return usage.reduce((acc, item) => {
    acc[item[key]] = (acc[item[key]] || 0) + item.totalSeconds;
    return acc;
  }, {});
}

function formatDuration(totalSeconds) {
  const seconds = Math.max(0, Math.round(totalSeconds || 0));
  const hours = Math.floor(seconds / 3600);
  const minutes = Math.floor((seconds % 3600) / 60);
  if (hours > 0) return `${hours}h ${minutes}m`;
  return `${minutes}m`;
}

function renderHistoryChart(usage) {
  const ctx = document.getElementById('history-chart').getContext('2d');
  if (historyChart) historyChart.destroy();
  const mode = document.getElementById('history-chart-mode').value;
  const breakdown = document.getElementById('history-breakdown').checked;
  const byDate = {};
  usage.forEach(u => {
    if (!byDate[u.date]) byDate[u.date] = {};
    byDate[u.date][u.appName] = (byDate[u.date][u.appName] || 0) + u.totalSeconds / 60;
  });
  const dates = Object.keys(byDate).sort();
  const apps = [...new Set(usage.map(u => u.appName))];
  const colors = ['#f0a45d', '#69a7a0', '#cf766d', '#8caf72', '#a887b8', '#d2bc68', '#c08a62', '#7893ad'];
  const hasLegacy = usage.some(u => u.unclassifiedSeconds > 0);
  const sourceByDate = {};
  usage.forEach(u => {
    if (!sourceByDate[u.date]) sourceByDate[u.date] = { foreground: 0, background: 0, legacy: 0 };
    sourceByDate[u.date].foreground += u.foregroundSeconds / 60;
    sourceByDate[u.date].background += u.backgroundSeconds / 60;
    sourceByDate[u.date].legacy += u.unclassifiedSeconds / 60;
  });
  const datasets = breakdown
    ? [
        { label: t('Foreground'), data: dates.map(d => sourceByDate[d]?.foreground || 0), backgroundColor: '#f0a45d', borderRadius: 3 },
        { label: t('Background'), data: dates.map(d => sourceByDate[d]?.background || 0), backgroundColor: '#75a99b', borderRadius: 3 },
        ...(hasLegacy ? [{ label: t('Legacy / unclassified'), data: dates.map(d => sourceByDate[d]?.legacy || 0), backgroundColor: '#777', borderRadius: 3 }] : [])
      ]
    : mode === 'total'
    ? [{
        label: 'Total minutes',
        data: dates.map(d => Object.values(byDate[d]).reduce((sum, v) => sum + v, 0)),
        backgroundColor: '#f0a45d',
        borderRadius: 4
      }]
    : apps.map((app, i) => ({
    label: app,
    data: dates.map(d => byDate[d][app] || 0),
    backgroundColor: colors[i % colors.length],
    borderRadius: 3
  }));
  historyChart = new Chart(ctx, {
    type: 'bar',
    data: { labels: dates, datasets },
    options: {
      responsive: true,
      maintainAspectRatio: false,
      animation: { duration: 700, easing: 'easeOutQuart' },
      plugins: { legend: { labels: { color: '#7f8b85' } } },
      scales: {
        x: { stacked: breakdown || mode !== 'total', ticks: { color: '#7f8b85' }, grid: { display: false } },
        y: { stacked: breakdown || mode !== 'total', beginAtZero: true, ticks: { color: '#7f8b85' }, grid: { color: '#2b3531' }, title: { display: true, text: t('Minutes'), color: '#7f8b85' } }
      }
    }
  });
}

// Limits
// ---- Windows accounts, for groups, schedule rules and website rules that apply to one account
let accountChoices = [];

async function loadAccountChoices() {
  try {
    const st = await api('/api/screen-time');
    const accounts = (st.accounts || []).filter(a => a.eligible);
    // Only redraw the account bar when the list changed.
    const changed = accounts.map(a => a.sid + a.name).join('|') !== accountChoices.map(a => a.sid + a.name).join('|');
    accountChoices = accounts;
    if (changed || !document.getElementById('account-chips').childElementCount) applyMultiUserMode();
  } catch { /* keep the last list; the service may be briefly unavailable */ }
  return accountChoices;
}

function accountLabel(sid) {
  return sid ? (accountChoices.find(a => a.sid === sid)?.name || t('Unknown account')) : t('Everyone');
}

function fillAccountSelect(select, value) {
  if (!select) return;
  const chosen = value ?? select.value;
  select.replaceChildren();
  const all = document.createElement('option');
  all.value = '';
  all.textContent = t('Everyone');
  select.appendChild(all);
  accountChoices.forEach(a => {
    const o = document.createElement('option');
    o.value = a.sid;
    o.textContent = a.name;
    select.appendChild(o);
  });
  select.value = accountChoices.some(a => a.sid === chosen) ? chosen : '';
}

async function loadLimits() {
  try {
    const [limits, known, today, mappings, bonuses, groups] = await Promise.all([
      api('/api/limits'),
      api('/api/apps'),
      api('/api/usage/today' + viewQuery()),
      api('/api/mappings'),
      api('/api/bonus/today' + viewQuery()),
      api('/api/limit-groups'),
      loadAccountChoices()
    ]);
    fillAccountSelect(document.getElementById('group-account'), editingGroup?.userSid);
    if (!editingGroup) followViewAccount(document.getElementById('group-account'));
    renderLimitGroups(groups, known, limits);
    loadAppCategories();
    const table = document.getElementById('limits-table');
    if (!Array.isArray(mappings)) {
      table.innerHTML = `<p style="color:#ff4444;text-align:center">${t('Failed to load app mappings')}</p>`;
      return;
    }
    const mappingByProcess = new Map(mappings.map(m => [m.processName.toLowerCase(), m]));
    const rows = Object.entries(known)
      .map(([processName, appName]) => ({
        processName,
        appName,
        policy: mappingByProcess.get(processName.toLowerCase())
      }));
    const appsWithProcesses = new Set(rows.map(row => row.appName.toLowerCase()));
    limits.forEach(limit => {
      if (!appsWithProcesses.has(limit.appName.toLowerCase()))
        rows.push({ processName: '', appName: limit.appName, policy: null });
    });
    rows.sort((a, b) => a.appName.localeCompare(b.appName) || a.processName.localeCompare(b.processName));

    let html = `<table><thead><tr><th>${t('App')}</th><th>${t('Process')}</th><th title="${t("The shared limit group this app belongs to, if any.")}">${t('Group')}</th><th title="${t("Count time while the app runs behind other windows, not only when it is in front. Useful for chat and voice apps.")}">${t('Background')}</th><th title="${t("Ignore chat or voice overlays that appear on top of a game, so the game keeps being counted.")}">${t('Filter overlays')}</th><th title="${t("Maximum minutes per day, including any bonus time.")}">${t('Daily Max')}</th><th title="${t("Minutes used so far today.")}">${t('Today Used')}</th><th>${t('Status')}</th><th>${t('Actions')}</th></tr></thead><tbody>`;
    for (const row of rows) {
      const app = row.appName;
      const procName = row.processName;
      const limit = limits.find(l => l.appName === app);
      const usage = today.find(u => u.appName === app);
      const bonus = bonuses.find(b => b.appName === app)?.bonusMinutes || 0;
      const used = usage ? usedSeconds(usage) : 0;
      const max = limit ? (limit.dailyMaxMinutes + bonus) * 60 : 0;
      const pct = max > 0 ? Math.round((used / max) * 100) : 0;
      const exceeded = max > 0 && used >= max;
      const enabled = limit ? limit.enabled : false;
      const group = groups.find(g => g.appNames.some(name => name.toLowerCase() === app.toLowerCase()));
      html += `<tr data-tracking-row data-app="${escAttr(app)}">
        <td><strong>${esc(app)}</strong></td>
        <td style="font-size:11px;color:#666;max-width:250px;word-break:break-all">${esc(procName) || '-'}</td>
        <td>${group ? `<span style="color:#f0a45d">${esc(group.name)}</span>` : '-'}</td>
        <td>${procName ? `<input class="tracking-policy" type="checkbox" title="${t("Count this app's time even when it is not in front.")}" data-kind="background" data-process="${escAttr(procName)}" data-app="${escAttr(app)}" style="width:auto" ${row.policy?.countInBackground ? 'checked' : ''}>` : '-'}</td>
        <td>${procName ? `<input class="tracking-policy" type="checkbox" title="${t("Ignore overlay windows so they do not interrupt counting.")}" data-kind="overlay" data-process="${escAttr(procName)}" data-app="${escAttr(app)}" style="width:auto" ${row.policy?.ignoreOverlayFocus ? 'checked' : ''}>` : '-'}</td>
        <td>${limit ? limit.dailyMaxMinutes + ' min' + (bonus ? ` <span style="color:#ffcc66">(+${bonus})</span>` : '') : `<span style="color:#666">${t('No limit')}</span>`}</td>
        <td data-limit-today>${usage ? esc(usage.durationFormatted) : '0m'}</td>
        <td data-limit-status>${enabled ? (exceeded ? `<span style="color:#ff4444">${t('Exceeded')}</span>` : (pct > 80 ? '<span style="color:#ff8800">' + pct + '%</span>' : '<span style="color:#44bb44">' + pct + '%</span>')) : `<span style="color:#666">${t('Disabled')}</span>`}</td>
        <td class="actions">
          ${limit ? `<button title="${t("Change this limit.")}" onclick="editLimit('${escAttr(app)}')">${t('Edit')}</button>` : ''}
          ${limit ? `<button class="btn-secondary" title="${t("Give this app 15 more minutes today.")}" onclick="grantBonus('${escAttr(app)}',15)">+15m</button><button class="btn-secondary" title="${t("Give this app 30 more minutes today.")}" onclick="grantBonus('${escAttr(app)}',30)">+30m</button>` : ''}
          ${limit ? `<button class="btn-danger" title="${t("Remove this limit. The app is still tracked.")}" onclick="deleteLimit('${escAttr(app)}')">${t('Remove')}</button>` : `<button title="${t("Add a daily limit for this app.")}" onclick="addLimit('${escAttr(app)}')">${t('Add')}</button>`}
          ${procName ? `<button class="btn-danger" onclick="forgetApp('${escAttr(app)}','${escAttr(procName)}')" title="${t('Delete mapping & all data')}" style="background:#882222">&times; ${t('Forget')}</button>` : ''}
        </td>
      </tr>`;
    }
    html += '</tbody></table>';
    table.innerHTML = html;
    table.querySelectorAll('.tracking-policy').forEach(checkbox =>
      checkbox.addEventListener('change', saveTrackingPolicy));
  } catch (e) { log(e); }
}

async function refreshVisibleLimitUsage() {
  if (document.hidden || getActiveViewName() !== 'limits') return;
  const table = document.getElementById('limits-table');
  if (!table || !table.querySelector('[data-limit-today]')) return;

  try {
    const [limits, today, bonuses, groups] = await Promise.all([
      api('/api/limits'),
      api('/api/usage/today' + viewQuery()),
      api('/api/bonus/today' + viewQuery()),
      api('/api/limit-groups')
    ]);
    const limitsByApp = new Map(limits.map(limit => [limit.appName.toLowerCase(), limit]));
    const usageByApp = new Map(today.map(usage => [usage.appName.toLowerCase(), usage]));
    const bonusByApp = new Map(bonuses.map(bonus => [bonus.appName.toLowerCase(), bonus.bonusMinutes || 0]));

    table.querySelectorAll('[data-tracking-row][data-app]').forEach(row => {
      const app = row.dataset.app || '';
      const key = app.toLowerCase();
      const limit = limitsByApp.get(key);
      const usage = usageByApp.get(key);
      const bonus = bonusByApp.get(key) || 0;
      const used = usage ? usedSeconds(usage) : 0;
      const max = limit ? (limit.dailyMaxMinutes + bonus) * 60 : 0;
      const pct = max > 0 ? Math.round((used / max) * 100) : 0;
      const exceeded = max > 0 && used >= max;
      const enabled = limit ? limit.enabled : false;
      const todayCell = row.querySelector('[data-limit-today]');
      const statusCell = row.querySelector('[data-limit-status]');
      if (todayCell) todayCell.textContent = usage ? usage.durationFormatted : '0m';
      if (statusCell) {
        statusCell.innerHTML = enabled
          ? exceeded
            ? `<span style="color:#ff4444">${t('Exceeded')}</span>`
            : pct > 80
              ? `<span style="color:#ff8800">${pct}%</span>`
              : `<span style="color:#44bb44">${pct}%</span>`
          : `<span style="color:#666">${t('Disabled')}</span>`;
      }
    });

    const groupsById = new Map(groups.map(group => [String(group.id), group]));
    document.querySelectorAll('#limit-groups-table [data-group-id]').forEach(row => {
      const group = groupsById.get(row.dataset.groupId || '');
      if (!group) return;
      const max = group.dailyMaxMinutes * 60;
      const pct = max ? Math.round(group.todaySeconds / max * 100) : 0;
      const exceeded = group.enabled && group.todaySeconds >= max;
      const todayCell = row.querySelector('[data-group-today]');
      const statusCell = row.querySelector('[data-group-status]');
      if (todayCell) todayCell.textContent = formatDuration(group.todaySeconds);
      if (statusCell) {
        statusCell.innerHTML = group.enabled
          ? exceeded
            ? `<span style="color:#ff4444">${t('Exceeded')}</span>`
            : `<span style="color:${pct > 80 ? '#ff8800' : '#44bb44'}">${pct}%</span>`
          : `<span style="color:#666">${t('Disabled')}</span>`;
      }
    });
  } catch (e) {
    log(e);
  }
}

function renderLimitGroups(groups, known, limits) {
  currentLimitGroups = groups;
  currentGroupApps = [...new Set([
    ...Object.values(known),
    ...limits.map(limit => limit.appName)
  ])].sort((a, b) => a.localeCompare(b));

  const table = document.getElementById('limit-groups-table');
  if (!groups.length) {
    table.innerHTML = `<p style="color:#888;text-align:center;padding:12px">${t('No shared limit groups configured.')}</p>`;
  } else {
    let html = `<table><thead><tr><th>${t('Group')}</th><th>${t('Apps')}</th><th title="${t("Maximum minutes per day, including any bonus time.")}">${t('Daily Max')}</th><th title="${t("Minutes used so far today.")}">${t('Today Used')}</th><th>${t('Status')}</th><th>${t('Actions')}</th></tr></thead><tbody>`;
    groups.forEach(group => {
      const max = group.dailyMaxMinutes * 60;
      const pct = max ? Math.round(group.todaySeconds / max * 100) : 0;
      const exceeded = group.enabled && group.todaySeconds >= max;
      html += `<tr data-group-id="${group.id}">
        <td><strong>${esc(group.name)}</strong>${group.userSid ? `<br><small>${t('Only {name}', { name: esc(accountLabel(group.userSid)) })}</small>` : ''}</td>
        <td>${[...group.appNames.map(esc), ...(group.category ? [`<em>${esc(categoryLabel(group.category, true))}</em>`] : [])].join(', ')}</td>
        <td>${group.dailyMaxMinutes} ${t('min')}</td>
        <td data-group-today>${formatDuration(group.todaySeconds)}</td>
        <td data-group-status>${group.enabled ? (exceeded ? `<span style="color:#ff4444">${t('Exceeded')}</span>` : `<span style="color:${pct > 80 ? '#ff8800' : '#44bb44'}">${pct}%</span>`) : `<span style="color:#666">${t('Disabled')}</span>`}</td>
        <td class="actions"><button title="${t("Edit this group.")}" onclick="editLimitGroup(${group.id})">${t('Edit')}</button><button class="btn-danger" title="${t("Delete this group.")}" onclick="deleteLimitGroup(${group.id})">${t('Remove')}</button></td>
      </tr>`;
    });
    table.innerHTML = html + '</tbody></table>';
  }

  const selected = editingGroup?.appNames || [];
  document.getElementById('group-members').innerHTML = currentGroupApps.length
    ? currentGroupApps.map(app => `<label class="group-member"><input type="checkbox" value="${escAttr(app)}" ${selected.some(name => name.toLowerCase() === app.toLowerCase()) ? 'checked' : ''}> ${esc(app)}</label>`).join('')
    : `<p>${t('Add tracked apps before creating a group.')}</p>`;
}

function editLimitGroup(id) {
  editingGroup = currentLimitGroups.find(group => group.id === id) || null;
  if (!editingGroup) return;
  document.getElementById('group-name').value = editingGroup.name;
  document.getElementById('group-minutes').value = editingGroup.dailyMaxMinutes;
  document.getElementById('group-enabled').checked = editingGroup.enabled;
  document.getElementById('group-category').value = editingGroup.category || '';
  fillAccountSelect(document.getElementById('group-account'), editingGroup.userSid || '');
  document.getElementById('group-cancel').classList.remove('hidden');
  renderLimitGroups(currentLimitGroups, Object.fromEntries(currentGroupApps.map((app, i) => [i, app])), []);
}

function resetLimitGroupForm() {
  editingGroup = null;
  document.getElementById('group-name').value = '';
  document.getElementById('group-minutes').value = 180;
  document.getElementById('group-enabled').checked = true;
  document.getElementById('group-account').value = '';
  document.getElementById('group-category').value = '';
  document.getElementById('group-cancel').classList.add('hidden');
  renderLimitGroups(currentLimitGroups, Object.fromEntries(currentGroupApps.map((app, i) => [i, app])), []);
}

document.getElementById('group-save').addEventListener('click', async () => {
  const name = document.getElementById('group-name').value.trim();
  const dailyMaxMinutes = parseInt(document.getElementById('group-minutes').value);
  const appNames = [...document.querySelectorAll('#group-members input:checked')].map(input => input.value);
  const category = document.getElementById('group-category').value;
  if (!name || !dailyMaxMinutes || (!appNames.length && !category)) {
    alert(t('Enter a group name, daily limit, and select at least one app or a category.'));
    return;
  }
  try {
    await api('/api/limit-groups', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ id: editingGroup?.id || 0, name, dailyMaxMinutes, enabled: document.getElementById('group-enabled').checked, appNames, userSid: document.getElementById('group-account').value, category })
    });
    resetLimitGroupForm();
    loadLimits();
  } catch (e) { log(e); alert(e.message); }
});

document.getElementById('group-cancel').addEventListener('click', resetLimitGroupForm);

function categoryLabel(category, all) {
  const names = { games: 'Games', social: 'Social apps', video: 'Video apps', browsers: 'Browsers', school: 'School apps', none: 'No category' };
  const label = t(names[category] || category);
  return all ? t('+ all {category}', { category: label }) : label;
}

// Each app's category: DeviceMon's guess, or the parent's choice from the dropdown (saved at once).
async function loadAppCategories() {
  const box = document.getElementById('app-categories-table');
  try {
    const data = await api('/api/app-categories');
    if (!data.apps.length) { box.innerHTML = `<p style="color:#888;text-align:center;padding:12px">${t('No apps seen yet.')}</p>`; return; }
    let html = `<table><thead><tr><th>${t('App')}</th><th>${t('Guess')}</th><th>${t('Category')}</th></tr></thead><tbody>`;
    data.apps.forEach(item => {
      const options = ['auto', ...data.categories, 'none'].map(value =>
        `<option value="${value}" ${(item.chosen || 'auto') === value ? 'selected' : ''}>${value === 'auto' ? t('Use the guess') : esc(categoryLabel(value))}</option>`).join('');
      html += `<tr><td><strong>${esc(item.app)}</strong></td><td>${item.guess ? esc(categoryLabel(item.guess)) : '-'}</td>
        <td><select class="app-category" data-app="${escAttr(item.app)}" title="${t('The category this app counts in.')}">${options}</select></td></tr>`;
    });
    box.innerHTML = html + '</tbody></table>';
    box.querySelectorAll('.app-category').forEach(select => select.addEventListener('change', async () => {
      try {
        await api('/api/app-categories', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ app: select.dataset.app, category: select.value }) });
      } catch (e) { log(e); alert(e.message); loadAppCategories(); }
    }));
  } catch (e) { log(e); }
}

async function deleteLimitGroup(id) {
  const group = currentLimitGroups.find(item => item.id === id);
  if (!group || !confirm(t('Remove shared limit group {group}?', { group: group.name }))) return;
  await api(`/api/limit-groups/${id}`, { method: 'DELETE' });
  resetLimitGroupForm();
  loadLimits();
}

async function saveTrackingPolicy(event) {
  const checkbox = event.currentTarget;
  const row = checkbox.closest('[data-tracking-row]');
  const background = row.querySelector('[data-kind="background"]');
  const overlay = row.querySelector('[data-kind="overlay"]');
  const previous = !checkbox.checked;
  background.disabled = true;
  overlay.disabled = true;
  try {
    await api('/api/apps', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        processName: checkbox.dataset.process,
        appName: checkbox.dataset.app,
        countInBackground: background.checked,
        ignoreOverlayFocus: overlay.checked
      })
    });
  } catch (e) {
    checkbox.checked = previous;
    log(e);
    alert(t('Failed to update tracking settings.'));
  } finally {
    background.disabled = false;
    overlay.disabled = false;
  }
}

async function grantBonus(appName, minutes) {
  try {
    await api('/api/bonus', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ appName, minutes, userSid: viewSid })
    });
    loadLimits();
    loadLiveToday();
    loadToday();
  } catch (e) {
    log(e);
    alert(t('Failed to grant bonus time.'));
  }
}

function editLimit(appName) {
  document.getElementById('limit-app').value = appName;
  document.getElementById('limit-cancel').classList.remove('hidden');
  editingLimit = appName;
  api('/api/limits').then(limits => {
    const limit = limits.find(l => l.appName === appName);
    if (limit) document.getElementById('limit-minutes').value = limit.dailyMaxMinutes;
  });
  // Populate process name from the app mapping
  Promise.all([api('/api/mappings'), api('/api/apps')]).then(([mappings, known]) => {
    const m = mappings.find(x => x.appName === appName);
    document.getElementById('limit-process').value = m ? m.processName : (Object.keys(known).find(k => known[k] === appName) || '');
  }).catch(() => {});
}

function addLimit(appName) {
  document.getElementById('limit-app').value = appName;
  document.getElementById('limit-process').value = '';
  document.getElementById('limit-minutes').value = 120;
  document.getElementById('limit-cancel').classList.add('hidden');
  editingLimit = null;
}

document.getElementById('limit-save').addEventListener('click', async () => {
  const app = document.getElementById('limit-app').value.trim();
  const proc = document.getElementById('limit-process').value.trim();
  const minutes = parseInt(document.getElementById('limit-minutes').value);
  if (!app || !minutes) return;
  // If process name is provided, register mapping first
  if (proc) {
    const existingMappings = await api('/api/mappings');
    const existing = existingMappings.find(m => m.processName.toLowerCase() === proc.toLowerCase());
    await api('/api/apps', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        processName: proc,
        appName: app,
        countInBackground: !!existing?.countInBackground,
        ignoreOverlayFocus: !!existing?.ignoreOverlayFocus
      })
    });
  }
  await api('/api/limits', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ appName: app, dailyMaxMinutes: minutes, enabled: true }) });
  loadLimits();
  document.getElementById('limit-app').value = '';
  document.getElementById('limit-process').value = '';
  document.getElementById('limit-minutes').value = 120;
  document.getElementById('limit-cancel').classList.add('hidden');
  editingLimit = null;
});

document.getElementById('limit-cancel').addEventListener('click', () => {
  document.getElementById('limit-app').value = '';
  document.getElementById('limit-minutes').value = 120;
  document.getElementById('limit-cancel').classList.add('hidden');
  editingLimit = null;
});

async function deleteLimit(appName) {
  if (!confirm(t('Remove limit for {app}?', { app: appName }))) return;
  await api(`/api/limits/${encodeURIComponent(appName)}`, { method: 'DELETE' });
  loadLimits();
}

async function forgetApp(appName, procName) {
  if (!confirm(t('Remove all mapping & data for "{app}" ({proc})?', { app: appName, proc: procName }))) return;
  try {
    await api(`/api/apps/${encodeURIComponent(procName)}`, { method: 'DELETE' });
    loadLimits();
  } catch (e) {
    log(e);
    alert(t('Failed to forget app.'));
  }
}

// Schedule
async function loadSchedule() {
  try {
    const [rules, known, limits] = await Promise.all([
      api('/api/schedule'),
      api('/api/apps'),
      api('/api/limits'),
      loadAccountChoices()
    ]);
    syncScheduleAppOptions(known, limits);
    fillAccountSelect(document.getElementById('schedule-account'));
    followViewAccount(document.getElementById('schedule-account'));
    const shownRules = viewSid ? rules.filter(r => !r.userSid || r.userSid === viewSid) : rules;
    const scope = document.getElementById('schedule-scope');
    if (scope) scope.textContent = viewSid
      ? t('Showing the rules that apply to {name}: those for this account and those for everyone.', { name: accountLabel(viewSid) })
      : t('Showing every rule. Choose an account above to see only the rules that apply to it.');
    const table = document.getElementById('schedule-table');
    let html = `<table><thead><tr><th>${t('Applies To')}</th><th>${t('Account')}</th><th>${t('Day')}</th><th>${t('Start')}</th><th>${t('End')}</th><th>${t('Enabled')}</th><th>${t('Actions')}</th></tr></thead><tbody>`;
    shownRules.forEach(r => {
      html += `<tr>
        <td>${r.appName ? esc(r.appName) : t('All apps')}</td>
        <td>${esc(accountLabel(r.userSid))}</td>
        <td>${r.dayOfWeek}</td>
        <td>${r.startTime}</td>
        <td>${r.endTime}</td>
        <td><input type="checkbox" title="${t("Turn this rule on or off.")}" ${r.enabled ? 'checked' : ''} onchange="toggleSchedule(${r.id}, this.checked)"></td>
        <td class="actions"><button class="btn-danger" title="${t("Delete this rule.")}" onclick="deleteSchedule(${r.id})">${t('Delete')}</button></td>
      </tr>`;
    });
    if (shownRules.length === 0) html += `<tr><td colspan="7" style="color:#666;text-align:center">${t('No schedule rules configured')}</td></tr>`;
    html += '</tbody></table>';
    table.innerHTML = html;
  } catch (e) { log(e); }
}

function syncScheduleAppOptions(known, limits) {
  const select = document.getElementById('schedule-app');
  const current = select.value;
  const apps = [...new Set([
    ...Object.keys(known).map(k => known[k]),
    ...limits.map(l => l.appName)
  ])].filter(Boolean).sort();

  select.innerHTML = `<option value="">${t('All apps')}</option>` +
    apps.map(app => `<option value="${escAttr(app)}">${esc(app)}</option>`).join('');
  if (apps.includes(current)) select.value = current;
}

async function toggleSchedule(id, enabled) {
  const rules = await api('/api/schedule');
  const rule = rules.find(r => r.id === id);
  if (rule) {
    rule.enabled = enabled;
    await api('/api/schedule', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(rule) });
    loadSchedule();
  }
}

async function deleteSchedule(id) {
  if (!confirm(t('Delete this schedule rule?'))) return;
  await api(`/api/schedule/${id}`, { method: 'DELETE' });
  loadSchedule();
}

document.getElementById('schedule-save').addEventListener('click', async () => {
  const appName = document.getElementById('schedule-app').value;
  const day = document.getElementById('schedule-day').value;
  const start = document.getElementById('schedule-start').value;
  const end = document.getElementById('schedule-end').value;
  if (!day || !start || !end) return;
  const userSid = document.getElementById('schedule-account').value;
  await api('/api/schedule', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ appName, dayOfWeek: day, startTime: start, endTime: end, enabled: true, userSid }) });
  loadSchedule();
});

// Logs
async function loadLogs() {
  try {
    const count = parseInt(document.getElementById('logs-count').value) || 200;
    let lines = await api(`/api/logs?count=${count}`);
    const filter = document.getElementById('logs-filter').value.trim().toLowerCase();
    if (filter) {
      lines = lines.filter(l => l.toLowerCase().includes(filter));
    }
    document.getElementById('logs-stats').textContent = `${lines.length} ${t('events')}`;
    const out = document.getElementById('logs-output');
    out.innerHTML = lines.map(l => {
      let cls = 'log-info';
      if (l.includes('[WARN]')) cls = 'log-warn';
      else if (l.includes('[ERROR]')) cls = 'log-error';
      return `<span class="${cls}">${esc(l)}</span>`;
    }).join('\n');
    const scroller = document.getElementById('logs-container');
    scroller.scrollTop = scroller.scrollHeight;
  } catch (e) { log(e); }
}

document.getElementById('logs-refresh').addEventListener('click', loadLogs);
document.getElementById('logs-count').addEventListener('change', loadLogs);
document.getElementById('logs-filter').addEventListener('input', () => {
  clearTimeout(window._logFilterTimer);
  window._logFilterTimer = setTimeout(loadLogs, 300);
});
document.getElementById('logs-clear').addEventListener('click', async () => {
  if (!confirm(t('Clear event log history file?'))) return;
  try {
    await api('/api/logs', { method: 'DELETE' });
    loadLogs();
  } catch (e) { log(e); }
});

// Settings
const hotkeyKeyOptions = [
  ...'ABCDEFGHIJKLMNOPQRSTUVWXYZ'.split(''),
  ...'0123456789'.split(''),
  ...Array.from({ length: 24 }, (_, i) => `F${i + 1}`),
  'Insert', 'Delete', 'Home', 'End', 'PageUp', 'PageDown', 'Up', 'Down', 'Left', 'Right', 'Space'
];

function initHotkeyKeyOptions() {
  const select = document.getElementById('set-hotkey-key');
  if (!select || select.options.length > 0) return;
  select.innerHTML = hotkeyKeyOptions.map(k => `<option value="${escAttr(k)}">${esc(k)}</option>`).join('');
}

function setHotkeyControls(modifiers, key) {
  const parts = String(modifiers || 'Control+Alt').split('+').map(x => x.trim().toLowerCase());
  document.getElementById('hotkey-ctrl').checked = parts.includes('control') || parts.includes('ctrl');
  document.getElementById('hotkey-alt').checked = parts.includes('alt');
  document.getElementById('hotkey-shift').checked = parts.includes('shift');
  document.getElementById('hotkey-win').checked = parts.includes('win') || parts.includes('windows');
  const normalizedKey = key || 'H';
  const select = document.getElementById('set-hotkey-key');
  if ([...select.options].some(o => o.value.toLowerCase() === normalizedKey.toLowerCase())) {
    select.value = [...select.options].find(o => o.value.toLowerCase() === normalizedKey.toLowerCase()).value;
  }
}

function getHotkeyModifiers() {
  const parts = [];
  if (document.getElementById('hotkey-ctrl').checked) parts.push('Control');
  if (document.getElementById('hotkey-alt').checked) parts.push('Alt');
  if (document.getElementById('hotkey-shift').checked) parts.push('Shift');
  if (document.getElementById('hotkey-win').checked) parts.push('Win');
  return parts.join('+');
}

async function loadSettings() {
  try {
    const s = await api('/api/settings');
    await loadTranslations(s.uiLanguage || localStorage.getItem('uiLanguage') || 'en');
    document.getElementById('set-language').value = uiLanguage;
    applyTranslations();
    document.getElementById('set-kill-delay').value = s.killDelay;
    document.getElementById('set-show-warning').value = s.showWarning.toString();
    document.getElementById('set-warning-msg').value = s.warningMessage || '';
    document.getElementById('set-webhook-url').value = s.webhookUrl || '';
    document.getElementById('set-email-addr').value = s.emailAddress || '';
    document.getElementById('set-email-allowed-sender').value = s.emailAllowedSender || s.emailAddress || '';
    document.getElementById('set-email-device-id').value = s.emailDeviceId || s.hostname || '';
    document.getElementById('set-auto-start').checked = s.autoStart;
    document.getElementById('set-pause-idle').checked = s.pauseTrackingWhenIdle;
    document.getElementById('set-idle-threshold').value = s.idleThresholdMinutes || 10;
    document.getElementById('set-email-breach-notify').checked = s.emailBreachNotifyEnabled ?? s.emailNotifyEnabled;
    document.getElementById('set-email-kill-notify').checked = s.emailKillNotifyEnabled ?? s.emailNotifyEnabled;
    document.getElementById('set-email-start-notify').checked = s.emailStartNotifyEnabled;
    document.getElementById('set-email-control').checked = s.emailControlEnabled;
    document.getElementById('set-summary-enabled').checked = s.summaryEnabled;
    document.getElementById('set-summary-frequency').value = s.summaryFrequency || 'weekly';
    document.getElementById('set-summary-time').value = s.summaryTime || '18:00';
    document.getElementById('set-summary-weekly-day').value = String(s.summaryWeeklyDay ?? 0);
    document.getElementById('set-summary-monthly-day').value = s.summaryMonthlyDay || 1;
    document.getElementById('set-tamper-alerts').checked = s.tamperAlertsEnabled;
    document.getElementById('set-track-websites').checked = s.trackWebsites !== false;
    initHotkeyKeyOptions();
    setHotkeyControls(s.hotKeyModifiers, s.hotKeyKey);
    document.getElementById('current-hotkey').textContent = s.hotKey || `${s.hotKeyModifiers || 'Control+Alt'}+${s.hotKeyKey || 'H'}`;
    const port = window.location.port || '5000';
    const viaHostname = s.hostname ? `http://${esc(s.hostname)}:${port}` : esc(window.location.href);
    const viaIps = s.localIps ? s.localIps.map(ip => `http://${esc(ip)}:${port}`).join('<br>') : viaHostname;
    document.getElementById('access-url').innerHTML = s.remoteDashboardEnabled
      ? `<strong>${t('Computer name:')}</strong> ${viaHostname}<br><strong>${t('IP addresses:')}</strong><br>${viaIps}`
      : t('Remote dashboard is disabled. Use this dashboard on the child PC, or enable remote access in appsettings.json.');
    const tokenNote = document.getElementById('admin-token-note');
    tokenNote.textContent = s.adminPasswordSet
      ? t('Dashboard changes and shutdown require the admin password.')
      : t('Set an admin password to protect dashboard changes and shutdown.');
    loadUpdateStatus();
    loadHealth();
  } catch (e) { log(e); }
}

async function loadUpdateStatus() {
  const el = document.getElementById('update-status');
  if (!el) return;

  try {
    const status = await api('/api/settings/update-status');
    const state = (status.status || 'none').toLowerCase();
    if (state === 'none') {
      el.className = 'update-status';
      el.innerHTML = `<div class="update-status-empty">${t('No update has been recorded yet.')}</div>`;
      return;
    }

    const titleMap = {
      success: t('Last update succeeded'),
      failed: t('Last update failed'),
      running: t('Update is running'),
      starting: t('Update is starting'),
      unknown: t('Update status unknown')
    };
    const title = titleMap[state] || t('Update status');
    const finished = status.finishedAt ? formatDateTime(status.finishedAt) : '';
    const started = status.startedAt ? formatDateTime(status.startedAt) : '';
    const logLines = Array.isArray(status.logTail) ? status.logTail : [];
    const logHtml = logLines.length
      ? `<details><summary>${t('Show update log')}</summary><pre>${esc(logLines.join('\n'))}</pre></details>`
      : '';

    el.className = `update-status update-status-${state}`;
    el.innerHTML = `
      <div class="update-status-title">${esc(title)}</div>
      <div class="update-status-message">${esc(status.message || '')}</div>
      <div class="update-status-meta">
        ${started ? `<span>${t('Started')}: ${esc(started)}</span>` : ''}
        ${finished ? `<span>${t('Finished')}: ${esc(finished)}</span>` : ''}
      </div>
      ${status.source ? `<div class="update-status-source">${t('Source')}: ${esc(status.source)}</div>` : ''}
      ${logHtml}
    `;
  } catch (e) {
    log(e);
    el.className = 'update-status update-status-unknown';
    el.textContent = t('Could not load update status.');
  }
}

function formatDateTime(value) {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return String(value || '');
  return date.toLocaleString();
}

let healthReportText = '';

// Builds the Diagnostics rows: [label, value, level] where level is ok | warn | bad | ''.
// Note: the dashboard hotkey combination is never shown here, only whether it works.
function buildHealthItems(h) {
  const r = h.runtime || {};
  const d = r.diagnostics || {};
  const items = [
    [t('Watchdog'), `${r.watchdog?.installed ? t('Installed') : t('Not installed')} (${translateHealthStatus(r.watchdog?.status)})`,
      r.watchdog?.status === 'Running' ? 'ok' : 'bad'],
    [t('Autostart'), r.autoStart?.enabled ? t('Enabled') : t('Disabled'), ''],
    [t('Dashboard'), `${r.dashboard?.bindAddress || 'unknown'}:${r.dashboard?.port || ''} ${r.dashboard?.remoteEnabled ? t('remote') : t('local')}`, ''],
    [t('Email'), r.email?.configured ? t('Configured') : t('Not configured'), ''],
    [t('Database'), `${r.database?.exists ? t('Found') : t('Missing')} - ${r.database?.path || ''}`, r.database?.exists ? '' : 'bad']
  ];
  if (!d.version) return items;

  items.unshift([t('Version'), 'v' + d.version, '']);
  items.push([t('Running as'), `${d.process?.user || '?'} (${t('session')} ${d.process?.sessionId ?? '?'})` +
    (d.process?.isAdministrator ? ' - ' + t('administrator') : ''), d.process?.isAdministrator ? 'warn' : '']);
  items.push([t('Install folder'), d.install?.protectedFromChild
    ? t('Protected - the child cannot modify the app files')
    : t('Not protected - the child could modify or delete the app files'), d.install?.protectedFromChild ? 'ok' : 'warn']);
  items.push([t('Settings loaded from'), d.config?.source || '?', d.config?.source === 'appsettings.json' ? 'ok' : 'warn']);
  items.push([t('Dashboard hotkey'), d.hotkey?.registered
    ? t('Registered')
    : t('Not working') + (d.hotkey?.problem ? ': ' + d.hotkey.problem : ''), d.hotkey?.registered ? 'ok' : 'bad']);
  const channel = d.updates?.channel === 'system'
    ? t('Remote silent updates (service)')
    : d.updates?.canUpdateFromDashboard ? t('Built-in updater') : t('Not available: protected install without a trusted update source');
  items.push([t('Updates'), channel, d.updates?.canUpdateFromDashboard ? 'ok' : 'warn']);
  const last = d.updates?.lastStatus;
  items.push([t('Last update'), !last || last === 'none' ? t('None recorded')
    : [last, d.updates?.lastFinished ? formatDateTime(d.updates.lastFinished) : '', d.updates?.lastMessage].filter(Boolean).join(' - '),
    last === 'failed' || last === 'unreadable' ? 'bad' : '']);
  items.push([t('PC Time service'), d.screenTime?.working ? t('Working')
    : t('Not running') + ` (${d.screenTime?.service || '?'})`, d.screenTime?.working ? 'ok' : 'warn']);
  items.push([t('Data folder'), `${d.data?.directory || ''} (${t('database')} ${d.data?.databaseKb ?? 0} KB, ${t('log')} ${d.data?.logKb ?? 0} KB)`, '']);
  return items;
}

async function loadHealth() {
  try {
    const h = await api('/api/health');
    const items = buildHealthItems(h);
    healthReportText = `Monitor & Control diagnostics (${h.machine || ''}, ${new Date().toLocaleString()})\n` +
      items.map(([label, value, level]) => `${level ? '[' + level.toUpperCase() + '] ' : ''}${label}: ${value}`).join('\n');
    document.getElementById('health-status').innerHTML = items.map(([label, value, level]) =>
      `<div class="health-item ${level}"><div class="label">${esc(label)}</div><div class="value">${esc(value)}</div></div>`
    ).join('');
  } catch (e) {
    log(e);
    healthReportText = '';
    document.getElementById('health-status').innerHTML =
      `<div class="health-item"><div class="label">${t('Health')}</div><div class="value">${t('Unable to load')}</div></div>`;
  }
}

document.getElementById('settings-health-copy').addEventListener('click', async () => {
  if (!healthReportText) await loadHealth();
  if (!healthReportText) return;
  try {
    await navigator.clipboard.writeText(healthReportText);
  } catch (_) {
    // navigator.clipboard needs a secure context; fall back for LAN (http) access.
    const area = document.createElement('textarea');
    area.value = healthReportText;
    document.body.appendChild(area);
    area.select();
    document.execCommand('copy');
    area.remove();
  }
  const button = document.getElementById('settings-health-copy');
  const original = button.textContent;
  button.textContent = t('Copied');
  setTimeout(() => { button.textContent = original; }, 1500);
});

document.getElementById('settings-health-refresh').addEventListener('click', loadHealth);

document.getElementById('settings-admin-password').addEventListener('click', async () => {
  const el = document.getElementById('admin-password-result');
  const currentPassword = document.getElementById('set-admin-current-pw').value;
  const newPassword = document.getElementById('set-admin-pw').value;
  el.textContent = t('Saving...');
  try {
    await api('/api/auth/password', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ currentPassword, newPassword })
    });
    document.getElementById('set-admin-current-pw').value = '';
    document.getElementById('set-admin-pw').value = '';
    el.style.color = '#44bb44';
    el.textContent = t('Saved');
  } catch (e) {
    el.style.color = '#ff4444';
    el.textContent = e.message || t('Failed');
  }
  setTimeout(() => el.textContent = '', 8000);
});

document.getElementById('settings-logout').addEventListener('click', async () => {
  try {
    await fetch('/api/auth/logout', { method: 'POST' });
  } catch {
  }
  window.location.replace('/login.html');
});

document.getElementById('settings-rotate-token').addEventListener('click', async () => {
  if (!confirm(t('Rotate the dashboard session token? Other open dashboard sessions will need to log in again.'))) return;
  const el = document.getElementById('session-result');
  el.textContent = t('Rotating...');
  try {
    await api('/api/auth/token/rotate', { method: 'POST' });
    el.style.color = '#44bb44';
    el.textContent = t('Token rotated');
  } catch (e) {
    el.style.color = '#ff4444';
    el.textContent = e.message || t('Failed');
  }
  setTimeout(() => el.textContent = '', 8000);
});

document.getElementById('settings-save').addEventListener('click', async () => {
  const killDelay = parseInt(document.getElementById('set-kill-delay').value);
  const showWarning = document.getElementById('set-show-warning').value === 'true';
  const warningMessage = document.getElementById('set-warning-msg').value.trim();
  const webhookUrl = document.getElementById('set-webhook-url').value.trim();
  const emailAddress = document.getElementById('set-email-addr').value.trim();
  const emailPassword = document.getElementById('set-email-pw').value;
  const emailAllowedSender = document.getElementById('set-email-allowed-sender').value.trim();
  const emailDeviceId = document.getElementById('set-email-device-id').value.trim();
  const emailBreachNotifyEnabled = document.getElementById('set-email-breach-notify').checked;
  const emailKillNotifyEnabled = document.getElementById('set-email-kill-notify').checked;
  const emailStartNotifyEnabled = document.getElementById('set-email-start-notify').checked;
  const emailControlEnabled = document.getElementById('set-email-control').checked;
  const summaryEnabled = document.getElementById('set-summary-enabled').checked;
  const summaryFrequency = document.getElementById('set-summary-frequency').value;
  const summaryTime = document.getElementById('set-summary-time').value || '18:00';
  const summaryWeeklyDay = parseInt(document.getElementById('set-summary-weekly-day').value);
  const summaryMonthlyDay = parseInt(document.getElementById('set-summary-monthly-day').value) || 1;
  const tamperAlertsEnabled = document.getElementById('set-tamper-alerts').checked;
  const trackWebsites = document.getElementById('set-track-websites').checked;
  const autoStart = document.getElementById('set-auto-start').checked;
  const pauseTrackingWhenIdle = document.getElementById('set-pause-idle').checked;
  const idleThresholdMinutes = parseInt(document.getElementById('set-idle-threshold').value) || 10;
  const hotKeyModifiers = getHotkeyModifiers();
  const hotKeyKey = document.getElementById('set-hotkey-key').value;
  uiLanguage = document.getElementById('set-language').value;
  const payload = { killDelay, showWarning, warningMessage, webhookUrl, emailAddress, emailAllowedSender, emailDeviceId, autoStart, pauseTrackingWhenIdle, idleThresholdMinutes, emailBreachNotifyEnabled, emailKillNotifyEnabled, emailStartNotifyEnabled, emailControlEnabled, summaryEnabled, summaryFrequency, summaryTime, summaryWeeklyDay, summaryMonthlyDay, tamperAlertsEnabled, trackWebsites, uiLanguage, hotKeyModifiers, hotKeyKey };
  if (emailPassword) payload.emailPassword = emailPassword;
  await api('/api/settings', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload) });
  document.getElementById('set-email-pw').value = '';
  localStorage.setItem('uiLanguage', uiLanguage);
  document.getElementById('current-hotkey').textContent = `${hotKeyModifiers}+${hotKeyKey}`;
  alert(t('Settings saved.'));
});

// Theme: dark (default) or light, remembered in this browser. index.html applies it before first paint.
function applyTheme(theme) {
  const light = theme === 'light';
  if (light) document.documentElement.dataset.theme = 'light';
  else delete document.documentElement.dataset.theme;
  try { localStorage.setItem('theme', light ? 'light' : 'dark'); } catch { }
  // The bundled chart library reads its colors from the CSS variables each time it draws.
  [todayChart, historyChart].forEach(chart => chart?.render?.());
}
document.getElementById('set-theme').value = document.documentElement.dataset.theme === 'light' ? 'light' : 'dark';
document.getElementById('set-theme').addEventListener('change', e => applyTheme(e.target.value));

document.getElementById('set-language').addEventListener('change', async e => {
  const newLang = e.target.value;
  await loadTranslations(newLang);
  try {
    await api('/api/settings', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ uiLanguage: newLang })
    });
  } catch (err) {
    log(err);
  }
  location.reload();
});

document.getElementById('settings-webhook-test').addEventListener('click', async () => {
  const el = document.getElementById('webhook-test-result');
  el.textContent = t('Sending...');
  try {
    await api('/api/settings/webhook-test', { method: 'POST' });
    el.style.color = '#44bb44';
    el.textContent = t('Test sent. Check your webhook endpoint.');
  } catch {
    el.style.color = '#ff4444';
    el.textContent = t('Failed');
  }
  setTimeout(() => el.textContent = '', 8000);
});

document.getElementById('settings-email-test').addEventListener('click', async () => {
  const el = document.getElementById('email-test-result');
  el.textContent = t('Sending...');
  try {
    const emailAddress = document.getElementById('set-email-addr').value.trim();
    const emailPassword = document.getElementById('set-email-pw').value;
    const r = await api('/api/settings/email-test', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ emailAddress, emailPassword })
    });
    if (r.status === 'test_sent') {
      el.style.color = '#44bb44';
      el.textContent = t('Test sent. Check your inbox.');
    } else {
      el.style.color = '#ff4444';
      el.textContent = (r.error || t('Failed'));
    }
  } catch (e) {
    el.style.color = '#ff4444';
    el.textContent = (e.message || t('Failed'));
  }
  setTimeout(() => el.textContent = '', 10000);
});

document.getElementById('settings-email-start-test').addEventListener('click', async () => {
  const el = document.getElementById('email-test-result');
  el.textContent = t('Sending app-start test...');
  try {
    const r = await api('/api/settings/email-start-test', { method: 'POST' });
    if (r.status === 'test_sent') {
      el.style.color = '#44bb44';
      el.textContent = t('App-start test sent.');
    } else {
      el.style.color = '#ff4444';
      el.textContent = r.error || t('Failed');
    }
  } catch (e) {
    el.style.color = '#ff4444';
    el.textContent = e.message || t('Failed');
  }
  setTimeout(() => el.textContent = '', 10000);
});

document.getElementById('settings-email-start-reset').addEventListener('click', async () => {
  const el = document.getElementById('email-test-result');
  el.textContent = t('Resetting...');
  try {
    await api('/api/settings/email-start-reset', { method: 'POST' });
    el.style.color = '#44bb44';
    el.textContent = t('App-start email markers reset.');
  } catch (e) {
    el.style.color = '#ff4444';
    el.textContent = e.message || t('Failed');
  }
  setTimeout(() => el.textContent = '', 8000);
});

document.getElementById('settings-export-config').addEventListener('click', async () => {
  const el = document.getElementById('config-backup-result');
  el.textContent = t('Exporting...');
  try {
    const backup = await api('/api/config/export');
    const blob = new Blob([JSON.stringify(backup, null, 2)], { type: 'application/json' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    const stamp = new Date().toISOString().slice(0, 10);
    a.href = url;
    a.download = `monitor-config-${stamp}.json`;
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
    el.style.color = '#44bb44';
    el.textContent = t('Exported');
  } catch (e) {
    el.style.color = '#ff4444';
    el.textContent = e.message || t('Export failed');
  }
  setTimeout(() => el.textContent = '', 8000);
});

document.getElementById('settings-import-config').addEventListener('click', async () => {
  const el = document.getElementById('config-backup-result');
  const file = document.getElementById('settings-import-file').files[0];
  if (!file) {
    el.style.color = '#ff4444';
    el.textContent = t('Choose a JSON backup first.');
    return;
  }
  if (!confirm(t('Import this config backup? Current limits, schedules, and app mappings will be replaced.'))) return;

  el.textContent = t('Importing...');
  try {
    const text = await file.text();
    JSON.parse(text);
    const result = await api('/api/config/import', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: text
    });
    el.style.color = '#44bb44';
    el.textContent = result?.skippedAccountRules
      ? t('Imported. {n} rule(s) for Windows accounts that are not on this PC were left out.', { n: result.skippedAccountRules })
      : t('Imported');
    loadSettings();
    loadLimits();
    loadSchedule();
    loadLiveToday();
  } catch (e) {
    el.style.color = '#ff4444';
    el.textContent = e.message || t('Import failed');
  }
  setTimeout(() => el.textContent = '', 10000);
});

document.getElementById('settings-import-file').addEventListener('change', e => {
  const file = e.target.files[0];
  const label = document.getElementById('settings-import-file-label');
  if (label) label.textContent = file ? file.name : t('No file chosen');
});

document.getElementById('settings-run-update').addEventListener('click', async () => {
  const el = document.getElementById('update-result');
  const source = document.getElementById('set-update-source').value.trim();
  const username = document.getElementById('set-update-username').value.trim();
  const password = document.getElementById('set-update-password').value;
  const sha256 = document.getElementById('set-update-sha256').value.trim();

  // Ask which update path applies: the service (protected install with a trusted source),
  // the built-in updater, or neither. The service ignores the source typed here.
  let updates = {};
  try { updates = (await api('/api/health')).runtime?.diagnostics?.updates || {}; } catch (_) {}
  const viaService = updates.channel === 'system';
  if (!viaService && updates.canUpdateFromDashboard === false) {
    el.style.color = '#ff4444';
    el.textContent = t('This is a protected install: the dashboard cannot write to the app folder. Updates run through the GameHost service. Re-run install.ps1 as administrator with -UpdateSource to enable remote updates.');
    return;
  }
  if (!source && !viaService) {
    el.style.color = '#ff4444';
    el.textContent = t('Enter an update source first.');
    return;
  }

  if (!confirm(t('Update the app now? The dashboard will disconnect while DeviceMon restarts.'))) return;

  el.style.color = '#ffaa44';
  el.textContent = t('Starting update...');
  try {
    await api('/api/settings/update', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ source, username, password, sha256 })
    });
    document.getElementById('set-update-password').value = '';
    el.style.color = '#44bb44';
    el.textContent = viaService
      ? t('Update requested. The GameHost service will download and install it in the background; the dashboard may disconnect briefly.')
      : t('Update started. Reopen the dashboard after the app restarts.');
    loadUpdateStatus();
  } catch (e) {
    el.style.color = '#ff4444';
    el.textContent = e.message || t('Update failed');
    loadUpdateStatus();
  }
});

function renderTable(id, data, props, headers) {
  const el = document.getElementById(id);
  let html = '<table><thead><tr>' + headers.map(h => `<th>${h}</th>`).join('') + '</tr></thead><tbody>';
  if (data.length === 0) {
    html += `<tr><td colspan="${headers.length}" style="color:#666;text-align:center">${t('No data')}</td></tr>`;
  } else {
    data.forEach(item => {
      html += '<tr>' + props.map(p => `<td>${esc(String(item[p] || '-'))}</td>`).join('') + '</tr>';
    });
  }
  html += '</tbody></table>';
  el.innerHTML = html;
}

function enhanceInterface() {
  document.querySelectorAll('.view > h2').forEach(heading => {
    const wrapper = document.createElement('div');
    wrapper.className = 'page-heading simple';
    heading.parentNode.insertBefore(wrapper, heading);
    wrapper.appendChild(heading);
  });

  const form = document.querySelector('#view-settings .settings-form');
  if (form && !form.querySelector('.settings-panel')) {
    const children = [...form.children];
    let panel = document.createElement('section');
    panel.className = 'settings-panel';
    const generalHeading = document.createElement('h3');
    generalHeading.textContent = t('General & Security');
    panel.appendChild(generalHeading);

    const finishPanel = () => {
      if (panel.children.length) form.appendChild(panel);
      panel = document.createElement('section');
      panel.className = 'settings-panel';
    };

    children.forEach(child => {
      if (child.tagName === 'HR') {
        child.remove();
        finishPanel();
      } else {
        panel.appendChild(child);
      }
    });
    finishPanel();

    const actionPanel = document.getElementById('settings-save')?.closest('.settings-panel');
    if (actionPanel) actionPanel.classList.add('settings-actions');
  }

  const updateClock = () => {
    const now = new Date();
    const time = document.getElementById('live-clock-time');
    const date = document.getElementById('live-clock-date');
    if (time) time.textContent = now.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
    if (date) date.textContent = now.toLocaleDateString([], { weekday: 'short', month: 'short', day: 'numeric' });
  };
  updateClock();
  setInterval(updateClock, 30000);

  document.addEventListener('pointerdown', event => {
    const button = event.target.closest('button');
    if (!button || button.disabled) return;
    const rect = button.getBoundingClientRect();
    const ripple = document.createElement('span');
    ripple.className = 'button-ripple';
    ripple.style.left = `${event.clientX - rect.left}px`;
    ripple.style.top = `${event.clientY - rect.top}px`;
    button.appendChild(ripple);
    ripple.addEventListener('animationend', () => ripple.remove(), { once: true });
  });
}

// Init
(async function init() {
  await loadTranslations(uiLanguage);
  initHotkeyKeyOptions();
  applyTranslations();
  enhanceInterface();
  startApp();
})();

