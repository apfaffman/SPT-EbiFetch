const els = {
  sptRoot: document.getElementById('spt-root'),
  serverUrl: document.getElementById('server-url'),
  profileId: document.getElementById('profile-id'),
  uploadToken: document.getElementById('upload-token'),
  uploadLogs: document.getElementById('upload-logs'),
  search: document.getElementById('search-input'),
  optionalList: document.getElementById('optional-list'),
  enforcedList: document.getElementById('enforced-list'),
  optionalCount: document.getElementById('optional-count'),
  optionalSummary: document.getElementById('optional-summary'),
  enforcedCount: document.getElementById('enforced-count'),
  enforcedSummary: document.getElementById('enforced-summary'),
  btnUploadLogs: document.getElementById('btn-upload-logs'),
  btnReload: document.getElementById('btn-reload'),
  btnSync: document.getElementById('btn-sync'),
  btnUpdateSpt: document.getElementById('btn-update-spt'),
  sptBanner: document.getElementById('spt-update-banner'),
  sptBannerTitle: document.getElementById('spt-banner-title'),
  sptBannerDesc: document.getElementById('spt-banner-desc'),
  alertBox: document.getElementById('alert-box'),
  progressPanel: document.getElementById('progress-panel'),
  progressPhase: document.getElementById('progress-phase'),
  progressCount: document.getElementById('progress-count'),
  progressFill: document.getElementById('progress-fill'),
  progressFile: document.getElementById('progress-file'),
};

let state = { enforcedMods: [], optionalMods: [], enabled: new Set(), csrfToken: '', sptUpdate: null };

function formatBytes(bytes) {
  const units = ['B', 'KB', 'MB', 'GB'];
  let v = bytes || 0;
  let i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return `${v.toFixed(i === 0 ? 0 : 1)} ${units[i]}`;
}

function showAlert(kind, msg) {
  els.alertBox.className = `alert ${kind === 'ok' ? 'alert-ok' : 'alert-err'}`;
  els.alertBox.textContent = msg;
}

function clearAlert() {
  els.alertBox.className = 'alert hidden';
  els.alertBox.textContent = '';
}

function safeHttpUrl(raw) {
  const s = String(raw || '').trim();
  return /^https?:\/\//i.test(s) ? s : '';
}

function escapeHtml(s) {
  return String(s || '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;');
}

function buildPrefsPayload() {
  return {
    serverUrl: els.serverUrl.value.trim(),
    profileId: els.profileId.value.trim(),
    uploadToken: els.uploadToken.value.trim(),
    uploadLogs: els.uploadLogs.checked,
    enabledOptionalMods: Array.from(state.enabled).sort(),
  };
}

