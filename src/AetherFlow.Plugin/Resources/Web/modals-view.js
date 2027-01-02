import {
  KEYBOARD_SHORTCUTS,
  filterTemplates,
  isBundleShareCode,
  isShareCode,
  normalizeLanguageSetting,
  normalizeTrigger,
  summarizeExtensions,
  validateTriggerHotkey
} from './graph-store.js';
import {
  escapeHtml
} from './studio-helpers.js';

export function syncModalFocusStack(stack, el, isOpen, activeElement, bodyEl = (typeof document !== 'undefined' ? document.body : null)) {
  if (!el || !Array.isArray(stack)) return;
  const idx = stack.findIndex((entry) => entry.el === el);
  if (isOpen) {
    if (idx === -1) {
      const opener = activeElement && activeElement !== bodyEl
        ? activeElement
        : null;
      stack.push({ el, opener });
    }
    return;
  }
  if (idx === -1) return;
  const wasTop = idx === stack.length - 1;
  const [removed] = stack.splice(idx, 1);
  if (!wasTop) return;

  if (stack.length === 0) {
    if (removed && removed.opener && removed.opener.isConnected && typeof removed.opener.focus === 'function') {
      removed.opener.focus();
    }
    return;
  }

  const parent = stack[stack.length - 1].el;
  if (
    removed &&
    removed.opener &&
    removed.opener.isConnected &&
    typeof removed.opener.focus === 'function' &&
    (!parent || typeof parent.contains !== 'function' || parent.contains(removed.opener))
  ) {
    removed.opener.focus();
    return;
  }

  if (parent && typeof parent.querySelector === 'function') {
    const firstFocusable = parent.querySelector('button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])');
    if (firstFocusable && typeof firstFocusable.focus === 'function') {
      firstFocusable.focus();
      return;
    }
  }
  if (parent && typeof parent.focus === 'function') {
    parent.focus();
  }
}

