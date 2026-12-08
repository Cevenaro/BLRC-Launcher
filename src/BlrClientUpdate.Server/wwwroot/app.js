// BLR Client Update Server — MUM-CP-Style Dark Admin SPA (Vanilla ES Module, zero external dependencies)

const STOCK_EXE_PIN = {
  path: 'Binaries/Win32/BLR.exe',
  size: 20518400,
  sha256: '4032ed1c45e717757a280e4cfe2408bb0c4e366676b785f0ffd177c3054c13a5',
};

const VERSION_RE = /^v140-build-v1\.0\.(0|[1-9][0-9]*)$/;

// RFC 8410 Section 7 PKCS#8 ASN.1 DER prefix wrapping a 32-byte Ed25519 private key seed (OID 1.3.101.112)
const ED25519_PKCS8_PREFIX = new Uint8Array([
  0x30, 0x2e, 0x02, 0x01, 0x00, 0x30, 0x05, 0x06,
  0x03, 0x2b, 0x65, 0x70, 0x04, 0x22, 0x04, 0x20,
]);

const state = {
  auth: null, // { setup_required, authenticated, username }
  route: 'overview', // 'overview' | 'publish' | 'publishers' | 'audit'
  overview: null,
  releaseDetails: {}, // version -> ReleaseDetailDto
  expandedVersions: new Set(),
  publishers: [],
  tokens: [],
  newlyCreatedToken: null, // { token, summary }
  audit: [],
  auditFilter: '',

  // Publish page state
  publishMode: 'folder', // 'folder' | 'envelope'
  publishVersion: 'v140-build-v1.0.1',
  publishNotes: '',
  publishActivate: true,
  stagedFiles: [], // [{ path, size, sha256, install_mode, file }]
  refusedFiles: [], // [{ path, reason }]
  publisherKey: null, // { alg, public_key, private_key, fingerprint, fileName }
  envelopeDraft: null, // parsed SignedReleaseEnvelope
  envelopeRawName: '',
  publishProgress: null, // { label, percent, detail }
  busy: false,
};

// ---------------------------------------------------------------------------
// Utilities & Formatting
// ---------------------------------------------------------------------------

function esc(value) {
  if (value === null || value === undefined) return '';
  return String(value)
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}

function fmtBytes(bytes) {
  if (bytes === null || bytes === undefined) return '-';
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let i = 0;
  let v = Number(bytes);
  while (v >= 1024 && i < units.length - 1) {
    v /= 1024;
    i++;
  }
  return `${v.toFixed(v >= 10 || i === 0 ? 0 : 1)} ${units[i]}`;
}

function fmtTime(iso) {
  if (!iso) return '-';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return iso;
  return d.toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' });
}

function fmtAgo(iso) {
  if (!iso) return 'never';
  const diffSec = Math.floor((Date.now() - new Date(iso).getTime()) / 1000);
  if (Number.isNaN(diffSec)) return iso;
  if (diffSec < 60) return 'just now';
  if (diffSec < 3600) return `${Math.floor(diffSec / 60)}m ago`;
  if (diffSec < 86400) return `${Math.floor(diffSec / 3600)}h ago`;
  return `${Math.floor(diffSec / 86400)}d ago`;
}

function toast(message, kind = 'info') {
  const container = document.getElementById('toast-container');
  if (!container) return;
  const el = document.createElement('div');
  el.className = `toast ${kind}`;
  el.textContent = message;
  container.appendChild(el);
  setTimeout(() => {
    el.remove();
  }, 4600);
}

function confirmModal({ title, bodyHtml, confirmLabel = 'Confirm', variant = 'btn-sky' }) {
  return new Promise((resolve) => {
    const root = document.getElementById('modal-root');
    root.innerHTML = `
      <div class="modal-backdrop" id="confirm-backdrop">
        <div class="modal-card">
          <div class="modal-head">${esc(title)}</div>
          <div class="modal-body">${bodyHtml}</div>
          <div class="modal-foot">
            <button type="button" class="btn" id="confirm-cancel">Cancel</button>
            <button type="button" class="btn ${esc(variant)}" id="confirm-ok">${esc(confirmLabel)}</button>
          </div>
        </div>
      </div>
    `;
    const close = (result) => {
      root.innerHTML = '';
      resolve(result);
    };
    document.getElementById('confirm-cancel').onclick = () => close(false);
    document.getElementById('confirm-ok').onclick = () => close(true);
    document.getElementById('confirm-backdrop').onmousedown = (ev) => {
      if (ev.target.id === 'confirm-backdrop') close(false);
    };
  });
}

// ---------------------------------------------------------------------------
// API Client
// ---------------------------------------------------------------------------

async function apiRequest(method, path, body = undefined, { allow401 = false } = {}) {
  const opts = {
    method,
    credentials: 'same-origin',
    headers: {},
  };
  if (body !== undefined) {
    opts.headers['Content-Type'] = 'application/json';
    opts.body = JSON.stringify(body);
  }

  const res = await fetch(path, opts);
  const text = await res.text();
  let data = null;
  if (text) {
    try {
      data = JSON.parse(text);
    } catch {
      data = { error: text };
    }
  }

  if (res.status === 401 && !allow401) {
    await refreshAuthStatus();
    render();
    throw new Error(data?.error || 'Session expired. Please sign in again.');
  }

  if (!res.ok) {
    throw new Error(data?.error || `HTTP ${res.status}`);
  }

  return data;
}

function uploadBlobWithProgress(sha256, file, onProgress) {
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    xhr.open('PUT', `/api/admin/blobs/${encodeURIComponent(sha256)}`);
    xhr.withCredentials = true;
    xhr.setRequestHeader('Content-Type', 'application/octet-stream');

    xhr.upload.onprogress = (ev) => {
      if (ev.lengthComputable && onProgress) {
        onProgress(ev.loaded, ev.total);
      }
    };

    xhr.onload = () => {
      let parsed = null;
      try {
        parsed = JSON.parse(xhr.responseText);
      } catch {
        parsed = { error: xhr.responseText };
      }
      if (xhr.status >= 200 && xhr.status < 300) {
        resolve(parsed);
      } else {
        reject(new Error(parsed?.error || `Upload failed with HTTP ${xhr.status}`));
      }
    };

    xhr.onerror = () => reject(new Error('Network error while uploading blob.'));
    xhr.send(file);
  });
}

// ---------------------------------------------------------------------------
// Client-Side Allowlist & WebCrypto Helpers (matching BlrClientUpdate.Protocol)
// ---------------------------------------------------------------------------

function validateAllowlistedPath(rawPath) {
  if (!rawPath || typeof rawPath !== 'string') {
    return { ok: false, reason: 'Empty file path.' };
  }

  const slash = rawPath.replace(/\\/g, '/').replace(/^\/+/, '');
  if (!slash || slash.endsWith('/')) {
    return { ok: false, reason: 'Invalid directory path.' };
  }
  if (slash.includes(':')) {
    return { ok: false, reason: 'Drive or stream separator ":" is forbidden.' };
  }

  const segments = slash.split('/');
  for (const seg of segments) {
    if (!seg || seg === '.' || seg === '..') {
      return { ok: false, reason: `Invalid path segment "${seg}".` };
    }
    const lower = seg.toLowerCase();
    if (lower === 'blr.exe') {
      return { ok: false, normalized: slash, reason: 'BLR.exe is pinned locally and never hosted or distributed.' };
    }
    if (lower === 'config.bin') {
      return { ok: false, normalized: slash, reason: 'config.bin is hard-refused in client patches.' };
    }
    if (lower.includes('.before-')) {
      return { ok: false, normalized: slash, reason: 'Backup file (*.before-*) is hard-refused.' };
    }
  }

  if (slash === 'Binaries/Win32/dinput8.dll' || slash === 'Binaries/Win32/blr.ini') {
    return {
      ok: true,
      normalized: slash,
      defaultMode: slash === 'Binaries/Win32/blr.ini' ? 'if_missing' : 'enforce',
    };
  }

  if (slash.startsWith('FoxGame/DLC/') && slash.length > 'FoxGame/DLC/'.length) {
    return { ok: true, normalized: slash, defaultMode: 'enforce' };
  }

  const lastSlash = slash.lastIndexOf('/');
  if (lastSlash > 0) {
    const dir = slash.slice(0, lastSlash);
    const fileName = slash.slice(lastSlash + 1);

    if (
      dir === 'FoxGame/Localization/INT' &&
      fileName.startsWith('FoxGameContent_DLC_') &&
      fileName.endsWith('.int') &&
      fileName.length > 'FoxGameContent_DLC_.int'.length
    ) {
      return { ok: true, normalized: slash, defaultMode: 'if_missing' };
    }

    if (
      dir === 'FoxGame/CookedPCConsole' &&
      fileName.startsWith('SB_DLC_') &&
      fileName.endsWith('.bnk') &&
      fileName.length > 'SB_DLC_.bnk'.length
    ) {
      return { ok: true, normalized: slash, defaultMode: 'enforce' };
    }
  }

  return { ok: false, normalized: slash, reason: 'Path is outside the client allowlist.' };
}