function renderLists() {
  const q = els.search.value.trim().toLowerCase();

  const filteredOpt = state.optionalMods.filter(m =>
    !q ||
    m.name.toLowerCase().includes(q) ||
    m.id.toLowerCase().includes(q) ||
    (m.description || '').toLowerCase().includes(q)
  );

  els.optionalCount.textContent = String(state.optionalMods.length);
  els.enforcedCount.textContent = String(state.enforcedMods.length);

  let optSelectedCount = 0;
  let optSelectedBytes = 0;
  let optPendingDownloadBytes = 0;
  let optPendingRemoveCount = 0;
  for (const m of state.optionalMods) {
    const isChecked = state.enabled.has(m.id);
    if (isChecked) {
      optSelectedCount++;
      optSelectedBytes += m.clientBytes || 0;
      if (!m.installedOnDisk) optPendingDownloadBytes += m.clientBytes || 0;
    } else if (m.managedOnDisk) {
      optPendingRemoveCount++;
    }
  }
  const optParts = [`${optSelectedCount} selected (${formatBytes(optSelectedBytes)})`];
  if (optPendingDownloadBytes > 0) optParts.push(`+${formatBytes(optPendingDownloadBytes)} to download`);
  if (optPendingRemoveCount > 0) optParts.push(`-${optPendingRemoveCount} to remove`);
  els.optionalSummary.textContent = state.optionalMods.length > 0 ? optParts.join(' · ') : '';

  let enfTotalBytes = 0;
  let enfPendingBytes = 0;
  for (const m of state.enforcedMods) {
    enfTotalBytes += m.clientBytes || 0;
    if (!m.installedOnDisk) enfPendingBytes += m.clientBytes || 0;
  }
  els.enforcedSummary.textContent = state.enforcedMods.length === 0
    ? 'Always synced by server policy'
    : (enfPendingBytes > 0
      ? `Total: ${formatBytes(enfTotalBytes)} · +${formatBytes(enfPendingBytes)} pending download`
      : `Total: ${formatBytes(enfTotalBytes)} · All synced`);

  if (filteredOpt.length === 0) {
    els.optionalList.innerHTML = `<p class="muted small">${
      state.optionalMods.length === 0 ? 'No optional mods published by server.' : 'No optional mods match your filter.'
    }</p>`;
  } else {
    els.optionalList.innerHTML = filteredOpt.map(m => {
      const checked = state.enabled.has(m.id);
      let pill = '';
      if (checked && m.installedOnDisk) {
        pill = m.managedOnDisk
          ? '<span class="pill pill-ok">Installed</span>'
          : '<span class="pill pill-ok" title="Present on disk but not tracked as EbiFetch-owned (will not be removed if unchecked)">Installed (Local)</span>';
      }
      else if (checked && !m.installedOnDisk) pill = '<span class="pill pill-warn">Will Download</span>';
      else if (!checked && m.managedOnDisk) pill = '<span class="pill pill-warn">Will Remove</span>';

      const href = safeHttpUrl(m.forgeUrl);
      const title = href
        ? `<a href="${escapeHtml(href)}" target="_blank" rel="noreferrer">${escapeHtml(m.name)}</a>`
        : escapeHtml(m.name);

      return `
        <div class="mod-row">
          <div class="mod-main">
            <input type="checkbox" data-mod-id="${escapeHtml(m.id)}" ${checked ? 'checked' : ''} />
            <div>
              <div class="mod-title">${title} <span class="muted small">v${escapeHtml(m.version)}</span> ${pill}</div>
              ${m.description ? `<div class="mod-desc">${escapeHtml(m.description)}</div>` : ''}
            </div>
          </div>
          <div class="mod-meta">
            <div>${formatBytes(m.clientBytes)}</div>
            <div>${m.clientFiles} file(s)</div>
          </div>
        </div>`;
    }).join('');

    els.optionalList.querySelectorAll('input[type="checkbox"]').forEach(cb => {
      cb.addEventListener('change', () => {
        const id = cb.dataset.modId;
        if (cb.checked) state.enabled.add(id);
        else state.enabled.delete(id);
        renderLists();
      });
    });
  }

  if (state.enforcedMods.length === 0) {
    els.enforcedList.innerHTML = '<p class="muted small">No enforced mods loaded yet.</p>';
  } else {
    els.enforcedList.innerHTML = state.enforcedMods.map(m => {
      const href = safeHttpUrl(m.forgeUrl);
      const title = href
        ? `<a href="${escapeHtml(href)}" target="_blank" rel="noreferrer">${escapeHtml(m.name)}</a>`
        : escapeHtml(m.name);
      const pill = m.installedOnDisk
        ? '<span class="pill pill-ok">Synced</span>'
        : '<span class="pill pill-warn">Pending Sync</span>';

      return `
        <div class="mod-row">
          <div class="mod-main">
            <div>
              <div class="mod-title">${title} <span class="muted small">v${escapeHtml(m.version)}</span> ${pill}</div>
              ${m.description ? `<div class="mod-desc">${escapeHtml(m.description)}</div>` : ''}
            </div>
          </div>
          <div class="mod-meta">
            <div>${formatBytes(m.clientBytes)}</div>
            <div>${m.clientFiles} file(s)</div>
          </div>
        </div>`;
    }).join('');
  }
}

async function loadState(useInputUrl = false, preserveAlert = false) {
  if (!preserveAlert) clearAlert();
  const qs = useInputUrl && els.serverUrl.value.trim()
    ? `?serverUrl=${encodeURIComponent(els.serverUrl.value.trim())}`
    : '';
  try {
    const res = await fetch(`/api/state${qs}`);
    const data = await res.json();
    state.csrfToken = data.csrfToken || res.headers.get('X-EbiFetch-CSRF') || state.csrfToken;
    state.sptUpdate = data.sptUpdate || null;
    const localVer = state.sptUpdate && state.sptUpdate.localVersion;
    els.sptRoot.textContent = localVer
      ? `SPT ${localVer} · Root: ${data.sptRoot}`
      : `SPT Root: ${data.sptRoot}`;
    renderSptBanner(state.sptUpdate);
    if (!useInputUrl) {
      els.serverUrl.value = data.prefs.serverUrl || '';
      els.profileId.value = data.prefs.profileId || '';
      els.uploadToken.value = data.prefs.uploadToken || '';
      els.uploadLogs.checked = !!data.prefs.uploadLogs;
    }
    const hadModsBefore = state.optionalMods.length > 0;
    state.enforcedMods = data.enforcedMods || [];
    state.optionalMods = data.optionalMods || [];

    const sourceIds = useInputUrl && hadModsBefore
      ? Array.from(state.enabled)
      : [
          ...state.optionalMods.filter(m => m.enabled).map(m => m.id),
          ...(data.prefs.enabledOptionalMods || []),
        ];
    const reconciled = new Set();
    for (const id of sourceIds) {
      const lower = String(id).toLowerCase();
      const match = state.optionalMods.find(m => m.id.toLowerCase() === lower);
      reconciled.add(match ? match.id : id);
    }
    state.enabled = reconciled;
    if (data.manifestError) {
      showAlert('err', `Could not load server manifest: ${data.manifestError}`);
    }
    renderLists();
  } catch (err) {
    showAlert('err', `Failed to query local helper: ${err.message}`);
  }
}