export function createModalsView(ctx) {
  const {
    $,
    applyExtensionsPayload,
    applyServerSettings,
    closeAlignMenu,
    closeContextMenu,
    closeQuickNodePicker,
    copyText,
    createLanPairingCode,
    els,
    installSamplePack,
    openImportPackDialog,
    refreshLanRemoteState,
    refreshWorkflowList,
    reloadExtensionPacks,
    renameLanDevice,
    renderCanvas,
    requestClearHistory,
    revokeAllLanDevices,
    revokeLanDevice,
    rpc,
    saveWorkflow,
    scheduleValidation,
    showToast,
    showView,
    state,
    stopLanQrTimer,
    store,
    t,
    token
  } = ctx;

  async function openSettingsModal(tab = null) {
    if (tab) state.settingsTab = tab;
    if (state.connected) {
      const [liveSettings, extPayload] = await Promise.all([
        rpc('settings.get').catch(() => null),
        rpc('extensions.list').catch(() => null)
      ]);
      if (liveSettings) applyServerSettings(liveSettings);
      if (extPayload) applyExtensionsPayload(extPayload);
    }
    state.settingsDraft = { ...state.settings };
    renderSettingsModal();
    els.settingsBackdrop.classList.remove('hidden');
    if (state.connected && state.settingsTab === 'server' && typeof refreshLanRemoteState === 'function') {
      refreshLanRemoteState();
    }
  }

  function renderSettingsModal() {
    const d = state.settingsDraft;
    document.querySelectorAll('[data-settings-tab]').forEach((btn) => {
      btn.classList.toggle('active', btn.dataset.settingsTab === state.settingsTab);
    });
    const c = els.settingsContent;
    c.innerHTML = '';

    if (state.settingsTab === 'safety') {
      c.innerHTML = `
        <div class="section-label">Global Safety Supervisor (Plugin Configuration)</div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Abort Workflow on Logout</span><span class="switch"><input id="set-logout" type="checkbox" ${d.abortOnLogout ? 'checked' : ''} /><span class="switch-track"></span></span></label>
          <div class="field-help">Immediately cancels active execution if the character logs out of FFXIV (<code>AbortOnLogout</code>).</div>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Pause Workflow on Death</span><span class="switch"><input id="set-death" type="checkbox" ${d.pauseOnDeath ? 'checked' : ''} /><span class="switch-track"></span></span></label>
          <div class="field-help">Pauses active execution if the player becomes unconscious (<code>PauseOnDeath</code>).</div>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Pause Workflow on Unexpected Zone Change</span><span class="switch"><input id="set-zone" type="checkbox" ${d.pauseOnZoneChange ? 'checked' : ''} /><span class="switch-track"></span></span></label>
          <div class="field-help">Halts execution when TerritoryType changes unexpectedly (<code>PauseOnZoneChange</code>).</div>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Pause Workflow on Cutscene</span><span class="switch"><input id="set-cutscene" type="checkbox" ${d.pauseOnCutscene ? 'checked' : ''} /><span class="switch-track"></span></span></label>
          <div class="field-help">Pauses execution when entering an FFXIV cutscene (<code>PauseOnCutscene</code>).</div>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Pause Workflow on Duty Finder Pop</span><span class="switch"><input id="set-dutypop" type="checkbox" ${d.pauseOnDutyPop ? 'checked' : ''} /><span class="switch-track"></span></span></label>
          <div class="field-help">Pauses execution when <code>ContentsFinderConfirm</code> opens (<code>PauseOnDutyPop</code>).</div>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Pause Workflow on Incoming Tell (Opt-In)</span><span class="switch"><input id="set-tell" type="checkbox" ${d.pauseOnTell ? 'checked' : ''} /><span class="switch-track"></span></span></label>
          <div class="field-help">Pauses execution when a new incoming Tell arrives after run start (<code>PauseOnTell</code>).</div>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Abort Workflow Immediately on GM Chat</span><span class="switch"><input id="set-gmchat" type="checkbox" ${d.pauseOnGmChat ? 'checked' : ''} /><span class="switch-track"></span></span></label>
          <div class="field-help">Immediately stops execution if any GM chat message arrives (<code>PauseOnGmChat</code>).</div>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Auto-Disarm Triggers on Emergency Stop</span><span class="switch"><input id="set-disarm-triggers" type="checkbox" ${d.disarmTriggersOnEmergencyStop ? 'checked' : ''} /><span class="switch-track"></span></span></label>
          <div class="field-help">Automatically disarms all workflow triggers when Emergency Stop or <code>/af stop</code> fires (<code>DisarmTriggersOnEmergencyStop</code>).</div>
        </div>
        <div class="section-label">Stuck Loop Watchdog &amp; Compact Mini-HUD</div>
        <div class="field-group">
          <div class="field-label-row"><label class="field-label">Stuck Loop Watchdog Threshold</label><span class="mono" style="font-size:10.5px;color:var(--muted);">0 = off, or 5 – 100</span></div>
          <input id="set-watchdog" class="input tabular" type="number" min="0" max="100" step="1" value="${d.stuckWatchdogThreshold}" />
          <div class="field-help">Pauses if the same <code>game.*</code> action node repeats N consecutive times without changing Territory, Gil, Leves, or visible UI addons (<code>StuckWatchdogThreshold</code>).</div>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Auto-Show Compact Pinned Mini-HUD While Running</span><span class="switch"><input id="set-minihud" type="checkbox" ${d.showMiniHudWhenRunning ? 'checked' : ''} /><span class="switch-track"></span></span></label>
          <div class="field-help">Automatically shows the compact in-game Mini-HUD overlay (<code>/af mini</code>) while a workflow is running or paused (<code>ShowMiniHudWhenRunning</code>).</div>
        </div>
        <div class="section-label">Execution Defaults</div>
        <div class="field-group">
          <div class="resilience-grid" style="grid-template-columns:1fr 1fr 1fr;">
            <div><label class="field-label" style="display:block;margin-bottom:5px;font-size:11px;">Emergency Stop Hotkey</label><input id="set-hotkey" class="input mono" readonly value="${escapeHtml(d.emergencyStopHotkey)}" /></div>
            <div><label class="field-label" style="display:block;margin-bottom:5px;font-size:11px;">Default Timeout (ms)</label><input id="set-timeout" class="input tabular" type="number" min="0" step="500" value="${d.defaultNodeTimeoutMs}" /></div>
            <div><label class="field-label" style="display:block;margin-bottom:5px;font-size:11px;">Default Max Retries</label><input id="set-retries" class="input tabular" type="number" min="0" max="20" value="${d.defaultMaxRetries}" /></div>
          </div>
        </div>
      `;
      c.querySelector('#set-logout').addEventListener('change', (e) => { d.abortOnLogout = e.target.checked; });
      c.querySelector('#set-death').addEventListener('change', (e) => { d.pauseOnDeath = e.target.checked; });
      c.querySelector('#set-zone').addEventListener('change', (e) => { d.pauseOnZoneChange = e.target.checked; });
      c.querySelector('#set-cutscene').addEventListener('change', (e) => { d.pauseOnCutscene = e.target.checked; });
      c.querySelector('#set-dutypop').addEventListener('change', (e) => { d.pauseOnDutyPop = e.target.checked; });
      c.querySelector('#set-tell').addEventListener('change', (e) => { d.pauseOnTell = e.target.checked; });
      c.querySelector('#set-gmchat').addEventListener('change', (e) => { d.pauseOnGmChat = e.target.checked; });
      c.querySelector('#set-disarm-triggers').addEventListener('change', (e) => { d.disarmTriggersOnEmergencyStop = e.target.checked; });
      c.querySelector('#set-watchdog').addEventListener('input', (e) => {
        const parsed = parseInt(e.target.value, 10);
        d.stuckWatchdogThreshold = Number.isFinite(parsed) && parsed > 0 ? Math.min(100, Math.max(5, parsed)) : 0;
      });
      c.querySelector('#set-minihud').addEventListener('change', (e) => { d.showMiniHudWhenRunning = e.target.checked; });
      c.querySelector('#set-timeout').addEventListener('input', (e) => { d.defaultNodeTimeoutMs = Math.max(0, parseInt(e.target.value, 10) || 0); });
      c.querySelector('#set-retries').addEventListener('input', (e) => { d.defaultMaxRetries = Math.max(0, parseInt(e.target.value, 10) || 0); });
    } else if (state.settingsTab === 'server') {
      const lanEnabled = Boolean(d.lanRemoteEnabled);
      const lanBind = typeof d.lanRemoteBindAddress === 'string' ? d.lanRemoteBindAddress : '';
      const lanPort = Number.isFinite(Number(d.lanRemotePort)) && Number(d.lanRemotePort) > 0
        ? Math.min(65535, Math.max(1024, Math.trunc(Number(d.lanRemotePort))))
        : 38413;
      const lanAllowTriggers = d.lanRemoteAllowTriggerArming !== false;
      const lanAllowStep = d.lanRemoteAllowDebugStep !== false;
      const lanPersist = d.lanRemotePersistPairedDevices !== false;
      d.lanRemoteEnabled = lanEnabled;
      d.lanRemoteBindAddress = lanBind;
      d.lanRemotePort = lanPort;
      d.lanRemoteAllowTriggerArming = lanAllowTriggers;
      d.lanRemoteAllowDebugStep = lanAllowStep;
      d.lanRemotePersistPairedDevices = lanPersist;

      const lanStatus = state.lanRemoteStatus;
      const isLanRunning = Boolean(lanStatus && lanStatus.isRunning);
      const lanInterfaces = Array.isArray(state.lanRemoteInterfaces) ? state.lanRemoteInterfaces : [];
      const ifaceOptionsHtml = [
        `<option value="" ${lanBind === '' ? 'selected' : ''}>${escapeHtml(t('remote.autoAddress', null, 'Auto (Preferred Private LAN)'))}</option>`,
        ...lanInterfaces.map((iface) => {
          const addr = String(iface.address || '');
          const name = String(iface.name || '');
          const kind = String(iface.kind || 'lan');
          const pref = iface.isPreferred ? ' *' : '';
          return `<option value="${escapeHtml(addr)}" ${lanBind === addr ? 'selected' : ''}>${escapeHtml(`${addr} (${name} · ${kind})${pref}`)}</option>`;
        })
      ];
      if (lanBind && !lanInterfaces.some((i) => String(i.address || '') === lanBind)) {
        ifaceOptionsHtml.push(`<option value="${escapeHtml(lanBind)}" selected>${escapeHtml(`${lanBind} (Configured)`)}</option>`);
      }

      const statusText = isLanRunning && lanStatus.remoteUrl
        ? t('remote.listeningOn', { 0: lanStatus.remoteUrl }, `Listening on ${lanStatus.remoteUrl}`)
        : t('remote.stopped', null, 'Stopped');
      const statusBorder = isLanRunning ? 'var(--success-border)' : 'var(--border)';
      const statusBg = isLanRunning ? 'var(--success-soft)' : 'transparent';
      const statusColor = isLanRunning ? 'var(--success)' : 'var(--muted)';
      const lastErrorHtml = lanStatus && lanStatus.lastError
        ? `<div class="field-help" style="color:var(--danger-text);margin-top:4px;">${escapeHtml(lanStatus.lastError)}</div>`
        : '';

      const pairing = state.lanRemotePairing;
      const remainingSec = pairing && pairing.expiresAtUtc
        ? Math.max(0, Math.ceil((Date.parse(pairing.expiresAtUtc) - Date.now()) / 1000))
        : 0;
      const showPairing = Boolean(isLanRunning && pairing && pairing.qrSvg && remainingSec > 0);
      const devices = lanStatus && Array.isArray(lanStatus.devices) ? lanStatus.devices : [];

      const devicesHtml = devices.length === 0
        ? `<div class="empty-note">${escapeHtml(t('remote.noPairedDevices', null, 'No phones paired yet.'))}</div>`
        : devices.map((dev) => {
            const isEditing = state.lanRemoteEditingDeviceId === dev.deviceId;
            const statusPill = dev.isConnected
              ? `<span class="chip chip-ok" style="font-size:10.5px;">${escapeHtml(t('remote.connected', null, 'Connected'))}</span>`
              : `<span class="chip" style="font-size:10.5px;color:var(--muted);">${escapeHtml(t('remote.offline', null, 'Offline'))}</span>`;
            const mainCol = isEditing
              ? `<input id="remote-rename-input" class="input" type="text" maxlength="48" value="${escapeHtml(state.lanRemoteRenameDraft)}" style="height:28px;font-size:12px;" />`
              : `<div style="display:flex;align-items:center;gap:8px;min-width:0;flex-wrap:wrap;"><strong style="font-size:12.5px;">${escapeHtml(dev.label || 'Phone')}</strong><span class="mono" style="font-size:11px;color:var(--muted);">${escapeHtml(dev.remoteIp || '')}</span>${statusPill}</div>`;
            const actionCol = isEditing
              ? `<div style="display:flex;gap:6px;flex-shrink:0;">
                   <button type="button" class="btn btn-primary btn-xs btn-lan-rename-save" data-device-id="${escapeHtml(dev.deviceId)}" ${state.lanRemoteBusy ? 'disabled' : ''}>${escapeHtml(t('nav.save', null, 'Save'))}</button>
                   <button type="button" class="btn btn-xs btn-lan-rename-cancel">${escapeHtml(t('common.cancel', null, 'Cancel'))}</button>
                 </div>`
              : `<div style="display:flex;gap:6px;flex-shrink:0;">
                   <button type="button" class="btn btn-xs btn-lan-rename-start" data-device-id="${escapeHtml(dev.deviceId)}" data-device-label="${escapeHtml(dev.label || '')}" ${state.lanRemoteBusy ? 'disabled' : ''}>${escapeHtml(t('remote.rename', null, 'Rename'))}</button>
                   <button type="button" class="btn btn-danger-soft btn-xs btn-lan-revoke" data-device-id="${escapeHtml(dev.deviceId)}" ${state.lanRemoteBusy ? 'disabled' : ''}>${escapeHtml(t('remote.revoke', null, 'Revoke'))}</button>
                 </div>`;
            return `<div style="display:flex;align-items:center;justify-content:space-between;gap:10px;padding:8px 0;border-top:1px solid var(--border);">${mainCol}${actionCol}</div>`;
          }).join('');

      c.innerHTML = `
        <div class="section-label">Embedded Loopback Web Server</div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Auto-Start Web Server on Plugin Load</span><span class="switch"><input id="set-autostart" type="checkbox" ${d.autoStartWebServer ? 'checked' : ''} /><span class="switch-track"></span></span></label>
          <div class="field-help">Starts the pure .NET TcpListener + WebSocket server automatically when AetherFlow loads (Wine / Linux compatible).</div>
        </div>
        <div class="field-group">
          <div class="field-label-row"><label class="field-label">Preferred Localhost Port</label><span class="mono" style="font-size:10.5px;color:var(--muted);">1024 – 65535</span></div>
          <input id="set-port" class="input mono tabular" type="number" min="1024" max="65535" value="${d.webServerPort}" />
          <div class="field-help">Bound strictly to <code>127.0.0.1</code> (never exposed on LAN). Restart the server from the in-game UI to rebind.</div>
        </div>
        <div class="field-group" style="border-color:var(--success-border);background:var(--success-soft);">
          <div class="field-label" style="color:var(--success);">Loopback Security Active</div>
          <div class="field-help" style="color:var(--text-secondary);">256-bit per-session token required on every WebSocket upgrade. Strict <code>Host</code> and <code>Origin</code> matching enforced.</div>
        </div>

        <div class="section-label" style="margin-top:16px;">${escapeHtml(t('hud.lanRemoteCard', null, 'Phone Remote (LAN)'))}</div>
        <div class="field-group" style="border-color:var(--warning-border);background:var(--warning-soft);">
          <div class="field-label" style="color:var(--warning-text);">Plaintext LAN Companion Warning</div>
          <div class="field-help" style="color:var(--text-secondary);">${escapeHtml(t('remote.lanWarning', null, 'Trusted home Wi-Fi only. Traffic is unencrypted HTTP with Runner-only permissions.'))}</div>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">${escapeHtml(t('remote.enableLan', null, 'Enable LAN Phone Remote'))}</span><span class="switch"><input id="set-lan-enabled" type="checkbox" ${lanEnabled ? 'checked' : ''} /><span class="switch-track"></span></span></label>
          <div class="field-help">Save settings to apply listener start, stop, or interface/port changes.</div>
        </div>
        <div class="field-group">
          <div class="field-label-row">
            <label class="field-label" for="set-lan-bind">${escapeHtml(t('remote.bindAddress', null, 'Network Interface'))}</label>
            <button id="btn-lan-refresh-ifaces" type="button" class="btn btn-xs" ${!state.connected ? 'disabled' : ''}>${escapeHtml(t('common.refresh', null, 'Refresh'))}</button>
          </div>
          <select id="set-lan-bind" class="input">${ifaceOptionsHtml.join('')}</select>
        </div>
        <div class="field-group">
          <div class="field-label-row"><label class="field-label" for="set-lan-port">${escapeHtml(t('remote.port', null, 'Remote Port'))}</label><span class="mono" style="font-size:10.5px;color:var(--muted);">1024 – 65535</span></div>
          <input id="set-lan-port" class="input mono tabular" type="number" min="1024" max="65535" value="${lanPort}" />
          <div class="field-help">${escapeHtml(t('remote.firewallHint', { 0: lanPort }, `Allow inbound TCP port ${lanPort} on your Private network profile in Windows Firewall.`))}</div>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">${escapeHtml(t('remote.allowTriggerArming', null, 'Allow phone to arm and disarm triggers'))}</span><span class="switch"><input id="set-lan-triggers" type="checkbox" ${lanAllowTriggers ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">${escapeHtml(t('remote.allowDebugStep', null, 'Allow phone to step, pause-start, and set breakpoints'))}</span><span class="switch"><input id="set-lan-step" type="checkbox" ${lanAllowStep ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">${escapeHtml(t('remote.persistDevices', null, 'Keep paired devices across restarts (salted hash)'))}</span><span class="switch"><input id="set-lan-persist" type="checkbox" ${lanPersist ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        </div>
        <div class="field-group" style="border-color:${statusBorder};background:${statusBg};">
          <div class="field-label-row">
            <span class="field-label" style="color:${statusColor};">${escapeHtml(statusText)}</span>
            <button id="btn-lan-pair" type="button" class="btn btn-primary btn-xs" ${!state.connected || !isLanRunning || state.lanRemoteBusy ? 'disabled' : ''}>${escapeHtml(t('remote.pairPhone', null, 'Pair Phone (QR Code)'))}</button>
          </div>
          ${lastErrorHtml}
          ${showPairing ? `
            <div style="margin-top:12px;display:flex;gap:14px;align-items:center;flex-wrap:wrap;">
              <div id="remote-qr-box" style="background:#ffffff;padding:12px;border-radius:10px;line-height:0;display:inline-block;"></div>
              <div style="display:flex;flex-direction:column;gap:8px;min-width:180px;">
                <div id="remote-qr-countdown" class="mono" style="font-size:12px;color:${remainingSec <= 20 ? 'var(--warning-text)' : 'var(--success)'};">${escapeHtml(t('remote.qrExpiresIn', { 0: remainingSec }, `QR expires in ${remainingSec}s`))}</div>
                <div style="display:flex;gap:8px;flex-wrap:wrap;">
                  <button id="btn-lan-copy-pair-url" type="button" class="btn btn-xs">${escapeHtml(t('remote.copyPairUrl', null, 'Copy Pairing URL'))}</button>
                  <button id="btn-lan-refresh-qr" type="button" class="btn btn-xs" ${state.lanRemoteBusy ? 'disabled' : ''}>${escapeHtml(t('common.refresh', null, 'Refresh'))} QR</button>
                </div>
              </div>
            </div>
          ` : ''}
        </div>
        <div class="field-group">
          <div class="field-label-row">
            <span class="field-label">${escapeHtml(t('remote.pairedDevices', null, 'Paired Devices'))} (${devices.length})</span>
            <button id="btn-lan-revoke-all" type="button" class="btn btn-danger-soft btn-xs" ${!state.connected || devices.length === 0 || state.lanRemoteBusy ? 'disabled' : ''}>${escapeHtml(t('remote.disconnectAll', null, 'Disconnect All'))}</button>
          </div>
          <div>${devicesHtml}</div>
        </div>
      `;

      c.querySelector('#set-autostart').addEventListener('change', (e) => { d.autoStartWebServer = e.target.checked; });
      c.querySelector('#set-port').addEventListener('input', (e) => {
        const n = parseInt(e.target.value, 10);
        if (Number.isFinite(n)) d.webServerPort = Math.min(65535, Math.max(1024, n));
      });
      c.querySelector('#set-lan-enabled').addEventListener('change', (e) => { d.lanRemoteEnabled = e.target.checked; });
      c.querySelector('#set-lan-bind').addEventListener('change', (e) => { d.lanRemoteBindAddress = e.target.value; });
      c.querySelector('#set-lan-port').addEventListener('input', (e) => {
        const n = parseInt(e.target.value, 10);
        if (Number.isFinite(n)) d.lanRemotePort = Math.min(65535, Math.max(1024, n));
      });
      c.querySelector('#set-lan-triggers').addEventListener('change', (e) => { d.lanRemoteAllowTriggerArming = e.target.checked; });
      c.querySelector('#set-lan-step').addEventListener('change', (e) => { d.lanRemoteAllowDebugStep = e.target.checked; });
      c.querySelector('#set-lan-persist').addEventListener('change', (e) => { d.lanRemotePersistPairedDevices = e.target.checked; });

      c.querySelector('#btn-lan-refresh-ifaces').addEventListener('click', () => {
        if (typeof refreshLanRemoteState === 'function') refreshLanRemoteState();
      });
      c.querySelector('#btn-lan-pair').addEventListener('click', () => {
        if (typeof createLanPairingCode === 'function') createLanPairingCode();
      });
      c.querySelector('#btn-lan-revoke-all').addEventListener('click', () => {
        if (typeof revokeAllLanDevices === 'function') revokeAllLanDevices();
      });

      if (showPairing) {
        const qrBox = c.querySelector('#remote-qr-box');
        if (qrBox && typeof pairing.qrSvg === 'string') {
          const trimmedSvg = pairing.qrSvg.trim();
          if (trimmedSvg.startsWith('<svg') && !/<script/i.test(trimmedSvg) && !/\son[a-z]+\s*=/i.test(trimmedSvg)) {
            qrBox.innerHTML = trimmedSvg;
            const svgEl = qrBox.querySelector('svg');
            if (svgEl) {
              svgEl.style.width = '184px';
              svgEl.style.height = '184px';
              svgEl.style.display = 'block';
            }
          }
        }
        const copyBtn = c.querySelector('#btn-lan-copy-pair-url');
        if (copyBtn) copyBtn.addEventListener('click', () => copyText(pairing.url || '', 'Copied pairing URL'));
        const refreshQrBtn = c.querySelector('#btn-lan-refresh-qr');
        if (refreshQrBtn) refreshQrBtn.addEventListener('click', () => {
          if (typeof createLanPairingCode === 'function') createLanPairingCode();
        });
      } else if (typeof stopLanQrTimer === 'function') {
        stopLanQrTimer();
      }

      const renameInp = c.querySelector('#remote-rename-input');
      if (renameInp) {
        renameInp.addEventListener('input', (e) => { state.lanRemoteRenameDraft = e.target.value; });
        renameInp.addEventListener('keydown', (e) => {
          if (e.key === 'Enter') {
            e.preventDefault();
            const devId = state.lanRemoteEditingDeviceId;
            if (devId && typeof renameLanDevice === 'function') renameLanDevice(devId, renameInp.value);
          } else if (e.key === 'Escape') {
            e.preventDefault();
            state.lanRemoteEditingDeviceId = null;
            state.lanRemoteRenameDraft = '';
            renderSettingsModal();
          }
        });
        renameInp.focus();
      }

      c.querySelectorAll('.btn-lan-rename-start').forEach((btn) => {
        btn.addEventListener('click', () => {
          state.lanRemoteEditingDeviceId = btn.dataset.deviceId || null;
          state.lanRemoteRenameDraft = btn.dataset.deviceLabel || '';
          renderSettingsModal();
        });
      });
      c.querySelectorAll('.btn-lan-rename-cancel').forEach((btn) => {
        btn.addEventListener('click', () => {
          state.lanRemoteEditingDeviceId = null;
          state.lanRemoteRenameDraft = '';
          renderSettingsModal();
        });
      });
      c.querySelectorAll('.btn-lan-rename-save').forEach((btn) => {
        btn.addEventListener('click', () => {
          const devId = btn.dataset.deviceId;
          const val = (renameInp ? renameInp.value : state.lanRemoteRenameDraft) || '';
          if (devId && typeof renameLanDevice === 'function') renameLanDevice(devId, val);
        });
      });
      c.querySelectorAll('.btn-lan-revoke').forEach((btn) => {
        btn.addEventListener('click', () => {
          const devId = btn.dataset.deviceId;
          if (devId && typeof revokeLanDevice === 'function') revokeLanDevice(devId);
        });
      });
    } else if (state.settingsTab === 'canvas') {
      const curLang = normalizeLanguageSetting(d.language);
      c.innerHTML = `
        <div class="section-label">${escapeHtml(t('settings.canvas', null, 'Visual Studio & Wire Rendering'))}</div>
        <div class="field-group">
          <div class="field-label-row"><label class="field-label" for="set-language">${escapeHtml(t('settings.language', null, 'UI Language'))}</label><span class="mono" style="font-size:10.5px;color:var(--muted);">${escapeHtml(t('settings.liveSynced', null, 'Live Synced'))}</span></div>
          <select id="set-language" class="input">
            <option value="auto" ${curLang === 'auto' ? 'selected' : ''}>${escapeHtml(t('settings.languageAuto', null, 'Auto (Match Client / OS)'))}</option>
            <option value="en" ${curLang === 'en' ? 'selected' : ''}>${escapeHtml(t('settings.languageEn', null, 'English (en)'))}</option>
            <option value="zh-TW" ${curLang === 'zh-TW' ? 'selected' : ''}>${escapeHtml(t('settings.languageZhTw', null, '繁體中文 (zh-TW)'))}</option>
            <option value="zh-CN" ${curLang === 'zh-CN' ? 'selected' : ''}>${escapeHtml(t('settings.languageZhCn', null, '简体中文 (zh-CN)'))}</option>
            <option value="ja" ${curLang === 'ja' ? 'selected' : ''}>${escapeHtml(t('settings.languageJa', null, '日本語 (ja)'))}</option>
          </select>
          <div class="field-help">${escapeHtml(t('settings.cjkFontNote', null, "In-game CJK text uses FFXIV's native Axis font when available on your game client (zero bundled TTFs)."))}</div>
        </div>
        <div class="field-group">
          <div class="field-label-row"><label class="field-label">${escapeHtml(t('settings.studioTheme', null, 'Studio Color Theme'))}</label></div>
          <select id="set-theme" class="input"><option value="dark" ${d.theme === 'dark' ? 'selected' : ''}>${escapeHtml(t('settings.themeDarkStudio', null, 'Dark Studio'))}</option><option value="light" ${d.theme === 'light' ? 'selected' : ''}>${escapeHtml(t('settings.themeLightStudio', null, 'Light Studio'))}</option></select>
        </div>
        <div class="field-group">
          <div class="field-label-row"><label class="field-label">${escapeHtml(t('settings.defaultWireStyle', null, 'Default Wire Style'))}</label></div>
          <select id="set-edge-style" class="input">
            <option value="bezier" ${d.defaultEdgeStyle === 'bezier' ? 'selected' : ''}>Smooth Bezier Curve</option>
            <option value="step" ${d.defaultEdgeStyle === 'step' ? 'selected' : ''}>Rounded Step (Orthogonal)</option>
            <option value="straight" ${d.defaultEdgeStyle === 'straight' ? 'selected' : ''}>Straight Line</option>
          </select>
          <div class="field-help">Individual wires can still be customized anytime by clicking or right-clicking them on the canvas.</div>
        </div>
        <div class="field-group">
          <div class="field-label-row"><label class="field-label">${escapeHtml(t('settings.wheelBehavior', null, 'Canvas Scroll Wheel Behavior'))}</label></div>
          <select id="set-wheel-mode" class="input">
            <option value="zoom" ${d.canvasWheelMode === 'zoom' ? 'selected' : ''}>Zoom Toward Cursor (Default)</option>
            <option value="auto" ${d.canvasWheelMode === 'auto' ? 'selected' : ''}>Auto (Trackpad Pan, Mouse Wheel Zoom)</option>
            <option value="pan" ${d.canvasWheelMode === 'pan' ? 'selected' : ''}>Pan Canvas (Ctrl/Cmd + Wheel to Zoom)</option>
          </select>
          <div class="field-help">Pinch-to-zoom (<code>Ctrl/Cmd + Wheel</code>) always zooms toward the cursor in every mode.</div>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Always Float Loop Wires Above Nodes</span><span class="switch"><input id="set-loop-float" type="checkbox" ${d.floatLoopEdgesAboveNodes ? 'checked' : ''} /><span class="switch-track"></span></span></label>
          <div class="field-help">Prevents backward loop connections from hiding behind node cards when nodes are moved close together.</div>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Show Directional Arrows on Wires</span><span class="switch"><input id="set-arrows" type="checkbox" ${d.showEdgeArrows ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Snap Nodes to 24px Grid</span><span class="switch"><input id="set-snap" type="checkbox" ${d.snapToGrid ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Auto-Fit View on Workflow Open</span><span class="switch"><input id="set-autofit" type="checkbox" ${d.autoFitOnOpen ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        </div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Show Canvas Minimap (M)</span><span class="switch"><input id="set-minimap" type="checkbox" ${d.showMinimap !== false ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        </div>
      `;
      c.querySelector('#set-language').addEventListener('change', (e) => { d.language = normalizeLanguageSetting(e.target.value); });
      c.querySelector('#set-theme').addEventListener('change', (e) => { d.theme = e.target.value; });
      c.querySelector('#set-edge-style').addEventListener('change', (e) => { d.defaultEdgeStyle = e.target.value; });
      c.querySelector('#set-wheel-mode').addEventListener('change', (e) => { d.canvasWheelMode = e.target.value; });
      c.querySelector('#set-loop-float').addEventListener('change', (e) => { d.floatLoopEdgesAboveNodes = e.target.checked; });
      c.querySelector('#set-arrows').addEventListener('change', (e) => { d.showEdgeArrows = e.target.checked; });
      c.querySelector('#set-snap').addEventListener('change', (e) => { d.snapToGrid = e.target.checked; });
      c.querySelector('#set-autofit').addEventListener('change', (e) => { d.autoFitOnOpen = e.target.checked; });
      c.querySelector('#set-minimap').addEventListener('change', (e) => { d.showMinimap = e.target.checked; });
    } else if (state.settingsTab === 'extensions') {
      const extList = Array.isArray(state.extensions) ? state.extensions : [];
      const summary = summarizeExtensions(extList);
      const packsDir = state.extensionsPacksDirectory || '<PluginConfigDir>/packs';
      const reloadLabel = state.extensionsReloading
        ? t('ext.reloading', null, 'Reloading…')
        : t('ext.reloadPacks', null, 'Reload Packs');

      const statusLabelFor = (st) => {
        if (st === 'Active') return t('ext.active', null, 'Active');
        if (st === 'PluginMissing') return t('ext.pluginMissing', null, 'Plugin Missing');
        if (st === 'Faulted') return t('ext.faulted', null, 'Faulted');
        return String(st || '');
      };

      const cardsHtml = extList.length === 0
        ? `<div class="empty-note">${escapeHtml(t('ext.emptyHint', null, 'No *.pack.json packs or Tier 3 IPC addons loaded yet. Copy a pack into your packs folder and click Reload Packs, or load a standalone Dalamud addon targeting AetherFlow.RegisterAddon.'))}</div>`
        : extList.map((ext) => {
            const statusClass = ext.status === 'Active'
              ? 'is-active'
              : (ext.status === 'PluginMissing' ? 'is-missing' : 'is-faulted');
            const tierLabel = ext.tier === 'tier3-addon'
              ? t('ext.tier3Addon', null, 'Tier 3 Addon')
              : t('ext.tier1Pack', null, 'Tier 1 Pack');
            const nsChips = ext.stateNamespaces.length > 0
              ? ext.stateNamespaces.map((ns) => `<span class="ext-ns-chip">ext.${escapeHtml(ns)}.*</span>`).join('')
              : '';
            const reqNote = ext.requiredPlugin
              ? `<span>Plugin: <code class="mono">${escapeHtml(ext.requiredPlugin)}</code></span>`
              : '<span>Plugin: <code class="mono">none</code></span>';
            const sourceLabel = ext.tier === 'tier3-addon' ? 'IPC' : 'File';
            const fileNote = ext.sourceFile
              ? `<span>${sourceLabel}: <code class="mono">${escapeHtml(ext.sourceFile)}</code></span>`
              : '';
            const errBlock = ext.error
              ? `<div class="ext-error-box">${escapeHtml(ext.error)}</div>`
              : '';
            return `
              <div class="ext-card">
                <div class="ext-card-head">
                  <div class="ext-card-title">
                    <span class="ext-card-name">${escapeHtml(ext.name)}</span>
                    <span class="mono" style="font-size:10.5px;color:var(--muted);">${escapeHtml(ext.id)} v${escapeHtml(ext.version)}</span>
                    <span class="ext-tier-badge">${escapeHtml(tierLabel)}</span>
                  </div>
                  <span class="ext-status-pill ${statusClass}">${escapeHtml(statusLabelFor(ext.status))}</span>
                </div>
                <div class="ext-meta-row">
                  <span><strong>${ext.nodeCount}</strong> node(s)</span>
                  <span><strong>${ext.stateFieldCount}</strong> state field(s)</span>
                  ${reqNote}
                  ${fileNote}
                  ${nsChips}
                </div>
                ${errBlock}
              </div>
            `;
          }).join('');

      const sampleList = Array.isArray(state.samplePacks) ? state.samplePacks : [];
      const sampleCardsHtml = sampleList.length > 0
        ? `
          <div class="section-label" style="margin-top:4px;">${escapeHtml(t('ext.samplePacksTitle', null, 'Curated Sample Packs'))}</div>
          <div class="ext-sample-grid">
            ${sampleList.map((s) => {
              const busy = state.sampleInstallingId === s.packId;
              const btnLabel = busy
                ? '…'
                : (s.installed ? t('ext.reinstallSample', null, 'Reinstall') : t('ext.installSample', null, 'Install'));
              const badge = s.installed
                ? `<span class="ext-status-pill is-active">${escapeHtml(t('ext.installedBadge', null, 'Installed'))}</span>`
                : '';
              return `
                <div class="ext-sample-card">
                  <div class="ext-sample-card-head">
                    <span class="ext-card-name">${escapeHtml(s.name)}</span>
                    ${badge}
                  </div>
                  <div class="ext-sample-desc">${escapeHtml(s.description || s.fileName)}</div>
                  <div class="ext-meta-row" style="justify-content:space-between;align-items:center;">
                    <span class="mono" style="font-size:10px;color:var(--muted);">${s.nodeCount} node(s) · ${s.stateFieldCount} state</span>
                    <button type="button" class="btn btn-xs ${s.installed ? '' : 'btn-primary'} btn-install-sample" data-sample-id="${escapeHtml(s.packId)}" data-sample-overwrite="${s.installed ? '1' : '0'}" ${busy || !state.connected ? 'disabled' : ''}>${escapeHtml(btnLabel)}</button>
                  </div>
                </div>
              `;
            }).join('')}
          </div>
        `
        : '';

      c.innerHTML = `
        <div class="section-label">${escapeHtml(t('ext.sectionTitle', null, 'Extensions: Declarative Packs (Tier 1) & IPC Addons (Tier 3)'))}</div>
        <div class="field-group">
          <div class="field-label-row">
            <label class="field-label">${escapeHtml(t('ext.packsFolder', null, 'Packs Folder'))}</label>
            <div class="ext-toolbar">
              <button id="btn-copy-packsdir" type="button" class="btn btn-xs">${escapeHtml(t('ext.copyPath', null, 'Copy Path'))}</button>
              <button id="btn-import-pack" type="button" class="btn btn-xs" ${!state.connected ? 'disabled' : ''}>${escapeHtml(t('ext.importPackButton', null, 'Import .pack.json'))}</button>
              <button id="btn-reload-packs" type="button" class="btn btn-primary btn-xs" ${state.extensionsReloading || !state.connected ? 'disabled' : ''}>${escapeHtml(reloadLabel)}</button>
            </div>
          </div>
          <input class="input mono" readonly value="${escapeHtml(packsDir)}" />
          <div class="field-help">Drop <code>*.pack.json</code> manifests into this folder and click <strong>${escapeHtml(t('ext.reloadPacks', null, 'Reload Packs'))}</strong> to register <code>pack.&lt;id&gt;.*</code> nodes. Standalone Dalamud Tier 3 addons register <code>ext.&lt;addon&gt;.*</code> nodes and <code>ext.&lt;namespace&gt;.*</code> state automatically over <code>AetherFlow.*</code> IPC.</div>
        </div>
        ${sampleCardsHtml}
        <div class="ext-summary-strip">
          <div class="ext-stat-pill"><span class="ext-stat-val">${summary.total}</span><span class="ext-stat-lbl">${escapeHtml(t('ext.loaded', null, 'Loaded'))}</span></div>
          <div class="ext-stat-pill"><span class="ext-stat-val" style="color:var(--success);">${summary.active}</span><span class="ext-stat-lbl">${escapeHtml(t('ext.active', null, 'Active'))}</span></div>
          <div class="ext-stat-pill"><span class="ext-stat-val" style="color:var(--warning-text);">${summary.pluginMissing}</span><span class="ext-stat-lbl">${escapeHtml(t('ext.pluginMissing', null, 'Plugin Missing'))}</span></div>
          <div class="ext-stat-pill"><span class="ext-stat-val" style="color:var(--danger-text);">${summary.faulted}</span><span class="ext-stat-lbl">${escapeHtml(t('ext.faulted', null, 'Faulted'))}</span></div>
        </div>
        <div class="ext-list">${cardsHtml}</div>
      `;
      c.querySelector('#btn-copy-packsdir').addEventListener('click', () => copyText(state.extensionsPacksDirectory || ''));
      c.querySelector('#btn-import-pack').addEventListener('click', () => openImportPackDialog());
      c.querySelector('#btn-reload-packs').addEventListener('click', () => reloadExtensionPacks());
      c.querySelectorAll('.btn-install-sample').forEach((btn) => {
        btn.addEventListener('click', () => {
          const packId = btn.dataset.sampleId;
          const overwrite = btn.dataset.sampleOverwrite === '1';
          if (packId) installSamplePack(packId, overwrite);
        });
      });
    } else {
      const presetValues = [50, 100, 250, 500, 1000];
      const presetChipsHtml = presetValues
        .map((n) => `<button type="button" class="preset-chip ${d.maxExecutionHistoryRecords === n ? 'active' : ''}" data-hist-preset="${n}">${n}</button>`)
        .join('');
      c.innerHTML = `
        <div class="section-label">Execution History Retention</div>
        <div class="field-group">
          <label class="switch-row"><span class="field-label">Persist Execution History Across Restarts</span><span class="switch"><input id="set-persist-history" type="checkbox" ${d.persistExecutionHistory ? 'checked' : ''} /><span class="switch-track"></span></span></label>
          <div class="field-help">Writes structured execution summaries, step traces, and scoped logs off-thread under the plugin config <code>history/</code> directory.</div>
        </div>
        <div class="field-group">
          <div class="field-label-row"><label class="field-label">Max Stored Execution Records</label><span class="mono" style="font-size:10.5px;color:var(--muted);">10 – 1000</span></div>
          <input id="set-max-history" class="input tabular" type="number" min="10" max="1000" step="10" value="${d.maxExecutionHistoryRecords}" />
          <div class="preset-chips-row">${presetChipsHtml}</div>
          <div class="field-help">Lowering this limit immediately prunes oldest records and run trace files on save.</div>
        </div>
        <div class="field-group">
          <div class="field-label-row"><label class="field-label">Max Logs Per Run Record</label><span class="mono" style="font-size:10.5px;color:var(--muted);">50 – 2000</span></div>
          <input id="set-max-logs-run" class="input tabular" type="number" min="50" max="2000" step="50" value="${d.maxLogsPerRunRecord}" />
        </div>
        <div class="field-group">
          <button id="btn-settings-clear-history" type="button" class="btn btn-danger btn-sm">Clear Stored History…</button>
        </div>
        <div class="section-label">Logging &amp; Session Diagnostics</div>
        <div class="field-group">
          <div class="field-label-row"><label class="field-label">Engine Log Verbosity</label></div>
          <select id="set-loglevel" class="input">
            <option value="INFO" ${d.logLevel === 'INFO' ? 'selected' : ''}>Info (Default)</option>
            <option value="DEBUG" ${d.logLevel === 'DEBUG' ? 'selected' : ''}>Debug (Verbose transitions)</option>
            <option value="WARN" ${d.logLevel === 'WARN' ? 'selected' : ''}>Warnings &amp; Errors Only</option>
          </select>
        </div>
        <div class="field-group">
          <div class="field-label-row"><label class="field-label">Dev Session Log Path</label><button id="btn-copy-logpath" type="button" class="btn btn-xs">Copy</button></div>
          <input class="input mono" readonly value="${escapeHtml(d.sessionLogPath || '(Enabled in Dev Plugin builds)')}" />
          <div class="field-help">FrameGuard protects <code>IFramework.Update</code> and <code>DrawUi</code>; per-frame logging is never emitted.</div>
        </div>
      `;
      const maxHistInp = c.querySelector('#set-max-history');
      c.querySelector('#set-persist-history').addEventListener('change', (e) => { d.persistExecutionHistory = e.target.checked; });
      maxHistInp.addEventListener('input', (e) => {
        const n = parseInt(e.target.value, 10);
        if (Number.isFinite(n)) {
          d.maxExecutionHistoryRecords = Math.min(1000, Math.max(10, n));
          c.querySelectorAll('[data-hist-preset]').forEach((b) => b.classList.toggle('active', Number(b.dataset.histPreset) === d.maxExecutionHistoryRecords));
        }
      });
      c.querySelectorAll('[data-hist-preset]').forEach((btn) => {
        btn.addEventListener('click', () => {
          const val = Number(btn.dataset.histPreset);
          d.maxExecutionHistoryRecords = val;
          maxHistInp.value = String(val);
          c.querySelectorAll('[data-hist-preset]').forEach((b) => b.classList.toggle('active', Number(b.dataset.histPreset) === val));
        });
      });
      c.querySelector('#set-max-logs-run').addEventListener('input', (e) => {
        const n = parseInt(e.target.value, 10);
        if (Number.isFinite(n)) d.maxLogsPerRunRecord = Math.min(2000, Math.max(50, n));
      });
      c.querySelector('#btn-settings-clear-history').addEventListener('click', () => requestClearHistory(''));
      c.querySelector('#set-loglevel').addEventListener('change', (e) => { d.logLevel = e.target.value; });
      c.querySelector('#btn-copy-logpath').addEventListener('click', () => copyText(d.sessionLogPath || ''));
    }
  }

  function syncDialogCtrlGuard() {
    if (!state.dialogRequireCtrl) {
      els.dialogConfirm.disabled = false;
      return;
    }
    const unlocked = Boolean(state.ctrlHeld);
    els.dialogConfirm.disabled = !unlocked;
    els.dialogConfirm.textContent = unlocked ? state.dialogConfirmLabel : `Hold Ctrl to ${state.dialogConfirmLabel}`;
  }

  function openDialog({
    title,
    confirmLabel = 'Confirm',
    confirmClass = 'btn btn-primary',
    cancelLabel = 'Cancel',
    hideConfirm = false,
    secondaryAction = null,
    requireCtrl = false,
    bodyHtml,
    onInit,
    onSubmit
  }) {
    els.dialogTitle.textContent = title;
    els.dialogCancel.textContent = cancelLabel;
    els.dialogConfirm.textContent = confirmLabel;
    els.dialogConfirm.className = confirmClass;
    els.dialogConfirm.classList.toggle('hidden', Boolean(hideConfirm));
    if (secondaryAction && secondaryAction.label) {
      els.dialogSecondary.textContent = secondaryAction.label;
      els.dialogSecondary.className = secondaryAction.className || 'btn btn-danger-soft';
      els.dialogSecondary.classList.remove('hidden');
      state.dialogSecondaryAction = secondaryAction.onClick || null;
    } else {
      els.dialogSecondary.classList.add('hidden');
      state.dialogSecondaryAction = null;
    }
    els.dialogContent.innerHTML = bodyHtml;
    els.dialogError.classList.add('hidden');
    state.dialogSubmit = onSubmit || null;
    state.dialogRequireCtrl = Boolean(requireCtrl);
    state.dialogConfirmLabel = confirmLabel;
    syncDialogCtrlGuard();
    els.dialogBackdrop.classList.remove('hidden');
    if (onInit) onInit(els.dialogContent);
    const first = els.dialogContent.querySelector('input, textarea, select');
    if (first) first.focus();
  }

  function closeDialog() {
    els.dialogBackdrop.classList.add('hidden');
    els.dialogContent.innerHTML = '';
    state.dialogSubmit = null;
    state.dialogSecondaryAction = null;
    state.dialogRequireCtrl = false;
    els.dialogConfirm.disabled = false;
    els.dialogConfirm.classList.remove('hidden');
    els.dialogSecondary.classList.add('hidden');
  }

  function openUnsavedChangesModal(targetWorkflowId, onProceed) {
    const currentName = (store.workflow && store.workflow.name) || 'Current workflow';
    const targetMeta = (state.workflows || []).find((w) => w.id === targetWorkflowId);
    const targetName = (targetMeta && targetMeta.name) || targetWorkflowId || 'another workflow';

    openDialog({
      title: 'Unsaved Changes',
      confirmLabel: 'Save & Switch',
      confirmClass: 'btn btn-primary',
      cancelLabel: 'Cancel',
      secondaryAction: {
        label: 'Discard & Switch',
        className: 'btn btn-danger-soft',
        onClick: async () => {
          closeDialog();
          await onProceed();
        }
      },
      bodyHtml: `
        <div style="font-size:13px;line-height:1.5;color:var(--text);">
          <strong>${escapeHtml(currentName)}</strong> has unsaved edits.
        </div>
        <div class="field-help" style="font-size:12px;">
          Choose whether to save your edits before switching to <strong>${escapeHtml(targetName)}</strong>, discard them, or stay on this workflow.
        </div>
      `,
      onSubmit: async () => {
        const saved = await saveWorkflow();
        if (!saved) {
          throw new Error('Could not save current workflow. Fix validation errors or choose Discard & Switch.');
        }
        await onProceed();
      }
    });
  }

  function renderShortcutsModalBody() {
    els.shortcutsBody.innerHTML = '';
    for (const group of KEYBOARD_SHORTCUTS) {
      const sec = document.createElement('section');
      sec.className = 'shortcut-group';

      const heading = document.createElement('div');
      heading.className = 'shortcut-group-title';
      heading.textContent = group.title;
      sec.appendChild(heading);

      const grid = document.createElement('div');
      grid.className = 'shortcut-grid';
      for (const item of group.items) {
        const row = document.createElement('div');
        row.className = 'shortcut-row';
        const keysHtml = item.keys
          .map((k) => `<kbd class="shortcut-kbd">${escapeHtml(k)}</kbd>`)
          .join('<span class="shortcut-plus">+</span>');
        row.innerHTML = `
          <div class="shortcut-meta">
            <div class="shortcut-label">${escapeHtml(item.label)}</div>
            <div class="shortcut-desc">${escapeHtml(item.description)}</div>
          </div>
          <div class="shortcut-keys">${keysHtml}</div>
        `;
        grid.appendChild(row);
      }
      sec.appendChild(grid);
      els.shortcutsBody.appendChild(sec);
    }
  }

  function openShortcutsModal() {
    closeContextMenu();
    closeAlignMenu();
    closeQuickNodePicker();
    els.wfMenu.classList.add('hidden');
    renderShortcutsModalBody();
    els.shortcutsBackdrop.classList.remove('hidden');
  }

  function closeShortcutsModal() {
    els.shortcutsBackdrop.classList.add('hidden');
  }

  function toggleShortcutsModal() {
    if (els.shortcutsBackdrop.classList.contains('hidden')) openShortcutsModal();
    else closeShortcutsModal();
  }

  function closeLivePickerModal() {
    if (state.livePicker && state.livePicker.searchTimer) {
      clearTimeout(state.livePicker.searchTimer);
    }
    state.livePicker = null;
    els.livePickerBackdrop.classList.add('hidden');
    els.livePickerList.innerHTML = '';
  }

  function renderLivePickerList() {
    const ctx = state.livePicker;
    if (!ctx) return;

    const list = els.livePickerList;
    list.innerHTML = '';

    if (ctx.loading) {
      list.innerHTML = `<div class="empty-note">${escapeHtml(ctx.loadingText || 'Loading from FFXIV...')}</div>`;
      return;
    }

    if (ctx.error) {
      list.innerHTML = `<div class="empty-note" style="color:var(--danger-text);">${escapeHtml(ctx.error)}</div>`;
      return;
    }

    const q = els.livePickerSearch.value.trim().toLowerCase();

    if (ctx.mode === 'item') {
      const isAllTab = ctx.tab === 'all';
      if (isAllTab && !q) {
        list.innerHTML = '<div class="empty-note">Type an item name or ID to search all FFXIV items.</div>';
        return;
      }

      const source = isAllTab ? ctx.allItems : ctx.inventoryItems;
      const filtered = !q || isAllTab
        ? source
        : source.filter((it) =>
            String(it.name || '').toLowerCase().includes(q) ||
            String(it.itemId || '').includes(q));

      if (filtered.length === 0) {
        list.innerHTML = isAllTab
          ? `<div class="empty-note">No items matched "${escapeHtml(els.livePickerSearch.value.trim())}".</div>`
          : '<div class="empty-note">No matching items in player inventory (or not logged in). Switch to "All Items" to search the full catalog.</div>';
        return;
      }

      for (const item of filtered) {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'live-picker-row';
        const pillsHtml = isAllTab
          ? (item.canBeHq ? '<span class="gs-inv-pill is-hq">HQ</span>' : '')
          : `<span class="gs-inv-pill is-hq">HQ ${Number(item.hqCount || 0).toLocaleString()}</span><span class="gs-inv-pill is-nq">NQ ${Number(item.nqCount || 0).toLocaleString()}</span>`;
        btn.innerHTML = `
          <span class="live-picker-main">
            <span class="live-picker-row-title">${escapeHtml(item.name || `Item #${item.itemId}`)}</span>
            <span class="live-picker-row-sub">#${escapeHtml(String(item.itemId))}</span>
          </span>
          <span class="live-picker-pills">${pillsHtml}</span>
        `;
        btn.addEventListener('click', () => {
          const cb = ctx.onSelect;
          closeLivePickerModal();
          cb({ itemId: item.itemId, name: item.name || `Item #${item.itemId}` });
        });
        list.appendChild(btn);
      }
      return;
    }

    if (ctx.mode === 'menu') {
      const menu = ctx.menuInfo;
      const entries = menu && Array.isArray(menu.entries) ? menu.entries : [];
      const filtered = q
        ? entries.filter((e) => String(e.text || '').toLowerCase().includes(q) || String(e.index).includes(q))
        : entries;

      if (entries.length === 0) {
        list.innerHTML = '<div class="empty-note">No SelectString or SelectIconString window is currently open in FFXIV. Open a dialogue menu and click Refresh.</div>';
        return;
      }

      if (filtered.length === 0) {
        list.innerHTML = `<div class="empty-note">No menu options matched "${escapeHtml(els.livePickerSearch.value.trim())}".</div>`;
        return;
      }

      for (const entry of filtered) {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'live-picker-row';
        btn.innerHTML = `
          <span class="live-picker-main">
            <span class="live-picker-row-title">${escapeHtml(entry.text || '(empty)')}</span>
            <span class="live-picker-row-sub">Index [${escapeHtml(String(entry.index))}] · ${escapeHtml(menu.addonName || 'SelectString')}</span>
          </span>
          <span class="live-picker-pills"><span class="gs-inv-pill">[${escapeHtml(String(entry.index))}]</span></span>
        `;
        btn.addEventListener('click', () => {
          const alsoSetExtra = els.livePickerExtraCheck.checked;
          const cb = ctx.onSelect;
          closeLivePickerModal();
          cb({ index: entry.index, text: entry.text || '', addonName: menu.addonName, alsoSetExtra });
        });
        list.appendChild(btn);
      }
      return;
    }

    if (ctx.mode === 'leve') {
      const leves = Array.isArray(ctx.leves) ? ctx.leves : [];
      const filtered = q
        ? leves.filter((l) => String(l.title || '').toLowerCase().includes(q) || String(l.leveId || '').includes(q))
        : leves;

      if (leves.length === 0) {
        list.innerHTML = '<div class="empty-note">No open GuildLeve entries or accepted leves found. Open a Levemete window in FFXIV and click Refresh.</div>';
        return;
      }

      if (filtered.length === 0) {
        list.innerHTML = `<div class="empty-note">No leves matched "${escapeHtml(els.livePickerSearch.value.trim())}".</div>`;
        return;
      }

      for (const leve of filtered) {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'live-picker-row';
        const lvText = leve.classJobLevel > 0 ? `Lv.${leve.classJobLevel} · ` : '';
        const pills = leve.isAccepted
          ? '<span class="gs-inv-badge is-auto">Accepted</span>'
          : '<span class="gs-inv-badge is-pinned">Open</span>';
        btn.innerHTML = `
          <span class="live-picker-main">
            <span class="live-picker-row-title">${escapeHtml(leve.title || `Leve #${leve.leveId}`)}</span>
            <span class="live-picker-row-sub">${escapeHtml(lvText)}#${escapeHtml(String(leve.leveId))}</span>
          </span>
          <span class="live-picker-pills">${pills}</span>
        `;
        btn.addEventListener('click', () => {
          const alsoSetExtra = els.livePickerExtraCheck.checked;
          const cb = ctx.onSelect;
          closeLivePickerModal();
          cb({ leveId: leve.leveId, title: leve.title || '', alsoSetExtra });
        });
        list.appendChild(btn);
      }
    }
  }

  async function fetchLivePickerData() {
    const ctx = state.livePicker;
    if (!ctx) return;

    const seq = ++ctx.reqSeq;
    ctx.error = null;

    if (ctx.mode === 'item') {
      if (ctx.tab === 'inventory') {
        ctx.loading = true;
        ctx.loadingText = 'Scanning player bags...';
        renderLivePickerList();
        try {
          const items = await rpc('capture.inventoryItems');
          if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
          ctx.inventoryItems = Array.isArray(items) ? items : [];
          for (const it of ctx.inventoryItems) {
            if (it && it.itemId && it.name) state.itemNameCache.set(Number(it.itemId), String(it.name));
          }
          ctx.loading = false;
        } catch (err) {
          if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
          ctx.loading = false;
          ctx.error = err.message;
        }
        renderLivePickerList();
      } else {
        const q = els.livePickerSearch.value.trim();
        if (!q) {
          ctx.allItems = [];
          ctx.loading = false;
          renderLivePickerList();
          return;
        }
        ctx.loading = true;
        ctx.loadingText = 'Searching Lumina item catalog...';
        renderLivePickerList();
        try {
          const items = await rpc('game.searchItems', { query: q, limit: 25 });
          if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
          ctx.allItems = Array.isArray(items) ? items : [];
          for (const it of ctx.allItems) {
            if (it && it.itemId && it.name) state.itemNameCache.set(Number(it.itemId), String(it.name));
          }
          ctx.loading = false;
        } catch (err) {
          if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
          ctx.loading = false;
          ctx.error = err.message;
        }
        renderLivePickerList();
      }
      return;
    }

    if (ctx.mode === 'menu') {
      ctx.loading = true;
      ctx.loadingText = 'Reading open SelectString / SelectIconString menu...';
      renderLivePickerList();
      try {
        const info = await rpc('capture.openMenu');
        if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
        ctx.menuInfo = info || null;
        els.livePickerTitle.textContent = info && info.addonName
          ? `${t('picker.captureMenu', null, 'Capture Menu')} (${info.addonName})`
          : t('picker.captureMenu', null, 'Capture Menu');
        ctx.loading = false;
      } catch (err) {
        if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
        ctx.loading = false;
        ctx.error = err.message;
      }
      renderLivePickerList();
      return;
    }

    if (ctx.mode === 'leve') {
      ctx.loading = true;
      ctx.loadingText = 'Capturing open GuildLeve & accepted leves...';
      renderLivePickerList();
      try {
        const leves = await rpc('capture.openLeves');
        if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
        ctx.leves = Array.isArray(leves) ? leves : [];
        ctx.loading = false;
      } catch (err) {
        if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
        ctx.loading = false;
        ctx.error = err.message;
      }
      renderLivePickerList();
    }
  }

  function syncLivePickerTabUI() {
    const ctx = state.livePicker;
    if (!ctx || ctx.mode !== 'item') return;
    const isInv = ctx.tab === 'inventory';
    els.livePickerTabInv.classList.toggle('active', isInv);
    els.livePickerTabInv.setAttribute('aria-selected', isInv ? 'true' : 'false');
    els.livePickerTabAll.classList.toggle('active', !isInv);
    els.livePickerTabAll.setAttribute('aria-selected', !isInv ? 'true' : 'false');
    els.livePickerSearch.placeholder = isInv
      ? 'Filter inventory items by name or ID...'
      : 'Search all FFXIV items by name or ID...';
  }

  function openLivePickerModal({ mode, nodeId, paramKey, onSelect }) {
    state.livePicker = {
      mode,
      nodeId,
      paramKey,
      onSelect,
      tab: 'inventory',
      loading: false,
      loadingText: '',
      error: null,
      reqSeq: 0,
      searchTimer: null,
      inventoryItems: [],
      allItems: [],
      menuInfo: null,
      leves: []
    };

    els.livePickerSearch.value = '';
    els.livePickerTabs.classList.toggle('hidden', mode !== 'item');
    els.livePickerOptionRow.classList.toggle('hidden', mode === 'item');

    if (mode === 'item') {
      els.livePickerTitle.textContent = t('picker.pickItem', null, 'Pick Item');
      syncLivePickerTabUI();
    } else if (mode === 'menu') {
      els.livePickerTitle.textContent = t('picker.captureMenu', null, 'Capture Menu');
      els.livePickerExtraCheck.checked = true;
      els.livePickerExtraLabel.textContent = t('picker.alsoSetFallback', null, 'Also set Fallback Index');
      els.livePickerSearch.placeholder = t('picker.searchPlaceholder', null, 'Search...');
    } else {
      els.livePickerTitle.textContent = t('picker.pickLeve', null, 'Pick Levequest');
      els.livePickerExtraCheck.checked = false;
      els.livePickerExtraLabel.textContent = t('picker.alsoSetTitle', null, 'Also fill Title Substring');
      els.livePickerSearch.placeholder = t('picker.searchPlaceholder', null, 'Search...');
    }

    els.livePickerBackdrop.classList.remove('hidden');
    els.livePickerSearch.focus();
    fetchLivePickerData();
  }

  let templatesCache = [];
  let templatesCategory = 'all';

  function closeTemplatesModal() {
    els.templatesBackdrop.classList.add('hidden');
  }

  function renderTemplatesGallery() {
    const categories = ['all', ...Array.from(new Set(templatesCache.map((tpl) => tpl.category).filter(Boolean)))];
    els.tplCatPills.innerHTML = '';
    for (const cat of categories) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = `nodes-cat-pill${templatesCategory === cat ? ' active' : ''}`;
      btn.setAttribute('role', 'tab');
      btn.setAttribute('aria-selected', templatesCategory === cat ? 'true' : 'false');
      btn.textContent = cat === 'all' ? t('wf.all', null, 'All') : cat;
      btn.addEventListener('click', () => {
        templatesCategory = cat;
        renderTemplatesGallery();
      });
      els.tplCatPills.appendChild(btn);
    }

    const filtered = filterTemplates(templatesCache, {
      category: templatesCategory,
      search: els.tplSearch.value
    });

    els.tplGrid.innerHTML = '';
    if (filtered.length === 0) {
      els.tplGrid.innerHTML = `<div class="empty-note">${escapeHtml(t('tpl.empty', null, 'No starter templates match the current filter.'))}</div>`;
      return;
    }

    for (const tpl of filtered) {
      const card = document.createElement('div');
      card.className = 'tpl-card';
      const tagsHtml = (tpl.tags || [])
        .map((tag) => `<span class="preflight-chip">#${escapeHtml(tag)}</span>`)
        .join('');
      card.innerHTML = `
        <div style="display:flex;flex-direction:column;gap:7px;">
          <div class="tpl-card-head">
            <div class="tpl-card-title">${escapeHtml(tpl.name)}</div>
            <span class="preflight-chip">${escapeHtml(tpl.category)}</span>
          </div>
          <div class="tpl-card-desc">${escapeHtml(tpl.description)}</div>
          <div class="tpl-card-tags">${tagsHtml}</div>
        </div>
        <div class="tpl-card-foot">
          <span class="mono" style="font-size:11px;color:var(--muted);">${tpl.nodeCount} nodes · ${tpl.edgeCount} wires</span>
          <button type="button" class="btn btn-primary btn-xs tpl-use-btn">${escapeHtml(t('tpl.useTemplate', null, 'Use Template'))}</button>
        </div>
      `;
      card.querySelector('.tpl-use-btn').addEventListener('click', async (e) => {
        const btn = e.currentTarget;
        btn.disabled = true;
        btn.textContent = t('tpl.creating', null, 'Creating…');
        try {
          const created = await rpc('template.instantiate', { templateId: tpl.id });
          closeTemplatesModal();
          await refreshWorkflowList();
          await showView('editor', created.id);
          showToast(`Created from template: "${created.name}"`);
        } catch (err) {
          btn.disabled = false;
          btn.textContent = t('tpl.useTemplate', null, 'Use Template');
          showToast(`Template failed: ${err.message}`);
        }
      });
      els.tplGrid.appendChild(card);
    }
  }

  async function openTemplatesModal() {
    templatesCategory = 'all';
    els.tplSearch.value = '';
    els.tplGrid.innerHTML = `<div class="empty-note">${escapeHtml(t('tpl.loading', null, 'Loading starter templates…'))}</div>`;
    els.templatesBackdrop.classList.remove('hidden');
    try {
      const list = await rpc('template.list');
      templatesCache = Array.isArray(list) ? list : [];
      renderTemplatesGallery();
      els.tplSearch.focus();
    } catch (err) {
      els.tplGrid.innerHTML = `<div class="empty-note" style="color:var(--danger-text);">Failed to load templates: ${escapeHtml(err.message)}</div>`;
    }
  }

  function closeImportPreflightModal() {
    state.importPreflightState = null;
    els.importPreflightBackdrop.classList.add('hidden');
    els.impPfError.classList.add('hidden');
    els.impPfReviewError.classList.add('hidden');
  }

  function updateImportFormatBadge() {
    const raw = els.impPfText.value.trim();
    if (!raw) {
      els.impPfFormatBadge.classList.add('hidden');
      return;
    }
    els.impPfFormatBadge.classList.remove('hidden');
    if (isBundleShareCode(raw)) {
      els.impPfFormatBadge.className = 'preflight-chip is-ok';
      els.impPfFormatBadge.textContent = t('preflight.formatBundleCode', null, 'AF1B Bundle');
    } else if (isShareCode(raw)) {
      els.impPfFormatBadge.className = 'preflight-chip is-ok';
      els.impPfFormatBadge.textContent = t('preflight.formatShareCode', null, 'AF1 Share Code');
    } else if (raw.startsWith('{')) {
      els.impPfFormatBadge.className = 'preflight-chip';
      els.impPfFormatBadge.textContent = t('preflight.formatWorkflowJson', null, 'Workflow JSON');
    } else {
      els.impPfFormatBadge.className = 'preflight-chip is-warn';
      els.impPfFormatBadge.textContent = t('preflight.formatUnrecognized', null, 'Unrecognized format');
    }
  }

  function renderImportPreflightReview(pf) {
    const sections = [];
    const formatText = pf.format === 'bundle'
      ? t('preflight.formatBundleCode', null, 'AF1B Bundle')
      : (pf.format === 'shareCode'
        ? t('preflight.formatShareCode', null, 'AF1 Share Code')
        : t('preflight.formatRawJson', null, 'Raw JSON'));

    sections.push(`
      <div class="preflight-summary-grid">
        <div class="preflight-stat">
          <div class="preflight-stat-label">${escapeHtml(t('hud.workflow', null, 'Workflow'))}</div>
          <div class="preflight-stat-val" title="${escapeHtml(pf.name)}">${escapeHtml(pf.name)}</div>
        </div>
        <div class="preflight-stat">
          <div class="preflight-stat-label">${escapeHtml(t('preflight.format', null, 'Format'))}</div>
          <div class="preflight-stat-val">${escapeHtml(formatText)}</div>
        </div>
        <div class="preflight-stat">
          <div class="preflight-stat-label">${escapeHtml(t('preflight.graph', null, 'Graph'))}</div>
          <div class="preflight-stat-val">${pf.nodeCount} nodes · ${pf.edgeCount} wires</div>
        </div>
        <div class="preflight-stat">
          <div class="preflight-stat-label">${escapeHtml(t('preflight.runReady', null, 'Run Ready'))}</div>
          <div class="preflight-stat-val" style="color:${pf.canRun ? 'var(--success, #4ade80)' : 'var(--danger-text)'};">${escapeHtml(pf.canRun ? t('preflight.yes', null, 'Yes') : t('preflight.hasErrors', null, 'Has Errors'))}</div>
        </div>
      </div>
    `);

    if (pf.description) {
      sections.push(`<div class="field-help">${escapeHtml(pf.description)}</div>`);
    }

    if (pf.idConflict && !pf.isBundle) {
      sections.push(`
        <div class="preflight-section" style="border-color:var(--warning-border);">
          <div class="preflight-section-title" style="color:var(--warning-text);">${escapeHtml(t('preflight.idCollision', null, 'ID Collision Detected'))}</div>
          <div style="font-size:12px;color:var(--text-secondary);">A workflow with ID <span class="mono">${escapeHtml(pf.suggestedId)}</span> already exists. Rename the Target Workflow ID below or enable Overwrite.</div>
        </div>
      `);
    }

    const reqPacks = Array.isArray(pf.requiredPacks) ? pf.requiredPacks : [];
    const missPacks = new Set((pf.missingPacks || []).map((p) => String(p).toLowerCase()));
    if (reqPacks.length > 0 || (pf.ghostNodeTypes && pf.ghostNodeTypes.length > 0)) {
      const packChips = reqPacks.map((p) => {
        const miss = missPacks.has(String(p).toLowerCase());
        return `<span class="preflight-chip ${miss ? 'is-err' : 'is-ok'}">${escapeHtml(p)}${miss ? ' (missing)' : ''}</span>`;
      }).join('');
      const ghostChips = (pf.ghostNodeTypes || [])
        .map((g) => `<span class="preflight-chip is-warn">Ghost: ${escapeHtml(g)}</span>`)
        .join('');
      sections.push(`
        <div class="preflight-section">
          <div class="preflight-section-title">${escapeHtml(t('preflight.packsAndNodes', null, 'Packs & Node Types'))}</div>
          <div class="preflight-chips">${packChips}${ghostChips}</div>
        </div>
      `);
    }

    const npcIds = pf.referencedNpcIds || [];
    const itemRefs = pf.referencedItems || [];
    if (npcIds.length > 0 || itemRefs.length > 0) {
      const npcChips = npcIds.map((id) => `<span class="preflight-chip">NPC #${escapeHtml(String(id))}</span>`).join('');
      const itemChips = itemRefs.map((it) => {
        const label = it.name ? `${it.name} (#${it.itemId})` : `Item #${it.itemId}`;
        return `<span class="preflight-chip">${escapeHtml(label)}</span>`;
      }).join('');
      sections.push(`
        <div class="preflight-section">
          <div class="preflight-section-title">${escapeHtml(t('preflight.referencedIds', null, 'Referenced FFXIV IDs to Verify'))}</div>
          <div class="preflight-chips">${npcChips}${itemChips}</div>
        </div>
      `);
    }

    const refSubs = Array.isArray(pf.referencedSubWorkflowIds) ? pf.referencedSubWorkflowIds : [];
    const missSubs = new Set((pf.missingSubWorkflowIds || []).map((s) => String(s)));
    if (refSubs.length > 0 || missSubs.size > 0) {
      const allSubs = refSubs.length > 0 ? refSubs : Array.from(missSubs);
      const subChips = allSubs
        .map((s) => {
          const isMissing = missSubs.has(String(s));
          return `<span class="preflight-chip ${isMissing ? 'is-warn' : 'is-ok'}">${isMissing ? 'Missing child: ' : 'Child: '}${escapeHtml(s)}</span>`;
        })
        .join('');
      sections.push(`
        <div class="preflight-section">
          <div class="preflight-section-title">${escapeHtml(t('preflight.subWorkflowDeps', null, 'Sub-Workflow Dependencies'))}</div>
          <div class="preflight-chips">${subChips}</div>
        </div>
      `);
    }

    if (pf.exposedVariables && pf.exposedVariables.length > 0) {
      const varChips = pf.exposedVariables
        .map((v) => {
          const formattedDefault = typeof v.default === 'object' && v.default !== null
            ? JSON.stringify(v.default)
            : String(v.default ?? '');
          return `<span class="preflight-chip">${escapeHtml(v.label || v.name)} (${escapeHtml(v.type)}) = ${escapeHtml(formattedDefault)}</span>`;
        })
        .join('');
      sections.push(`
        <div class="preflight-section">
          <div class="preflight-section-title">Exposed HUD Variables (${pf.exposedVariables.length})</div>
          <div class="preflight-chips">${varChips}</div>
        </div>
      `);
    }

    const triggerCount = Number(pf.triggerCount || 0);
    if (triggerCount > 0 || pf.hadTriggersEnabled) {
      const kindChips = (Array.isArray(pf.triggerKinds) ? pf.triggerKinds : [])
        .map((k) => `<span class="preflight-chip">${escapeHtml(String(k))}</span>`)
        .join('');
      const hotkeyChips = (Array.isArray(pf.hotkeyChords) ? pf.hotkeyChords : [])
        .map((h) => `<span class="preflight-chip is-warn">Hotkey: ${escapeHtml(String(h))}</span>`)
        .join('');
      const enabledChip = pf.hadTriggersEnabled
        ? `<span class="preflight-chip is-warn">${escapeHtml(t('preflight.hadTriggersEnabled', null, 'Source had triggers enabled'))}</span>`
        : '';
      const senderChip = pf.hasChatSenderFilter
        ? `<span class="preflight-chip is-warn">${escapeHtml(t('preflight.hasChatSenderFilter', null, 'Contains chat sender filter'))}</span>`
        : '';
      sections.push(`
        <div class="preflight-section" style="border-color:var(--warning-border);">
          <div class="preflight-section-title" style="color:var(--warning-text);">${escapeHtml(t('preflight.triggers', null, 'Triggers'))} (${triggerCount})</div>
          <div class="preflight-chips">${kindChips}${hotkeyChips}${enabledChip}${senderChip}</div>
          <div style="margin-top:6px;font-size:11.5px;color:var(--text-secondary);">${escapeHtml(t('preflight.triggersDisarmedNote', null, 'Imported workflows always save with triggers disabled until you explicitly enable them.'))}</div>
        </div>
      `);
    }

    const codeNodeCount = Number(pf.codeNodeCount || 0);
    if (codeNodeCount > 0) {
      const codeNodes = Array.isArray(pf.codeNodes) ? pf.codeNodes.slice(0, 6) : [];
      const codeItemsHtml = codeNodes.map((cn) => {
        const wfPrefix = cn.workflowId ? `[${cn.workflowId}] ` : '';
        const heading = `${wfPrefix}${cn.label || cn.nodeId} (${cn.nodeId}) · ${cn.scriptLength || 0} chars`;
        return `<div class="preflight-code-item"><div class="preflight-code-meta">${escapeHtml(heading)}</div><pre class="preflight-code-preview">${escapeHtml(cn.scriptPreview || '')}</pre></div>`;
      }).join('');
      sections.push(`
        <div class="preflight-section" style="border-color:var(--warning-border);">
          <div class="preflight-section-title" style="color:var(--warning-text);">${escapeHtml(t('preflight.codeNodes', null, 'Embedded JavaScript Nodes'))} (${codeNodeCount})</div>
          <div style="font-size:11.5px;color:var(--text-secondary);">${escapeHtml(t('preflight.codeAuditWarning', null, 'Review embedded code below before importing. Scripts run in a zero-CLR sandbox with read-only state and strict time/memory limits.'))}</div>
          ${codeItemsHtml}
        </div>
      `);
    }

    const issues = pf.validationIssues || [];
    if (issues.length > 0) {
      const issueHtml = issues.slice(0, 6).map((iss) => {
        const cls = iss.severity === 'error' ? 'is-err' : 'is-warn';
        return `<div class="preflight-chip ${cls}" style="border-radius:6px;white-space:normal;">[${escapeHtml(String(iss.severity || 'warn').toUpperCase())}] ${escapeHtml(iss.message)}</div>`;
      }).join('');
      sections.push(`
        <div class="preflight-section">
          <div class="preflight-section-title">Validation Notes (${issues.length})</div>
          <div style="display:flex;flex-direction:column;gap:4px;">${issueHtml}</div>
        </div>
      `);
    }

    els.impPfSummary.innerHTML = `<div style="display:flex;flex-direction:column;gap:9px;">${sections.join('')}</div>`;

    if (pf.isBundle && Array.isArray(pf.bundleWorkflows) && els.impPfBundleResolutions) {
      els.impPfTargetRow?.classList.add('hidden');
      els.impPfOverwriteRow.classList.add('hidden');
      els.impPfBundleResolutions.classList.remove('hidden');
      const rowsHtml = pf.bundleWorkflows.map((entry, idx) => {
        const roleLabel = entry.isRoot ? t('preflight.rootBadge', null, 'Root') : t('preflight.childBadge', null, 'Child');
        const roleCls = entry.isRoot ? 'is-ok' : '';
        const conflictHtml = entry.idConflict
          ? `<span class="preflight-chip is-warn">${escapeHtml(t('preflight.idCollision', null, 'ID Collision Detected'))}</span>`
          : '';
        const skipHtml = entry.isRoot
          ? ''
          : `<label class="checkbox-inline" style="font-size:11.5px;display:inline-flex;align-items:center;gap:5px;"><input type="checkbox" class="bundle-res-skip" data-idx="${idx}" /><span>${escapeHtml(t('preflight.skipExisting', null, 'Skip'))}</span></label>`;
        return `
          <div class="bundle-res-row ${entry.idConflict ? 'is-conflict' : ''}" data-orig-id="${escapeHtml(entry.originalId)}" data-is-root="${entry.isRoot ? '1' : '0'}">
            <div class="bundle-res-row-head">
              <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;">
                <span class="preflight-chip ${roleCls}">${escapeHtml(roleLabel)}</span>
                <strong>${escapeHtml(entry.name)}</strong>
                <span class="mono" style="font-size:11px;color:var(--muted);">${escapeHtml(entry.originalId)}</span>
                ${conflictHtml}
              </div>
              <span class="mono" style="font-size:10.5px;color:var(--muted);">${entry.nodeCount}n · ${entry.edgeCount}w</span>
            </div>
            <div class="bundle-res-controls">
              <input type="text" class="input mono bundle-res-target" data-idx="${idx}" value="${escapeHtml(entry.suggestedId || entry.originalId)}" />
              <label class="checkbox-inline bundle-res-overwrite-wrap ${entry.idConflict ? '' : 'hidden'}" style="font-size:11.5px;display:inline-flex;align-items:center;gap:5px;">
                <input type="checkbox" class="bundle-res-overwrite" data-idx="${idx}" />
                <span>${escapeHtml(t('preflight.overwriteExisting', null, 'Overwrite'))}</span>
              </label>
              ${skipHtml}
            </div>
          </div>
        `;
      }).join('');
      els.impPfBundleResolutions.innerHTML = `
        <div class="preflight-section">
          <div class="preflight-section-title">${escapeHtml(t('preflight.bundleWorkflows', null, 'Bundle Workflows'))} (${pf.bundleWorkflows.length})</div>
          <div class="bundle-res-list">${rowsHtml}</div>
        </div>
      `;
      els.impPfBundleResolutions.querySelectorAll('.bundle-res-row').forEach((row) => {
        const targetInput = row.querySelector('.bundle-res-target');
        const overwriteWrap = row.querySelector('.bundle-res-overwrite-wrap');
        const overwriteChk = row.querySelector('.bundle-res-overwrite');
        const skipChk = row.querySelector('.bundle-res-skip');
        const syncRow = () => {
          const skipped = Boolean(skipChk && skipChk.checked);
          targetInput.disabled = skipped;
          const target = targetInput.value.trim();
          const conflict = !skipped && Boolean(target && state.workflows.some((w) => w.id.toLowerCase() === target.toLowerCase()));
          row.classList.toggle('is-conflict', conflict);
          if (!conflict && overwriteChk) overwriteChk.checked = false;
          overwriteWrap.classList.toggle('hidden', !conflict);
        };
        targetInput.addEventListener('input', syncRow);
        if (skipChk) skipChk.addEventListener('change', syncRow);
        syncRow();
      });
    } else {
      els.impPfBundleResolutions?.classList.add('hidden');
      if (els.impPfBundleResolutions) els.impPfBundleResolutions.innerHTML = '';
      els.impPfTargetRow?.classList.remove('hidden');
      els.impPfTargetId.value = pf.suggestedId || '';
      els.impPfOverwrite.checked = false;
      els.impPfOverwriteRow.classList.toggle('hidden', !pf.idConflict);
    }
  }

  function openImportDialog() {
    state.importPreflightState = { rawInput: '', preflight: null };
    els.impPfFile.value = '';
    els.impPfText.value = '';
    els.impPfFormatBadge.classList.add('hidden');
    els.impPfError.classList.add('hidden');
    els.impPfReviewError.classList.add('hidden');
    els.impStepInput.classList.remove('hidden');
    els.impStepReview.classList.add('hidden');
    els.importPreflightBackdrop.classList.remove('hidden');
    els.impPfText.focus();
  }

  function openTriggersModal() {
    if (!store.workflow) {
      showToast('Open a workflow first to configure triggers.');
      return;
    }
    renderTriggersModal();
    els.triggersBackdrop.classList.remove('hidden');
  }

  function closeTriggersModal() {
    els.triggersBackdrop.classList.add('hidden');
  }

  function describeTriggerSummary(t) {
    if (t.kind === 'gameState') return `When: ${t.condition || '(empty)'} · hold ${t.holdMs ?? 250}ms`;
    if (t.kind === 'interval') return `Every ${Math.round((t.intervalMs || 60000) / 1000)}s${t.onlyWhenIdle !== false ? ' (idle only)' : ''}`;
    if (t.kind === 'chat') return `Chat /${t.chatPattern || ''}/${t.senderFilter ? ` from "${t.senderFilter}"` : ''}`;
    if (t.kind === 'hotkey') return `Hotkey: ${t.hotkey || '(unbound)'}`;
    return t.kind;
  }

  function renderTriggersModal() {
    const wf = store.workflow;
    if (!wf) return;
    els.trigWfEnabled.checked = Boolean(wf.triggersEnabled);
    const triggers = Array.isArray(wf.triggers) ? wf.triggers : [];
    if (els.btnTriggersCount) els.btnTriggersCount.textContent = String(triggers.length);

    els.triggersList.innerHTML = '';
    if (triggers.length === 0) {
      els.triggersList.innerHTML = '<div class="empty-note">No triggers configured yet. Click "+ Add Trigger" to automate this workflow.</div>';
      return;
    }

    for (const t of triggers) {
      const card = document.createElement('div');
      card.className = 'trigger-item-card';
      card.innerHTML = `
        <div class="trigger-item-meta">
          <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;">
            <span class="trigger-kind-pill">${escapeHtml(t.kind)}</span>
            <strong>${escapeHtml(t.label || t.id)}</strong>
            <span class="mono" style="font-size:10.5px;color:var(--muted);">${escapeHtml(t.id)}</span>
            <span class="mono" style="font-size:10.5px;color:var(--muted);">${escapeHtml(t.conflictPolicy || 'skip')} · cd ${t.cooldownMs ?? 5000}ms</span>
          </div>
          <div class="mono" style="font-size:11px;color:var(--text-secondary);">${escapeHtml(describeTriggerSummary(t))}</div>
        </div>
        <div style="display:flex;align-items:center;gap:6px;flex-shrink:0;">
          <label class="switch" title="Enable or disable this trigger"><input type="checkbox" class="trig-toggle" ${t.enabled !== false ? 'checked' : ''} /><span class="switch-track"></span></label>
          <button type="button" class="btn btn-xs btn-trig-edit">Edit</button>
          <button type="button" class="btn btn-ghost btn-xs btn-trig-del">Delete</button>
        </div>
      `;
      card.querySelector('.trig-toggle').addEventListener('change', (e) => {
        store.updateTrigger(t.id, { enabled: e.target.checked });
        renderTriggersModal();
        renderCanvas();
        scheduleValidation();
      });
      card.querySelector('.btn-trig-edit').addEventListener('click', () => openTriggerEditDialog(t));
      card.querySelector('.btn-trig-del').addEventListener('click', () => {
        store.removeTrigger(t.id);
        renderTriggersModal();
        renderCanvas();
        scheduleValidation();
      });
      els.triggersList.appendChild(card);
    }
  }

  function openTriggerEditDialog(existing = null) {
    const cur = existing ? normalizeTrigger(existing) : normalizeTrigger({ kind: 'gameState', condition: 'world.territoryId == 962 && !character.isInCombat' });
    openDialog({
      title: existing ? `Edit Trigger "${cur.id}"` : 'Add Workflow Trigger',
      confirmLabel: existing ? 'Save Trigger' : 'Add Trigger',
      bodyHtml: `
        <div><label class="field-label" style="display:block;margin-bottom:4px;">Trigger Kind</label>
          <select id="d-tkind" class="input">
            <option value="gameState" ${cur.kind === 'gameState' ? 'selected' : ''}>GameState (Expression Rising Edge)</option>
            <option value="interval" ${cur.kind === 'interval' ? 'selected' : ''}>Interval (Schedule)</option>
            <option value="chat" ${cur.kind === 'chat' ? 'selected' : ''}>Chat (Regex / Sender)</option>
            <option value="hotkey" ${cur.kind === 'hotkey' ? 'selected' : ''}>Hotkey (Custom Chord)</option>
          </select>
        </div>
        <div><label class="field-label" style="display:block;margin-bottom:4px;">Label (Optional)</label><input id="d-tlabel" class="input" value="${escapeHtml(cur.label || '')}" placeholder="e.g. Enter Old Sharlayan" /></div>
        <div id="d-t-gamestate">
          <label class="field-label" style="display:block;margin-bottom:4px;">Condition Expression</label>
          <input id="d-tcond" class="input mono" value="${escapeHtml(cur.condition || '')}" placeholder="world.territoryId == 962 && !character.isInCombat" />
          <div class="resilience-grid" style="margin-top:6px;">
            <div><label class="field-label" style="font-size:11px;">Poll (ms)</label><input id="d-tpoll" class="input tabular" type="number" min="50" value="${cur.pollIntervalMs ?? 250}" /></div>
            <div><label class="field-label" style="font-size:11px;">Hold Debounce (ms)</label><input id="d-thold" class="input tabular" type="number" min="0" value="${cur.holdMs ?? 250}" /></div>
          </div>
        </div>
        <div id="d-t-interval" class="hidden">
          <label class="field-label" style="display:block;margin-bottom:4px;">Interval (ms, min 1000)</label>
          <input id="d-tint" class="input tabular" type="number" min="1000" step="1000" value="${cur.intervalMs ?? 60000}" />
          <label class="switch-row" style="margin-top:6px;"><span>Only When Idle</span><span class="switch"><input id="d-tidle" type="checkbox" ${cur.onlyWhenIdle !== false ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        </div>
        <div id="d-t-chat" class="hidden">
          <label class="field-label" style="display:block;margin-bottom:4px;">Chat Pattern (Regex)</label>
          <input id="d-tpat" class="input mono" value="${escapeHtml(cur.chatPattern || '')}" placeholder="Levequest completed" />
          <div class="resilience-grid" style="margin-top:6px;">
            <div><label class="field-label" style="font-size:11px;">Chat Types (comma)</label><input id="d-ttypes" class="input mono" value="${escapeHtml((cur.chatTypes || []).join(', '))}" placeholder="Echo, System, TellIncoming" /></div>
            <div><label class="field-label" style="font-size:11px;">Sender Filter</label><input id="d-tsender" class="input" value="${escapeHtml(cur.senderFilter || '')}" placeholder="Optional sender" /></div>
          </div>
        </div>
        <div id="d-t-hotkey" class="hidden">
          <label class="field-label" style="display:block;margin-bottom:4px;">Hotkey Chord (e.g. Ctrl+Alt+1 or F9)</label>
          <input id="d-thk" class="input mono" value="${escapeHtml(cur.hotkey || '')}" placeholder="Ctrl+Alt+1" />
        </div>
        <div class="resilience-grid">
          <div><label class="field-label" style="font-size:11px;">Cooldown (ms, min 500)</label><input id="d-tcd" class="input tabular" type="number" min="500" step="500" value="${cur.cooldownMs ?? 5000}" /></div>
          <div><label class="field-label" style="font-size:11px;">Conflict Policy</label>
            <select id="d-tpol" class="input">
              <option value="skip" ${cur.conflictPolicy === 'skip' ? 'selected' : ''}>Skip if busy</option>
              <option value="queueOne" ${cur.conflictPolicy === 'queueOne' ? 'selected' : ''}>Queue One</option>
              <option value="preempt" ${cur.conflictPolicy === 'preempt' ? 'selected' : ''}>Preempt (Stop current)</option>
            </select>
          </div>
        </div>
      `,
      onOpen: (root) => {
        const kindSel = root.querySelector('#d-tkind');
        const syncFields = () => {
          const k = kindSel.value;
          root.querySelector('#d-t-gamestate').classList.toggle('hidden', k !== 'gameState' && k !== 'interval');
          root.querySelector('#d-t-interval').classList.toggle('hidden', k !== 'interval');
          root.querySelector('#d-t-chat').classList.toggle('hidden', k !== 'chat');
          root.querySelector('#d-t-hotkey').classList.toggle('hidden', k !== 'hotkey');
        };
        kindSel.addEventListener('change', syncFields);
        syncFields();
      },
      onSubmit: (root) => {
        const kind = root.querySelector('#d-tkind').value;
        const patch = {
          kind,
          label: root.querySelector('#d-tlabel').value.trim(),
          cooldownMs: parseInt(root.querySelector('#d-tcd').value, 10) || 5000,
          conflictPolicy: root.querySelector('#d-tpol').value
        };
        if (kind === 'gameState') {
          const cond = root.querySelector('#d-tcond').value.trim();
          if (!cond) throw new Error('Condition expression is required.');
          patch.condition = cond;
          patch.pollIntervalMs = parseInt(root.querySelector('#d-tpoll').value, 10) || 250;
          patch.holdMs = parseInt(root.querySelector('#d-thold').value, 10) || 0;
        } else if (kind === 'interval') {
          patch.intervalMs = parseInt(root.querySelector('#d-tint').value, 10) || 60000;
          patch.onlyWhenIdle = root.querySelector('#d-tidle').checked;
          patch.condition = root.querySelector('#d-tcond').value.trim();
        } else if (kind === 'chat') {
          const pat = root.querySelector('#d-tpat').value.trim();
          if (!pat) throw new Error('Chat pattern is required.');
          patch.chatPattern = pat;
          patch.chatTypes = root.querySelector('#d-ttypes').value.split(',').map((s) => s.trim()).filter(Boolean);
          patch.senderFilter = root.querySelector('#d-tsender').value.trim();
        } else if (kind === 'hotkey') {
          const hk = root.querySelector('#d-thk').value.trim();
          const check = validateTriggerHotkey(hk);
          if (!check.ok) throw new Error(check.error);
          patch.hotkey = hk;
        }

        if (existing) store.updateTrigger(existing.id, patch);
        else store.addTrigger(patch);

        renderTriggersModal();
        renderCanvas();
        scheduleValidation();
        showToast(existing ? `Updated trigger "${existing.id}"` : 'Added trigger');
      }
    });
  }

  return {
    openSettingsModal,
    renderSettingsModal,
    syncDialogCtrlGuard,
    openDialog,
    closeDialog,
    openUnsavedChangesModal,
    openShortcutsModal,
    closeShortcutsModal,
    toggleShortcutsModal,
    closeLivePickerModal,
    renderLivePickerList,
    fetchLivePickerData,
    syncLivePickerTabUI,
    openLivePickerModal,
    closeTemplatesModal,
    renderTemplatesGallery,
    openTemplatesModal,
    closeImportPreflightModal,
    updateImportFormatBadge,
    renderImportPreflightReview,
    openImportDialog,
    openTriggersModal,
    closeTriggersModal,
    openTriggerEditDialog
  };
}
