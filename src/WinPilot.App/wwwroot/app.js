(() => {
  const pending = new Map();
  let reqSeq = 0;
  let state = null;
  let logFilter = 'ALL';
  let installedCache = [];
  let selectedInstalled = new Set();
  let unlockEditing = false;

  function rpc(action, payload = {}) {
    return new Promise((resolve, reject) => {
      const id = String(++reqSeq);
      pending.set(id, { resolve, reject });
      window.chrome.webview.postMessage({ id, action, payload });
    });
  }

  window.chrome.webview.addEventListener('message', (ev) => {
    const msg = ev.data;
    if (msg.id && pending.has(msg.id)) {
      const { resolve, reject } = pending.get(msg.id);
      pending.delete(msg.id);
      if (msg.ok) resolve(msg.data);
      else reject(new Error(msg.error || 'Lỗi không xác định'));
      return;
    }

    if (msg.event === 'logsUpdated') {
      if (state) state.logs = msg.data;
      renderLogs();
    } else if (msg.event === 'stateUpdated') {
      state = msg.data;
      renderAll();
    }
  });

  const ICONS = {
    up: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="m18 15-6-6-6 6"/></svg>',
    down: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="m6 9 6 6 6-6"/></svg>',
    play: '<svg width="13" height="13" viewBox="0 0 24 24" fill="currentColor"><polygon points="6 4 20 12 6 20 6 4"/></svg>',
    stop: '<svg width="12" height="12" viewBox="0 0 24 24" fill="currentColor"><rect x="5" y="5" width="14" height="14" rx="2"/></svg>',
    edit: '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 20h9"/><path d="M16.5 3.5a2.121 2.121 0 0 1 3 3L7 19l-4 1 1-4Z"/></svg>',
    del: '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><line x1="18" y1="6" x2="6" y2="18"/><line x1="6" y1="6" x2="18" y2="18"/></svg>'
  };

  function toast(title, message = '', type = 'info') {
    const container = document.getElementById('toast-container');
    const el = document.createElement('div');
    el.className = `toast ${type === 'error' ? 'toast-error' : type === 'success' ? 'toast-success' : ''}`;
    const iconHtml = type === 'error'
      ? '<svg class="toast-icon" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="#f87171" stroke-width="2"><circle cx="12" cy="12" r="10"/><line x1="15" y1="9" x2="9" y2="15"/><line x1="9" y1="9" x2="15" y2="15"/></svg>'
      : type === 'success'
        ? '<svg class="toast-icon" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="#34d399" stroke-width="2"><path d="M22 11.08V12a10 10 0 1 1-5.93-9.14"/><polyline points="22 4 12 14.01 9 11.01"/></svg>'
        : '<svg class="toast-icon" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="#60a5fa" stroke-width="2"><circle cx="12" cy="12" r="10"/><line x1="12" y1="16" x2="12" y2="12"/><line x1="12" y1="8" x2="12.01" y2="8"/></svg>';
    el.innerHTML = `
      ${iconHtml}
      <div style="flex:1;min-width:0">
        <div class="toast-title">${escapeHtml(title)}</div>
        ${message ? `<div class="toast-msg">${escapeHtml(message)}</div>` : ''}
      </div>
    `;
    container.appendChild(el);
    setTimeout(() => {
      el.style.opacity = '0';
      el.style.transition = 'opacity 140ms ease';
      setTimeout(() => el.remove(), 150);
    }, 3600);
  }

  function escapeHtml(str) {
    return String(str ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  // ---- Navigation & Subtabs ----
  function switchTab(tabName) {
    const targetView = document.getElementById(`tab-${tabName}`);
    if (!targetView) return;
    document.querySelectorAll('.nav-item').forEach((b) => {
      b.classList.toggle('active', b.dataset.tab === tabName);
    });
    document.querySelectorAll('.view').forEach((v) => {
      v.classList.toggle('active', v === targetView);
    });
    const mainEl = document.querySelector('.main-content');
    if (mainEl) mainEl.scrollTop = 0;
  }

  document.querySelectorAll('.nav-item').forEach((btn) => {
    btn.addEventListener('click', () => switchTab(btn.dataset.tab));
  });

  document.addEventListener('click', (e) => {
    const jump = e.target.closest('[data-goto-tab]');
    if (jump) switchTab(jump.dataset.gotoTab);
  });

  function initSubtabs() {
    document.querySelectorAll('.subtabs[data-subtab-group]').forEach((groupEl) => {
      const group = groupEl.dataset.subtabGroup;
      const buttons = groupEl.querySelectorAll('.subtab-btn[data-subtab]');
      buttons.forEach((btn) => {
        btn.addEventListener('click', () => {
          const targetId = btn.dataset.subtab;
          buttons.forEach((b) => {
            const active = b === btn;
            b.classList.toggle('active', active);
            b.setAttribute('aria-selected', active ? 'true' : 'false');
            const panel = document.getElementById(`subtab-${b.dataset.subtab}`);
            if (panel) panel.classList.toggle('active', active);
          });
          if (group === 'settings') {
            const saveBtn = document.getElementById('btn-save-settings');
            if (saveBtn) saveBtn.classList.toggle('hidden', targetId !== 'set-general');
          }
          const mainEl = document.querySelector('.main-content');
          if (mainEl) mainEl.scrollTop = 0;
        });
      });
    });
  }
  initSubtabs();

  // ---- Segmented Controls ----
  function initSegmented(containerId, onChange) {
    const root = document.getElementById(containerId);
    root.querySelectorAll('.seg-btn').forEach((btn) => {
      btn.addEventListener('click', () => {
        root.querySelectorAll('.seg-btn').forEach((b) => b.classList.remove('active'));
        btn.classList.add('active');
        onChange?.(btn.dataset.value);
      });
    });
  }
  function setSegmentedValue(containerId, value) {
    document.querySelectorAll(`#${containerId} .seg-btn`).forEach((b) => {
      b.classList.toggle('active', b.dataset.value === value);
    });
  }
  function getSegmentedValue(containerId) {
    const active = document.querySelector(`#${containerId} .seg-btn.active`);
    return active ? active.dataset.value : null;
  }

  // ---- Custom Select ----
  function initCustomSelect(selectId, onChange) {
    const el = document.getElementById(selectId);
    el.querySelector('.custom-select-trigger').addEventListener('click', (e) => {
      e.stopPropagation();
      document.querySelectorAll('.custom-select.open').forEach((s) => { if (s !== el) s.classList.remove('open'); });
      el.classList.toggle('open');
    });
    el.querySelectorAll('.custom-select-option').forEach((opt) => {
      opt.addEventListener('click', () => {
        setCustomSelectValue(selectId, opt.dataset.value);
        el.classList.remove('open');
        if (typeof onChange === 'function') onChange(opt.dataset.value);
      });
    });
  }
  function setCustomSelectValue(selectId, val) {
    const el = document.getElementById(selectId);
    el.dataset.value = val;
    el.querySelectorAll('.custom-select-option').forEach((o) => {
      const match = o.dataset.value === val;
      o.classList.toggle('selected', match);
      if (match) el.querySelector('.custom-select-label').textContent = o.textContent;
    });
  }
  initCustomSelect('edit-app-window-select');
  initCustomSelect('wh-type-select');
  initCustomSelect('tg-destination-select', updateDestinationUi);
  document.addEventListener('click', () => {
    document.querySelectorAll('.custom-select.open').forEach((s) => s.classList.remove('open'));
  });

  // ---- Render State ----
  function renderAll() {
    if (!state) return;
    renderDashboard();
    renderProfilesAndConditions();
    renderApps();
    renderVmware();
    renderTelegram();
    renderWebhooks();
    renderLogs();
    renderSettings();
  }

  function renderDashboard() {
    document.getElementById('dash-device-pill').textContent = `${state.deviceName} · ${state.localIp}`;
    document.getElementById('dash-autostart-toggle').checked = state.registryEnabled;
    document.getElementById('dash-startup-status').textContent = state.registryEnabled ? 'Đang bật' : 'Đang tắt';
    document.getElementById('sidebar-startup-text').textContent = state.registryEnabled
      ? 'Startup Windows: Đang bật'
      : 'Startup Windows: Chưa bật';

    const activeProf = state.profiles.find((p) => p.id === state.activeProfileId);
    const enabledCount = state.apps.filter((a) => a.enabled).length;
    document.getElementById('nav-apps-count').textContent = state.apps.length;
    document.getElementById('dash-apps-pill').textContent = activeProf ? activeProf.name : 'Mặc định';
    document.getElementById('dash-apps-count').textContent = `${enabledCount} / ${state.apps.length} ứng dụng`;
    document.getElementById('dash-last-startup').textContent = state.stats.lastStartupSummary;

    const tgPill = document.getElementById('dash-tg-pill');
    tgPill.className = 'pill ' + (state.telegram.isConfigured ? 'pill-emerald' : 'pill-amber');
    tgPill.textContent = state.telegram.isConfigured ? 'Sẵn sàng' : 'Chưa đủ thông tin';
    document.getElementById('dash-tg-status').textContent = state.telegram.isConfigured ? 'Đã kết nối' : 'Chưa cấu hình';
    document.getElementById('dash-last-tg').textContent = state.stats.lastTelegramStatus;
    document.getElementById('dash-last-shutdown').textContent = state.stats.lastShutdownStatus;

    const vmSummaryEl = document.getElementById('dash-vm-summary');
    if (vmSummaryEl) {
      const vms = state.vmware?.vms || [];
      const runningCount = vms.filter((v) => v.isRunning).length;
      vmSummaryEl.textContent = runningCount > 0 ? `${runningCount}/${vms.length} VM →` : `${vms.length} VM →`;
    }
  }

  function renderProfilesAndConditions() {
    const pillsEl = document.getElementById('profile-pills');
    pillsEl.innerHTML = state.profiles.map((p) => `
      <button type="button" class="profile-pill ${p.id === state.activeProfileId ? 'active' : ''}" data-pid="${escapeHtml(p.id)}">
        ${escapeHtml(p.name)}
      </button>
    `).join('');

    document.getElementById('btn-delete-profile').disabled = state.profiles.length <= 1;

    const cond = state.conditions || { enabled: false, allowedDays: [1, 2, 3, 4, 5], allowedWifiSsids: '' };
    document.getElementById('cond-enabled').checked = !!cond.enabled;
    const condBody = document.getElementById('cond-body');
    if (condBody) condBody.classList.toggle('is-disabled', !cond.enabled);
    document.getElementById('cond-wifi').value = cond.allowedWifiSsids || '';
    const days = new Set(cond.allowedDays || []);
    document.querySelectorAll('#cond-days .day-pill').forEach((btn) => {
      btn.classList.toggle('active', days.has(parseInt(btn.dataset.day, 10)));
    });
  }

  function renderLogRows(logs) {
    if (!logs || logs.length === 0) {
      return `<div class="empty-state" style="padding:24px"><div class="empty-desc">Chưa có nhật ký nào.</div></div>`;
    }
    return logs.map((l) => {
      const pillClass = l.level === 'Success' ? 'pill-emerald' : l.level === 'Warning' ? 'pill-amber' : l.level === 'Error' ? 'pill-red' : 'pill-neutral';
      const label = l.level === 'Success' ? 'OK' : l.level === 'Warning' ? 'WARN' : l.level === 'Error' ? 'ERR' : 'INFO';
      return `
        <div class="log-row level-${escapeHtml(l.level)}">
          <span class="log-time">${escapeHtml(l.time)}</span>
          <span class="pill ${pillClass}">${label}</span>
          <span class="log-cat">${escapeHtml(l.category)}</span>
          <span class="log-msg">${escapeHtml(l.message)}</span>
        </div>
      `;
    }).join('');
  }

  function formatBytes(bytes) {
    const num = Number(bytes) || 0;
    if (num < 1024) return `${num} B`;
    if (num < 1048576) return `${(num / 1024).toFixed(1)} KB`;
    return `${(num / 1048576).toFixed(2)} MB`;
  }

  function renderLogs() {
    if (!state) return;
    document.getElementById('dash-recent-logs').innerHTML = renderLogRows(state.logs.slice(0, 12));

    let filtered = state.logs;
    if (logFilter === 'Success') filtered = filtered.filter((l) => l.level === 'Success');
    else if (logFilter === 'Issues') filtered = filtered.filter((l) => l.level === 'Warning' || l.level === 'Error');

    const logQuery = (document.getElementById('logs-search')?.value || '').trim().toLowerCase();
    if (logQuery) {
      filtered = filtered.filter((l) =>
        (l.message || '').toLowerCase().includes(logQuery) ||
        (l.category || '').toLowerCase().includes(logQuery) ||
        (l.time || '').toLowerCase().includes(logQuery));
    }

    const countPill = document.getElementById('logs-count-pill');
    if (countPill) countPill.textContent = `${filtered.length} dòng`;
    const diskPill = document.getElementById('logs-disk-pill');
    if (diskPill) {
      const storage = state.logStorage || { fileCount: 0, totalBytes: 0 };
      diskPill.textContent = `${storage.fileCount} file · ${formatBytes(storage.totalBytes)}`;
    }
    document.getElementById('full-logs-list').innerHTML = renderLogRows(filtered);
  }

  function renderApps() {
    const query = (document.getElementById('apps-search').value || '').trim().toLowerCase();
    const listEl = document.getElementById('apps-list');
    const emptyEl = document.getElementById('apps-empty');

    const filtered = state.apps.filter((a) =>
      !query || a.name.toLowerCase().includes(query) || a.path.toLowerCase().includes(query));

    emptyEl.classList.toggle('hidden', filtered.length > 0);
    listEl.innerHTML = filtered.map((app, idx) => {
      const iconHtml = app.iconDataUrl
        ? `<img src="${app.iconDataUrl}" alt="" />`
        : `<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="#71717a" stroke-width="1.8"><rect x="3" y="3" width="18" height="18" rx="3"/></svg>`;

      const badges = [
        !app.exists ? `<span class="pill pill-red">Không tìm thấy file</span>` : '',
        app.delaySeconds > 0 ? `<span class="pill pill-neutral">+${app.delaySeconds}s</span>` : '',
        app.runAsAdmin ? `<span class="pill pill-amber">Admin</span>` : ''
      ].join('');

      return `
        <div class="app-row" data-id="${escapeHtml(app.id)}">
          <label class="switch">
            <input type="checkbox" class="app-toggle" ${app.enabled ? 'checked' : ''} />
            <span class="slider"></span>
          </label>
          <div class="app-icon-box">${iconHtml}</div>
          <div class="app-main">
            <div class="app-title-row">
              <span class="app-name">${escapeHtml(app.name)}</span>
              ${badges}
            </div>
            <div class="app-path">${escapeHtml(app.path)}${app.arguments ? ' ' + escapeHtml(app.arguments) : ''}</div>
          </div>
          <div class="app-actions">
            <button class="icon-btn" data-act="up" title="Di chuyển lên" aria-label="Di chuyển lên" ${idx === 0 ? 'disabled' : ''}>${ICONS.up}</button>
            <button class="icon-btn" data-act="down" title="Di chuyển xuống" aria-label="Di chuyển xuống" ${idx === filtered.length - 1 ? 'disabled' : ''}>${ICONS.down}</button>
            <button class="icon-btn" data-act="run" title="Mở thử" aria-label="Mở thử">${ICONS.play}</button>
            <button class="icon-btn" data-act="edit" title="Chỉnh sửa" aria-label="Chỉnh sửa">${ICONS.edit}</button>
            <button class="icon-btn danger" data-act="delete" title="Xóa ứng dụng" aria-label="Xóa ứng dụng">${ICONS.del}</button>
          </div>
        </div>
      `;
    }).join('');
  }

  function updateDestinationUi(mode) {
    const isForum = mode === 'ForumTopic';
    document.getElementById('tg-panel-standard').classList.toggle('hidden', isForum);
    document.getElementById('tg-panel-forum').classList.toggle('hidden', !isForum);
    document.getElementById('tg-destination-hint').textContent = isForum
      ? 'Gửi vào đúng 1 Topic cụ thể trong nhóm có bật Topics (dùng Chat ID của nhóm + Topic ID).'
      : 'Gửi thẳng vào cuộc trò chuyện, nhóm không chia Topic hoặc đăng thành bài mới trong Channel.';
  }

  function updateTelegramEnabledPill(enabled) {
    const pill = document.getElementById('tg-status-pill');
    pill.textContent = enabled ? 'Đang bật' : 'Đang tắt';
    pill.className = `pill ${enabled ? 'pill-emerald' : 'pill-neutral'}`;
  }

  function renderTelegram() {
    const tg = state.telegram;
    document.getElementById('tg-enabled').checked = tg.enabled;
    updateTelegramEnabledPill(!!tg.enabled);
    document.getElementById('tg-token').value = tg.botToken || '';
    const destType = tg.destinationType || 'Standard';
    setCustomSelectValue('tg-destination-select', destType);
    updateDestinationUi(destType);
    document.getElementById('tg-chat-ids').value = tg.chatIds || '';
    document.getElementById('tg-forum-chat-id').value = tg.forumChatId || '';
    document.getElementById('tg-forum-topic-id').value = tg.topicId || '';
    document.getElementById('tg-notify-startup').checked = tg.notifyOnStartup;
    setSegmentedValue('startup-mode-segmented', tg.startupSendMode);
    document.getElementById('tg-startup-template').value = tg.startupTemplate || '';
    document.getElementById('tg-notify-shutdown').checked = tg.notifyOnShutdown;
    document.getElementById('tg-notify-logoff').checked = tg.notifyOnLogoff;
    document.getElementById('tg-notify-sleep').checked = tg.notifyOnSleep;
    document.getElementById('tg-notify-wake').checked = tg.notifyOnWake;
    document.getElementById('tg-notify-lock').checked = tg.notifyOnLock;
    document.getElementById('tg-notify-unlock').checked = tg.notifyOnUnlock;
    const uncleanToggle = document.getElementById('tg-notify-unclean-shutdown');
    if (uncleanToggle) uncleanToggle.checked = tg.notifyOnUncleanShutdown !== false;
    document.getElementById('tg-shutdown-timeout').value = tg.shutdownTimeoutMs || 3500;
    document.getElementById('tg-shutdown-template').value = tg.shutdownTemplate || '';
    document.getElementById('tg-remote-enabled').checked = !!tg.enableRemoteCommands;
    const authSummaryEl = document.getElementById('tg-remote-authorized-summary');
    if (authSummaryEl) {
      const ids = Array.isArray(tg.authorizedChatIds) ? tg.authorizedChatIds : [];
      authSummaryEl.textContent = ids.length > 0
        ? `Đang nhận lệnh từ (cấu hình tại tab Kết nối Bot): ${ids.join(', ')}`
        : 'Chưa có Chat ID nào — hãy cấu hình tại tab Kết nối Bot';
    }
    const preLogonRemoteRegistered = !!tg.preLogonRemoteTaskRegistered;
    const preLogonRemoteToggle = document.getElementById('tg-prelogon-remote-enabled');
    const preLogonRemoteSyncBtn = document.getElementById('btn-sync-prelogon-remote-task');
    const preLogonRemoteStatusEl = document.getElementById('tg-prelogon-remote-status');
    if (preLogonRemoteToggle) preLogonRemoteToggle.checked = !!tg.enablePreLogonRemoteCommands || preLogonRemoteRegistered;
    if (preLogonRemoteSyncBtn) preLogonRemoteSyncBtn.disabled = !preLogonRemoteRegistered && !tg.enablePreLogonRemoteCommands;
    if (preLogonRemoteStatusEl) {
      if (preLogonRemoteRegistered || tg.enablePreLogonRemoteCommands) {
        const runtimeNote = tg.preLogonRemoteAgentRunning
          ? 'Agent nền đang chạy (tự nhường Tray khi đã đăng nhập)'
          : 'Tác vụ đã sẵn sàng chạy từ lần khởi động máy tiếp theo';
        preLogonRemoteStatusEl.textContent = tg.preLogonRemoteTaskQueryUncertain
          ? `Đã bật trong cấu hình · ${runtimeNote} (cần Admin để kiểm tra lại Task Scheduler)`
          : `Đã đăng ký: WinPilot_PreLogonRemote (SYSTEM) · ${runtimeNote}`;
      } else {
        preLogonRemoteStatusEl.textContent = 'Chưa đăng ký tác vụ chạy trước khi mở khóa';
      }
    }
    const remoteStatusEl = document.getElementById('tg-remote-status');
    if (tg.remoteCommandRunning || tg.remoteCommandHasError) {
      remoteStatusEl.className = `inline-feedback ${tg.remoteCommandHasError ? 'err' : 'ok'}`;
      remoteStatusEl.textContent = tg.remoteCommandStatus || 'Đang lắng nghe lệnh';
      remoteStatusEl.classList.remove('hidden');
    } else {
      remoteStatusEl.className = 'inline-feedback hidden';
      remoteStatusEl.textContent = '';
    }
    renderRemoteUnlock();
    renderResourceAlerts();
    updatePreviews();
  }

  function renderResourceAlerts() {
    const ra = state.resourceAlerts || {};
    const pill = document.getElementById('res-alert-pill');
    if (pill) {
      pill.textContent = ra.enabled ? 'Đang bật' : 'Đang tắt';
      pill.className = `pill ${ra.enabled ? 'pill-emerald' : 'pill-neutral'}`;
    }

    const setChecked = (id, val) => {
      const el = document.getElementById(id);
      if (el) el.checked = !!val;
    };
    const setValue = (id, val) => {
      const el = document.getElementById(id);
      if (el && document.activeElement !== el) el.value = val;
    };

    setChecked('res-alert-enabled', ra.enabled);
    setChecked('res-disk-enabled', ra.diskAlertEnabled !== false);
    setChecked('res-disk-sys-only', ra.diskSystemDriveOnly);
    setChecked('res-cpu-enabled', ra.cpuAlertEnabled !== false);
    setChecked('res-ram-enabled', ra.ramAlertEnabled !== false);
    setValue('res-disk-min-gb', ra.diskMinFreeGb ?? 10);
    setValue('res-cpu-threshold', ra.cpuThresholdPercent ?? 90);
    setValue('res-ram-threshold', ra.ramThresholdPercent ?? 90);
    setValue('res-sustained-min', ra.sustainedMinutes ?? 3);
    setValue('res-cooldown-min', ra.cooldownMinutes ?? 30);

    const statusEl = document.getElementById('res-alert-status');
    if (statusEl) {
      if (ra.lastMetrics) {
        const m = ra.lastMetrics;
        const drives = Array.isArray(m.drives) ? m.drives : [];
        const lowest = drives.length > 0
          ? drives.reduce((min, d) => (d.freeGb < min.freeGb ? d : min), drives[0])
          : null;
        const diskText = lowest ? `Ổ ${lowest.name}: còn ${lowest.freeGb.toFixed(1)} GB` : 'Không có dữ liệu ổ đĩa';
        statusEl.textContent =
          `Lần đo ${ra.lastCheckedAt || '--:--:--'}: CPU ${m.cpuUsagePercent}% · RAM ${m.ramUsagePercent}% · ${diskText} · ${ra.lastAlertSummary || 'Chưa có cảnh báo nào'}`;
      } else {
        statusEl.textContent = `Chưa đo mẫu (kiểm tra nền mỗi 30s khi bật) · ${ra.lastAlertSummary || 'Chưa có cảnh báo nào'}`;
      }
    }
  }

  function collectResourceAlertsPayload() {
    const readInt = (id, fallback) => {
      const parsed = parseInt(document.getElementById(id)?.value, 10);
      return Number.isNaN(parsed) ? fallback : parsed;
    };
    return {
      enabled: !!document.getElementById('res-alert-enabled')?.checked,
      diskAlertEnabled: !!document.getElementById('res-disk-enabled')?.checked,
      diskSystemDriveOnly: !!document.getElementById('res-disk-sys-only')?.checked,
      cpuAlertEnabled: !!document.getElementById('res-cpu-enabled')?.checked,
      ramAlertEnabled: !!document.getElementById('res-ram-enabled')?.checked,
      diskMinFreeGb: readInt('res-disk-min-gb', 10),
      cpuThresholdPercent: readInt('res-cpu-threshold', 90),
      ramThresholdPercent: readInt('res-ram-threshold', 90),
      sustainedMinutes: readInt('res-sustained-min', 3),
      cooldownMinutes: readInt('res-cooldown-min', 30)
    };
  }

  function renderRemoteUnlock() {
    const ru = state.remoteUnlock || {};
    const enabledEl = document.getElementById('tg-unlock-enabled');
    const userEl = document.getElementById('tg-unlock-username');
    const domainEl = document.getElementById('tg-unlock-domain');
    const winPassEl = document.getElementById('tg-unlock-winpass');
    const passcodeEl = document.getElementById('tg-unlock-passcode');
    const winPassBadge = document.getElementById('tg-unlock-winpass-badge');
    const passcodeBadge = document.getElementById('tg-unlock-passcode-badge');
    const privateOnlyEl = document.getElementById('tg-unlock-private-only');
    const privateChatIdEl = document.getElementById('tg-unlock-private-chat-id');
    const clearBtn = document.getElementById('btn-clear-unlock-lsa');
    const editBtn = document.getElementById('btn-edit-unlock');
    const cancelBtn = document.getElementById('btn-cancel-unlock');
    const saveBtn = document.getElementById('btn-save-unlock');
    const pillEl = document.getElementById('tg-unlock-pill');
    const diagEl = document.getElementById('tg-unlock-diagnostics');

    const hasSavedConfig = !!(ru.credentialsStoredInLsa || ru.passcodeConfigured);
    const isEditing = unlockEditing || !hasSavedConfig;

    if (enabledEl) enabledEl.checked = !!ru.enabled;
    if (userEl) {
      userEl.disabled = !isEditing;
      if (!isEditing || (!unlockEditing && document.activeElement !== userEl)) {
        userEl.value = ru.username || state.userName || '';
      }
    }
    if (domainEl) {
      domainEl.disabled = !isEditing;
      if (!isEditing || (!unlockEditing && document.activeElement !== domainEl)) {
        domainEl.value = ru.domain || '';
      }
    }
    if (winPassEl) {
      winPassEl.disabled = !isEditing;
      if (!isEditing) {
        winPassEl.value = ru.credentialsStoredInLsa ? '••••••••••••' : '';
      }
      winPassEl.placeholder = ru.credentialsStoredInLsa
        ? 'Đã lưu trong LSA — để trống nếu giữ nguyên mật khẩu cũ'
        : 'Nhập mật khẩu Windows để lưu vào LSA Secrets';
    }
    if (passcodeEl) {
      passcodeEl.disabled = !isEditing;
      if (!isEditing) {
        passcodeEl.value = ru.passcodeConfigured ? '••••••••' : '';
      }
      passcodeEl.placeholder = ru.passcodeConfigured
        ? 'Đã đặt mã — để trống nếu giữ nguyên mã cũ'
        : 'Tối thiểu 4 ký tự, tách biệt mật khẩu Windows';
    }
    if (winPassBadge) winPassBadge.classList.toggle('hidden', !ru.credentialsStoredInLsa);
    if (passcodeBadge) passcodeBadge.classList.toggle('hidden', !ru.passcodeConfigured);
    if (privateOnlyEl) {
      privateOnlyEl.disabled = false;
      if (!unlockEditing) {
        privateOnlyEl.checked = !ru.allowInGroupChats;
      }
    }
    if (privateChatIdEl && document.activeElement !== privateChatIdEl) {
      privateChatIdEl.value = ru.privateChatId || '';
    }

    const conflictBox = document.getElementById('tg-unlock-conflict-box');
    const conflictText = document.getElementById('tg-unlock-conflict-text');
    const addPrivateBtn = document.getElementById('btn-unlock-add-private-chat');
    const showConflict = !ru.allowInGroupChats && !ru.hasPrivateAuthorizedChatId;
    if (conflictBox) conflictBox.classList.toggle('hidden', !showConflict);
    if (showConflict && conflictText) {
      const suggested = (ru.suggestedPrivateChatId || '').trim();
      if (suggested) {
        conflictText.textContent = `Thiếu Chat ID cá nhân: Bạn đang chọn chỉ mở khóa trong Chat riêng, nhưng hiện mới có Group/Forum nhận thông báo. Đã phát hiện Chat ID cá nhân của bạn là ${suggested} — bấm nút dưới để lưu vào mục "Chat ID cá nhân" trong tab Kết nối Bot (không ảnh hưởng Group/Forum), hoặc cho phép dùng /unlock trong Group.`;
        if (addPrivateBtn) {
          addPrivateBtn.textContent = `Điền & lưu Chat ID cá nhân (${suggested})`;
          addPrivateBtn.classList.remove('hidden');
        }
      } else {
        conflictText.textContent = 'Thiếu Chat ID cá nhân: Bạn đang chọn chỉ mở khóa trong Chat riêng, nhưng hiện mới có Group/Forum nhận thông báo. Hãy nhắn /start trong Chat riêng với Bot để tự phát hiện ID (hoặc tự nhập vào mục "Chat ID cá nhân" trong tab Kết nối Bot), hoặc cho phép dùng /unlock trong Group.';
        if (addPrivateBtn) addPrivateBtn.classList.add('hidden');
      }
    }
    if (clearBtn) clearBtn.disabled = !ru.credentialsStoredInLsa;
    if (editBtn) editBtn.classList.toggle('hidden', isEditing);
    if (cancelBtn) cancelBtn.classList.toggle('hidden', !isEditing || !hasSavedConfig);
    if (saveBtn) saveBtn.classList.toggle('hidden', !isEditing);

    if (pillEl) {
      if (ru.enabled && ru.credentialsStoredInLsa && ru.passcodeConfigured) {
        pillEl.className = 'pill pill-emerald';
        pillEl.textContent = 'Đang bật';
      } else if (ru.credentialsStoredInLsa && ru.passcodeConfigured) {
        pillEl.className = 'pill pill-amber';
        pillEl.textContent = 'Đã lưu (đang tắt)';
      } else {
        pillEl.className = 'pill pill-neutral';
        pillEl.textContent = 'Chưa cấu hình';
      }
    }

    if (diagEl) {
      const port = ru.rdpPort > 0 ? ru.rdpPort : (ru.detectedRdpPort || 3389);
      const rdpText = ru.rdpEnabled ? `RDP: Bật (cổng ${port})` : 'RDP: Đang tắt';
      const tsconText = ru.tsconExists ? 'tscon.exe: Có' : 'tscon.exe: Không hỗ trợ';
      const pipeText = ru.systemAgentPipeReady ? 'SYSTEM Agent: Sẵn sàng' : 'SYSTEM Agent: Chưa chạy';
      const lsaText = ru.credentialsStoredInLsa ? 'LSA Secret: Đã lưu' : 'LSA Secret: Chưa lưu';
      const passText = ru.passcodeConfigured ? 'Mã /unlock: Đã đặt' : 'Mã /unlock: Chưa đặt';
      diagEl.textContent = `${rdpText} · ${tsconText} · ${pipeText} · ${lsaText} · ${passText}`;
    }

    const agentBox = document.getElementById('tg-unlock-agent-box');
    if (agentBox) {
      agentBox.classList.toggle('hidden', !(ru.enabled && !ru.systemAgentPipeReady));
    }
  }

  function renderWebhooks() {
    const list = state.extraWebhooks || [];
    const el = document.getElementById('webhooks-list');
    if (list.length === 0) {
      el.innerHTML = `<div class="muted-xs" style="padding:8px 0">Chưa có Webhook ngoài nào.</div>`;
      return;
    }
    el.innerHTML = list.map((w) => `
      <div class="webhook-row" data-wid="${escapeHtml(w.id)}">
        <div class="webhook-info">
          <div class="webhook-name">${escapeHtml(w.name)} <span class="pill pill-neutral">${escapeHtml(w.channelType)}</span></div>
          <div class="webhook-url">${escapeHtml(w.url)}</div>
        </div>
        <div style="display:flex;gap:4px">
          <button class="btn btn-secondary btn-sm" data-wh="test" type="button">Test</button>
          <button class="icon-btn danger" data-wh="delete" type="button" title="Xóa Webhook" aria-label="Xóa Webhook">${ICONS.del}</button>
        </div>
      </div>
    `).join('');
  }

  function renderSettings() {
    document.getElementById('set-autostart').checked = state.registryEnabled;
    document.getElementById('settings-reg-cmd').textContent = state.registryCommand || 'Chưa đăng ký trong HKCU\\...\\Run';
    document.getElementById('set-start-minimized').checked = state.general.startMinimizedToTray;
    document.getElementById('set-minimize-close').checked = state.general.minimizeToTrayOnClose;
    document.getElementById('set-only-startup-arg').checked = state.general.runStartupTasksOnlyWithStartupArg;
    document.getElementById('set-startup-delay').value = state.general.startupDelaySeconds;
    document.getElementById('set-network-wait').value = state.general.networkWaitTimeoutSeconds;
    document.getElementById('set-log-retention-days').value = state.general.logRetentionDays ?? 14;
    document.getElementById('settings-config-path').textContent = `Tệp cấu hình: ${state.configPath}`;

    const preLogonEnabled = !!state.preLogonBootNotifyRegistered;
    document.getElementById('set-prelogon-boot-notify').checked = preLogonEnabled;
    document.getElementById('btn-test-boot-notify-task').disabled = !preLogonEnabled;
    document.getElementById('settings-boot-task-status').textContent = preLogonEnabled
      ? (state.preLogonBootNotifyQueryUncertain
          ? 'Đã bật trong cấu hình (Task Scheduler: chạy quyền SYSTEM — cần quyền Admin để kiểm tra lại)'
          : 'Đã đăng ký: WinPilot_BootNotify (Boot + Fast Startup · SYSTEM · chờ mạng tối đa 300s)')
      : 'Chưa đăng ký tác vụ chạy trước khi đăng nhập';

    const ws = state.wakeSchedule || { enabled: false, wakeTime: '07:30', daysOfWeek: [1, 2, 3, 4, 5, 6, 0], autoEnableWakeTimers: true };
    document.getElementById('wake-enabled').checked = !!ws.enabled;
    document.getElementById('wake-time').value = ws.wakeTime || '07:30';
    document.getElementById('wake-auto-timers').checked = ws.autoEnableWakeTimers !== false;
    const wakeDays = new Set(ws.daysOfWeek || []);
    document.querySelectorAll('#wake-days .day-pill').forEach((btn) => {
      btn.classList.toggle('active', wakeDays.has(parseInt(btn.dataset.day, 10)));
    });
    document.getElementById('settings-wake-task-status').textContent = state.wakeTaskRegistered
      ? `Đã đăng ký lịch bật lúc ${ws.wakeTime || '07:30'} (WakeToRun=true)`
      : 'Chưa đăng ký lịch tự bật máy từ Hibernate/Sleep';
  }

  async function updatePreviews() {
    const st = document.getElementById('tg-startup-template').value;
    const sd = document.getElementById('tg-shutdown-template').value;
    try {
      const [r1, r2] = await Promise.all([
        rpc('renderPreview', { template: st, isShutdown: false }),
        rpc('renderPreview', { template: sd, isShutdown: true })
      ]);
      document.getElementById('preview-startup').innerHTML = r1.html;
      document.getElementById('preview-shutdown').innerHTML = r2.html;
    } catch { /* ignore */ }
  }

  function collectTelegramPayload() {
    return {
      enabled: document.getElementById('tg-enabled').checked,
      destinationType: document.getElementById('tg-destination-select').dataset.value || 'Standard',
      botToken: document.getElementById('tg-token').value.trim(),
      chatIds: document.getElementById('tg-chat-ids').value.trim(),
      forumChatId: document.getElementById('tg-forum-chat-id').value.trim(),
      topicId: document.getElementById('tg-forum-topic-id').value.trim(),
      notifyOnStartup: document.getElementById('tg-notify-startup').checked,
      startupSendMode: getSegmentedValue('startup-mode-segmented') || 'ParallelImmediate',
      startupTemplate: document.getElementById('tg-startup-template').value,
      notifyOnShutdown: document.getElementById('tg-notify-shutdown').checked,
      notifyOnLogoff: document.getElementById('tg-notify-logoff').checked,
      notifyOnSleep: document.getElementById('tg-notify-sleep').checked,
      notifyOnWake: document.getElementById('tg-notify-wake').checked,
      notifyOnLock: document.getElementById('tg-notify-lock').checked,
      notifyOnUnlock: document.getElementById('tg-notify-unlock').checked,
      notifyOnUncleanShutdown: !!document.getElementById('tg-notify-unclean-shutdown')?.checked,
      shutdownTimeoutMs: parseInt(document.getElementById('tg-shutdown-timeout').value, 10) || 3500,
      shutdownTemplate: document.getElementById('tg-shutdown-template').value,
      enableRemoteCommands: document.getElementById('tg-remote-enabled').checked,
      privateChatId: document.getElementById('tg-unlock-private-chat-id').value.trim(),
      resourceAlerts: collectResourceAlertsPayload()
    };
  }

  // ---- Event Wiring ----
  document.getElementById('dash-autostart-toggle').addEventListener('change', async (e) => {
    try {
      state = await rpc('toggleAutoStart', { enabled: e.target.checked });
      renderAll();
      toast(e.target.checked ? 'Đã bật khởi động cùng Windows' : 'Đã tắt khởi động cùng Windows', '', 'success');
    } catch (err) {
      toast('Lỗi Registry', err.message, 'error');
    }
  });

  document.getElementById('btn-run-startup').addEventListener('click', runStartupNow);
  document.getElementById('btn-run-apps-tab').addEventListener('click', runStartupNow);
  async function runStartupNow() {
    toast('Đang chạy quy trình khởi động...', 'Đang mở ứng dụng và gửi thông báo song song.');
    try {
      state = await rpc('runStartupNow');
      renderAll();
      toast('Hoàn tất chạy khởi động', state.stats.lastStartupSummary, 'success');
    } catch (err) {
      toast('Lỗi chạy khởi động', err.message, 'error');
    }
  }

  document.getElementById('btn-test-startup-tg').addEventListener('click', testStartupTg);
  document.getElementById('btn-test-startup-inline').addEventListener('click', testStartupTg);
  async function testStartupTg() {
    try {
      const res = await rpc('testStartupTelegram', collectTelegramPayload());
      state = res.state;
      renderAll();
      toast(res.allSucceeded ? 'Gửi Telegram thành công' : 'Gửi Telegram thất bại', res.summary, res.allSucceeded ? 'success' : 'error');
    } catch (err) {
      toast('Lỗi Telegram', err.message, 'error');
    }
  }

  document.getElementById('btn-test-shutdown-tg').addEventListener('click', testShutdownTg);
  document.getElementById('btn-test-shutdown-inline').addEventListener('click', testShutdownTg);
  async function testShutdownTg() {
    try {
      const res = await rpc('testShutdownTelegram', collectTelegramPayload());
      state = res.state;
      renderAll();
      toast(res.allSucceeded ? 'Giả lập tắt máy thành công' : 'Giả lập tắt máy thất bại', res.summary, res.allSucceeded ? 'success' : 'error');
    } catch (err) {
      toast('Lỗi Telegram', err.message, 'error');
    }
  }

  // Profiles & Conditions
  document.getElementById('profile-pills').addEventListener('click', async (e) => {
    const pill = e.target.closest('.profile-pill');
    if (!pill) return;
    state = await rpc('setActiveProfile', { profileId: pill.dataset.pid });
    renderAll();
  });

  document.getElementById('btn-new-profile').addEventListener('click', () => {
    const inp = document.getElementById('new-profile-name');
    inp.value = '';
    document.getElementById('modal-profile').classList.remove('hidden');
    setTimeout(() => inp.focus(), 20);
  });
  document.getElementById('new-profile-name').addEventListener('keydown', (e) => {
    if (e.key === 'Enter') document.getElementById('btn-save-profile-modal').click();
  });
  document.getElementById('btn-close-profile-modal').addEventListener('click', () => document.getElementById('modal-profile').classList.add('hidden'));
  document.getElementById('btn-cancel-profile-modal').addEventListener('click', () => document.getElementById('modal-profile').classList.add('hidden'));
  document.getElementById('btn-save-profile-modal').addEventListener('click', async () => {
    const name = document.getElementById('new-profile-name').value.trim();
    if (!name) return;
    try {
      state = await rpc('createProfile', { name });
      document.getElementById('modal-profile').classList.add('hidden');
      renderAll();
      toast('Đã tạo Profile mới', name, 'success');
    } catch (err) {
      toast('Lỗi tạo Profile', err.message, 'error');
    }
  });

  document.getElementById('btn-delete-profile').addEventListener('click', async () => {
    try {
      state = await rpc('deleteProfile', { profileId: state.activeProfileId });
      renderAll();
      toast('Đã xóa Profile', '', 'info');
    } catch (err) {
      toast('Không thể xóa', err.message, 'error');
    }
  });

  document.getElementById('cond-enabled').addEventListener('change', (e) => {
    const condBody = document.getElementById('cond-body');
    if (condBody) condBody.classList.toggle('is-disabled', !e.target.checked);
  });

  document.getElementById('cond-days').addEventListener('click', (e) => {
    const btn = e.target.closest('.day-pill');
    if (btn) btn.classList.toggle('active');
  });

  document.getElementById('btn-fill-wifi').addEventListener('click', async () => {
    const res = await rpc('getCurrentWifi');
    if (!res.ssid) {
      toast('Không tìm thấy Wi-Fi đang kết nối', 'Có thể máy đang dùng dây LAN.', 'info');
      return;
    }
    const inp = document.getElementById('cond-wifi');
    const existing = inp.value.split(',').map((s) => s.trim()).filter(Boolean);
    if (!existing.includes(res.ssid)) existing.push(res.ssid);
    inp.value = existing.join(', ');
  });

  document.getElementById('btn-save-conditions').addEventListener('click', async () => {
    const days = Array.from(document.querySelectorAll('#cond-days .day-pill.active'))
      .map((b) => parseInt(b.dataset.day, 10));
    state = await rpc('saveConditions', {
      enabled: document.getElementById('cond-enabled').checked,
      allowedDays: days,
      allowedWifiSsids: document.getElementById('cond-wifi').value.trim()
    });
    renderAll();
    toast('Đã lưu điều kiện tự động chạy', '', 'success');
  });

  // Apps Actions
  document.getElementById('apps-search').addEventListener('input', renderApps);
  document.getElementById('btn-add-browse').addEventListener('click', async () => {
    state = await rpc('browseAppFiles');
    renderAll();
  });
  document.getElementById('btn-add-manual').addEventListener('click', () => openAppModal(null));

  document.getElementById('apps-list').addEventListener('click', async (e) => {
    const row = e.target.closest('.app-row');
    if (!row) return;
    const id = row.dataset.id;

    if (e.target.classList.contains('app-toggle')) {
      state = await rpc('toggleAppEnabled', { id, enabled: e.target.checked });
      renderDashboard();
      return;
    }

    const btn = e.target.closest('button[data-act]');
    if (!btn) return;
    const act = btn.dataset.act;

    if (act === 'edit') {
      const app = state.apps.find((a) => a.id === id);
      if (app) openAppModal(app);
    } else if (act === 'delete') {
      state = await rpc('deleteApp', { id });
      renderAll();
      toast('Đã xóa ứng dụng', '', 'info');
    } else if (act === 'run') {
      try {
        const res = await rpc('launchSingleApp', { id });
        const ok = res.outcome === 'Launched' || res.outcome === 'SkippedAlreadyRunning';
        toast(res.appName, res.detail, ok ? 'success' : 'error');
      } catch (err) {
        toast('Không thể mở ứng dụng', err.message, 'error');
      }
    } else if (act === 'up' || act === 'down') {
      const ids = state.apps.map((a) => a.id);
      const idx = ids.indexOf(id);
      const swap = act === 'up' ? idx - 1 : idx + 1;
      if (swap >= 0 && swap < ids.length) {
        [ids[idx], ids[swap]] = [ids[swap], ids[idx]];
        state = await rpc('reorderApps', { orderedIds: ids });
        renderApps();
      }
    }
  });

  // App Modal
  function openAppModal(app) {
    document.getElementById('modal-app-title').textContent = app ? 'Chỉnh sửa ứng dụng' : 'Thêm ứng dụng thủ công';
    document.getElementById('edit-app-id').value = app ? app.id : '';
    document.getElementById('edit-app-name').value = app ? app.name : '';
    document.getElementById('edit-app-path').value = app ? app.path : '';
    document.getElementById('edit-app-args').value = app ? (app.arguments || '') : '';
    document.getElementById('edit-app-workdir').value = app ? (app.workingDirectory || '') : '';
    document.getElementById('edit-app-delay').value = app ? app.delaySeconds : 0;
    setCustomSelectValue('edit-app-window-select', app ? app.windowMode : 'Normal');
    document.getElementById('edit-app-skip').checked = app ? app.skipIfAlreadyRunning : true;
    document.getElementById('edit-app-admin').checked = app ? app.runAsAdmin : false;
    document.getElementById('modal-app-editor').classList.remove('hidden');
  }
  function closeAppModal() { document.getElementById('modal-app-editor').classList.add('hidden'); }
  document.getElementById('btn-close-app-modal').addEventListener('click', closeAppModal);
  document.getElementById('btn-cancel-app-modal').addEventListener('click', closeAppModal);
  document.getElementById('btn-browse-workdir').addEventListener('click', async () => {
    const res = await rpc('browseWorkDir');
    if (res.path) document.getElementById('edit-app-workdir').value = res.path;
  });

  document.getElementById('btn-save-app-modal').addEventListener('click', async () => {
    const path = document.getElementById('edit-app-path').value.trim();
    if (!path) {
      toast('Thiếu đường dẫn', 'Vui lòng nhập đường dẫn file hoặc URL.', 'error');
      return;
    }
    try {
      state = await rpc('saveApp', {
        id: document.getElementById('edit-app-id').value || '',
        profileId: state.activeProfileId,
        name: document.getElementById('edit-app-name').value.trim(),
        path,
        arguments: document.getElementById('edit-app-args').value.trim(),
        workingDirectory: document.getElementById('edit-app-workdir').value.trim(),
        delaySeconds: Math.max(0, parseInt(document.getElementById('edit-app-delay').value, 10) || 0),
        windowMode: document.getElementById('edit-app-window-select').dataset.value || 'Normal',
        skipIfAlreadyRunning: document.getElementById('edit-app-skip').checked,
        runAsAdmin: document.getElementById('edit-app-admin').checked,
        enabled: true
      });
      closeAppModal();
      renderAll();
      toast('Đã lưu ứng dụng', '', 'success');
    } catch (err) {
      toast('Lỗi lưu ứng dụng', err.message, 'error');
    }
  });

  // Installed Apps Picker Modal
  document.getElementById('btn-add-installed').addEventListener('click', async () => {
    selectedInstalled.clear();
    document.getElementById('picker-selected-count').textContent = 'Đã chọn 0';
    document.getElementById('picker-search').value = '';
    document.getElementById('picker-list').innerHTML = `<div class="empty-state" style="padding:24px"><div class="empty-desc">Đang quét ứng dụng trên máy...</div></div>`;
    document.getElementById('modal-installed-picker').classList.remove('hidden');

    try {
      installedCache = await rpc('scanInstalledApps') || [];
      renderPickerList();
      loadPickerIconsAsync(installedCache);
    } catch (err) {
      document.getElementById('picker-list').innerHTML = `<div class="empty-state" style="padding:24px"><div class="empty-desc">Không thể quét danh sách ứng dụng: ${escapeHtml(err.message)}</div></div>`;
    }
  });

  async function loadPickerIconsAsync(items) {
    const missing = items.filter((i) => !i.iconDataUrl).map((i) => i.filePath);
    for (let i = 0; i < missing.length; i += 35) {
      if (document.getElementById('modal-installed-picker').classList.contains('hidden')) return;
      const chunk = missing.slice(i, i + 35);
      try {
        const iconMap = await rpc('getAppIcons', { paths: chunk });
        if (!iconMap) continue;
        for (const item of installedCache) {
          if (iconMap[item.filePath]) item.iconDataUrl = iconMap[item.filePath];
        }
        document.querySelectorAll('#picker-list .picker-item').forEach((row) => {
          const p = row.dataset.path;
          if (iconMap[p]) {
            const box = row.querySelector('.app-icon-box');
            if (box) box.innerHTML = `<img src="${iconMap[p]}" alt="" />`;
          }
        });
      } catch { /* ignore */ }
    }
  }

  document.getElementById('picker-search').addEventListener('input', renderPickerList);
  function renderPickerList() {
    const q = (document.getElementById('picker-search').value || '').trim().toLowerCase();
    const list = installedCache.filter((i) => !q || i.name.toLowerCase().includes(q) || i.filePath.toLowerCase().includes(q));
    const el = document.getElementById('picker-list');
    if (list.length === 0) {
      el.innerHTML = `<div class="empty-state" style="padding:24px"><div class="empty-desc">Không tìm thấy ứng dụng phù hợp.</div></div>`;
      return;
    }
    el.innerHTML = list.map((item) => {
      const isSel = selectedInstalled.has(item.filePath);
      const iconHtml = item.iconDataUrl
        ? `<img src="${item.iconDataUrl}" alt="" />`
        : `<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="#a1a1aa" stroke-width="1.8"><rect x="3" y="3" width="18" height="18" rx="3"/></svg>`;
      return `
        <div class="picker-item ${isSel ? 'selected' : ''}" data-path="${escapeHtml(item.filePath)}" data-name="${escapeHtml(item.name)}">
          <div class="app-icon-box">${iconHtml}</div>
          <div class="app-main">
            <div class="app-name">${escapeHtml(item.name)}</div>
            <div class="app-path">${escapeHtml(item.filePath)}</div>
          </div>
          <span class="pill pill-neutral">${escapeHtml(item.sourceLabel)}</span>
        </div>
      `;
    }).join('');
  }

  document.getElementById('picker-list').addEventListener('click', (e) => {
    const item = e.target.closest('.picker-item');
    if (!item) return;
    const p = item.dataset.path;
    if (selectedInstalled.has(p)) selectedInstalled.delete(p);
    else selectedInstalled.add(p);
    item.classList.toggle('selected', selectedInstalled.has(p));
    document.getElementById('picker-selected-count').textContent = `Đã chọn ${selectedInstalled.size}`;
  });

  function closePickerModal() { document.getElementById('modal-installed-picker').classList.add('hidden'); }
  document.getElementById('btn-close-picker-modal').addEventListener('click', closePickerModal);
  document.getElementById('btn-cancel-picker-modal').addEventListener('click', closePickerModal);
  document.getElementById('btn-confirm-picker-modal').addEventListener('click', async () => {
    if (selectedInstalled.size === 0) return;
    const toAdd = installedCache.filter((i) => selectedInstalled.has(i.filePath)).map((i) => ({ name: i.name, filePath: i.filePath }));
    state = await rpc('addInstalledApps', toAdd);
    closePickerModal();
    renderAll();
    toast(`Đã thêm ${toAdd.length} ứng dụng`, '', 'success');
  });

  // Webhooks Modal & Actions
  document.getElementById('btn-add-webhook').addEventListener('click', () => {
    document.getElementById('wh-name').value = '';
    document.getElementById('wh-url').value = '';
    setCustomSelectValue('wh-type-select', 'Discord');
    document.getElementById('modal-webhook').classList.remove('hidden');
  });
  document.getElementById('btn-close-wh-modal').addEventListener('click', () => document.getElementById('modal-webhook').classList.add('hidden'));
  document.getElementById('btn-cancel-wh-modal').addEventListener('click', () => document.getElementById('modal-webhook').classList.add('hidden'));
  document.getElementById('btn-save-wh-modal').addEventListener('click', async () => {
    try {
      state = await rpc('saveWebhook', {
        name: document.getElementById('wh-name').value.trim(),
        channelType: document.getElementById('wh-type-select').dataset.value || 'Discord',
        url: document.getElementById('wh-url').value.trim(),
        notifyOnStartup: document.getElementById('wh-startup').checked,
        notifyOnShutdown: document.getElementById('wh-shutdown').checked,
        enabled: true
      });
      document.getElementById('modal-webhook').classList.add('hidden');
      renderWebhooks();
      toast('Đã thêm Webhook', '', 'success');
    } catch (err) {
      toast('Lỗi lưu Webhook', err.message, 'error');
    }
  });

  document.getElementById('webhooks-list').addEventListener('click', async (e) => {
    const row = e.target.closest('.webhook-row');
    const btn = e.target.closest('button[data-wh]');
    if (!row || !btn) return;
    const id = row.dataset.wid;
    if (btn.dataset.wh === 'delete') {
      state = await rpc('deleteWebhook', { id });
      renderWebhooks();
    } else if (btn.dataset.wh === 'test') {
      try {
        const res = await rpc('testWebhook', { id });
        toast(res.ok ? 'Webhook OK' : 'Webhook lỗi', res.detail, res.ok ? 'success' : 'error');
      } catch (err) {
        toast('Lỗi Webhook', err.message, 'error');
      }
    }
  });

  // Telegram Controls
  initSegmented('startup-mode-segmented');
  initSegmented('log-filter-segmented', (val) => {
    logFilter = val;
    renderLogs();
  });

  document.getElementById('btn-toggle-token').addEventListener('click', () => {
    const inp = document.getElementById('tg-token');
    const btn = document.getElementById('btn-toggle-token');
    const isPass = inp.type === 'password';
    inp.type = isPass ? 'text' : 'password';
    btn.textContent = isPass ? 'Ẩn' : 'Hiện';
  });

  document.getElementById('btn-test-bot').addEventListener('click', async () => {
    const badge = document.getElementById('bot-verify-badge');
    badge.className = 'inline-feedback';
    badge.textContent = 'Đang kiểm tra kết nối...';
    badge.classList.remove('hidden');

    try {
      const info = await rpc('testBot', { token: document.getElementById('tg-token').value.trim() });
      if (info.success) {
        badge.className = 'inline-feedback ok';
        badge.textContent = `Kết nối thành công: ${info.firstName} (@${info.username})`;
      } else {
        badge.className = 'inline-feedback err';
        badge.textContent = `Lỗi: ${info.errorMessage}`;
      }
    } catch (err) {
      badge.className = 'inline-feedback err';
      badge.textContent = err.message;
    }
  });

  document.getElementById('tg-enabled').addEventListener('change', (e) => {
    updateTelegramEnabledPill(e.target.checked);
  });

  async function discoverTelegramChats(mode) {
    const wrapId = mode === 'ForumTopic' ? 'discovered-chats-forum' : 'discovered-chats-standard';
    const wrap = document.getElementById(wrapId);
    try {
      const chats = await rpc('discoverChats', { token: document.getElementById('tg-token').value.trim() });
      if (!chats || chats.length === 0) {
        toast('Chưa có tin nhắn gần đây', 'Hãy nhắn /start cho Bot (hoặc nhắn trong đúng Topic của Group) rồi bấm lại.', 'info');
        return;
      }
      wrap.classList.remove('hidden');
      wrap.innerHTML = chats.map((c) => {
        const topicLabel = c.messageThreadId
          ? (c.topicName ? ` · Topic: ${c.topicName} (#${c.messageThreadId})` : ` · Topic #${c.messageThreadId}`)
          : '';
        const idDisplay = c.messageThreadId ? `${c.chatId}:${c.messageThreadId}` : c.chatId;
        return `
          <button type="button" class="discovered-chip"
            data-chat-id="${escapeHtml(c.chatId)}"
            data-topic-id="${c.messageThreadId ? escapeHtml(String(c.messageThreadId)) : ''}">
            + ${escapeHtml(c.title)}${escapeHtml(topicLabel)} (${escapeHtml(idDisplay)})
          </button>
        `;
      }).join('');
    } catch (err) {
      toast('Không tìm được cấu hình', err.message, 'error');
    }
  }

  document.getElementById('btn-discover-chats-standard').addEventListener('click', () => discoverTelegramChats('Standard'));
  document.getElementById('btn-discover-chats-forum').addEventListener('click', () => discoverTelegramChats('ForumTopic'));

  document.getElementById('discovered-chats-standard').addEventListener('click', (e) => {
    const chip = e.target.closest('.discovered-chip');
    if (!chip) return;
    const id = chip.dataset.chatId;
    const inp = document.getElementById('tg-chat-ids');
    const existing = inp.value.split(',').map((s) => s.trim()).filter(Boolean);
    if (!existing.includes(id)) {
      existing.push(id);
      inp.value = existing.join(', ');
      toast('Đã điền Chat ID', id, 'success');
    }
  });

  document.getElementById('discovered-chats-forum').addEventListener('click', (e) => {
    const chip = e.target.closest('.discovered-chip');
    if (!chip) return;
    const chatId = chip.dataset.chatId || '';
    const topicId = chip.dataset.topicId || '';
    document.getElementById('tg-forum-chat-id').value = chatId;
    if (topicId) {
      document.getElementById('tg-forum-topic-id').value = topicId;
      toast('Đã điền cấu hình Topic', `Nhóm ${chatId} · Topic #${topicId}`, 'success');
    } else {
      toast('Đã điền Chat ID nhóm', `${chatId} (chưa thấy Topic ID — hãy nhắn vào đúng Topic rồi bấm lại)`, 'info');
    }
  });

  async function runQuickTestTelegram() {
    const fb = document.getElementById('tg-quick-test-feedback');
    fb.className = 'inline-feedback';
    fb.textContent = 'Đang gửi tin nhắn test...';
    fb.classList.remove('hidden');

    try {
      const payload = {
        ...collectTelegramPayload(),
        customMessage: document.getElementById('tg-quick-test-msg').value.trim()
      };
      const res = await rpc('quickTestTelegram', payload);
      if (res.allSucceeded) {
        fb.className = 'inline-feedback ok';
        fb.textContent = `Thành công: ${res.summary}`;
        toast('Test gửi tin thành công', res.summary, 'success');
      } else {
        fb.className = 'inline-feedback err';
        fb.textContent = `Thất bại: ${res.summary}`;
        toast('Test gửi tin thất bại', res.summary, 'error');
      }
    } catch (err) {
      fb.className = 'inline-feedback err';
      fb.textContent = err.message;
      toast('Không thể gửi test', err.message, 'error');
    }
  }

  document.getElementById('btn-quick-test-tg').addEventListener('click', runQuickTestTelegram);
  document.getElementById('btn-quick-test-send').addEventListener('click', runQuickTestTelegram);

  document.querySelectorAll('.chips-row').forEach((row) => {
    row.addEventListener('click', (e) => {
      const chip = e.target.closest('.chip');
      if (!chip) return;
      const ta = document.getElementById(row.dataset.target);
      const start = ta.selectionStart ?? ta.value.length;
      const end = ta.selectionEnd ?? ta.value.length;
      ta.value = ta.value.slice(0, start) + chip.dataset.var + ta.value.slice(end);
      ta.focus();
      ta.selectionStart = ta.selectionEnd = start + chip.dataset.var.length;
      updatePreviews();
    });
  });

  document.getElementById('tg-startup-template').addEventListener('input', updatePreviews);
  document.getElementById('tg-shutdown-template').addEventListener('input', updatePreviews);

  document.getElementById('btn-save-telegram').addEventListener('click', async () => {
    try {
      state = await rpc('saveTelegram', collectTelegramPayload());
      renderAll();
      toast('Đã lưu cấu hình Thông báo', 'Bot Token được mã hóa DPAPI.', 'success');
    } catch (err) {
      toast('Lỗi lưu cấu hình', err.message, 'error');
    }
  });

  document.getElementById('btn-save-resource-alerts')?.addEventListener('click', async () => {
    try {
      state = await rpc('saveResourceAlerts', collectResourceAlertsPayload());
      renderAll();
      toast('Đã lưu cảnh báo tài nguyên', '', 'success');
    } catch (err) {
      toast('Lỗi lưu cảnh báo tài nguyên', err.message, 'error');
    }
  });

  document.getElementById('btn-check-resources-now')?.addEventListener('click', async () => {
    const btn = document.getElementById('btn-check-resources-now');
    btn.disabled = true;
    try {
      const res = await rpc('checkResourcesNow');
      state = res.state;
      renderResourceAlerts();
      const m = res.metrics;
      const lowest = (m.drives || []).reduce((min, d) => (!min || d.freeGb < min.freeGb ? d : min), null);
      const diskInfo = lowest ? ` · Ổ ${lowest.name} còn ${lowest.freeGb.toFixed(1)} GB` : '';
      toast('Đã kiểm tra tài nguyên', `CPU ${m.cpuUsagePercent}% · RAM ${m.ramUsagePercent}%${diskInfo}`, 'info');
    } catch (err) {
      toast('Lỗi kiểm tra tài nguyên', err.message, 'error');
    } finally {
      btn.disabled = false;
    }
  });

  document.getElementById('tg-prelogon-remote-enabled').addEventListener('change', async (e) => {
    const enabled = e.target.checked;
    try {
      state = await rpc('setPreLogonRemoteCommands', { ...collectTelegramPayload(), enabled });
      renderAll();
      toast(
        enabled ? 'Đã bật điều khiển Telegram trước mở khóa' : 'Đã tắt điều khiển Telegram trước mở khóa',
        enabled ? 'WinPilot_PreLogonRemote sẽ chạy ngay khi bật máy (chưa mở khóa).' : 'Đã gỡ tác vụ WinPilot_PreLogonRemote khỏi Task Scheduler.',
        'success'
      );
    } catch (err) {
      e.target.checked = !enabled;
      toast('Không thể cập nhật tác vụ', err.message, 'error');
    }
  });

  document.getElementById('btn-sync-prelogon-remote-task').addEventListener('click', async () => {
    try {
      state = await rpc('syncPreLogonRemoteTask', collectTelegramPayload());
      renderAll();
      toast('Đã đồng bộ WinPilot_PreLogonRemote', 'Tác vụ nền (SYSTEM) đã được cập nhật cấu hình mới nhất.', 'success');
    } catch (err) {
      toast('Lỗi đồng bộ tác vụ', err.message, 'error');
    }
  });

  document.getElementById('tg-unlock-enabled').addEventListener('change', async (e) => {
    const enabled = e.target.checked;
    try {
      state = await rpc('toggleRemoteUnlock', { enabled });
      renderAll();
      toast(
        enabled ? 'Đã bật mở khóa từ xa (/unlock)' : 'Đã tắt mở khóa từ xa (/unlock)',
        enabled ? 'Bot sẽ mở khóa màn hình qua RDP Loopback + LSA Secrets khi nhận mã hợp lệ.' : '',
        'success'
      );
    } catch (err) {
      e.target.checked = !enabled;
      toast('Không thể thay đổi trạng thái mở khóa', err.message, 'error');
    }
  });

  document.getElementById('btn-edit-unlock').addEventListener('click', () => {
    unlockEditing = true;
    const winPassEl = document.getElementById('tg-unlock-winpass');
    const passcodeEl = document.getElementById('tg-unlock-passcode');
    if (winPassEl) winPassEl.value = '';
    if (passcodeEl) passcodeEl.value = '';
    renderRemoteUnlock();
    winPassEl?.focus();
  });

  document.getElementById('btn-cancel-unlock').addEventListener('click', () => {
    unlockEditing = false;
    renderRemoteUnlock();
  });

  document.getElementById('btn-save-unlock').addEventListener('click', async () => {
    const winPassEl = document.getElementById('tg-unlock-winpass');
    const passcodeEl = document.getElementById('tg-unlock-passcode');
    try {
      state = await rpc('saveRemoteUnlock', {
        enabled: document.getElementById('tg-unlock-enabled').checked,
        username: document.getElementById('tg-unlock-username').value.trim(),
        domain: document.getElementById('tg-unlock-domain').value.trim(),
        windowsPassword: winPassEl.value,
        passcode: passcodeEl.value,
        allowInGroupChats: !document.getElementById('tg-unlock-private-only').checked,
        privateChatId: document.getElementById('tg-unlock-private-chat-id').value.trim()
      });
      unlockEditing = false;
      winPassEl.value = '';
      passcodeEl.value = '';
      renderAll();
      toast('Đã lưu cấu hình mở khóa từ xa', 'Mật khẩu Windows đã được lưu an toàn trong LSA Secrets.', 'success');
    } catch (err) {
      toast('Lỗi lưu cấu hình mở khóa', err.message, 'error');
    }
  });

  document.getElementById('btn-clear-unlock-lsa').addEventListener('click', async () => {
    try {
      state = await rpc('clearRemoteUnlockCredentials');
      unlockEditing = false;
      document.getElementById('tg-unlock-winpass').value = '';
      renderAll();
      toast('Đã xóa mật khẩu LSA', 'Thông tin đăng nhập Windows đã được xóa khỏi LSA Secrets.', 'success');
    } catch (err) {
      toast('Lỗi xóa LSA Secret', err.message, 'error');
    }
  });

  document.getElementById('tg-unlock-private-only').addEventListener('change', async (e) => {
    if (unlockEditing) return;
    const allowInGroupChats = !e.target.checked;
    try {
      state = await rpc('setRemoteUnlockGroupPolicy', { allowInGroupChats });
      renderAll();
      toast(
        allowInGroupChats ? 'Đã cho phép /unlock trong Group' : 'Chỉ cho phép /unlock trong Chat riêng',
        allowInGroupChats ? 'Lưu ý: Group chat sẽ tự xóa tin chứa mã ngay sau khi Bot nhận lệnh.' : '',
        'success'
      );
    } catch (err) {
      e.target.checked = !e.target.checked;
      toast('Lỗi cập nhật chính sách /unlock', err.message, 'error');
    }
  });

  document.getElementById('btn-unlock-allow-group').addEventListener('click', async () => {
    try {
      state = await rpc('setRemoteUnlockGroupPolicy', { allowInGroupChats: true });
      renderAll();
      toast('Đã cho phép dùng /unlock trong Group', 'Bạn có thể dùng /unlock trực tiếp trong Group/Topic.', 'success');
    } catch (err) {
      toast('Lỗi cập nhật chính sách /unlock', err.message, 'error');
    }
  });

  document.getElementById('btn-test-unlock-private-chat').addEventListener('click', async () => {
    const btn = document.getElementById('btn-test-unlock-private-chat');
    const fb = document.getElementById('tg-private-chat-test-feedback');
    const privateChatId = document.getElementById('tg-unlock-private-chat-id').value.trim();
    const botToken = document.getElementById('tg-token').value.trim();
    const origText = btn.textContent;
    btn.disabled = true;
    btn.textContent = 'Đang gửi...';
    try {
      const res = await rpc('testPrivateChat', { botToken, privateChatId });
      fb.className = `inline-feedback ${res.allSucceeded ? 'ok' : 'err'}`;
      fb.textContent = res.summary || (res.allSucceeded ? 'Đã gửi tin test thành công tới Chat riêng!' : 'Gửi thất bại.');
      fb.classList.remove('hidden');
      toast(
        res.allSucceeded ? 'Đã gửi tin test Chat riêng' : 'Gửi tin test Chat riêng thất bại',
        res.summary,
        res.allSucceeded ? 'success' : 'error'
      );
    } catch (err) {
      fb.className = 'inline-feedback err';
      fb.textContent = err.message;
      fb.classList.remove('hidden');
      toast('Không thể gửi tin test Chat riêng', err.message, 'error');
    } finally {
      btn.disabled = false;
      btn.textContent = origText;
    }
  });

  document.getElementById('btn-save-unlock-private-chat').addEventListener('click', async () => {
    const privateChatId = document.getElementById('tg-unlock-private-chat-id').value.trim();
    try {
      state = await rpc('setRemoteUnlockPrivateChatId', { privateChatId });
      renderAll();
      toast(
        privateChatId ? 'Đã lưu Chat ID cá nhân' : 'Đã xóa Chat ID cá nhân',
        privateChatId ? `Đã cho phép Chat riêng (${privateChatId}) dùng /pc & /unlock độc lập với Group/Forum.` : '',
        'success'
      );
    } catch (err) {
      toast('Lỗi lưu Chat ID cá nhân', err.message, 'error');
    }
  });

  document.getElementById('btn-unlock-add-private-chat').addEventListener('click', async () => {
    const privateChatId = state?.remoteUnlock?.suggestedPrivateChatId || '';
    if (!privateChatId) return;
    try {
      state = await rpc('setRemoteUnlockPrivateChatId', { privateChatId });
      renderAll();
      toast('Đã lưu Chat ID cá nhân', `Đã lưu ${privateChatId} vào ô Chat ID cá nhân (dùng cho Chat riêng & /unlock).`, 'success');
    } catch (err) {
      toast('Lỗi lưu Chat ID cá nhân', err.message, 'error');
    }
  });

  document.getElementById('btn-unlock-restart-agent').addEventListener('click', async () => {
    const btn = document.getElementById('btn-unlock-restart-agent');
    const orig = btn.textContent;
    btn.disabled = true;
    btn.textContent = 'Đang khởi chạy lại...';
    try {
      state = await rpc('restartSystemAgentForUnlock');
      renderAll();
      const ready = !!state?.remoteUnlock?.systemAgentPipeReady;
      toast(
        ready ? 'SYSTEM Agent đã sẵn sàng' : 'Đã khởi chạy lại tác vụ nền',
        ready ? 'Tính năng /unlock đã kết nối sẵn sàng với dịch vụ nền SYSTEM.' : 'Hãy kiểm tra lại quyền Admin hoặc thử bấm lại sau vài giây.',
        ready ? 'success' : 'info'
      );
    } catch (err) {
      toast('Không thể khởi chạy SYSTEM Agent', err.message, 'error');
    } finally {
      btn.disabled = false;
      btn.textContent = orig;
    }
  });

  // Logs & Settings
  document.getElementById('logs-search')?.addEventListener('input', renderLogs);
  document.getElementById('btn-open-logs-folder').addEventListener('click', () => rpc('openLogsFolder'));
  document.getElementById('btn-clear-logs').addEventListener('click', async () => {
    state.logs = await rpc('clearLogs');
    renderLogs();
  });
  document.getElementById('btn-delete-log-files').addEventListener('click', async () => {
    if (!window.confirm('Xóa toàn bộ tệp nhật ký (winpilot-*.log) trên ổ đĩa và làm trống màn hình nhật ký?')) {
      return;
    }
    try {
      const res = await rpc('deleteAllLogFiles');
      state = res.state;
      renderAll();
      toast(
        'Đã xóa tệp nhật ký',
        res.deletedFiles > 0 ? `Đã xóa ${res.deletedFiles} tệp log trên ổ đĩa.` : 'Không có tệp log nào trên ổ đĩa.',
        'success'
      );
    } catch (err) {
      toast('Lỗi xóa tệp nhật ký', err.message, 'error');
    }
  });

  document.getElementById('btn-save-settings').addEventListener('click', async () => {
    try {
      const rawRetention = parseInt(document.getElementById('set-log-retention-days').value, 10);
      const logRetentionDays = Number.isNaN(rawRetention) ? 14 : rawRetention;
      state = await rpc('saveSettings', {
        autoStartWithWindows: document.getElementById('set-autostart').checked,
        startMinimizedToTray: document.getElementById('set-start-minimized').checked,
        minimizeToTrayOnClose: document.getElementById('set-minimize-close').checked,
        runStartupTasksOnlyWithStartupArg: document.getElementById('set-only-startup-arg').checked,
        startupDelaySeconds: parseInt(document.getElementById('set-startup-delay').value, 10) || 0,
        networkWaitTimeoutSeconds: parseInt(document.getElementById('set-network-wait').value, 10) || 25,
        logRetentionDays
      });
      renderAll();
      toast('Đã lưu cài đặt hệ thống', '', 'success');
    } catch (err) {
      toast('Lỗi lưu cài đặt', err.message, 'error');
    }
  });

  document.getElementById('set-prelogon-boot-notify').addEventListener('change', async (e) => {
    const enabled = e.target.checked;
    try {
      state = await rpc('setPreLogonBootNotify', { enabled });
      renderSettings();
      toast(
        enabled ? 'Đã bật gửi tin trước đăng nhập' : 'Đã tắt gửi tin trước đăng nhập',
        enabled ? 'WinPilot_BootNotify sẽ chạy ngay khi máy khởi động.' : 'Đã gỡ tác vụ khỏi Task Scheduler.',
        'success'
      );
    } catch (err) {
      e.target.checked = !enabled;
      toast('Không thể cập nhật tác vụ', err.message, 'error');
    }
  });

  document.getElementById('btn-test-boot-notify-task').addEventListener('click', async () => {
    try {
      state = await rpc('runBootNotifyTaskNow');
      renderAll();
      toast('Đã kích hoạt WinPilot_BootNotify', 'Kiểm tra tin nhắn Telegram và mục Nhật ký.', 'success');
    } catch (err) {
      toast('Lỗi chạy thử tác vụ', err.message, 'error');
    }
  });

  document.getElementById('wake-days').addEventListener('click', (e) => {
    const btn = e.target.closest('.day-pill');
    if (btn) btn.classList.toggle('active');
  });

  document.getElementById('btn-save-wake-schedule').addEventListener('click', async () => {
    const enabled = document.getElementById('wake-enabled').checked;
    const wakeTime = document.getElementById('wake-time').value || '07:30';
    const daysOfWeek = Array.from(document.querySelectorAll('#wake-days .day-pill.active'))
      .map((b) => parseInt(b.dataset.day, 10));
    const autoEnableWakeTimers = document.getElementById('wake-auto-timers').checked;

    try {
      state = await rpc('saveWakeSchedule', { enabled, wakeTime, daysOfWeek, autoEnableWakeTimers });
      renderSettings();
      const wakeNotice = enabled && state.telegram && !state.telegram.notifyOnWake
        ? ' (Lưu ý: hãy bật thêm "Mở lại từ Sleep" ở tab Telegram nếu muốn nhận tin khi máy tự dậy)'
        : '';
      toast(
        enabled ? `Đã đăng ký tự bật máy lúc ${wakeTime}` : 'Đã tắt lịch tự bật máy',
        wakeNotice,
        'success'
      );
    } catch (err) {
      toast('Lỗi lưu lịch tự bật máy', err.message, 'error');
    }
  });

  document.getElementById('btn-hibernate-now').addEventListener('click', async () => {
    try {
      await rpc('enterSleepOrHibernate', { hibernate: true });
    } catch (err) {
      toast('Không thể vào Hibernate', err.message, 'error');
    }
  });

  document.getElementById('btn-sleep-now').addEventListener('click', async () => {
    try {
      await rpc('enterSleepOrHibernate', { hibernate: false });
    } catch (err) {
      toast('Không thể vào Sleep', err.message, 'error');
    }
  });

  document.getElementById('btn-export-config').addEventListener('click', async () => {
    const res = await rpc('exportConfig');
    if (res.exported) toast('Đã xuất cấu hình', 'Bot Token được ẩn để bảo mật.', 'success');
  });
  document.getElementById('btn-import-config').addEventListener('click', async () => {
    try {
      const res = await rpc('importConfig');
      if (res.imported) {
        state = res.state;
        renderAll();
        toast('Đã nhập cấu hình thành công', '', 'success');
      }
    } catch (err) {
      toast('Lỗi nhập cấu hình', err.message, 'error');
    }
  });
  document.getElementById('btn-open-data-folder').addEventListener('click', () => rpc('openDataFolder'));

  function closeUninstallModal() {
    document.getElementById('modal-uninstall-confirm').classList.add('hidden');
  }
  document.getElementById('btn-open-uninstall-modal').addEventListener('click', () => {
    document.getElementById('uninstall-delete-data').checked = true;
    document.getElementById('modal-uninstall-confirm').classList.remove('hidden');
  });
  document.getElementById('btn-close-uninstall-modal').addEventListener('click', closeUninstallModal);
  document.getElementById('btn-cancel-uninstall-modal').addEventListener('click', closeUninstallModal);
  document.getElementById('btn-confirm-uninstall').addEventListener('click', async () => {
    const confirmBtn = document.getElementById('btn-confirm-uninstall');
    const deleteUserData = document.getElementById('uninstall-delete-data').checked;
    confirmBtn.disabled = true;
    confirmBtn.textContent = 'Đang gỡ cài đặt...';
    try {
      await rpc('uninstallApp', { deleteUserData });
      closeUninstallModal();
      toast('Đã gỡ cài đặt WinPilot', 'Ứng dụng sẽ tự đóng và dọn sạch tệp.', 'success');
    } catch (err) {
      confirmBtn.disabled = false;
      confirmBtn.textContent = 'Gỡ cài đặt ngay';
      toast('Không thể gỡ cài đặt', err.message, 'error');
    }
  });

  // ---- VMware VMs ----
  function renderVmware() {
    const vmw = state.vmware || { vmrunFound: false, resolvedVmrunPath: '', autoStartEnabled: true, stopVmsOnShutdown: false, vms: [] };
    const vms = vmw.vms || [];

    document.getElementById('nav-vms-count').textContent = vms.length;
    const vmListCount = document.getElementById('vm-list-count');
    if (vmListCount) vmListCount.textContent = `${vms.length} máy ảo`;
    document.getElementById('vm-autostart-enabled').checked = !!vmw.autoStartEnabled;
    document.getElementById('vm-stop-shutdown').checked = !!vmw.stopVmsOnShutdown;

    const statusEl = document.getElementById('vm-vmrun-status');
    if (vmw.vmrunFound) {
      statusEl.innerHTML = `<span class="pill pill-emerald" style="margin-right:6px">Sẵn sàng</span> <code>${escapeHtml(vmw.resolvedVmrunPath)}</code>`;
    } else {
      statusEl.innerHTML = `<span class="pill pill-red" style="margin-right:6px">Chưa tìm thấy vmrun.exe</span> Hãy cài VMware Workstation hoặc chọn file vmrun.exe thủ công.`;
    }

    const listEl = document.getElementById('vms-list');
    const emptyEl = document.getElementById('vms-empty');
    emptyEl.classList.toggle('hidden', vms.length > 0);

    listEl.innerHTML = vms.map((vm, idx) => {
      const badges = [
        vm.isRunning
          ? `<span class="pill pill-emerald">Đang chạy</span>`
          : `<span class="pill pill-neutral">Đã tắt</span>`,
        vm.headless
          ? `<span class="pill pill-neutral">Chạy ngầm (nogui)</span>`
          : `<span class="pill pill-amber">Hiện cửa sổ (GUI)</span>`,
        vm.delaySeconds > 0 ? `<span class="pill pill-neutral">+${vm.delaySeconds}s</span>` : '',
        !vm.exists ? `<span class="pill pill-red">Không thấy .vmx</span>` : ''
      ].join('');

      const runBtn = vm.isRunning
        ? `<button class="icon-btn danger" data-vact="stop" title="Tắt êm (soft stop)" aria-label="Tắt êm máy ảo">${ICONS.stop}</button>`
        : `<button class="icon-btn" data-vact="start" title="Khởi động ngay" aria-label="Khởi động máy ảo">${ICONS.play}</button>`;

      return `
        <div class="app-row" data-id="${escapeHtml(vm.id)}">
          <label class="switch">
            <input type="checkbox" class="vm-toggle" ${vm.enabled ? 'checked' : ''} />
            <span class="slider"></span>
          </label>
          <div class="app-icon-box">
            <svg width="17" height="17" viewBox="0 0 24 24" fill="none" stroke="${vm.isRunning ? '#34d399' : '#a1a1aa'}" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><rect x="2" y="3" width="20" height="7" rx="2"/><rect x="2" y="14" width="20" height="7" rx="2"/><line x1="6" y1="6.5" x2="6.01" y2="6.5"/><line x1="6" y1="17.5" x2="6.01" y2="17.5"/></svg>
          </div>
          <div class="app-main">
            <div class="app-title-row">
              <span class="app-name">${escapeHtml(vm.name)}</span>
              ${badges}
            </div>
            <div class="app-path">${escapeHtml(vm.vmxPath)}${vm.notes ? ' · ' + escapeHtml(vm.notes) : ''}</div>
          </div>
          <div class="app-actions">
            <button class="icon-btn" data-vact="up" title="Di chuyển lên" aria-label="Di chuyển lên" ${idx === 0 ? 'disabled' : ''}>${ICONS.up}</button>
            <button class="icon-btn" data-vact="down" title="Di chuyển xuống" aria-label="Di chuyển xuống" ${idx === vms.length - 1 ? 'disabled' : ''}>${ICONS.down}</button>
            ${runBtn}
            <button class="icon-btn" data-vact="edit" title="Chỉnh sửa" aria-label="Chỉnh sửa">${ICONS.edit}</button>
            <button class="icon-btn danger" data-vact="delete" title="Xóa máy ảo" aria-label="Xóa máy ảo">${ICONS.del}</button>
          </div>
        </div>
      `;
    }).join('');
  }

  function openVmModal(vm = null) {
    document.getElementById('modal-vm-title').textContent = vm ? 'Chỉnh sửa máy ảo' : 'Thêm máy ảo VMware';
    document.getElementById('edit-vm-id').value = vm ? vm.id : '';
    document.getElementById('edit-vm-name').value = vm ? vm.name : '';
    document.getElementById('edit-vm-path').value = vm ? vm.vmxPath : '';
    document.getElementById('edit-vm-delay').value = vm ? (vm.delaySeconds || 0) : 0;
    document.getElementById('edit-vm-notes').value = vm ? (vm.notes || '') : '';
    document.getElementById('edit-vm-headless').checked = vm ? !!vm.headless : true;
    document.getElementById('modal-vm-editor').classList.remove('hidden');
  }

  function closeVmModal() {
    document.getElementById('modal-vm-editor').classList.add('hidden');
  }

  document.getElementById('btn-close-vm-modal').addEventListener('click', closeVmModal);
  document.getElementById('btn-cancel-vm-modal').addEventListener('click', closeVmModal);

  document.getElementById('btn-save-vm-modal').addEventListener('click', async () => {
    try {
      const id = document.getElementById('edit-vm-id').value;
      const existing = id ? (state.vmware?.vms || []).find((v) => v.id === id) : null;
      state = await rpc('saveVm', {
        id: id || undefined,
        name: document.getElementById('edit-vm-name').value.trim(),
        vmxPath: document.getElementById('edit-vm-path').value.trim(),
        delaySeconds: parseInt(document.getElementById('edit-vm-delay').value, 10) || 0,
        notes: document.getElementById('edit-vm-notes').value.trim(),
        headless: document.getElementById('edit-vm-headless').checked,
        enabled: existing ? existing.enabled : true
      });
      closeVmModal();
      renderAll();
      toast('Đã lưu cấu hình máy ảo', '', 'success');
    } catch (err) {
      toast('Lỗi lưu máy ảo', err.message, 'error');
    }
  });

  document.getElementById('btn-vm-refresh').addEventListener('click', async () => {
    state = await rpc('refreshVms');
    renderVmware();
    toast('Đã cập nhật trạng thái máy ảo', '', 'info');
  });

  document.getElementById('btn-vm-scan').addEventListener('click', async () => {
    try {
      const res = await rpc('scanVmwareVms');
      state = res.state;
      renderAll();
      if (res.added > 0) {
        toast(`Đã thêm ${res.added} máy ảo mới`, `Tìm thấy tổng ${res.total} máy ảo trong VMware.`, 'success');
      } else if (res.total > 0) {
        toast('Không có máy ảo mới', `Tất cả ${res.total} máy ảo đã có trong danh sách.`, 'info');
      } else {
        toast('Không tìm thấy máy ảo', 'Hãy thử bấm "+ Thêm file .vmx" để chọn thủ công.', 'info');
      }
    } catch (err) {
      toast('Lỗi quét máy ảo', err.message, 'error');
    }
  });

  document.getElementById('btn-vm-browse').addEventListener('click', async () => {
    state = await rpc('browseVmFile');
    renderAll();
  });

  document.getElementById('btn-vm-browse-vmrun').addEventListener('click', async () => {
    state = await rpc('browseVmrunFile');
    renderVmware();
  });

  document.getElementById('btn-vm-run-all').addEventListener('click', async () => {
    toast('Đang khởi động các máy ảo...', 'Vui lòng chờ giây lát.', 'info');
    try {
      const res = await rpc('runAllVmsNow');
      state = res.state;
      renderAll();
      toast('Hoàn tất khởi chạy VM', `Đã bật: ${res.startedCount}, Đang chạy sẵn: ${res.skippedCount}, Lỗi: ${res.failedCount}`, res.failedCount > 0 ? 'error' : 'success');
    } catch (err) {
      toast('Lỗi khởi chạy VM', err.message, 'error');
    }
  });

  async function saveVmSettingsFromUi() {
    state = await rpc('saveVmwareSettings', {
      autoStartEnabled: document.getElementById('vm-autostart-enabled').checked,
      stopVmsOnShutdown: document.getElementById('vm-stop-shutdown').checked,
      vmrunPath: state.vmware?.vmrunPath || ''
    });
    renderVmware();
  }
  document.getElementById('vm-autostart-enabled').addEventListener('change', saveVmSettingsFromUi);
  document.getElementById('vm-stop-shutdown').addEventListener('change', saveVmSettingsFromUi);

  document.getElementById('vms-list').addEventListener('change', async (e) => {
    if (!e.target.classList.contains('vm-toggle')) return;
    const id = e.target.closest('.app-row').dataset.id;
    state = await rpc('toggleVmEnabled', { id, enabled: e.target.checked });
    renderVmware();
  });

  document.getElementById('vms-list').addEventListener('click', async (e) => {
    const btn = e.target.closest('button[data-vact]');
    if (!btn) return;
    const row = btn.closest('.app-row');
    const id = row.dataset.id;
    const act = btn.dataset.vact;
    const vms = state.vmware?.vms || [];

    if (act === 'edit') {
      const vm = vms.find((v) => v.id === id);
      if (vm) openVmModal(vm);
    } else if (act === 'delete') {
      state = await rpc('deleteVm', { id });
      renderVmware();
      toast('Đã xóa máy ảo khỏi danh sách', '', 'info');
    } else if (act === 'start') {
      toast('Đang bật máy ảo...', '', 'info');
      try {
        const res = await rpc('startSingleVm', { id });
        state = res.state;
        renderAll();
        toast(res.vmName, res.detail, res.outcome === 'Failed' ? 'error' : 'success');
      } catch (err) {
        toast('Lỗi bật máy ảo', err.message, 'error');
      }
    } else if (act === 'stop') {
      toast('Đang gửi lệnh tắt máy ảo...', '', 'info');
      try {
        const res = await rpc('stopSingleVm', { id });
        state = res.state;
        renderAll();
        toast(res.vmName, res.detail, res.ok ? 'success' : 'error');
      } catch (err) {
        toast('Lỗi tắt máy ảo', err.message, 'error');
      }
    } else if (act === 'up' || act === 'down') {
      const ids = vms.map((v) => v.id);
      const idx = ids.indexOf(id);
      const swapIdx = act === 'up' ? idx - 1 : idx + 1;
      if (idx < 0 || swapIdx < 0 || swapIdx >= ids.length) return;
      [ids[idx], ids[swapIdx]] = [ids[swapIdx], ids[idx]];
      state = await rpc('reorderVms', { orderedIds: ids });
      renderVmware();
    }
  });

  // Modal keyboard & backdrop close ergonomics
  document.querySelectorAll('.modal-backdrop').forEach((backdrop) => {
    backdrop.addEventListener('click', (e) => {
      if (e.target === backdrop) backdrop.classList.add('hidden');
    });
  });

  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') {
      document.querySelectorAll('.modal-backdrop:not(.hidden)').forEach((backdrop) => {
        backdrop.classList.add('hidden');
      });
    }
  });

  // Boot
  rpc('getState').then((s) => {
    state = s;
    renderAll();
  });
})();