function setBusy(busy) {
  els.btnSync.disabled = busy;
  els.btnReload.disabled = busy;
  els.btnUploadLogs.disabled = busy;
  els.btnUpdateSpt.disabled = busy;
}

function renderSptBanner(info) {
  if (!info) {
    els.sptBanner.classList.add('hidden');
    return;
  }
  if (info.canUpdate && info.release) {
    els.sptBanner.className = 'card spt-banner spt-banner-action';
    els.sptBannerTitle.textContent = `SPT Update Available: ${info.localVersion} → ${info.serverVersion}`;
    els.sptBannerDesc.textContent =
      `Server is running SPT ${info.serverVersion} (${formatBytes(info.release.size)}, EFT build ${info.release.eftBuild}). Close Escape From Tarkov and SPT Launcher before updating.`;
    els.btnUpdateSpt.textContent = `Update SPT to ${info.serverVersion}`;
    els.btnUpdateSpt.classList.remove('hidden');
    return;
  }
  if (info.serverVersion && !info.upToDate && info.reason) {
    els.sptBanner.className = 'card spt-banner spt-banner-note';
    els.sptBannerTitle.textContent = info.localVersion
      ? `SPT Version Mismatch (${info.localVersion} vs server ${info.serverVersion})`
      : `Server SPT Version: ${info.serverVersion}`;
    els.sptBannerDesc.textContent = info.reason;
    els.btnUpdateSpt.classList.add('hidden');
    return;
  }
  els.sptBanner.classList.add('hidden');
}

async function runSync() {
  clearAlert();
  const payload = buildPrefsPayload();
  if (!payload.serverUrl) {
    showAlert('err', 'Enter your SPT server URL (e.g. https://127.0.0.1:6969) before syncing.');
    return;
  }

  setBusy(true);
  els.progressPanel.classList.remove('hidden');
  els.progressPhase.textContent = 'Starting sync…';
  els.progressCount.textContent = '';
  els.progressFill.style.width = '5%';
  els.progressFile.textContent = '';

  try {
    const res = await fetch('/api/sync', {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'X-EbiFetch-CSRF': state.csrfToken,
      },
      body: JSON.stringify(payload),
    });

    if (!res.ok) {
      const err = await res.json().catch(() => ({}));
      throw new Error(err.error || `HTTP ${res.status}`);
    }

    const reader = res.body.getReader();
    const decoder = new TextDecoder();
    let buf = '';

    while (true) {
      const { value, done } = await reader.read();
      if (done) break;
      buf += decoder.decode(value, { stream: true });
      const lines = buf.split('\n');
      buf = lines.pop() || '';
      for (const line of lines) {
        if (!line.trim()) continue;
        const ev = JSON.parse(line);
        if (ev.type === 'progress') {
          els.progressPhase.textContent = ev.phase || 'Syncing…';
          if (ev.total > 0) {
            const pct = Math.min(100, Math.round((ev.completed / ev.total) * 100));
            els.progressFill.style.width = `${pct}%`;
            els.progressCount.textContent = `${ev.completed} / ${ev.total}`;
          }
          if (ev.file) els.progressFile.textContent = ev.file;
        } else if (ev.type === 'error') {
          throw new Error(ev.message || 'Sync failed');
        } else if (ev.type === 'done' && ev.result) {
          els.progressFill.style.width = '100%';
          els.progressPhase.textContent = 'Sync complete';
          const r = ev.result;
          let msg = `Sync complete: +${r.added} added, ~${r.updated} updated, -${r.removed} removed, ${r.skippedConfig} config(s) preserved.`;
          if (r.uploadedLogs && r.uploadedLogs.length > 0) {
            msg += ` Uploaded ${r.uploadedLogs.length} log(s).`;
          } else if (r.logUploadError) {
            msg += ` (Log upload warning: ${r.logUploadError})`;
          }
          showAlert('ok', msg);
        }
      }
    }

    await loadState(false, true);
  } catch (err) {
    showAlert('err', `Sync failed: ${err.message}`);
  } finally {
    setBusy(false);
  }
}