function normalizeCandidatePaths(fileRecords) {
  // fileRecords: [{ rawPath, file }]
  // If all files share a single wrapper root directory (e.g. "live/..." from webkitdirectory)
  // that is NOT "Binaries" or "FoxGame", strip that leading folder segment.
  const cleaned = fileRecords.map((r) => ({
    raw: r.rawPath.replace(/\\/g, '/').replace(/^\/+/, ''),
    file: r.file,
  }));

  if (cleaned.length > 0) {
    const firstSegs = new Set(
      cleaned.map((c) => {
        const idx = c.raw.indexOf('/');
        return idx > 0 ? c.raw.slice(0, idx) : '';
      })
    );
    if (firstSegs.size === 1) {
      const onlyRoot = [...firstSegs][0];
      if (onlyRoot && onlyRoot !== 'Binaries' && onlyRoot !== 'FoxGame') {
        for (const item of cleaned) {
          item.raw = item.raw.slice(onlyRoot.length + 1);
        }
      }
    }
  }

  // Convenience mapping if operator drops standalone allowlisted files directly without folder structure
  for (const item of cleaned) {
    if (!item.raw.includes('/')) {
      if (item.raw === 'dinput8.dll') item.raw = 'Binaries/Win32/dinput8.dll';
      else if (item.raw === 'blr.ini') item.raw = 'Binaries/Win32/blr.ini';
      else if (item.raw.startsWith('FoxGameContent_DLC_') && item.raw.endsWith('.int')) {
        item.raw = `FoxGame/Localization/INT/${item.raw}`;
      } else if (item.raw.startsWith('SB_DLC_') && item.raw.endsWith('.bnk')) {
        item.raw = `FoxGame/CookedPCConsole/${item.raw}`;
      }
    }
  }

  return cleaned;
}

function bytesToHexLower(uint8) {
  let out = '';
  for (let i = 0; i < uint8.length; i++) {
    out += uint8[i].toString(16).padStart(2, '0');
  }
  return out;
}

function base64ToBytes(b64) {
  const bin = atob(b64.trim());
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) {
    out[i] = bin.charCodeAt(i);
  }
  return out;
}

function bytesToBase64(bytes) {
  let bin = '';
  for (let i = 0; i < bytes.length; i++) {
    bin += String.fromCharCode(bytes[i]);
  }
  return btoa(bin);
}

async function sha256ArrayBufferHex(buffer) {
  if (!window.crypto?.subtle) {
    throw new Error('WebCrypto is unavailable over non-localhost plain HTTP. Use BlrClientUpdate.Cli push, or open Admin via http://127.0.0.1:5020 (SSH port-forward) or HTTPS.');
  }
  const digest = await window.crypto.subtle.digest('SHA-256', buffer);
  return bytesToHexLower(new Uint8Array(digest));
}

async function computePublicKeyFingerprint(publicKeyB64) {
  const rawPub = base64ToBytes(publicKeyB64);
  if (rawPub.length !== 32) {
    throw new Error(`Ed25519 public_key must be 32 bytes, got ${rawPub.length}.`);
  }
  const shaHex = await sha256ArrayBufferHex(rawPub);
  const groups = [];
  for (let i = 0; i < 8; i++) {
    groups.push(shaHex.slice(i * 4, i * 4 + 4));
  }
  return groups.join(':');
}

async function signManifestInBrowser(signedManifestUtf8, keyDoc) {
  if (!window.crypto?.subtle) {
    throw new Error('WebCrypto SubtleCrypto is unavailable over non-localhost plain HTTP. Use BlrClientUpdate.Cli push, or open Admin via http://127.0.0.1:5020 (SSH port-forward) or HTTPS.');
  }

  const seed = base64ToBytes(keyDoc.private_key);
  if (seed.length !== 32) {
    throw new Error(`Ed25519 private_key seed must decode to 32 bytes (got ${seed.length}).`);
  }

  const pkcs8 = new Uint8Array(48);
  pkcs8.set(ED25519_PKCS8_PREFIX, 0);
  pkcs8.set(seed, 16);
  seed.fill(0);

  let cryptoKey;
  try {
    cryptoKey = await window.crypto.subtle.importKey(
      'pkcs8',
      pkcs8,
      { name: 'Ed25519' },
      false,
      ['sign']
    );
  } finally {
    pkcs8.fill(0);
  }

  const messageBytes = new TextEncoder().encode(signedManifestUtf8);
  const sigBuffer = await window.crypto.subtle.sign({ name: 'Ed25519' }, cryptoKey, messageBytes);
  const sigBytes = new Uint8Array(sigBuffer);

  return {
    alg: 'ed25519',
    public_key: keyDoc.public_key.trim(),
    signature: bytesToBase64(sigBytes),
    key_fingerprint: keyDoc.fingerprint,
  };
}

async function collectDroppedEntries(dataTransferItemList) {
  const results = [];
  const entries = [];
  for (let i = 0; i < dataTransferItemList.length; i++) {
    const item = dataTransferItemList[i];
    if (typeof item.webkitGetAsEntry === 'function') {
      const entry = item.webkitGetAsEntry();
      if (entry) entries.push(entry);
    } else if (item.kind === 'file') {
      const f = item.getAsFile();
      if (f) results.push({ rawPath: f.webkitRelativePath || f.name, file: f });
    }
  }

  async function walkEntry(entry, prefix) {
    if (entry.isFile) {
      const file = await new Promise((res, rej) => entry.file(res, rej));
      results.push({ rawPath: prefix ? `${prefix}/${entry.name}` : entry.name, file });
    } else if (entry.isDirectory) {
      const reader = entry.createReader();
      const children = [];
      while (true) {
        const batch = await new Promise((res, rej) => reader.readEntries(res, rej));
        if (!batch || batch.length === 0) break;
        children.push(...batch);
      }
      const nextPrefix = prefix ? `${prefix}/${entry.name}` : entry.name;
      for (const child of children) {
        await walkEntry(child, nextPrefix);
      }
    }
  }

  for (const entry of entries) {
    await walkEntry(entry, '');
  }
  return results;
}

// ---------------------------------------------------------------------------
// Data Loading
// ---------------------------------------------------------------------------

async function refreshAuthStatus() {
  state.auth = await apiRequest('GET', '/api/admin/auth/status', undefined, { allow401: true });
}

async function loadOverviewData() {
  state.overview = await apiRequest('GET', '/api/admin/overview');
  suggestNextReleaseVersion();
}

async function loadPublishersAndTokens() {
  const [pubs, toks] = await Promise.all([
    apiRequest('GET', '/api/admin/publishers'),
    apiRequest('GET', '/api/admin/tokens'),
  ]);
  state.publishers = pubs;
  state.tokens = toks;
}

async function loadAuditData() {
  state.audit = await apiRequest('GET', '/api/admin/audit');
}

function suggestNextReleaseVersion() {
  const releases = state.overview?.releases || [];
  let maxRev = 0;
  for (const r of releases) {
    const m = VERSION_RE.exec(r.version);
    if (m) {
      const n = Number.parseInt(m[1], 10);
      if (n > maxRev) maxRev = n;
    }
  }
  const suggested = `v140-build-v1.0.${maxRev + 1}`;
  if (state.stagedFiles.length === 0 && !state.envelopeDraft) {
    state.publishVersion = suggested;
  }
}

async function navigateTo(route) {
  state.route = route;
  render();
  try {
    if (route === 'overview') await loadOverviewData();
    else if (route === 'publish') {
      await Promise.all([loadOverviewData(), loadPublishersAndTokens()]);
    } else if (route === 'publishers') await loadPublishersAndTokens();
    else if (route === 'audit') await loadAuditData();
    render();
  } catch (err) {
    toast(err.message, 'error');
  }
}

// ---------------------------------------------------------------------------
// SVG Icons (Inline Lucide-style strokes, zero CDN)
// ---------------------------------------------------------------------------

