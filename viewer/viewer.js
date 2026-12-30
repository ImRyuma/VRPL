// VR Performance Logger viewer: time chart of a recorded session, several curves, a time cursor and event markers.
// Served by the logger on demand (127.0.0.1, key in the URL); an app that bundles the logger can embed the same page.
"use strict";
(function () {
  const KEY = new URLSearchParams(location.search).get("k") || "";
  const $ = (id) => document.getElementById(id);
  const store = {
    // Cookies, not localStorage: the server takes another port each time, and only cookies are shared between ports.
    get(k, d) { try { const m = new RegExp("(?:^|; )vrpl_" + k + "=([^;]*)").exec(document.cookie); return m ? JSON.parse(decodeURIComponent(m[1])) : d; } catch (_) { return d; } },
    set(k, v) { document.cookie = "vrpl_" + k + "=" + encodeURIComponent(JSON.stringify(v)) + "; max-age=31536000; path=/; SameSite=Strict"; },
  };

  // ---------------------------------------------------------------- curves
  // range: [min, max] fixed, or null = automatic on the visible window (robust to spikes).
  const SERIES = [
    ["perf", "drv_fps", "fps", [0, 120]], ["perf", "drv_fps_min", "fps", [0, 120]], ["perf", "drv_enc_fps", "fps", [0, 120]],
    ["perf", "hmd_fps", "fps", [0, 120]], ["perf", "enc_wait", "", null], ["perf", "enc_skip_busy", "", null],
    ["perf", "enc_skip_net", "", null], ["perf", "hmd_replaced", "", null],
    ["perf", "hmd_app_fps", "fps", [0, 120]], ["perf", "hmd_stale", "", null],
    ["latency", "hmd_total_ms", "ms", null], ["latency", "hmd_render_ms", "ms", null], ["latency", "hmd_encode_ms", "ms", null],
    ["latency", "hmd_decode_ms", "ms", null], ["latency", "hmd_slack_ms", "ms", null], ["latency", "hmd_transport_ms", "ms", null], ["latency", "enc_lat_ms", "ms", null],
    ["latency", "enc_avg100_ms", "ms", null], ["latency", "net_queue_ms", "ms", null], ["latency", "drv_rtt_ms", "ms", null],
    ["network", "ping_avg", "ms", null], ["network", "ping_max", "ms", null], ["network", "ping_loss", "", null],
    ["network", "net_tx_mbps", "Mb/s", null], ["network", "hmd_kbps", "kb/s", null], ["network", "drv_kbps", "kb/s", null],
    ["network", "frame_kb", "KB", null], ["network", "hmd_rssi", "dBm", [-90, -20]],
    ["network", "pose_gap_ms", "ms", null],
    ["gpu", "gpu_util", "%", [0, 100]], ["gpu", "enc_util", "%", [0, 100]], ["gpu", "gpu_temp", "°C", [30, 100]],
    ["gpu", "gpu_w", "W", null], ["gpu", "gpu_clk", "MHz", null], ["gpu", "vram_mb", "MB", null], ["gpu", "gpu_shared_mb", "MB", null], ["gpu", "gpu_fan_rpm", "rpm", null],
    ["system", "cpu", "%", [0, 100]], ["system", "other_cpu", "%", [0, 100]], ["system", "game_thread", "%", [0, 100]], ["system", "cpu_mhz", "MHz", null], ["system", "ram_free_mb", "MB", null], ["system", "commit_pct", "%", [0, 100]],
    ["vrchat", "vrchat_cpu", "%", [0, 100]], ["vrchat", "vrchat_gpu", "%", [0, 100]], ["vrchat", "vrchat_mb", "MB", null],
    ["vrchat", "vrc_players", "", null], ["vrchat", "vrc_avatar_loads", "", null], ["vrchat", "vrc_avatar_dl_mb", "MB", null],
    ["vrchat", "vrc_err", "", null],
    ["headset", "hmd_temp_c", "°C", [30, 90]], ["headset", "hmd_batt", "%", [0, 100]], ["headset", "batt_hmd", "%", [0, 100]], ["headset", "hmd_load", "", null],
    ["headset", "hmd_thermal", "", [0, 6]], ["headset", "hmd_gpu_pct", "%", [0, 100]],
    ["context", "pose_rec", "", null], ["context", "getframe_slow", "", null],
    ["steamvr", "vr_fps", "fps", [0, 144]], ["steamvr", "vr_app_fps", "fps", [0, 144]], ["steamvr", "vr_dropped", "", null],
    ["steamvr", "vr_reproj", "", null], ["steamvr", "vr_app_gpu_ms", "ms", null], ["steamvr", "vr_app_gpu_ms_max", "ms", null],
    ["steamvr", "vr_cmp_gpu_ms", "ms", null], ["steamvr", "vr_frame_ms", "ms", null], ["steamvr", "vr_frame_ms_max", "ms", null],
  ].map(([group, key, unit, range]) => ({ group, key, unit, range }));
  const PALETTE = ["#6d86ff", "#ff6b8b", "#2fbfb5", "#f5a524", "#a77cf6", "#e93d82", "#3aa0ff", "#47b866", "#c08a5c", "#8f7cf0", "#f76b15", "#7a86a8"];
  const DEFAULT_SELECTION = ["drv_fps", "vr_app_fps", "hmd_fps", "enc_avg100_ms", "ping_avg", "gpu_util"];

  // Event markers: [category, test, color], the most important first: it is drawn on top of the others.
  const MARKERS = [
    ["mark", (e) => e.src === "user" && e.kind === "mark", "#e5484d"],
    ["crash", (e) => e.src === "process" && e.kind === "exit" && e.lvl === "error", "#d11a3d"],
    ["avatar", (e) => e.src === "vrchat" && e.kind === "avatar_suspect", "#d6409f"],
    ["freeze", (e) => e.kind === "freeze_suspect", "#f5a524"],
    ["gpu_held", (e) => e.kind === "gpu_held", "#c2410c"],
    ["cpu_held", (e) => e.kind === "cpu_held", "#7c4a03"],
    ["cpu_limited", (e) => e.kind === "cpu_limited", "#a16207"],
    ["incident", (e) => e.kind === "incident", "#8e4ec6"],
    ["settings", (e) => e.src === "settings" || e.kind === "encoder_config" || (e.src === "logger" && e.kind === "streamer"), "#0091ff"],
    ["world", (e) => e.src === "vrchat" && e.kind === "world", "#3e9b4f"],
    ["session", (e) => e.src === "logger" && (e.kind === "session_start" || e.kind === "session_end"), "#5b6b84"],
  ];

  // ---------------------------------------------------------------- state
  let L = {}, EN = {};
  let sessions = [], session = null;
  let times = [], cols = {}, header = [], events = [];
  // Longest time one metrics row covers: 1 s by default, up to 30 s when the logger combines seconds (sample_sec).
  let rowStep = 1000;          // the usual span of a row: one held up by a blocked PC covers more
  let spans = {};
  let tzShift = 0;              // the recording PC's time zone minus this browser's, in ms: the page shows the recording's own time
  let metricsOffset = 0, eventsOffset = 0, liveTimer = null;
  let selected = store.get("series", DEFAULT_SELECTION).filter((k) => SERIES.some((s) => s.key === k));
  let focusKey = selected[0] || "drv_fps";
  let view = null;              // [t0, t1] in ms
  let loadGen = 0;              // which loadSession call the data belongs to
  let cursorT = null, pinned = false;
  let drag = null;
  const t = (key, vars) => {
    let s = key in L ? L[key] : key in EN ? EN[key] : key;
    if (vars) for (const [k, v] of Object.entries(vars)) s = s.split("{" + k + "}").join(String(v));
    return s;
  };

  // ---------------------------------------------------------------- data
  async function get(path, opts = {}) {
    const sep = path.includes("?") ? "&" : "?";
    const r = await fetch(path + (path.startsWith("/api/") ? sep + "k=" + encodeURIComponent(KEY) : ""), { cache: "no-store" });
    if (!r.ok) throw new Error(path + ": HTTP " + r.status);
    return opts.raw ? r : r.json();
  }

  function parseLocalTime(s) {   // "2026-11-21 07:09:02.123" (local time)
    const m = /^(\d{4})-(\d{2})-(\d{2}) (\d{2}):(\d{2}):(\d{2})(?:\.(\d{1,3}))?/.exec(s || "");
    return m ? new Date(+m[1], +m[2] - 1, +m[3], +m[4], +m[5], +m[6], +(m[7] || 0)).getTime() : NaN;
  }

  function appendCsv(text) {
    const lines = text.split("\n");
    let i = 0;
    if (!header.length) {
      if (!(lines[0] || "").trim()) return;   // nothing on disk yet (the logger writes in blocks): wait for the header
      header = (lines[0] || "").trim().split(",");
      for (const h of header) cols[h] = [];
      i = 1;
    }
    const msCol = header.indexOf("ms"), spanCol = header.indexOf("span_s");
    for (; i < lines.length; i++) {
      const line = lines[i].replace(/\r$/, "");
      if (!line) continue;
      const cells = line.split(",");
      const tms = Number(cells[msCol]);
      if (!Number.isFinite(tms)) continue;
      if (!times.length) tzShift = Math.round((parseLocalTime(cells[0]) - tms) / 900000) * 900000 || 0;
      const span = spanCol > 0 && Number(cells[spanCol]);
      if (span > 0) { spans[span] = (spans[span] || 0) + 1; if (spans[span] >= (spans[rowStep / 1000] || 0)) rowStep = span * 1000; }
      times.push(tms);
      for (let c = 0; c < header.length; c++) {
        if (c === 0) continue;
        const v = cells[c];
        cols[header[c]].push(v === undefined || v === "" ? NaN : Number(v));
      }
    }
  }

  function appendEvents(text) {
    for (const line of text.split("\n")) {
      if (!line.trim()) continue;
      let e;
      try { e = JSON.parse(line); } catch (_) { continue; }
      e.time = parseLocalTime(e.src === "detector" && e.lt ? e.lt : e.t) - tzShift;   // a freeze is told a little after it was seen
      const m = MARKERS.find(([, test]) => test(e));
      e.cat = m ? m[0] : null;
      e.color = m ? m[2] : null;
      events.push(e);
    }
  }

  async function loadSession(id) {
    const gen = ++loadGen;   // a pull still running for the session shown before must not write into this one
    clearInterval(liveTimer);
    session = sessions.find((s) => s.id === id);
    times = []; cols = {}; header = []; events = []; rowStep = 1000; spans = {}; tzShift = 0; metricsOffset = 0; eventsOffset = 0;
    cursorT = null; pinned = false; view = null;
    setStatus(t("viewer.loading"));
    try { await pull(gen); } catch (e) { if (gen === loadGen) loadFailed(e); return; }
    if (gen !== loadGen) return;
    refreshAvailability();
    const live = !!session.live;
    $("live").hidden = !live;
    $("followWrap").hidden = !live;
    renderSummary();
    if (times.length) { setView(times[0], times[times.length - 1]); cursorT = times[times.length - 1]; }
    setStatus(times.length ? t("viewer.rows", { n: times.length.toLocaleString() }) : t("viewer.nodata"));
    draw();
    if (live) liveTimer = setInterval(async () => {
      if (document.hidden) return;   // catches up once the page is shown again
      const last = times[times.length - 1];
      const atEnd = view && last && view[1] >= last - 1500;
      const whole = atEnd && view[0] <= times[0];
      try { await pull(gen); } catch (_) { return; }
      if (gen !== loadGen) return;
      refreshAvailability();
      if (!view && times.length) { setView(times[0], times[times.length - 1]); cursorT = times[times.length - 1]; }
      if ($("follow").checked && atEnd && view && times.length) {
        const span = whole ? Math.max(10000, times[times.length - 1] - times[0]) : view[1] - view[0];
        view = [times[times.length - 1] - span, times[times.length - 1]];
        if (!pinned) cursorT = times[times.length - 1];
      }
      setStatus(t("viewer.rows", { n: times.length.toLocaleString() }));
      draw();
    }, 5000);
  }

  async function pull(gen) {
    const m = await get(`/api/session/${session.id}/metrics.csv?from=${metricsOffset}`, { raw: true });
    const csv = await m.text();
    if (gen !== loadGen) return;
    metricsOffset = Number(m.headers.get("X-Next-Offset")) || metricsOffset;
    appendCsv(csv);
    try {
      const e = await get(`/api/session/${session.id}/events.jsonl?from=${eventsOffset}`, { raw: true });
      const lines = await e.text();
      if (gen !== loadGen) return;
      eventsOffset = Number(e.headers.get("X-Next-Offset")) || eventsOffset;
      appendEvents(lines);
    } catch (_) { /* no events yet */ }
  }

  function loadFailed(e) {   // nothing of the session shown before stays under this one's name
    refreshAvailability();
    $("live").hidden = true;
    $("followWrap").hidden = true;
    renderSummary();
    draw();
    setStatus(t("viewer.error", { msg: e.message }));
  }

  // New sessions appear, and a session that ended stops being followed, without reloading the page.
  async function refreshSessionList() {
    let list;
    try { list = await get("/api/sessions"); } catch (_) { setStatus(t("viewer.offline")); return; }
    const sel = $("session"), cur = sel.value;
    sessions = list;
    sel.innerHTML = sessions.map((s) => `<option value="${s.id}">${esc(sessionLabel(s))}</option>`).join("");
    sel.value = cur;
    const s = sessions.find((x) => x.id === cur);
    if (s && session && session.id === s.id && session.live && !s.live) {
      session = s;
      clearInterval(liveTimer);
      $("live").hidden = true;
      $("followWrap").hidden = true;
      renderSummary();
    }
  }

  // ---------------------------------------------------------------- UI building
  function fmtDuration(sec) {
    if (!Number.isFinite(sec)) return "—";
    const h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60);
    return h ? `${h} h ${String(m).padStart(2, "0")}` : `${m} min`;
  }
  const pad = (n) => String(n).padStart(2, "0");
  const clock = (ms, withSec = true) => { const d = new Date(ms + tzShift); return pad(d.getHours()) + ":" + pad(d.getMinutes()) + (withSec ? ":" + pad(d.getSeconds()) : ""); };

  function sessionLabel(s) {
    const sum = s.summary || {};
    const start = parseLocalTime(sum.start);
    const d = Number.isFinite(start) ? new Date(start) : null;
    const date = d ? `${d.toLocaleDateString(document.documentElement.lang, { day: "numeric", month: "short" })} ${pad(d.getHours())}:${pad(d.getMinutes())}` : s.id;
    const dur = s.live ? t("viewer.recording") : fmtDuration(sum.duration_s);
    return `${date} · ${dur}`;
  }

  function renderSummary() {
    const sum = session.summary || {};
    const st = sum.static || {};
    // The streamer and its stream settings (session.json "static.streamer"); sessions of logger 1.x only had
    // NewLink's driver section of SteamVR's settings.
    const sr = st.streamer || null;
    const nl = (k) => ((st.steamvr || {}).settings || {})["driver_newlink." + k];
    const res = nl("eyeSize");
    const parts = [];
    const add = (label, value) => { if (value !== undefined && value !== null && value !== "") parts.push(`<span>${esc(label)} <b>${esc(String(value))}</b></span>`); };
    add(t("viewer.sum.start"), sum.start ? sum.start.slice(0, 16) : "");
    add(t("viewer.sum.duration"), session.live ? t("viewer.recording") : fmtDuration(sum.duration_s));
    if (sr && sr.id && sr.id !== "none") add(t("viewer.sum.streamer"), sr.name || sr.id);
    if (sr && sr.stream) add(t("viewer.sum.stream"), sr.stream);
    else if (!sr && res) add(t("viewer.sum.stream"), `${res} px · ${Math.round(Number(nl("bitrateKbps")) * 2 / 1000) || "?"} Mb/s · SR ${Number(nl("sharpenPercent")) > 0 ? "on" : "off"}`);
    const c = sum.counts || {};
    add(t("viewer.sum.freezes"), c.freeze_suspects);
    add(t("viewer.sum.incidents"), c.incidents);
    add(t("viewer.sum.crashes"), c.process_crashes);
    if (sum.worlds && sum.worlds.length) add(t("viewer.sum.worlds"), sum.worlds.slice(0, 3).join(", ") + (sum.worlds.length > 3 ? "…" : ""));
    $("summary").innerHTML = parts.join("") || `<span class="empty">${esc(t("viewer.sum.none"))}</span>`;
  }

  // The page CSP forbids inline style attributes, so colors go through data-color and the CSSOM.
  function paint(root) { for (const el of root.querySelectorAll("[data-color]")) el.style.background = el.dataset.color; }

  function esc(s) { return s.replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c])); }

  function colorOf(key) {
    const i = selected.indexOf(key);
    return i < 0 ? null : PALETTE[i % PALETTE.length];
  }

  // Columns with at least one value in this session; the others are greyed out in the list (the streamer or the
  // hardware does not give that measure). Null before a session is loaded.
  let available = null;
  function availability() {
    if (!times.length) return null;
    return new Set(SERIES.map((s) => s.key).filter((k) => (cols[k] || []).some(Number.isFinite)));
  }
  function refreshAvailability() {
    const next = availability();
    const sig = (x) => (x ? [...x].sort().join(",") : "");
    if (sig(next) === sig(available) && !next === !available) return;
    available = next;
    renderSeriesList();
  }

  function renderSeriesList() {
    const box = $("series");
    box.innerHTML = "";
    let group = null;
    for (const s of SERIES) {
      if (s.group !== group) {
        group = s.group;
        const h = document.createElement("h4");
        h.textContent = t("viewer.group." + group);
        box.appendChild(h);
      }
      const label = document.createElement("label");
      const missing = available && !available.has(s.key);
      label.className = missing ? "nodata" : s.key === focusKey && selected.includes(s.key) ? "focus" : "";
      label.title = missing ? t("viewer.series.nodata") : t("viewer.focus.hint");
      const cb = document.createElement("input");
      cb.type = "checkbox";
      cb.checked = selected.includes(s.key);
      cb.disabled = !!missing && !cb.checked;
      cb.addEventListener("change", () => {
        if (cb.checked) { selected.push(s.key); focusKey = s.key; }
        else { selected = selected.filter((k) => k !== s.key); if (focusKey === s.key) focusKey = selected[0] || null; }
        store.set("series", selected);
        const at = [...box.querySelectorAll("input")].indexOf(cb);
        renderSeriesList();
        box.querySelectorAll("input")[at].focus();   // the list was built again
        draw();
      });
      const sw = document.createElement("span");
      sw.className = "swatch";
      const c = colorOf(s.key);
      if (c) sw.style.background = c;
      const name = document.createElement("span");
      name.textContent = t("viewer.series." + s.key);
      name.addEventListener("click", (ev) => { if (selected.includes(s.key)) { ev.preventDefault(); focusKey = s.key; renderSeriesList(); draw(); } });
      label.append(cb, sw, name);
      box.appendChild(label);
    }
  }

  function renderLegend() {
    $("legend").innerHTML = MARKERS.map(([cat, , color]) => `<li><span class="dot" data-color="${color}"></span>${esc(t("viewer.marker." + cat))}</li>`).join("");
    paint($("legend"));
  }

  function setStatus(s) { $("status").textContent = s; }

  // ---------------------------------------------------------------- chart geometry
  const chart = $("chart"), ctx = chart.getContext("2d");
  const ov = $("overview"), octx = ov.getContext("2d");
  const M = { l: 58, r: 14, t: 24, b: 26 };   // plot margins (CSS px)
  let W = 0, H = 0, OW = 0, OH = 0;

  function resize() {
    const dpr = window.devicePixelRatio || 1;
    const r = chart.getBoundingClientRect();
    W = r.width; H = r.height;
    chart.width = Math.round(W * dpr); chart.height = Math.round(H * dpr);
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    const o = ov.getBoundingClientRect();
    OW = o.width; OH = o.height;
    ov.width = Math.round(OW * dpr); ov.height = Math.round(OH * dpr);
    octx.setTransform(dpr, 0, 0, dpr, 0, 0);
    draw();
  }

  const css = (name) => getComputedStyle(document.documentElement).getPropertyValue(name).trim();
  const plotW = () => Math.max(10, W - M.l - M.r);
  const plotH = () => Math.max(10, H - M.t - M.b);
  const xOf = (tm) => M.l + (tm - view[0]) / (view[1] - view[0]) * plotW();
  const tOf = (x) => view[0] + (x - M.l) / plotW() * (view[1] - view[0]);

  function lowerBound(tm) {   // first index with times[i] >= tm
    let lo = 0, hi = times.length;
    while (lo < hi) { const mid = (lo + hi) >> 1; if (times[mid] < tm) lo = mid + 1; else hi = mid; }
    return lo;
  }
  const inside = (tm) => Math.min(Math.max(tm, times[0]), times[times.length - 1]);
  function nearestIndex(tm) {
    const i = lowerBound(tm);
    if (i <= 0) return 0;
    if (i >= times.length) return times.length - 1;
    return tm - times[i - 1] <= times[i] - tm ? i - 1 : i;
  }

  // Scales are worked out once per view: the mouse moving over the chart redraws it many times a second.
  let scaleMemo = { tag: "", map: new Map() };
  function scaleFor(s) {
    if (s.range) return s.range;
    const tag = view[0] + "|" + view[1] + "|" + times.length;
    if (scaleMemo.tag !== tag) scaleMemo = { tag, map: new Map() };
    let r = scaleMemo.map.get(s.key);
    if (!r) { r = computeScale(s); scaleMemo.map.set(s.key, r); }
    return r;
  }

  // Automatic scale: 1st-99th percentile of the visible values, so a single spike does not flatten the curve.
  function computeScale(s) {
    const v = cols[s.key] || [];
    const i0 = Math.max(0, lowerBound(view[0]) - 1), i1 = Math.min(times.length, lowerBound(view[1]) + 1);   // as in draw()
    const step = Math.max(1, Math.floor((i1 - i0) / 4000));
    const vals = [];
    for (let i = i0; i < i1; i += step) if (Number.isFinite(v[i])) vals.push(v[i]);
    if (!vals.length) return [0, 1];
    vals.sort((a, b) => a - b);
    let lo = vals[Math.floor(vals.length * 0.01)], hi = vals[Math.ceil(vals.length * 0.99) - 1];
    if (lo > 0 && lo < hi * 0.5) lo = 0;
    if (hi === lo) { hi = lo + 1; lo = Math.max(0, lo - 1); }
    const padding = (hi - lo) * 0.08;
    return [lo - (lo === 0 ? 0 : padding), hi + padding];
  }

  function niceStep(span, target) {
    const raw = span / target, p = Math.pow(10, Math.floor(Math.log10(raw)));
    for (const m of [1, 2, 5, 10]) if (m * p >= raw) return m * p;
    return 10 * p;
  }
  const TIME_STEPS = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200].map((s) => s * 1000);

  function fmtValue(v, unit) {
    if (!Number.isFinite(v)) return "—";
    const a = Math.abs(v);
    const one = a >= 10 && a < 100 ? 1 : 0;
    const s = v.toLocaleString(document.documentElement.lang, { minimumFractionDigits: one, maximumFractionDigits: a < 10 ? 2 : one });
    return unit ? `${s} ${unit}` : s;
  }

  // ---------------------------------------------------------------- drawing
  function draw() {
    if (!W) return;
    ctx.clearRect(0, 0, W, H);
    octx.clearRect(0, 0, OW, OH);
    if (!times.length || !view) { drawEmpty(); updateInfo(); return; }
    const grid = css("--grid"), muted = css("--muted"), text = css("--text"), line = css("--line");
    ctx.font = "11px Segoe UI, system-ui, sans-serif";
    // horizontal grid
    ctx.strokeStyle = grid; ctx.lineWidth = 1;
    for (let k = 0; k <= 4; k++) { const y = Math.round(M.t + plotH() * k / 4) + 0.5; ctx.beginPath(); ctx.moveTo(M.l, y); ctx.lineTo(M.l + plotW(), y); ctx.stroke(); }
    // time axis
    const span = view[1] - view[0];
    const step = TIME_STEPS.find((s) => span / s <= Math.max(3, plotW() / 90)) || 3600000 * 4;
    ctx.fillStyle = muted; ctx.textAlign = "center"; ctx.textBaseline = "top";
    const first = Math.ceil((view[0] + tzShift) / step) * step - tzShift;
    for (let tm = first; tm <= view[1]; tm += step) {
      const x = Math.round(xOf(tm)) + 0.5;
      ctx.strokeStyle = grid; ctx.beginPath(); ctx.moveTo(x, M.t); ctx.lineTo(x, M.t + plotH()); ctx.stroke();
      ctx.fillText(clock(tm, step < 60000), x, M.t + plotH() + 6);
    }
    // focus axis
    const focus = SERIES.find((s) => s.key === focusKey && selected.includes(s.key));
    if (focus) {
      const [lo, hi] = scaleFor(focus);
      ctx.textAlign = "right"; ctx.textBaseline = "middle"; ctx.fillStyle = colorOf(focus.key);
      for (let k = 0; k <= 4; k++) ctx.fillText(fmtValue(hi - (hi - lo) * k / 4, ""), M.l - 6, M.t + plotH() * k / 4);
      ctx.save(); ctx.translate(12, M.t + plotH() / 2); ctx.rotate(-Math.PI / 2); ctx.textAlign = "center";
      ctx.fillText(t("viewer.series." + focus.key) + (focus.unit ? " (" + focus.unit + ")" : ""), 0, 0); ctx.restore();
    }
    // curves: per pixel column, a min-max band and the mean line
    const i0 = Math.max(0, lowerBound(view[0]) - 1), i1 = Math.min(times.length, lowerBound(view[1]) + 1);
    const cols_ = Math.ceil(plotW());
    ctx.save(); ctx.beginPath(); ctx.rect(M.l, M.t, plotW(), plotH()); ctx.clip();
    for (const key of selected) {
      const s = SERIES.find((x) => x.key === key);
      const v = cols[key];
      if (!s || !v) continue;
      const worst = key === "drv_fps" ? cols.drv_fps_min : null;   // a one-second stall inside a row of several seconds
      const [lo, hi] = scaleFor(s);
      const yOf = (val) => M.t + plotH() - (Math.min(Math.max(val, lo), hi) - lo) / (hi - lo) * plotH();
      const color = colorOf(key);
      const bins = new Array(cols_ + 2);   // the first and last hold the rows just outside: the curve runs to the edges
      for (let i = i0; i < i1; i++) {
        const val = v[i];
        if (!Number.isFinite(val)) continue;
        const b = Math.min(cols_ + 1, Math.max(0, Math.floor(xOf(times[i]) - M.l) + 1));
        const bin = bins[b] || (bins[b] = { min: val, max: val, sum: 0, n: 0, t: times[i] });
        bin.min = Math.min(bin.min, val); bin.max = Math.max(bin.max, val); bin.sum += val; bin.n++;
        if (worst && worst[i] < bin.min) bin.min = worst[i];
      }
      ctx.globalAlpha = 0.22; ctx.fillStyle = color;
      for (let b = 1; b <= cols_; b++) { const bin = bins[b]; if (bin && bin.max > bin.min) { const y1 = yOf(bin.max), y2 = yOf(bin.min); ctx.fillRect(M.l + b - 1, y1, 1, Math.max(1, y2 - y1)); } }
      ctx.globalAlpha = 1; ctx.strokeStyle = color; ctx.lineWidth = key === focusKey ? 2 : 1.4;
      ctx.beginPath();
      let open = false, lastT = null;
      const gap = Math.max(5000, rowStep * 2.5, (view[1] - view[0]) / cols_ * 3);
      for (let b = 0; b < cols_ + 2; b++) {
        const bin = bins[b];
        if (!bin) continue;
        const x = b === 0 || b > cols_ ? xOf(bin.t) : M.l + b - 0.5, y = yOf(bin.sum / bin.n);
        // A piece starts with a short dash, so that a value alone between two gaps shows.
        if (!open || (lastT !== null && bin.t - lastT > gap)) { ctx.moveTo(x - 1.5, y); ctx.lineTo(x + 1.5, y); } else ctx.lineTo(x, y);
        open = true; lastT = bin.t;
      }
      ctx.stroke();
    }
    ctx.restore();
    // markers
    drawMarkers();
    // plot border
    ctx.strokeStyle = line; ctx.lineWidth = 1; ctx.strokeRect(M.l + 0.5, M.t + 0.5, plotW() - 1, plotH() - 1);
    // cursor
    if (cursorT !== null && cursorT >= view[0] && cursorT <= view[1]) {
      const x = Math.round(xOf(cursorT)) + 0.5;
      ctx.strokeStyle = text; ctx.lineWidth = pinned ? 1.5 : 1; ctx.setLineDash(pinned ? [] : [4, 3]);
      ctx.beginPath(); ctx.moveTo(x, M.t - 6); ctx.lineTo(x, M.t + plotH()); ctx.stroke(); ctx.setLineDash([]);
      const idx = nearestIndex(cursorT);
      for (const key of selected) {
        const s = SERIES.find((x2) => x2.key === key), val = (cols[key] || [])[idx];
        if (!s || !Number.isFinite(val)) continue;
        const [lo, hi] = scaleFor(s);
        const y = M.t + plotH() - (Math.min(Math.max(val, lo), hi) - lo) / (hi - lo) * plotH();
        ctx.fillStyle = colorOf(key); ctx.beginPath(); ctx.arc(x, y, 3.5, 0, Math.PI * 2); ctx.fill();
      }
    }
    drawOverview();
    updateInfo();
  }

  function drawEmpty() {
    ctx.fillStyle = css("--muted"); ctx.textAlign = "center"; ctx.textBaseline = "middle"; ctx.font = "13px Segoe UI, system-ui, sans-serif";
    ctx.fillText(t(session ? "viewer.nodata" : "viewer.nosession"), W / 2, H / 2);
  }

  let markerHits = [];
  function drawMarkers() {
    markerHits = [];
    const y = M.t - 13;
    const rank = (e) => MARKERS.findIndex(([cat]) => cat === e.cat);
    for (const e of events.filter((ev) => ev.cat).sort((a, b) => rank(b) - rank(a))) {
      // The start and the end are a little outside the rows: shown at the first and last one.
      const tm = inside(e.time);
      if (!(tm >= view[0] && tm <= view[1])) continue;
      const x = xOf(tm);
      ctx.fillStyle = e.color;
      ctx.beginPath(); ctx.moveTo(x, y + 9); ctx.lineTo(x - 4.5, y); ctx.lineTo(x + 4.5, y); ctx.closePath(); ctx.fill();
      if (e.cat === "mark" || e.cat === "crash" || e.cat === "incident") {
        ctx.globalAlpha = 0.35; ctx.strokeStyle = e.color; ctx.beginPath(); ctx.moveTo(x, M.t); ctx.lineTo(x, M.t + plotH()); ctx.stroke(); ctx.globalAlpha = 1;
      }
      markerHits.unshift({ x, y: y + 4, e });   // the one on top answers first
    }
  }

  function drawOverview() {
    const all = [times[0], times[times.length - 1]];
    if (!(all[1] > all[0])) return;
    const ox = (tm) => (tm - all[0]) / (all[1] - all[0]) * OW;
    const key = focusKey && cols[focusKey] ? focusKey : "drv_fps";
    const s = SERIES.find((x) => x.key === key), v = cols[key];
    if (s && v) {
      const range = s.range || (() => { let mx = 0; for (let i = 0; i < v.length; i += Math.max(1, v.length >> 12)) if (v[i] > mx) mx = v[i]; return [0, mx || 1]; })();
      const bins = new Array(Math.ceil(OW)).fill(null);
      for (let i = 0; i < times.length; i++) { const b = Math.floor(ox(times[i])); if (Number.isFinite(v[i]) && b >= 0 && b < bins.length) bins[b] = bins[b] === null ? v[i] : (bins[b] + v[i]) / 2; }
      octx.strokeStyle = colorOf(key) || css("--accent"); octx.globalAlpha = 0.8; octx.lineWidth = 1; octx.beginPath();
      let open = false;
      bins.forEach((val, b) => { if (val === null) return; const y = OH - 4 - (Math.min(Math.max(val, range[0]), range[1]) - range[0]) / (range[1] - range[0]) * (OH - 8); if (open) octx.lineTo(b, y); else octx.moveTo(b, y); open = true; });
      octx.stroke(); octx.globalAlpha = 1;
    }
    for (const e of events) if (e.cat === "mark" || e.cat === "crash") { octx.fillStyle = e.color; octx.fillRect(Math.round(ox(e.time)), 0, 2, OH); }
    octx.fillStyle = css("--accent"); octx.globalAlpha = 0.15;
    const x0 = ox(view[0]), x1 = ox(view[1]);
    octx.fillRect(x0, 0, Math.max(2, x1 - x0), OH); octx.globalAlpha = 1;
    octx.strokeStyle = css("--accent"); octx.strokeRect(x0 + 0.5, 0.5, Math.max(2, x1 - x0) - 1, OH - 1);
    if (cursorT !== null) { octx.fillStyle = css("--text"); octx.fillRect(Math.round(ox(cursorT)), 0, 1, OH); }
    $("slider").value = String(Math.round(((cursorT === null ? all[1] : cursorT) - all[0]) / (all[1] - all[0]) * 1000));
  }

  // ---------------------------------------------------------------- info panel
  function updateInfo() {
    if (cursorT === null || !times.length) { $("cursorTime").textContent = "--:--:--"; $("values").innerHTML = ""; $("events").innerHTML = ""; return; }
    const idx = nearestIndex(cursorT);
    const tm = times[idx];
    const since = (tm - times[0]) / 1000;
    $("cursorTime").textContent = clock(tm) + "  ";
    const rel = document.createElement("small");
    rel.textContent = "+" + fmtDuration(since).replace(/^0 min$/, Math.round(since) + " s");
    $("cursorTime").appendChild(rel);
    $("pinned").hidden = !pinned;
    const rows = selected.map((key) => {
      const s = SERIES.find((x) => x.key === key);
      return `<tr><td><span class="swatch" data-color="${colorOf(key)}"></span></td><td>${esc(t("viewer.series." + key))}</td><td class="v">${esc(fmtValue((cols[key] || [])[idx], s.unit))}</td></tr>`;
    });
    $("values").innerHTML = rows.join("") || `<tr><td class="empty">${esc(t("viewer.noseries"))}</td></tr>`;
    paint($("values"));
    const near = events.filter((e) => e.cat && Math.abs(e.time - tm) <= 15000).sort((a, b) => Math.abs(a.time - tm) - Math.abs(b.time - tm)).slice(0, 12)
      .sort((a, b) => a.time - b.time);
    const list = $("events");
    list.innerHTML = "";
    if (!near.length) { list.innerHTML = `<li class="empty">${esc(t("viewer.events.none"))}</li>`; return; }
    for (const e of near) {
      const li = document.createElement("li");
      li.innerHTML = `<span class="dot" data-color="${e.color}"></span><span class="t">${clock(e.time)}</span>${esc(t("viewer.marker." + e.cat))}: ${esc(String(e.msg || "").slice(0, 160))}`;
      paint(li);
      li.addEventListener("click", () => { cursorT = inside(e.time); pinned = true; draw(); });
      list.appendChild(li);
    }
  }

  // ---------------------------------------------------------------- interaction
  function setView(a, b) {
    if (!times.length) return;
    const all0 = times[0], all1 = times[times.length - 1];
    const span = Math.max(10000, Math.min(b - a, all1 - all0 || 10000));
    a = Math.max(all0, Math.min(a, all1 - span)); b = a + span;
    view = [a, Math.min(b, Math.max(all1, a + span))];
    draw();
  }

  chart.addEventListener("mousemove", (ev) => {
    if (!view) return;
    const r = chart.getBoundingClientRect(), x = ev.clientX - r.left, y = ev.clientY - r.top;
    if (drag) {
      const dx = x - drag.x;
      if (Math.abs(dx) > 3) drag.moved = true;
      if (drag.moved) { const dt = dx / plotW() * (drag.view[1] - drag.view[0]); setView(drag.view[0] - dt, drag.view[1] - dt); }
      return;
    }
    const hit = markerHits.find((h) => Math.abs(h.x - x) < 6 && Math.abs(h.y - y) < 8);
    const tip = $("tip");
    if (hit) {
      tip.hidden = false;
      tip.textContent = `${clock(hit.e.time)} · ${t("viewer.marker." + hit.e.cat)}: ${String(hit.e.msg || "").slice(0, 200)}`;
      tip.style.left = Math.min(x + 12, W - 330) + "px"; tip.style.top = (y + 14) + "px";
    } else tip.hidden = true;
    if (!pinned && x >= M.l && x <= M.l + plotW()) { cursorT = tOf(x); draw(); }
  });
  chart.addEventListener("mouseleave", () => { $("tip").hidden = true; drag = null; });
  chart.addEventListener("mousedown", (ev) => { if (!view) return; const r = chart.getBoundingClientRect(); drag = { x: ev.clientX - r.left, view: view.slice(), moved: false }; });
  window.addEventListener("mouseup", (ev) => {
    if (!drag) return;
    const was = drag; drag = null;
    if (was.moved) return;
    const r = chart.getBoundingClientRect(), x = ev.clientX - r.left, y = ev.clientY - r.top;
    const hit = markerHits.find((h) => Math.abs(h.x - x) < 6 && Math.abs(h.y - y) < 8);
    if (hit) { cursorT = inside(hit.e.time); pinned = true; }
    else if (x >= M.l && x <= M.l + plotW()) {
      const onPin = pinned && cursorT !== null && Math.abs(xOf(cursorT) - x) <= 4;
      if (onPin) pinned = false; else { cursorT = tOf(x); pinned = true; }
    }
    draw();
  });
  chart.addEventListener("dblclick", () => { pinned = false; setView(times[0], times[times.length - 1]); });
  chart.addEventListener("wheel", (ev) => {
    if (!view) return;
    ev.preventDefault();
    const r = chart.getBoundingClientRect(), x = ev.clientX - r.left;
    const at = tOf(Math.min(Math.max(x, M.l), M.l + plotW()));
    if (!ev.deltaY) return;                                         // a sideways swipe
    const k = Math.pow(1.25, ev.deltaY / (ev.deltaMode ? 3 : 100));   // one mouse notch: 1.25; a trackpad sends many small steps
    setView(at - (at - view[0]) * k, at + (view[1] - at) * k);
  }, { passive: false });

  function overviewTime(ev) {
    const r = ov.getBoundingClientRect();
    return times[0] + (ev.clientX - r.left) / r.width * (times[times.length - 1] - times[0]);
  }
  let ovDrag = false;
  ov.addEventListener("mousedown", (ev) => { if (!times.length) return; ovDrag = true; const c = overviewTime(ev), span = view[1] - view[0]; setView(c - span / 2, c + span / 2); });
  window.addEventListener("mousemove", (ev) => { if (!ovDrag) return; const c = overviewTime(ev), span = view[1] - view[0]; setView(c - span / 2, c + span / 2); });
  window.addEventListener("mouseup", () => { ovDrag = false; });

  $("slider").addEventListener("input", () => {
    if (!times.length) return;
    cursorT = times[0] + Number($("slider").value) / 1000 * (times[times.length - 1] - times[0]);
    pinned = true;
    if (cursorT < view[0] || cursorT > view[1]) { const span = view[1] - view[0]; setView(cursorT - span / 2, cursorT + span / 2); }
    else draw();
  });

  window.addEventListener("keydown", (ev) => {
    if (!times.length || ev.target.tagName === "SELECT" || ev.target.tagName === "INPUT" && ev.target.type !== "range") return;
    if (ev.key !== "ArrowLeft" && ev.key !== "ArrowRight") { if (ev.key === "Escape") { pinned = false; draw(); } return; }
    ev.preventDefault();
    const d = Math.max(ev.shiftKey ? 10000 : 1000, rowStep) * (ev.key === "ArrowLeft" ? -1 : 1);
    cursorT = Math.min(times[times.length - 1], Math.max(times[0], (cursorT === null ? times[times.length - 1] : cursorT) + d));
    pinned = true;
    if (cursorT < view[0] || cursorT > view[1]) { const span = view[1] - view[0]; setView(cursorT - span / 2, cursorT + span / 2); } else draw();
  });

  for (const b of document.querySelectorAll("#ranges button")) {
    b.addEventListener("click", () => {
      if (!times.length) return;
      const end = times[times.length - 1];
      if (b.dataset.range === "all") setView(times[0], end);
      else { const span = Number(b.dataset.range) * 1000, c = cursorT === null ? end : cursorT; setView(c - span / 2, c + span / 2); }
    });
  }
  window.addEventListener("resize", resize);

  // ---------------------------------------------------------------- i18n and start
  function applyTexts() {
    document.documentElement.lang = store.get("lang", "en");
    for (const el of document.querySelectorAll("[data-i18n]")) el.textContent = t(el.dataset.i18n);
    document.title = t("viewer.title");
    renderSeriesList();
    renderLegend();
    const sel = $("session");
    for (const o of sel.options) { const s = sessions.find((x) => x.id === o.value); if (s) o.textContent = sessionLabel(s); }
    if (session) renderSummary();
    draw();
  }

  async function setLanguage(lang) {
    try { L = await (await fetch("/locales/" + lang + ".json")).json(); } catch (_) { L = {}; }
    store.set("lang", lang);
    applyTexts();
  }

  async function start() {
    try { EN = await (await fetch("/locales/en.json")).json(); } catch (_) { EN = {}; }
    const langs = ["en", "fr", "de", "es", "it", "pt-BR", "ru", "ja", "ko", "zh-CN"];
    const names = {};
    await Promise.all(langs.map(async (l) => { try { names[l] = (await (await fetch("/locales/" + l + ".json")).json())["language.name"] || l; } catch (_) { names[l] = l; } }));
    const nav = (navigator.language || "en").toLowerCase();
    const auto = nav.startsWith("zh") ? "zh-CN" : nav.startsWith("pt") ? "pt-BR" : langs.includes(nav.split("-")[0]) ? nav.split("-")[0] : "en";
    // The logger's window passes its language (?lang=) and the session to show (?s=).
    const params = new URLSearchParams(location.search);
    const lang = langs.includes(params.get("lang")) ? params.get("lang") : store.get("lang", auto);
    const ls = $("lang");
    ls.innerHTML = langs.map((l) => `<option value="${l}">${esc(names[l])}</option>`).join("");
    ls.value = langs.includes(lang) ? lang : "en";
    ls.addEventListener("change", () => setLanguage(ls.value));
    await setLanguage(ls.value);
    new ResizeObserver(resize).observe(chart);   // also when a text above or below changes the chart's size
    try { sessions = await get("/api/sessions"); }
    catch (e) { setStatus(t("viewer.error", { msg: e.message })); return; }
    const sel = $("session");
    sel.innerHTML = sessions.map((s) => `<option value="${s.id}">${esc(sessionLabel(s))}</option>`).join("");
    sel.addEventListener("change", () => loadSession(sel.value));
    if (!sessions.length) { setStatus(t("viewer.nosession")); draw(); return; }
    setInterval(refreshSessionList, 60000);   // also keeps the server alive while the page is open
    const want = sessions.find((s) => s.id === params.get("s"));
    sel.value = (want || sessions[0]).id;
    await loadSession(sel.value);
  }
  start();
})();