async function runSptUpdate() {
  clearAlert();
  const info = state.sptUpdate;
  const serverUrl = els.serverUrl.value.trim();
  if (!serverUrl || !info || !info.canUpdate || !info.release) {
    showAlert('err', 'No eligible SPT update is available.');
    return;
  }

  const ok = window.confirm(
    `Update SPT from ${info.localVersion} to ${info.serverVersion} (${formatBytes(info.release.size)})?\n\nMake sure Escape From Tarkov and SPT Launcher are closed before continuing.`
  );
  if (!ok) return;

  setBusy(true);
  els.progressPanel.classList.remove('hidden');
  els.progressPhase.textContent = `Preparing SPT ${info.serverVersion} update…`;
  els.progressCount.textContent = '';
  els.progressFill.style.width = '5%';
  els.progressFile.textContent = '';

  try {
    const res = await fetch('/api/update-spt', {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'X-EbiFetch-CSRF': state.csrfToken,
      },
      body: JSON.stringify({ serverUrl }),
    });

    if (!res.ok) {
      const err = await res.json().catch(() => ({}));
      throw new Error(err.error || `HTTP ${res.status}`);
    }

    const reader = res.body.getReader();
    const decoder = new TextDecoder();
    let buf = '';

    while (true) {
      const { value, done } = await reader.read();
      if (done) break;
      buf += decoder.decode(value, { stream: true });
      const lines = buf.split('\n');
      buf = lines.pop() || '';
      for (const line of lines) {
        if (!line.trim()) continue;
        const ev = JSON.parse(line);
        if (ev.type === 'progress') {
          els.progressPhase.textContent = ev.phase || 'Updating SPT…';
          if (ev.total > 0) {
            const pct = Math.min(100, Math.round((ev.completed / ev.total) * 100));
            els.progressFill.style.width = `${pct}%`;
            els.progressCount.textContent = `${ev.completed} / ${ev.total}`;
          } else {
            els.progressCount.textContent = '';
          }
          if (ev.file) els.progressFile.textContent = ev.file;
        } else if (ev.type === 'error') {
          throw new Error(ev.message || 'SPT update failed');
        } else if (ev.type === 'done' && ev.sptUpdate) {
          els.progressFill.style.width = '100%';
          els.progressPhase.textContent = 'SPT update complete';
          const r = ev.sptUpdate;
          showAlert(
            'ok',
            `Updated SPT from ${r.fromVersion} to ${r.toVersion} (${r.updatedFiles} files updated, ${r.skippedConfigs} config(s) preserved). Click "Save & Sync Now" to verify mods.`
          );
        }
      }
    }

    await loadState(true, true);
  } catch (err) {
    showAlert('err', `SPT update failed: ${err.message}`);
  } finally {
    setBusy(false);
  }
}

async function uploadLogsNow() {
  clearAlert();
  const payload = buildPrefsPayload();
  if (!payload.serverUrl) {
    showAlert('err', 'Enter your SPT server URL before uploading logs.');
    return;
  }
  if (!payload.profileId) {
    showAlert('err', 'Profile ID is required to upload logs.');
    return;
  }

  setBusy(true);
  try {
    const res = await fetch('/api/upload-logs', {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'X-EbiFetch-CSRF': state.csrfToken,
      },
      body: JSON.stringify(payload),
    });
    const data = await res.json().catch(() => ({}));
    if (!res.ok) {
      throw new Error(data.error || `HTTP ${res.status}`);
    }
    const uploaded = data.uploaded || [];
    if (uploaded.length === 0) {
      showAlert('err', 'No client log files (LogOutput.log / Player.log) were found to upload.');
    } else {
      showAlert('ok', `Uploaded ${uploaded.length} log file(s): ${uploaded.join(', ')}.`);
    }
  } catch (err) {
    showAlert('err', `Log upload failed: ${err.message}`);
  } finally {
    setBusy(false);
  }
}

els.search.addEventListener('input', renderLists);
els.btnUploadLogs.addEventListener('click', uploadLogsNow);
els.btnReload.addEventListener('click', () => loadState(true));
els.btnSync.addEventListener('click', runSync);
els.btnUpdateSpt.addEventListener('click', runSptUpdate);

loadState(false);