const ICONS = {
  server: '<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect width="20" height="8" x="2" y="2" rx="2"/><rect width="20" height="8" x="2" y="14" rx="2"/><line x1="6" x2="6.01" y1="6" y2="6"/><line x1="6" x2="6.01" y1="18" y2="18"/></svg>',
  layers: '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="m12.83 2.18a2 2 0 0 0-1.66 0L2.6 6.08a1 1 0 0 0 0 1.83l8.58 3.91a2 2 0 0 0 1.66 0l8.58-3.9a1 1 0 0 0 0-1.83Z"/><path d="m22 17.65-9.17 4.16a2 2 0 0 1-1.66 0L2 17.65"/><path d="m22 12.65-9.17 4.16a2 2 0 0 1-1.66 0L2 12.65"/></svg>',
  upload: '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4"/><polyline points="17 8 12 3 7 8"/><line x1="12" x2="12" y1="3" y2="15"/></svg>',
  key: '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="7.5" cy="15.5" r="5.5"/><path d="m21 2-9.6 9.6"/><path d="m15.5 7.5 3 3L22 7l-3-3"/></svg>',
  scroll: '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M8 21h12a2 2 0 0 0 2-2v-2H10v2a2 2 0 1 1-4 0V5a2 2 0 1 0-4 0v3h4"/><path d="M19 17V5a2 2 0 0 0-2-2H4"/></svg>',
  logout: '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M9 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h4"/><polyline points="16 17 21 12 16 7"/><line x1="21" x2="9" y1="12" y2="12"/></svg>',
  refresh: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 12a9 9 0 0 1 9-9 9.75 9.75 0 0 1 6.74 2.74L21 8"/><path d="M21 3v5h-5"/><path d="M21 12a9 9 0 0 1-9 9 9.75 9.75 0 0 1-6.74-2.74L3 16"/><path d="M8 16H3v5"/></svg>',
};

// ---------------------------------------------------------------------------
// Views: Setup & Sign-In
// ---------------------------------------------------------------------------

function renderAuthScreen() {
  const isSetup = Boolean(state.auth?.setup_required);
  return `
    <div class="auth-shell">
      <form class="auth-card" id="auth-form">
        <div class="row-wrap" style="gap: 11px;">
          <div class="brand-icon">${ICONS.server}</div>
          <div>
            <div class="brand-title">BLRC CLIENT UPDATE SERVER</div>
            <div class="brand-sub">${isSetup ? 'first-time owner bootstrap' : 'private admin console'}</div>
          </div>
        </div>

        ${
          isSetup
            ? `<div class="banner banner-amber">
                 Read your one-time setup code from container logs:<br/>
                 <span class="mono">docker logs blr-client-update</span>
               </div>
               <label class="field">
                 <span class="field-label">First-Run Setup Code</span>
                 <input class="input mono" id="auth-code" autocomplete="off" placeholder="8-character code" required />
               </label>`
            : ''
        }

        <label class="field">
          <span class="field-label">Username</span>
          <input class="input" id="auth-username" value="owner" autocomplete="username" required />
        </label>

        <label class="field">
          <span class="field-label">${isSetup ? 'Password (10+ characters)' : 'Password'}</span>
          <input class="input" id="auth-password" type="password" autocomplete="${isSetup ? 'new-password' : 'current-password'}" required />
        </label>

        <button type="submit" class="btn btn-sky" style="width: 100%; margin-top: 4px;" ${state.busy ? 'disabled' : ''}>
          ${state.busy ? '<span class="spinner"></span>' : ''}
          ${isSetup ? 'Create Owner Account' : 'Sign In'}
        </button>
      </form>
    </div>
  `;
}

// ---------------------------------------------------------------------------
// View: Overview / Releases
// ---------------------------------------------------------------------------

function renderOverviewPage() {
  const ov = state.overview;
  if (!ov) {
    return `<div class="boot-loader"><span class="spinner"></span><span>Loading overview...</span></div>`;
  }

  const releases = ov.releases || [];
  const releaseRowsHtml =
    releases.length === 0
      ? `<div class="card-body muted" style="text-align: center; padding: 32px;">
           No client releases published yet. Open <strong>Publish</strong> or push via <span class="mono">BlrClientUpdate.Cli</span>.
         </div>`
      : `<div class="release-list">
          ${releases
            .map((r) => {
              const expanded = state.expandedVersions.has(r.version);
              const detail = state.releaseDetails[r.version];
              return `
                <div class="release-item">
                  <div class="release-summary">
                    <div class="release-meta">
                      <div class="release-title-row">
                        <span class="release-version">${esc(r.version)}</span>
                        ${
                          r.is_active
                            ? `<span class="pill pill-emerald">● Active Live</span>`
                            : `<span class="pill pill-slate">Published</span>`
                        }
                        <span class="pill pill-sky mono" title="Publisher Key Fingerprint">${esc(r.key_fingerprint.slice(0, 19))}…</span>
                      </div>
                      ${r.notes ? `<div class="release-notes">${esc(r.notes)}</div>` : ''}
                      <div class="release-sub">
                        <span><strong>${r.file_count}</strong> files (${fmtBytes(r.total_bytes)})</span>
                        <span>Published ${esc(fmtAgo(r.published_at))} by <span class="mono">${esc(r.published_by)}</span></span>
                        <span class="muted" title="${esc(r.published_at)}">${esc(fmtTime(r.published_at))}</span>
                      </div>
                    </div>
                    <div class="row-wrap">
                      ${
                        !r.is_active
                          ? `<button type="button" class="btn btn-sm btn-orange" data-activate-version="${esc(r.version)}">
                               Set Active / Rollback
                             </button>`
                          : ''
                      }
                      <button type="button" class="btn btn-sm" data-toggle-inspect="${esc(r.version)}">
                        ${expanded ? 'Hide Files' : `Inspect Files (${r.file_count})`}
                      </button>
                    </div>
                  </div>
                  ${expanded ? renderReleaseDrawer(r.version, detail) : ''}
                </div>
              `;
            })
            .join('')}
        </div>`;

  return `
    <div class="page-header">
      <div>
        <h1 class="page-title">${ICONS.layers} Overview &amp; Releases</h1>
        <p class="page-subtitle">
          Ed25519-signed client delta manifests &amp; content-addressed SHA-256 blobs · Stock <span class="mono">BLR.exe</span> pin <span class="mono">${STOCK_EXE_PIN.sha256.slice(0, 12)}…</span>
        </p>
      </div>
      <div class="header-actions">
        <a class="btn btn-sm" href="/v1/health" target="_blank" rel="noopener">/v1/health</a>
        ${ov.active_version ? `<a class="btn btn-sm" href="/v1/manifest" target="_blank" rel="noopener">/v1/manifest</a>` : ''}
        <button type="button" class="btn btn-sm" id="btn-refresh-overview">${ICONS.refresh} Refresh</button>
      </div>
    </div>

    <div class="stat-grid">
      <div class="stat-card">
        <div class="stat-label">Active Release</div>
        <div class="stat-value ${ov.active_version ? 'tone-good mono' : ''}">${esc(ov.active_version || 'None')}</div>
        <div class="stat-hint">Served on public player listener :5120</div>
      </div>
      <div class="stat-card">
        <div class="stat-label">Published Releases</div>
        <div class="stat-value tone-sky">${ov.release_count}</div>
        <div class="stat-hint">Immutable signed manifests (${esc(ov.server_version)})</div>
      </div>
      <div class="stat-card">
        <div class="stat-label">Deduplicated Blobs</div>
        <div class="stat-value tone-orange">${ov.blob_count} <span style="font-size: 14px; font-weight: 400; color: var(--text-400);">(${fmtBytes(ov.blob_storage_bytes)})</span></div>
        <div class="stat-hint">Content-addressed under /data/blobs/&lt;aa&gt;/</div>
      </div>
      <div class="stat-card">
        <div class="stat-label">Publisher Keys</div>
        <div class="stat-value">${ov.publisher_count}</div>
        <div class="stat-hint">${ov.active_token_count} active CLI bearer token(s)</div>
      </div>
    </div>

    <section class="card">
      <header class="card-header">
        <h2 class="card-title">Published Release History</h2>
        <button type="button" class="btn btn-sm btn-sky" data-goto="publish">+ New Release</button>
      </header>
      <div class="card-body flush">
        ${releaseRowsHtml}
      </div>
    </section>
  `;
}

function renderReleaseDrawer(version, detail) {
  if (!detail) {
    return `<div class="release-drawer muted"><span class="spinner"></span> Loading manifest for ${esc(version)}...</div>`;
  }
  const files = detail.envelope?.files || [];
  const sig = detail.envelope?.signature;
  return `
    <div class="release-drawer stack-sm">
      <div class="row-wrap" style="justify-content: space-between;">
        <div class="muted" style="font-size: 12px;">
          Signer Public Key: <span class="mono" style="color: var(--text-300);">${esc(sig?.public_key || '')}</span>
          · Built: <span class="mono">${esc(detail.built_at)}</span>
        </div>
        <button type="button" class="btn btn-sm" data-copy-envelope="${esc(version)}">Copy Signed Envelope JSON</button>
      </div>
      <div class="table-wrap table-scroll" style="border: 1px solid var(--border-800); border-radius: 8px;">
        <table class="data-table">
          <thead>
            <tr>
              <th>Allowlisted Path (Live-relative)</th>
              <th>Install Mode</th>
              <th>Size</th>
              <th>SHA-256</th>
            </tr>
          </thead>
          <tbody>
            ${files
              .map(
                (f) => `
              <tr>
                <td class="mono">${esc(f.path)}</td>
                <td>
                  <span class="pill ${f.install_mode === 'if_missing' ? 'pill-amber' : 'pill-sky'} mono">
                    ${esc(f.install_mode)}
                  </span>
                </td>
                <td class="mono">${fmtBytes(f.size)}</td>
                <td class="mono" style="font-size: 11.5px; color: var(--text-400);">${esc(f.sha256)}</td>
              </tr>`
              )
              .join('')}
          </tbody>
        </table>
      </div>
    </div>
  `;
}

// ---------------------------------------------------------------------------
// View: Publish
// ---------------------------------------------------------------------------

function renderPublishPage() {
  const activePubs = state.publishers.filter((p) => !p.revoked_at);
  const totalBytes = state.stagedFiles.reduce((acc, f) => acc + f.size, 0);
  const uniqueHashes = new Set(state.stagedFiles.map((f) => f.sha256)).size;
  const hasWebCrypto = Boolean(window.crypto?.subtle);

  const keyMatched =
    state.publisherKey && activePubs.some((p) => p.fingerprint === state.publisherKey.fingerprint);

  return `
    <div class="page-header">
      <div>
        <h1 class="page-title">${ICONS.upload} Publish Client Release</h1>
        <p class="page-subtitle">
          Deduplicated SHA-256 blob upload + client-side Ed25519 signing (private key never leaves your browser)
        </p>
      </div>
      <div class="segmented">
        <button type="button" class="seg-btn ${state.publishMode === 'folder' ? 'active' : ''}" data-pub-mode="folder">
          Folder / Files (WebCrypto Sign)
        </button>
        <button type="button" class="seg-btn ${state.publishMode === 'envelope' ? 'active' : ''}" data-pub-mode="envelope">
          Pre-Signed Envelope (.json)
        </button>
      </div>
    </div>

    ${
      !hasWebCrypto
        ? `<div class="banner banner-amber">
             <strong>In-browser WebCrypto (<span class="mono">crypto.subtle</span>) is unavailable on plain HTTP</strong>
             (such as <span class="mono">http://&lt;oci-ip&gt;:5020</span>). Browsers disable SHA-256 hashing and Ed25519 signing outside secure contexts —
             publish via <span class="mono">BlrClientUpdate.Cli push</span>, upload a <strong>Pre-Signed Envelope (.json)</strong>, or open Admin via
             <span class="mono">http://127.0.0.1:5020</span> (SSH port-forward) / HTTPS.
           </div>`
        : ''
    }

    ${
      activePubs.length === 0
        ? `<div class="banner banner-amber">
             No active publisher public keys are registered yet. Register your <span class="mono">publisher-key.json</span> public key in
             <button type="button" class="btn btn-sm" style="margin-left: 6px;" data-goto="publishers">Publishers &amp; Tokens</button> before publishing.
           </div>`
        : ''
    }

    ${
      state.publishProgress
        ? `<div class="progress-box">
             <div class="progress-top">
               <span><strong>${esc(state.publishProgress.label)}</strong></span>
               <span class="mono">${esc(state.publishProgress.detail || `${state.publishProgress.percent}%`)}</span>
             </div>
             <div class="progress-track">
               <div class="progress-fill" style="width: ${Math.min(100, Math.max(0, state.publishProgress.percent))}%;"></div>
             </div>
           </div>`
        : ''
    }

    ${state.publishMode === 'folder' ? renderFolderPublishBody(totalBytes, uniqueHashes, keyMatched) : renderEnvelopePublishBody()}
  `;
}

function renderFolderPublishBody(totalBytes, uniqueHashes, keyMatched) {
  return `
    <div class="split-2">
      <section class="card">
        <header class="card-header">
          <h2 class="card-title">1. Release Metadata &amp; Local Signing Key</h2>
        </header>
        <div class="card-body stack-md">
          <div class="form-grid">
            <label class="field">
              <span class="field-label">Release Version (<span class="mono">v140-build-v1.0.N</span>)</span>
              <input class="input mono" id="pub-version" value="${esc(state.publishVersion)}" placeholder="v140-build-v1.0.1" />
              <span class="field-hint">Monotonic integer revision without leading zeros.</span>
            </label>
            <div class="field">
              <span class="field-label">Publisher Signing Key (<span class="mono">publisher-key.json</span>)</span>
              <div class="row-wrap">
                <label class="btn" style="cursor: pointer;">
                  Load publisher-key.json
                  <input type="file" id="input-key-file" accept=".json,application/json" hidden />
                </label>
                ${
                  state.publisherKey
                    ? `<button type="button" class="btn btn-sm btn-ghost" id="btn-clear-key">Unload</button>`
                    : ''
                }
              </div>
              <span class="field-hint">
                ${
                  state.publisherKey
                    ? `Loaded <span class="mono">${esc(state.publisherKey.fingerprint.slice(0, 19))}…</span> ${
                        keyMatched
                          ? '<span class="pill pill-emerald" style="margin-left:4px;">Trusted on Server</span>'
                          : '<span class="pill pill-red" style="margin-left:4px;">Not Registered on Server</span>'
                      }`
                    : '32-byte Ed25519 seed stays in browser RAM; only the 64-byte signature is transmitted.'
                }
              </span>
            </div>
          </div>

          <label class="field">
            <span class="field-label">Release Notes</span>
            <textarea class="textarea" id="pub-notes" placeholder="DLC packages, dinput8.dll proxy fixes, localization updates...">${esc(state.publishNotes)}</textarea>
          </label>

          <label class="checkbox-row">
            <input type="checkbox" id="pub-activate" ${state.publishActivate ? 'checked' : ''} />
            <span>Activate immediately on <span class="mono">GET /v1/manifest</span> after publish</span>
          </label>
        </div>
      </section>

      <section class="card">
        <header class="card-header">
          <h2 class="card-title">2. Select or Drop <span class="mono">patches/live</span> Files</h2>
          ${
            state.stagedFiles.length > 0 || state.refusedFiles.length > 0
              ? `<button type="button" class="btn btn-sm btn-ghost" id="btn-clear-staged">Clear Staged</button>`
              : ''
          }
        </header>
        <div class="card-body stack-md">
          <div class="dropzone" id="live-dropzone">
            <div class="dropzone-title">Drop <span class="mono">blr-client/patches/live</span> folder or allowlisted files here</div>
            <div class="dropzone-sub">
              Allows <span class="mono">dinput8.dll</span>, <span class="mono">blr.ini</span>, <span class="mono">FoxGame/DLC/**</span>,
              <span class="mono">FoxGameContent_DLC_*.int</span>, <span class="mono">SB_DLC_*.bnk</span> · Automatically flags &amp; excludes <span class="mono">BLR.exe</span>, <span class="mono">config.bin</span>, <span class="mono">*.before-*</span>
            </div>
            <div class="dropzone-actions">
              <label class="btn btn-sky" style="cursor: pointer;">
                Select Live Folder
                <input type="file" id="input-live-dir" webkitdirectory directory multiple hidden />
              </label>
              <label class="btn" style="cursor: pointer;">
                Add Files
                <input type="file" id="input-live-files" multiple hidden />
              </label>
            </div>
          </div>

          <div class="row-wrap" style="justify-content: space-between;">
            <div class="muted" style="font-size: 12.5px;">
              <strong>${state.stagedFiles.length}</strong> allowlisted file(s) · <strong>${uniqueHashes}</strong> unique SHA-256 blob(s) · <strong>${fmtBytes(totalBytes)}</strong>
            </div>
            <button
              type="button"
              class="btn btn-orange"
              id="btn-sign-publish"
              ${state.busy || state.stagedFiles.length === 0 || !state.publisherKey ? 'disabled' : ''}
            >
              ${state.busy ? '<span class="spinner"></span> Publishing...' : 'Upload Missing Blobs, Sign & Publish'}
            </button>
          </div>
        </div>
      </section>
    </div>

    ${
      state.refusedFiles.length > 0
        ? `<section class="card">
             <header class="card-header">
               <h2 class="card-title" style="color: var(--amber-300);">Flagged &amp; Excluded Non-Allowlisted Files (${state.refusedFiles.length})</h2>
             </header>
             <div class="card-body flush table-wrap table-scroll">
               <table class="data-table">
                 <thead><tr><th>Relative Path</th><th>Exclusion Reason</th></tr></thead>
                 <tbody>
                   ${state.refusedFiles
                     .map(
                       (rf) => `<tr>
                         <td class="mono">${esc(rf.path)}</td>
                         <td style="color: var(--amber-200);">${esc(rf.reason)}</td>
                       </tr>`
                     )
                     .join('')}
                 </tbody>
               </table>
             </div>
           </section>`
        : ''
    }

    <section class="card">
      <header class="card-header">
        <h2 class="card-title">Staged Allowlisted Manifest Entries (${state.stagedFiles.length})</h2>
      </header>
      <div class="card-body flush table-wrap table-scroll">
        <table class="data-table">
          <thead>
            <tr>
              <th>Path</th>
              <th>Install Mode</th>
              <th>Size</th>
              <th>SHA-256</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            ${
              state.stagedFiles.length === 0
                ? `<tr><td colspan="5" class="empty-cell">Drop a <span class="mono">patches/live</span> folder above to inspect allowlist &amp; compute SHA-256 digests in-browser.</td></tr>`
                : state.stagedFiles
                    .map(
                      (f, idx) => `
                  <tr>
                    <td class="mono">${esc(f.path)}</td>
                    <td>
                      <select class="select mono" style="padding: 3px 8px; width: auto; font-size: 12px;" data-mode-idx="${idx}">
                        <option value="enforce" ${f.install_mode === 'enforce' ? 'selected' : ''}>enforce</option>
                        <option value="if_missing" ${f.install_mode === 'if_missing' ? 'selected' : ''}>if_missing</option>
                      </select>
                    </td>
                    <td class="mono">${fmtBytes(f.size)}</td>
                    <td class="mono" style="font-size: 11.5px; color: var(--text-400);">${esc(f.sha256)}</td>
                    <td style="text-align: right;">
                      <button type="button" class="btn btn-sm btn-ghost" data-remove-staged="${idx}">✕</button>
                    </td>
                  </tr>`
                    )
                    .join('')
            }
          </tbody>
        </table>
      </div>
    </section>
  `;
}

function renderEnvelopePublishBody() {
  const env = state.envelopeDraft;
  return `
    <section class="card">
      <header class="card-header">
        <h2 class="card-title">Upload Pre-Signed Release Envelope (<span class="mono">.json</span>)</h2>
      </header>
      <div class="card-body stack-md">
        <div class="row-wrap">
          <label class="btn btn-sky" style="cursor: pointer;">
            Choose Signed Envelope JSON
            <input type="file" id="input-envelope-json" accept=".json,application/json" hidden />
          </label>
          ${env ? `<span class="mono">${esc(state.envelopeRawName)} · <strong>${esc(env.version)}</strong> (${env.files?.length || 0} files)</span>` : '<span class="muted">Select an envelope generated by BlrClientUpdate.Cli</span>'}
        </div>

        <label class="checkbox-row">
          <input type="checkbox" id="pub-env-activate" ${state.publishActivate ? 'checked' : ''} />
          <span>Activate immediately on <span class="mono">GET /v1/manifest</span> after publish</span>
        </label>

        ${
          env
            ? `<div class="banner banner-sky">
                 Version: <strong class="mono">${esc(env.version)}</strong> ·
                 Signer Fingerprint: <span class="mono">${esc(env.signature?.key_fingerprint || '')}</span> ·
                 Files: <strong>${env.files?.length || 0}</strong>
               </div>`
            : ''
        }

        <div>
          <button type="button" class="btn btn-orange" id="btn-publish-envelope" ${state.busy || !env ? 'disabled' : ''}>
            ${state.busy ? '<span class="spinner"></span> Publishing...' : 'Verify Signature & Publish Envelope'}
          </button>
        </div>
      </div>
    </section>
  `;
}

// ---------------------------------------------------------------------------
// View: Publishers & Tokens
// ---------------------------------------------------------------------------

function renderPublishersPage() {
  return `
    <div class="page-header">
      <div>
        <h1 class="page-title">${ICONS.key} Trusted Publishers &amp; CLI Tokens</h1>
        <p class="page-subtitle">Manage Ed25519 public verification keys and <span class="mono">blrcu_</span> bearer tokens for <span class="mono">BlrClientUpdate.Cli</span></p>
      </div>
      <div class="header-actions">
        <button type="button" class="btn btn-sm" id="btn-refresh-pub">${ICONS.refresh} Refresh</button>
      </div>
    </div>

    ${
      state.newlyCreatedToken
        ? `<div class="banner banner-emerald stack-sm">
             <div><strong>Copy your new bearer token now — it will never be shown again:</strong></div>
             <div class="secret-box">
               <span id="created-token-secret">${esc(state.newlyCreatedToken.token)}</span>
               <div class="row-wrap">
                 <button type="button" class="btn btn-sm btn-sky" id="btn-copy-token">Copy Token</button>
                 <button type="button" class="btn btn-sm" id="btn-dismiss-token">Dismiss</button>
               </div>
             </div>
           </div>`
        : ''
    }

    <div class="split-2">
      <section class="card">
        <header class="card-header">
          <h2 class="card-title">Register Ed25519 Publisher Public Key</h2>
          <label class="btn btn-sm" style="cursor: pointer;">
            Import from publisher-key.json
            <input type="file" id="input-import-pubkey" accept=".json,application/json" hidden />
          </label>
        </header>
        <form class="card-body stack-sm" id="form-register-publisher">
          <label class="field">
            <span class="field-label">Publisher Label</span>
            <input class="input" id="reg-pub-name" placeholder="e.g. Release Signing Key" required />
          </label>
          <label class="field">
            <span class="field-label">Ed25519 Public Key (32-byte Base64)</span>
            <input class="input mono" id="reg-pub-key" placeholder="44-character canonical Base64 public_key" required />
          </label>
          <div>
            <button type="submit" class="btn btn-sky" ${state.busy ? 'disabled' : ''}>Register Public Key</button>
          </div>
        </form>
      </section>

      <section class="card">
        <header class="card-header">
          <h2 class="card-title">Create CLI Bearer Token</h2>
        </header>
        <form class="card-body stack-sm" id="form-create-token">
          <div class="form-grid">
            <label class="field">
              <span class="field-label">Token Name</span>
              <input class="input" id="tok-name" placeholder="e.g. Dev PC CLI Push" required />
            </label>
            <label class="field">
              <span class="field-label">Expires In Days (optional)</span>
              <input class="input mono" id="tok-days" type="number" min="1" max="3650" placeholder="Never" />
            </label>
          </div>
          <label class="field">
            <span class="field-label">Scope</span>
            <select class="select" id="tok-scope">
              <option value="publish">publish (Upload blobs, preview, publish &amp; activate releases)</option>
              <option value="admin">admin (Full access incl. publishers, tokens &amp; audit)</option>
              <option value="read">read (Read-only overview &amp; release inspection)</option>
            </select>
          </label>
          <div>
            <button type="submit" class="btn btn-orange" ${state.busy ? 'disabled' : ''}>Generate Token</button>
          </div>
        </form>
      </section>
    </div>

    <section class="card">
      <header class="card-header"><h2 class="card-title">Registered Publisher Keys (${state.publishers.length})</h2></header>
      <div class="card-body flush table-wrap">
        <table class="data-table">
          <thead>
            <tr>
              <th>Name</th>
              <th>Fingerprint</th>
              <th>Public Key (Base64)</th>
              <th>Created</th>
              <th>Status</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            ${
              state.publishers.length === 0
                ? `<tr><td colspan="6" class="empty-cell">No publisher keys registered yet.</td></tr>`
                : state.publishers
                    .map(
                      (p) => `
                  <tr>
                    <td><strong>${esc(p.name)}</strong></td>
                    <td class="mono" style="font-size: 12px;">${esc(p.fingerprint)}</td>
                    <td class="mono" style="font-size: 11.5px; color: var(--text-400);">${esc(p.public_key)}</td>
                    <td title="${esc(p.created_at)}">${esc(fmtAgo(p.created_at))}</td>
                    <td>${
                      p.revoked_at
                        ? `<span class="pill pill-red" title="Revoked ${esc(p.revoked_at)}">Revoked</span>`
                        : `<span class="pill pill-emerald">Active</span>`
                    }</td>
                    <td style="text-align: right;">
                      ${
                        !p.revoked_at
                          ? `<button type="button" class="btn btn-sm btn-danger" data-revoke-pub="${esc(p.id)}">Revoke</button>`
                          : ''
                      }
                    </td>
                  </tr>`
                    )
                    .join('')
            }
          </tbody>
        </table>
      </div>
    </section>

    <section class="card">
      <header class="card-header"><h2 class="card-title">API Bearer Tokens (${state.tokens.length})</h2></header>
      <div class="card-body flush table-wrap">
        <table class="data-table">
          <thead>
            <tr>
              <th>Name</th>
              <th>Prefix</th>
              <th>Scopes</th>
              <th>Created</th>
              <th>Last Used</th>
              <th>Status</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            ${
              state.tokens.length === 0
                ? `<tr><td colspan="7" class="empty-cell">No CLI bearer tokens created yet.</td></tr>`
                : state.tokens
                    .map(
                      (t) => `
                  <tr>
                    <td><strong>${esc(t.name)}</strong></td>
                    <td class="mono">${esc(t.token_prefix)}…</td>
                    <td>${(t.scopes || []).map((s) => `<span class="pill pill-sky mono" style="margin-right:4px;">${esc(s)}</span>`).join('')}</td>
                    <td title="${esc(t.created_at)}">${esc(fmtAgo(t.created_at))}</td>
                    <td title="${esc(t.last_used_at || '')}">${t.last_used_at ? esc(fmtAgo(t.last_used_at)) : '<span class="muted">never</span>'}</td>
                    <td>${
                      t.revoked_at
                        ? `<span class="pill pill-red">Revoked</span>`
                        : `<span class="pill pill-emerald">Active${t.expires_at ? ` · exp ${esc(fmtTime(t.expires_at))}` : ''}</span>`
                    }</td>
                    <td style="text-align: right;">
                      ${
                        !t.revoked_at
                          ? `<button type="button" class="btn btn-sm btn-danger" data-revoke-tok="${esc(t.id)}">Revoke</button>`
                          : ''
                      }
                    </td>
                  </tr>`
                    )
                    .join('')
            }
          </tbody>
        </table>
      </div>
    </section>
  `;
}

// ---------------------------------------------------------------------------
// View: Audit
// ---------------------------------------------------------------------------

function auditToneClass(action) {
  if (!action) return 'pill-slate';
  if (action.includes('failed') || action.includes('revoke')) return 'pill-red';
  if (action.includes('publish') || action.includes('owner_created')) return 'pill-emerald';
  if (action.includes('activate')) return 'pill-orange';
  return 'pill-sky';
}

function renderAuditPage() {
  const q = state.auditFilter.trim().toLowerCase();
  const filtered = q
    ? state.audit.filter(
        (a) =>
          (a.action || '').toLowerCase().includes(q) ||
          (a.actor || '').toLowerCase().includes(q) ||
          (a.target || '').toLowerCase().includes(q) ||
          (a.detail || '').toLowerCase().includes(q)
      )
    : state.audit;

  return `
    <div class="page-header">
      <div>
        <h1 class="page-title">${ICONS.scroll} Security &amp; Release Audit Log</h1>
        <p class="page-subtitle">Latest ${state.audit.length} administrative, authentication, key, and release actions</p>
      </div>
      <div class="header-actions">
        <input class="input" id="audit-search" style="width: 240px;" placeholder="Filter actor, action, version..." value="${esc(state.auditFilter)}" />
        <button type="button" class="btn btn-sm" id="btn-refresh-audit">${ICONS.refresh} Refresh</button>
      </div>
    </div>

    <section class="card">
      <div class="card-body flush table-wrap">
        <table class="data-table">
          <thead>
            <tr>
              <th>ID</th>
              <th>Timestamp</th>
              <th>Actor</th>
              <th>Action</th>
              <th>Target</th>
              <th>Detail</th>
              <th>IP</th>
            </tr>
          </thead>
          <tbody>
            ${
              filtered.length === 0
                ? `<tr><td colspan="7" class="empty-cell">No matching audit entries.</td></tr>`
                : filtered
                    .map(
                      (a) => `
                  <tr>
                    <td class="mono muted">#${a.id}</td>
                    <td class="mono" style="font-size: 12px;" title="${esc(a.timestamp)}">${esc(fmtTime(a.timestamp))}</td>
                    <td class="mono">${esc(a.actor)}</td>
                    <td><span class="pill ${auditToneClass(a.action)} mono">${esc(a.action)}</span></td>
                    <td class="mono">${esc(a.target || '-')}</td>
                    <td style="color: var(--text-300); font-size: 12.5px;">${esc(a.detail || '-')}</td>
                    <td class="mono muted" style="font-size: 12px;">${esc(a.ip_address || '-')}</td>
                  </tr>`
                    )
                    .join('')
            }
          </tbody>
        </table>
      </div>
    </section>
  `;
}

// ---------------------------------------------------------------------------
// Main Shell Render & Event Binding
// ---------------------------------------------------------------------------

function render() {
  const root = document.getElementById('app');
  if (!state.auth) {
    root.innerHTML = `<div class="boot-loader"><span class="spinner"></span><span>Connecting...</span></div>`;
    return;
  }

  if (state.auth.setup_required || !state.auth.authenticated) {
    root.innerHTML = renderAuthScreen();
    bindAuthEvents();
    return;
  }

  let pageHtml = '';
  if (state.route === 'overview') pageHtml = renderOverviewPage();
  else if (state.route === 'publish') pageHtml = renderPublishPage();
  else if (state.route === 'publishers') pageHtml = renderPublishersPage();
  else if (state.route === 'audit') pageHtml = renderAuditPage();

  root.innerHTML = `
    <div class="shell">
      <aside class="sidebar">
        <div class="brand">
          <div class="brand-icon">${ICONS.server}</div>
          <div>
            <div class="brand-title">BLRC CLIENT UPDATE</div>
            <div class="brand-sub">SERVER · private</div>
          </div>
        </div>
        <nav class="sidebar-nav">
          <button type="button" class="nav-btn ${state.route === 'overview' ? 'active' : ''}" data-nav="overview">
            ${ICONS.layers} Overview / Releases
          </button>
          <button type="button" class="nav-btn ${state.route === 'publish' ? 'active' : ''}" data-nav="publish">
            ${ICONS.upload} Publish
          </button>
          <button type="button" class="nav-btn ${state.route === 'publishers' ? 'active' : ''}" data-nav="publishers">
            ${ICONS.key} Publishers &amp; Tokens
          </button>
          <button type="button" class="nav-btn ${state.route === 'audit' ? 'active' : ''}" data-nav="audit">
            ${ICONS.scroll} Audit
          </button>
        </nav>
        <div class="sidebar-footer">
          <div class="user-badge" title="${esc(state.auth.username || 'owner')}">
            <span class="user-dot"></span>
            <span class="mono">${esc(state.auth.username || 'owner')}</span>
          </div>
          <button type="button" class="btn btn-sm btn-ghost" id="btn-logout" title="Sign out">
            ${ICONS.logout}
          </button>
        </div>
      </aside>
      <main class="main-pane">
        <div class="page-wrap">
          ${pageHtml}
        </div>
      </main>
    </div>
  `;

  bindShellEvents();
}

function bindAuthEvents() {
  const form = document.getElementById('auth-form');
  if (!form) return;

  form.onsubmit = async (ev) => {
    ev.preventDefault();
    const isSetup = Boolean(state.auth?.setup_required);
    const username = document.getElementById('auth-username').value.trim();
    const password = document.getElementById('auth-password').value;

    state.busy = true;
    render();
    try {
      if (isSetup) {
        const setupCode = document.getElementById('auth-code').value.trim();
        state.auth = await apiRequest(
          'POST',
          '/api/admin/auth/setup',
          { setup_code: setupCode, username, password },
          { allow401: true }
        );
        toast('Owner account created.', 'success');
      } else {
        state.auth = await apiRequest(
          'POST',
          '/api/admin/auth/login',
          { username, password },
          { allow401: true }
        );
        toast('Signed in.', 'success');
      }
      state.busy = false;
      await navigateTo('overview');
    } catch (err) {
      state.busy = false;
      render();
      toast(err.message, 'error');
    }
  };
}

function bindShellEvents() {
  document.querySelectorAll('[data-nav]').forEach((btn) => {
    btn.onclick = () => navigateTo(btn.getAttribute('data-nav'));
  });
  document.querySelectorAll('[data-goto]').forEach((btn) => {
    btn.onclick = () => navigateTo(btn.getAttribute('data-goto'));
  });

  const logoutBtn = document.getElementById('btn-logout');
  if (logoutBtn) {
    logoutBtn.onclick = async () => {
      try {
        await apiRequest('POST', '/api/admin/auth/logout');
      } catch {
        // Ignore logout errors
      }
      state.publisherKey = null;
      await refreshAuthStatus();
      render();
    };
  }

  // Overview actions
  const refreshOv = document.getElementById('btn-refresh-overview');
  if (refreshOv) {
    refreshOv.onclick = async () => {
      await loadOverviewData();
      render();
    };
  }

  document.querySelectorAll('[data-toggle-inspect]').forEach((btn) => {
    btn.onclick = async () => {
      const version = btn.getAttribute('data-toggle-inspect');
      if (state.expandedVersions.has(version)) {
        state.expandedVersions.delete(version);
        render();
        return;
      }
      state.expandedVersions.add(version);
      render();
      if (!state.releaseDetails[version]) {
        try {
          state.releaseDetails[version] = await apiRequest(
            'GET',
            `/api/admin/releases/${encodeURIComponent(version)}`
          );
          render();
        } catch (err) {
          toast(err.message, 'error');
        }
      }
    };
  });

  document.querySelectorAll('[data-copy-envelope]').forEach((btn) => {
    btn.onclick = async () => {
      const version = btn.getAttribute('data-copy-envelope');
      const detail = state.releaseDetails[version];
      if (detail?.envelope) {
        await navigator.clipboard.writeText(JSON.stringify(detail.envelope, null, 2));
        toast(`Copied signed envelope for ${version}.`, 'success');
      }
    };
  });

  document.querySelectorAll('[data-activate-version]').forEach((btn) => {
    btn.onclick = async () => {
      const version = btn.getAttribute('data-activate-version');
      const ok = await confirmModal({
        title: 'Switch Active Live Release',
        bodyHtml: `Serve <strong class="mono">${esc(version)}</strong> as the live release on <span class="mono">GET /v1/manifest</span>? Players running <span class="mono">BLRC Launcher.exe</span> will immediately sync to this version.`,
        confirmLabel: `Activate ${version}`,
        variant: 'btn-orange',
      });
      if (!ok) return;
      try {
        await apiRequest('POST', '/api/admin/releases/active', { version });
        toast(`Active release switched to ${version}.`, 'success');
        await loadOverviewData();
        render();
      } catch (err) {
        toast(err.message, 'error');
      }
    };
  });

  // Publish page actions
  document.querySelectorAll('[data-pub-mode]').forEach((btn) => {
    btn.onclick = () => {
      state.publishMode = btn.getAttribute('data-pub-mode');
      render();
    };
  });

  const verInput = document.getElementById('pub-version');
  if (verInput) verInput.oninput = (e) => { state.publishVersion = e.target.value; };
  const notesInput = document.getElementById('pub-notes');
  if (notesInput) notesInput.oninput = (e) => { state.publishNotes = e.target.value; };
  const actInput = document.getElementById('pub-activate');
  if (actInput) actInput.onchange = (e) => { state.publishActivate = e.target.checked; };
  const envActInput = document.getElementById('pub-env-activate');
  if (envActInput) envActInput.onchange = (e) => { state.publishActivate = e.target.checked; };

  const keyInput = document.getElementById('input-key-file');
  if (keyInput) {
    keyInput.onchange = async (e) => {
      const file = e.target.files?.[0];
      if (!file) return;
      try {
        const doc = JSON.parse(await file.text());
        if (doc.alg !== 'ed25519' || !doc.public_key || !doc.private_key) {
          throw new Error('Invalid publisher-key.json: expected alg="ed25519", public_key, and private_key.');
        }
        const computedFp = await computePublicKeyFingerprint(doc.public_key);
        if (doc.fingerprint && doc.fingerprint !== computedFp) {
          throw new Error('Key fingerprint mismatch inside publisher-key.json.');
        }
        state.publisherKey = {
          alg: 'ed25519',
          public_key: doc.public_key.trim(),
          private_key: doc.private_key.trim(),
          fingerprint: computedFp,
          fileName: file.name,
        };
        toast(`Loaded signing key ${computedFp.slice(0, 19)}… in browser memory.`, 'success');
        render();
      } catch (err) {
        toast(err.message, 'error');
      }
    };
  }

  const clearKeyBtn = document.getElementById('btn-clear-key');
  if (clearKeyBtn) {
    clearKeyBtn.onclick = () => {
      state.publisherKey = null;
      render();
    };
  }

  const clearStagedBtn = document.getElementById('btn-clear-staged');
  if (clearStagedBtn) {
    clearStagedBtn.onclick = () => {
      state.stagedFiles = [];
      state.refusedFiles = [];
      render();
    };
  }

  const liveDirInput = document.getElementById('input-live-dir');
  if (liveDirInput) {
    liveDirInput.onchange = async (e) => {
      const files = Array.from(e.target.files || []);
      const records = files.map((f) => ({ rawPath: f.webkitRelativePath || f.name, file: f }));
      await stagePickedFiles(records);
    };
  }

  const liveFilesInput = document.getElementById('input-live-files');
  if (liveFilesInput) {
    liveFilesInput.onchange = async (e) => {
      const files = Array.from(e.target.files || []);
      const records = files.map((f) => ({ rawPath: f.webkitRelativePath || f.name, file: f }));
      await stagePickedFiles(records);
    };
  }

  const dropzone = document.getElementById('live-dropzone');
  if (dropzone) {
    dropzone.ondragover = (e) => {
      e.preventDefault();
      dropzone.classList.add('dragover');
    };
    dropzone.ondragleave = () => dropzone.classList.remove('dragover');
    dropzone.ondrop = async (e) => {
      e.preventDefault();
      dropzone.classList.remove('dragover');
      if (!e.dataTransfer?.items) return;
      const records = await collectDroppedEntries(e.dataTransfer.items);
      await stagePickedFiles(records);
    };
  }

  document.querySelectorAll('[data-mode-idx]').forEach((sel) => {
    sel.onchange = () => {
      const idx = Number.parseInt(sel.getAttribute('data-mode-idx'), 10);
      if (state.stagedFiles[idx]) {
        state.stagedFiles[idx].install_mode = sel.value;
      }
    };
  });

  document.querySelectorAll('[data-remove-staged]').forEach((btn) => {
    btn.onclick = () => {
      const idx = Number.parseInt(btn.getAttribute('data-remove-staged'), 10);
      state.stagedFiles.splice(idx, 1);
      render();
    };
  });

  const signPublishBtn = document.getElementById('btn-sign-publish');
  if (signPublishBtn) {
    signPublishBtn.onclick = handleFolderSignAndPublish;
  }

  const envInput = document.getElementById('input-envelope-json');
  if (envInput) {
    envInput.onchange = async (e) => {
      const file = e.target.files?.[0];
      if (!file) return;
      try {
        const parsed = JSON.parse(await file.text());
        if (!parsed.signed_manifest || !parsed.signature || !parsed.version) {
          throw new Error('File is not a valid SignedReleaseEnvelope JSON.');
        }
        state.envelopeDraft = parsed;
        state.envelopeRawName = file.name;
        render();
      } catch (err) {
        toast(err.message, 'error');
      }
    };
  }

  const pubEnvBtn = document.getElementById('btn-publish-envelope');
  if (pubEnvBtn) {
    pubEnvBtn.onclick = handlePublishEnvelopeDraft;
  }

  // Publishers & Tokens actions
  const refreshPubBtn = document.getElementById('btn-refresh-pub');
  if (refreshPubBtn) {
    refreshPubBtn.onclick = async () => {
      await loadPublishersAndTokens();
      render();
    };
  }

  const importPubInput = document.getElementById('input-import-pubkey');
  if (importPubInput) {
    importPubInput.onchange = async (e) => {
      const file = e.target.files?.[0];
      if (!file) return;
      try {
        const doc = JSON.parse(await file.text());
        if (!doc.public_key) throw new Error('JSON file does not contain a public_key field.');
        const keyField = document.getElementById('reg-pub-key');
        const nameField = document.getElementById('reg-pub-name');
        if (keyField) keyField.value = doc.public_key.trim();
        if (nameField && !nameField.value) nameField.value = file.name.replace(/\.json$/i, '');
        toast('Extracted public_key locally (private_key ignored).', 'info');
      } catch (err) {
        toast(err.message, 'error');
      }
    };
  }

  const regPubForm = document.getElementById('form-register-publisher');
  if (regPubForm) {
    regPubForm.onsubmit = async (ev) => {
      ev.preventDefault();
      const name = document.getElementById('reg-pub-name').value.trim();
      const publicKey = document.getElementById('reg-pub-key').value.trim();
      try {
        await apiRequest('POST', '/api/admin/publishers', { name, public_key: publicKey });
        toast(`Registered publisher "${name}".`, 'success');
        await loadPublishersAndTokens();
        render();
      } catch (err) {
        toast(err.message, 'error');
      }
    };
  }

  document.querySelectorAll('[data-revoke-pub]').forEach((btn) => {
    btn.onclick = async () => {
      const id = btn.getAttribute('data-revoke-pub');
      const ok = await confirmModal({
        title: 'Revoke Publisher Key',
        bodyHtml: 'Revoke this publisher public key? Future release uploads signed by this key will be rejected.',
        confirmLabel: 'Revoke Key',
        variant: 'btn-danger',
      });
      if (!ok) return;
      try {
        await apiRequest('DELETE', `/api/admin/publishers/${encodeURIComponent(id)}`);
        toast('Publisher key revoked.', 'success');
        await loadPublishersAndTokens();
        render();
      } catch (err) {
        toast(err.message, 'error');
      }
    };
  });

  const tokForm = document.getElementById('form-create-token');
  if (tokForm) {
    tokForm.onsubmit = async (ev) => {
      ev.preventDefault();
      const name = document.getElementById('tok-name').value.trim();
      const daysRaw = document.getElementById('tok-days').value.trim();
      const scope = document.getElementById('tok-scope').value;
      const body = {
        name,
        scopes: [scope],
        expires_in_days: daysRaw ? Number.parseInt(daysRaw, 10) : null,
      };
      try {
        state.newlyCreatedToken = await apiRequest('POST', '/api/admin/tokens', body);
        toast(`Created CLI bearer token "${name}".`, 'success');
        await loadPublishersAndTokens();
        render();
      } catch (err) {
        toast(err.message, 'error');
      }
    };
  }

  const copyTokBtn = document.getElementById('btn-copy-token');
  if (copyTokBtn) {
    copyTokBtn.onclick = async () => {
      if (state.newlyCreatedToken?.token) {
        await navigator.clipboard.writeText(state.newlyCreatedToken.token);
        toast('Bearer token copied to clipboard.', 'success');
      }
    };
  }

  const dismissTokBtn = document.getElementById('btn-dismiss-token');
  if (dismissTokBtn) {
    dismissTokBtn.onclick = () => {
      state.newlyCreatedToken = null;
      render();
    };
  }

  document.querySelectorAll('[data-revoke-tok]').forEach((btn) => {
    btn.onclick = async () => {
      const id = btn.getAttribute('data-revoke-tok');
      const ok = await confirmModal({
        title: 'Revoke API Bearer Token',
        bodyHtml: 'Revoke this token immediately? Any CLI scripts using it will receive 401 Unauthorized.',
        confirmLabel: 'Revoke Token',
        variant: 'btn-danger',
      });
      if (!ok) return;
      try {
        await apiRequest('DELETE', `/api/admin/tokens/${encodeURIComponent(id)}`);
        toast('Token revoked.', 'success');
        await loadPublishersAndTokens();
        render();
      } catch (err) {
        toast(err.message, 'error');
      }
    };
  });

  // Audit actions
  const auditSearch = document.getElementById('audit-search');
  if (auditSearch) {
    auditSearch.oninput = (e) => {
      state.auditFilter = e.target.value;
      const pos = e.target.selectionStart;
      render();
      const next = document.getElementById('audit-search');
      if (next) {
        next.focus();
        next.setSelectionRange(pos, pos);
      }
    };
  }

  const refreshAuditBtn = document.getElementById('btn-refresh-audit');
  if (refreshAuditBtn) {
    refreshAuditBtn.onclick = async () => {
      await loadAuditData();
      render();
    };
  }
}

// ---------------------------------------------------------------------------
// Publish Execution Flows
// ---------------------------------------------------------------------------

async function stagePickedFiles(fileRecords) {
  if (!fileRecords || fileRecords.length === 0) return;

  const candidates = normalizeCandidatePaths(fileRecords);
  const byLowerPath = new Map(state.stagedFiles.map((f) => [f.path.toLowerCase(), f]));
  const refused = [...state.refusedFiles];

  const allowedQueue = [];
  for (const cand of candidates) {
    const check = validateAllowlistedPath(cand.raw);
    if (!check.ok) {
      refused.push({ path: check.normalized || cand.raw, reason: check.reason });
    } else {
      allowedQueue.push({
        path: check.normalized,
        defaultMode: check.defaultMode,
        file: cand.file,
      });
    }
  }

  state.refusedFiles = refused;

  if (allowedQueue.length === 0) {
    render();
    toast('No allowlisted files found in selection.', 'error');
    return;
  }

  state.busy = true;
  try {
    for (let i = 0; i < allowedQueue.length; i++) {
      const item = allowedQueue[i];
      state.publishProgress = {
        label: `Hashing files with SHA-256 (${i + 1}/${allowedQueue.length})`,
        percent: Math.round(((i + 1) / allowedQueue.length) * 100),
        detail: item.path,
      };
      render();

      const buf = await item.file.arrayBuffer();
      const sha256 = await sha256ArrayBufferHex(buf);
      const existing = byLowerPath.get(item.path.toLowerCase());
      byLowerPath.set(item.path.toLowerCase(), {
        path: item.path,
        size: item.file.size,
        sha256,
        install_mode: existing ? existing.install_mode : item.defaultMode,
        file: item.file,
      });
    }

    state.stagedFiles = [...byLowerPath.values()].sort((a, b) =>
      a.path < b.path ? -1 : a.path > b.path ? 1 : 0
    );
    toast(`Staged ${allowedQueue.length} allowlisted file(s).`, 'success');
  } catch (err) {
    toast(err.message, 'error');
  } finally {
    state.publishProgress = null;
    state.busy = false;
    render();
  }
}

async function handleFolderSignAndPublish() {
  const version = state.publishVersion.trim();
  if (!VERSION_RE.test(version)) {
    toast('Invalid version. Expected format v140-build-v1.0.N without leading zeros.', 'error');
    return;
  }
  if (!state.publisherKey) {
    toast('Load your publisher-key.json file first.', 'error');
    return;
  }
  if (state.stagedFiles.length === 0) {
    toast('Stage at least one allowlisted file first.', 'error');
    return;
  }

  state.busy = true;
  try {
    // 1. Query missing blobs
    const blobMap = new Map();
    for (const entry of state.stagedFiles) {
      if (!blobMap.has(entry.sha256)) {
        blobMap.set(entry.sha256, entry.file);
      }
    }

    state.publishProgress = {
      label: 'Checking deduplicated server blob store...',
      percent: 5,
      detail: `${blobMap.size} unique hashes`,
    };
    render();

    const missingRes = await apiRequest('POST', '/api/admin/blobs/missing', {
      hashes: [...blobMap.keys()],
    });
    const missingHashes = missingRes.missing || [];

    // 2. Upload only missing blobs
    const totalUploadBytes = missingHashes.reduce((s, h) => s + (blobMap.get(h)?.size || 0), 0);
    let completedBytes = 0;

    for (let i = 0; i < missingHashes.length; i++) {
      const hash = missingHashes[i];
      const file = blobMap.get(hash);
      await uploadBlobWithProgress(hash, file, (loaded) => {
        const current = completedBytes + loaded;
        const pct = totalUploadBytes > 0 ? Math.round((current / totalUploadBytes) * 75) + 10 : 50;
        state.publishProgress = {
          label: `Uploading missing blob ${i + 1}/${missingHashes.length}`,
          percent: pct,
          detail: `${fmtBytes(current)} / ${fmtBytes(totalUploadBytes)}`,
        };
        render();
      });
      completedBytes += file.size;
    }

    // 3. Request canonical signed_manifest preview from server
    state.publishProgress = {
      label: 'Generating canonical manifest & signing with Ed25519 in browser...',
      percent: 90,
      detail: version,
    };
    render();

    const manifestFiles = state.stagedFiles.map((f) => ({
      path: f.path,
      size: f.size,
      sha256: f.sha256,
      install_mode: f.install_mode,
    }));

    const preview = await apiRequest('POST', '/api/admin/releases/preview', {
      version,
      notes: state.publishNotes,
      files: manifestFiles,
    });

    // 4. Sign exact UTF-8 bytes of signed_manifest in browser WebCrypto
    const signature = await signManifestInBrowser(preview.signed_manifest, state.publisherKey);

    // 5. Publish signed release
    state.publishProgress = {
      label: 'Publishing verified release...',
      percent: 97,
      detail: version,
    };
    render();

    const created = await apiRequest('POST', '/api/admin/releases', {
      signed_manifest: preview.signed_manifest,
      signature,
      activate: state.publishActivate,
    });

    toast(
      `Published ${created.version} (${missingHashes.length} new blob(s), ${missingRes.present_count} deduplicated).`,
      'success'
    );
    state.stagedFiles = [];
    state.refusedFiles = [];
    state.publishNotes = '';
    state.publishProgress = null;
    state.busy = false;
    await navigateTo('overview');
  } catch (err) {
    state.publishProgress = null;
    state.busy = false;
    render();
    toast(err.message, 'error');
  }
}

async function handlePublishEnvelopeDraft() {
  if (!state.envelopeDraft) return;
  state.busy = true;
  render();
  try {
    const env = state.envelopeDraft;
    const created = await apiRequest('POST', '/api/admin/releases', {
      signed_manifest: env.signed_manifest,
      signature: env.signature,
      activate: state.publishActivate,
    });
    toast(`Published pre-signed release ${created.version}.`, 'success');
    state.envelopeDraft = null;
    state.envelopeRawName = '';
    state.busy = false;
    await navigateTo('overview');
  } catch (err) {
    state.busy = false;
    render();
    toast(err.message, 'error');
  }
}

// ---------------------------------------------------------------------------
// Bootstrap
// ---------------------------------------------------------------------------

async function boot() {
  try {
    await refreshAuthStatus();
    if (state.auth && !state.auth.setup_required && state.auth.authenticated) {
      await loadOverviewData();
    }
    render();
  } catch (err) {
    const root = document.getElementById('app');
    root.innerHTML = `
      <div class="auth-shell">
        <div class="auth-card">
          <div class="banner banner-red">Failed to reach server: ${esc(err.message)}</div>
          <button type="button" class="btn btn-sky" id="btn-boot-retry">Retry</button>
        </div>
      </div>
    `;
    document.getElementById('btn-boot-retry')?.addEventListener('click', () => location.reload());
  }
}

boot();
