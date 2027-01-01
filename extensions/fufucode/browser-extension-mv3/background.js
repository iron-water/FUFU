const FUFUCODE_EXT_VERSION = "2.2.0";
const FUFUCODE_EXT_BUILD = "1f08a679e5e369d0";
"use strict";
(() => {
  // src/shared/constants.ts
  var NATIVE_HOST_NAME = "sh.fufucode.browser";
  var STORAGE_KEYS = {
    remoteHosts: "fufucode.remoteHosts.v2",
    activeTarget: "fufucode.activeTarget.v2",
    shortcuts: "fufucode.shortcuts.v2",
    sensitiveDomains: "fufucode.sensitiveDomains.v2",
    clientId: "fufucode.clientId.v2"
  }, DEFAULT_SENSITIVE_DOMAIN_PATTERNS = [
    "paypal.com",
    "stripe.com",
    "checkout.stripe.com",
    "alipay.com",
    "pay.weixin.qq.com",
    "tenpay.com",
    "unionpay.com",
    "accounts.google.com",
    "login.microsoftonline.com",
    "console.aws.amazon.com",
    "portal.azure.com",
    "console.cloud.google.com",
    "dash.cloudflare.com",
    "*bank*",
    "*.gov",
    "*.gov.*"
  ], SENSITIVE_ACTION_KEYWORDS = [
    "submit",
    "checkout",
    "pay",
    "purchase",
    "order",
    "delete",
    "remove",
    "destroy",
    "transfer",
    "revoke",
    "drop",
    "confirm"
  ];

  // src/shared/redaction.ts
  var SECRET_HEADERS = /* @__PURE__ */ new Set([
    "authorization",
    "proxy-authorization",
    "cookie",
    "set-cookie",
    "x-api-key",
    "x-auth-token",
    "x-csrf-token",
    "x-xsrf-token",
    "x-session-token",
    "x-access-token"
  ]), SECRET_QUERY = /* @__PURE__ */ new Set([
    "token",
    "access_token",
    "id_token",
    "refresh_token",
    "api_key",
    "apikey",
    "key",
    "secret",
    "password",
    "passwd",
    "code",
    "auth",
    "signature",
    "x-amz-signature",
    "x-amz-security-token"
  ]);
  function redactText(s) {
    return s && s.replace(/\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*/gi, "$1 [REDACTED]").replace(/\b(sk-[A-Za-z0-9_-]{12,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{16,}|AIza[0-9A-Za-z_-]{24,}|AKIA[0-9A-Z]{16})\b/g, "[REDACTED_TOKEN]").replace(/("(?:password|passwd|secret|token|apiKey|api_key|accessToken|access_token|refreshToken|authorization|cookie)"\s*:\s*")([^"]*)(")/gi, "$1[REDACTED]$3").replace(/(https?:\/\/)([^/\s:@]+):([^/\s@]+)@/gi, "$1[REDACTED]:[REDACTED]@");
  }
  function redactUrl(rawUrl) {
    if (!rawUrl) return rawUrl;
    try {
      let u = new URL(rawUrl);
      (u.username || u.password) && (u.username = u.username ? "[REDACTED]" : "", u.password = u.password ? "[REDACTED]" : "");
      for (let k of Array.from(u.searchParams.keys()))
        SECRET_QUERY.has(k.toLowerCase()) && u.searchParams.set(k, "[REDACTED]");
      return redactText(u.toString());
    } catch {
      return redactText(rawUrl);
    }
  }
  function redactHeaders(headers) {
    let out = {};
    if (!headers) return out;
    let pairs = Array.isArray(headers) ? headers.map((h) => [h.name, h.value]) : Object.entries(headers);
    for (let [k, v] of pairs)
      k && (out[k] = SECRET_HEADERS.has(k.toLowerCase()) ? "[REDACTED]" : redactText(String(v ?? "")));
    return out;
  }
  function isSensitiveUrl(rawUrl, custom = []) {
    if (!rawUrl) return { sensitive: !1 };
    try {
      let { hostname, pathname } = new URL(rawUrl), host = hostname.toLowerCase().replace(/^www\./, ""), target = `${host}${pathname.toLowerCase()}`;
      for (let pat of [...DEFAULT_SENSITIVE_DOMAIN_PATTERNS, ...custom]) {
        let p = pat.trim().toLowerCase();
        if (!p) continue;
        let re = new RegExp(`^${p.replace(/[.+?^${}()|[\]\\]/g, "\\$&").replace(/\*/g, ".*")}$`, "i");
        if (p.includes("/") ? re.test(target) : re.test(host) || !p.includes("*") && host.endsWith(`.${p}`))
          return { sensitive: !0, matchedPattern: pat };
      }
    } catch {
    }
    return { sensitive: !1 };
  }
  function requiresExtensionConfirmation(p) {
    let act = p.action.toLowerCase(), dom = isSensitiveUrl(p.url, p.customSensitiveDomains);
    if (dom.sensitive) return { required: !0, highRisk: !0, source: "domain", reason: `\u654F\u611F\u57DF\u540D\u4FDD\u62A4\u547D\u4E2D "${dom.matchedPattern}"` };
    if (act === "evaluate" || act === "eval") return { required: !0, highRisk: !0, source: "action", reason: "\u8FDC\u7A0B\u6267\u884C\u9875\u9762 JavaScript (evaluate)" };
    if (act === "cdp")
      return { required: !0, highRisk: !0, source: "action", reason: `\u8FDC\u7A0B\u8C03\u7528\u5E95\u5C42 CDP (${typeof p.argumentsObj?.method == "string" && p.argumentsObj.method ? p.argumentsObj.method : "unknown"})` };
    if (act === "cookies") return { required: !0, highRisk: !0, source: "action", reason: "\u8BFB\u53D6\u6216\u4FEE\u6539\u7AD9\u70B9 Cookies" };
    if (act === "network" && String(p.argumentsObj?.op || "").toLowerCase() === "intercept")
      return { required: !0, highRisk: !0, source: "action", reason: "\u62E6\u622A\u6216\u6A21\u62DF\u9875\u9762\u7F51\u7EDC\u8BF7\u6C42 (network intercept)" };
    if (act === "upload" || act === "file_upload") return { required: !0, highRisk: !0, source: "action", reason: "\u4E0A\u4F20\u672C\u5730\u6587\u4EF6" };
    if (act === "dialog" && p.argumentsObj?.accept !== !1 && String(p.argumentsObj?.decision || "").toLowerCase() !== "dismiss")
      return { required: !0, highRisk: !0, source: "action", reason: "\u786E\u8BA4\u7F51\u9875\u5F39\u7A97 (dialog accept)" };
    if (act === "submit" || p.argumentsObj?.submit || p.isSubmitLike || (act === "click" || act === "dblclick") && (p.targetType || "").toLowerCase() === "submit")
      return { required: !0, highRisk: !0, source: "target", reason: "\u89E6\u53D1\u8868\u5355\u63D0\u4EA4 (submit)" };
    if (act === "click" || act === "dblclick" || act === "rightclick" || act === "drag" || act === "press_key" || act === "key") {
      let hint = `${p.selector ?? ""} ${p.targetText ?? ""}`.toLowerCase(), kw = SENSITIVE_ACTION_KEYWORDS.find((w) => hint.includes(w));
      if (kw) return { required: !0, highRisk: !0, source: "target", reason: `\u76EE\u6807\u63A7\u4EF6\u542B\u9AD8\u98CE\u9669\u52A8\u4F5C "${kw}"` };
      if (p.targetText && /提交|确认|付款|支付|购买|下单|删除|注销|清空|转账|撤销/.test(p.targetText))
        return { required: !0, highRisk: !0, source: "target", reason: `\u76EE\u6807\u6309\u94AE\u542B\u654F\u611F\u52A8\u4F5C "${p.targetText.slice(0, 20)}"` };
    }
    return { required: !1, reason: "" };
  }

  // src/shared/selectors.ts
  function detectDevSiteContext(rawUrl) {
    if (!rawUrl) return null;
    try {
      let u = new URL(rawUrl), host = u.hostname.toLowerCase(), s = u.pathname.split("/").filter(Boolean);
      if ((host === "github.com" || host.endsWith(".github.com")) && s.length >= 4) {
        let [owner, repo, sec, id1, sec2] = s;
        if (sec === "pull") return { provider: "github", kind: "pr", owner, repo, number: id1, label: `PR #${id1} \xB7 ${owner}/${repo}`, url: rawUrl };
        if (sec === "issues") return { provider: "github", kind: "issue", owner, repo, number: id1, label: `Issue #${id1} \xB7 ${owner}/${repo}`, url: rawUrl };
        if (sec === "actions" && id1 === "runs" && sec2) return { provider: "github", kind: "actions", owner, repo, runId: sec2, label: `Actions #${sec2} \xB7 ${owner}/${repo}`, url: rawUrl };
        if (sec === "commit") return { provider: "github", kind: "commit", owner, repo, number: id1.slice(0, 8), label: `Commit ${id1.slice(0, 7)} \xB7 ${owner}/${repo}`, url: rawUrl };
      }
      let dash = s.indexOf("-");
      if (dash >= 2 && s[dash + 2]) {
        let owner = s.slice(0, dash - 1).join("/"), repo = s[dash - 1], sub = s[dash + 1], id = s[dash + 2];
        if (sub === "merge_requests") return { provider: "gitlab", kind: "mr", owner, repo, number: id, label: `MR !${id} \xB7 ${owner}/${repo}`, url: rawUrl };
        if (sub === "issues") return { provider: "gitlab", kind: "issue", owner, repo, number: id, label: `Issue #${id} \xB7 ${owner}/${repo}`, url: rawUrl };
        if (sub === "pipelines" || sub === "jobs") return { provider: "gitlab", kind: "pipeline", owner, repo, runId: id, label: `GitLab ${sub === "jobs" ? "Job" : "Pipeline"} #${id}`, url: rawUrl };
      }
    } catch {
    }
    return null;
  }

  // src/shared/rpc.ts
  function attachRpcServer(resolve, fallback) {
    chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
      if (!msg || typeof msg != "object" || msg.target === "offscreen") return !1;
      let handlers = resolve(sender);
      if (typeof msg.$rpc == "string" && Object.hasOwn(handlers, msg.$rpc))
        return Promise.resolve().then(() => handlers[msg.$rpc](...Array.isArray(msg.args) ? msg.args : [])).then(($res) => sendResponse({ $res })).catch((e) => sendResponse({ $err: e instanceof Error ? e.message : String(e) })), !0;
      let fb = fallback?.(msg, sender);
      return fb ? (fb.then(sendResponse).catch(
        (e) => sendResponse({ ok: !1, error: e instanceof Error ? e.message : String(e) })
      ), !0) : !1;
    });
  }

  // src/background/native-relay.ts
  var CHUNK_CHARS = 220 * 1024, NativeRelayClient = class {
    port = null;
    pending = /* @__PURE__ */ new Map();
    chunks = /* @__PURE__ */ new Map();
    isConnected = !1;
    error = null;
    onEvent = null;
    onReverseCommand = null;
    onStateChanged = null;
    connect() {
      if (this.port) return !0;
      try {
        let p = chrome.runtime.connectNative(NATIVE_HOST_NAME);
        return this.port = p, this.isConnected = !0, this.error = null, p.onMessage.addListener((raw) => this.onRaw(raw)), p.onDisconnect.addListener(() => {
          let msg = chrome.runtime.lastError?.message || "Native Host \u5DF2\u65AD\u5F00";
          this.port = null, this.isConnected = !1, this.error = msg;
          for (let w of this.pending.values())
            clearTimeout(w.timer), w.reject(new Error(msg));
          this.pending.clear(), this.onStateChanged?.(!1, msg);
        }), this.onStateChanged?.(!0, null), !0;
      } catch (e) {
        return this.isConnected = !1, this.error = e instanceof Error ? e.message : String(e), this.onStateChanged?.(!1, this.error), !1;
      }
    }
    async request(action, params = {}, ms = 25e3) {
      if (!this.port && !this.connect()) throw new Error(this.error || "\u672A\u5B89\u88C5 FuFuCode Native Messaging");
      let id = `nm_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 7)}`;
      return new Promise((resolve, reject) => {
        let timer = setTimeout(() => {
          this.pending.delete(id), reject(new Error(`Native "${action}" \u8D85\u65F6`));
        }, ms);
        this.pending.set(id, { resolve: (v) => resolve(v), reject, timer });
        try {
          this.sendChunked({ id, action, params });
        } catch (e) {
          clearTimeout(timer), this.pending.delete(id), reject(e instanceof Error ? e : new Error(String(e)));
        }
      });
    }
    sendReverseResult(requestId, result) {
      if (this.port) try {
        this.sendChunked({ id: `rr_${Date.now()}`, action: "reverseResult", params: { requestId, result } });
      } catch {
      }
    }
    sendChunked(obj) {
      let s = JSON.stringify(obj);
      if (s.length <= CHUNK_CHARS) return this.port.postMessage(obj);
      let id = `c_${Date.now().toString(36)}`;
      for (let off = 0, i = 0; off < s.length; off += CHUNK_CHARS, i++)
        this.port.postMessage({ t: "chunk", id, index: i, data: s.slice(off, off + CHUNK_CHARS), last: off + CHUNK_CHARS >= s.length });
    }
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    onRaw(m) {
      if (!m || typeof m != "object") return;
      if (m.t === "chunk") {
        let b = this.chunks.get(m.id) ?? { parts: /* @__PURE__ */ new Map(), len: 0 };
        if (this.chunks.set(m.id, b), b.parts.set(m.index, m.data), b.len += String(m.data).length, b.len > 16 * 1024 * 1024) return void this.chunks.delete(m.id);
        if (!m.last) return;
        let merged = [...b.parts.entries()].sort((a, x) => a[0] - x[0]).map((x) => x[1]).join("");
        this.chunks.delete(m.id);
        try {
          m = JSON.parse(merged);
        } catch {
          return;
        }
      }
      if (m.t === "relayEvent") return void this.onEvent?.(m);
      if (m.t === "reverseCommand") return void this.onReverseCommand?.(m);
      let w = this.pending.get(m.id);
      w && (clearTimeout(w.timer), this.pending.delete(m.id), m.ok === !1 ? w.reject(new Error(m.error || "\u5931\u8D25")) : w.resolve(m.data ?? m));
    }
  };

  // src/background/remote-relay.ts
  var loadRemoteProfiles = async () => (await chrome.storage.local.get(STORAGE_KEYS.remoteHosts))[STORAGE_KEYS.remoteHosts] ?? [], saveRemoteProfiles = (list) => chrome.storage.local.set({ [STORAGE_KEYS.remoteHosts]: list });
  async function pairHostWithCode(p) {
    let base = p.url.trim().replace(/\/+$/, ""), r = await fetch(`${base}/api/pair`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ code: p.code.trim(), pin: p.code.trim(), label: p.label || "FuFuCode Chrome Extension" })
    }), text = await r.text();
    try {
      let d = JSON.parse(text);
      return r.ok && d.ok ? { ok: !0, token: d.token, deviceId: d.deviceId } : { ok: !1, error: d.error || `HTTP ${r.status}` };
    } catch {
      return { ok: !1, error: `HTTP ${r.status}: ${text.slice(0, 100)}` };
    }
  }
  async function registeredHosts(dataRoot, entries) {
    let primary = entries.find((ep) => ep.hostType === "host"), localId;
    if (primary && dataRoot) {
      let digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(dataRoot));
      localId = "host:local:" + Array.from(new Uint8Array(digest, 0, 16), (b) => b.toString(16).padStart(2, "0")).join("");
    }
    return entries.map((ep) => ({
      ...ep,
      id: ep === primary && localId ? localId : ep.hostId || `${ep.hostType}:${ep.pid}:${ep.port}`,
      label: `[${ep.hostType.toUpperCase()}] ${ep.projectName || ep.projectPath}`,
      url: `http://127.0.0.1:${ep.port}`
    }));
  }
  async function discoverAllHosts(nativeRelay2) {
    let hosts = [];
    if (nativeRelay2.connect()) {
      try {
        let res = await nativeRelay2.request("listHosts", {}, 5e3);
        hosts.push(...await registeredHosts(res?.dataRoot, res?.hosts ?? []));
      } catch {
      }
      hosts.push({ id: "native:local", hostType: "native", label: "\u672C\u673A FumoHost (Native)", url: "native://sh.fufucode.browser", token: "", capabilities: ["sessions", "reverse-browser", "git-diff"], isDefaultNative: !0 });
    }
    let saved = await loadRemoteProfiles();
    for (let p of saved) hosts.push({ id: p.id, hostType: "remote", label: p.label || p.url, url: p.url.replace(/\/+$/, ""), token: p.token, capabilities: ["remote", "reverse-browser", "git-diff", "collect"] });
    try {
      let cfgResp = await fetch(chrome.runtime.getURL("config.json"));
      if (cfgResp.ok) {
        let cfg = await cfgResp.json(), cleanUrl = cfg.host?.replace(/\/+$/, "");
        if (cleanUrl && cfg.pin && !hosts.some((h) => h.url === cleanUrl)) {
          let paired = await pairHostWithCode({ url: cleanUrl, code: cfg.pin, label: "Desktop Bridge" }).catch(() => null);
          if (paired?.ok && paired.token) {
            let prof = { id: `legacy:${cleanUrl}`, label: `Desktop (${cleanUrl})`, url: cleanUrl, token: paired.token, deviceId: paired.deviceId, createdAtUtc: (/* @__PURE__ */ new Date()).toISOString() };
            await saveRemoteProfiles([prof, ...saved]), hosts.push({ id: prof.id, hostType: "app", label: prof.label, url: cleanUrl, token: paired.token, capabilities: ["remote", "reverse-browser", "collect"] });
          }
        }
      }
    } catch {
    }
    return hosts;
  }
  async function callHostHttp(ep, method, path, body) {
    let headers = {};
    ep.token && (headers.Authorization = `Bearer ${ep.token}`), body !== void 0 && (headers["Content-Type"] = "application/json");
    let r = await fetch(`${ep.url}${path}`, { method, headers, body: body !== void 0 ? JSON.stringify(body) : void 0 }), raw = await r.text(), data = raw ? (() => {
      try {
        return JSON.parse(raw);
      } catch {
        throw new Error(`HTTP ${r.status}: ${raw.slice(0, 120)}`);
      }
    })() : {};
    if (!r.ok) throw new Error(data.error || `HTTP ${r.status}`);
    return data;
  }
  var toWebSocketUrl = (httpUrl, path) => {
    let u = new URL(httpUrl);
    return u.protocol = u.protocol === "https:" ? "wss:" : "ws:", u.pathname = path, u.toString();
  };

  // src/background/panel-session.ts
  var MAX_EARLY_FRAMES = 512, PanelSession = class {
    constructor(post, closeNative) {
      this.post = post;
      this.closeNative = closeNative;
    }
    hostId = null;
    sessionId = null;
    projectPath = null;
    generation = 0;
    disposed = !1;
    socket = null;
    endpoint = null;
    reconnect;
    native = !1;
    pending = null;
    select(hostId) {
      this.generation++, this.release(), this.hostId = hostId;
    }
    dispose() {
      this.disposed = !0, this.select(null);
    }
    release() {
      let previous = this.sessionId;
      this.sessionId = this.projectPath = null, this.pending = null, this.native && previous && this.closeNative(previous), this.native = !1, this.endpoint = null, this.closeSocket();
    }
    closeSocket() {
      clearTimeout(this.reconnect), this.reconnect = void 0;
      let ws = this.socket;
      this.socket = null, ws?.close();
    }
    async open(host, load, expectedId) {
      if (this.disposed || this.hostId !== host.id) throw new Error("\u4F1A\u8BDD\u5BBF\u4E3B\u5DF2\u5207\u6362");
      let version = ++this.generation;
      (!expectedId || expectedId !== this.sessionId) && this.release();
      let pending = { native: host.hostType === "native", expectedId: expectedId ?? null, frames: [] };
      this.pending = pending;
      let snap;
      try {
        snap = await load();
      } catch (error) {
        throw this.pending === pending && (this.pending = null), version === this.generation && this.release(), error;
      }
      this.pending === pending && (this.pending = null);
      let id = snap?.session?.id;
      if (version !== this.generation || snap?.ok === !1 || !id || expectedId && id !== expectedId)
        throw host.hostType === "native" && id && id !== this.sessionId && this.closeNative(id), version === this.generation && this.release(), new Error(snap?.error || (version !== this.generation ? "\u4F1A\u8BDD\u5DF2\u5207\u6362" : "\u5BBF\u4E3B\u8FD4\u56DE\u4E86\u65E0\u6548\u4F1A\u8BDD"));
      if (this.sessionId = id, this.projectPath = snap.session?.projectPath ?? null, this.native = host.hostType === "native", this.native)
        for (let ev of pending.frames) ev.sessionId === id && this.postNative(ev);
      else this.socket || this.connect(host, id, snap.seq, snap.epoch);
      return snap;
    }
    nativeFrame(ev) {
      if (this.hostId !== "native:local") return;
      if (this.sessionId) {
        this.sessionId === ev.sessionId && this.postNative(ev);
        return;
      }
      let pending = this.pending;
      !pending?.native || pending.expectedId && pending.expectedId !== ev.sessionId || (pending.frames.length >= MAX_EARLY_FRAMES && pending.frames.shift(), pending.frames.push(ev));
    }
    postNative(ev) {
      this.post({
        t: "relay:frame",
        hostId: this.hostId,
        sessionId: ev.sessionId,
        frame: { seq: ev.seq, t: ev.eventType, payload: ev.payload, ts: ev.timestampUtc }
      });
    }
    refreshLocalEndpoint(host) {
      let previous = this.endpoint;
      if (!(previous?.hostType !== "host" || !this.sessionId)) {
        if (host?.hostType !== "host" || host.id !== this.hostId) {
          this.closeSocket();
          return;
        }
        (this.socket || this.reconnect) && previous.url === host.url && previous.token === host.token && previous.hostId === host.hostId && previous.startedAtUtc === host.startedAtUtc || (this.closeSocket(), this.connect(host, this.sessionId));
      }
    }
    connect(host, sessionId, lastSeq, epoch) {
      if (this.disposed || this.sessionId !== sessionId || this.hostId !== host.id) return;
      clearTimeout(this.reconnect), this.reconnect = void 0, this.endpoint = host;
      let url = new URL(toWebSocketUrl(host.url, `/api/sessions/${encodeURIComponent(sessionId)}/events`));
      lastSeq && lastSeq > 0 && (url.searchParams.set("lastSeq", String(lastSeq)), epoch && url.searchParams.set("epoch", epoch));
      let socket = new WebSocket(url.toString(), host.token ? ["fufucode", host.token] : ["fufucode"]);
      this.socket = socket, socket.onmessage = (event) => {
        if (this.socket !== socket) return;
        let frame = JSON.parse(String(event.data)), seq = frame.seq ?? (frame.t === "snapshot" ? frame.payload?.seq : void 0);
        frame.t === "snapshot" && frame.payload?.epoch && frame.payload.epoch !== epoch && (epoch = frame.payload.epoch, lastSeq = void 0), typeof seq == "number" && (lastSeq = Math.max(lastSeq ?? 0, seq)), this.post({ t: "relay:frame", hostId: host.id, sessionId, frame });
      }, socket.onclose = () => {
        this.socket === socket && (this.socket = null, this.reconnect = setTimeout(() => this.connect(host, sessionId, lastSeq, epoch), 2500));
      };
    }
  };

  // src/background/pending-drafts.ts
  var PendingDrafts = class {
    constructor(store) {
      this.store = store;
    }
    tail = Promise.resolve();
    access(windowId, patch) {
      let key = `fufucode.pendingDrafts.${windowId}`, task = this.tail.then(async () => {
        let value = (await this.store.get(key))[key], current = value ?? { attachments: [] };
        return patch ? ("attachment" in patch ? current.attachments = [...current.attachments, patch.attachment].slice(-8) : current.inspect = patch.inspect, await this.store.set({ [key]: current })) : value && await this.store.remove(key), current;
      });
      return this.tail = task.then(() => {
      }, () => {
      }), task;
    }
    enqueue(windowId, patch) {
      return this.access(windowId, patch);
    }
    drain(windowId) {
      return windowId === void 0 ? Promise.resolve({ attachments: [] }) : this.access(windowId);
    }
  };

  // src/shared/sourcemap.ts
  var B64_CHARS = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/", B64_LOOKUP = new Int8Array(128).fill(-1);
  for (let i = 0; i < B64_CHARS.length; i++) B64_LOOKUP[B64_CHARS.charCodeAt(i)] = i;
  function decodeVlqValue(str, pos) {
    let result = 0, shift = 0;
    for (; pos.i < str.length; ) {
      let code = str.charCodeAt(pos.i++), digit = code < 128 ? B64_LOOKUP[code] : -1;
      if (digit < 0) return null;
      let continuation = digit & 32;
      if (result += (digit & 31) << shift, shift += 5, !continuation) {
        let neg = (result & 1) === 1, val = result >> 1;
        return neg ? -val : val;
      }
    }
    return null;
  }
  function parseSourceMapV3(raw) {
    let sourceRoot = typeof raw.sourceRoot == "string" ? raw.sourceRoot : "", sources = Array.isArray(raw.sources) ? raw.sources.map((s) => sourceRoot && s && !/^(https?:|webpack:|\/)/i.test(s) ? `${sourceRoot.replace(/\/$/, "")}/${s}` : String(s || "")) : [], names = Array.isArray(raw.names) ? raw.names.map(String) : [], mappings = typeof raw.mappings == "string" ? raw.mappings : "", lines = [], srcIdx = 0, srcLine = 0, srcCol = 0, nameIdx = 0;
    for (let rawLine of mappings.split(";")) {
      let segs = [], genCol = 0;
      if (rawLine.length > 0) {
        let pos = { i: 0 };
        for (; pos.i < rawLine.length; ) {
          if (rawLine.charCodeAt(pos.i) === 44) {
            pos.i++;
            continue;
          }
          let dGenCol = decodeVlqValue(rawLine, pos);
          if (dGenCol === null) break;
          if (genCol += dGenCol, pos.i >= rawLine.length || rawLine.charCodeAt(pos.i) === 44) continue;
          let dSrcIdx = decodeVlqValue(rawLine, pos), dSrcLine = decodeVlqValue(rawLine, pos), dSrcCol = decodeVlqValue(rawLine, pos);
          if (dSrcIdx === null || dSrcLine === null || dSrcCol === null) break;
          srcIdx += dSrcIdx, srcLine += dSrcLine, srcCol += dSrcCol;
          let segName;
          if (pos.i < rawLine.length && rawLine.charCodeAt(pos.i) !== 44) {
            let dName = decodeVlqValue(rawLine, pos);
            dName !== null && (nameIdx += dName, segName = nameIdx);
          }
          segs.push({ genCol, srcIdx, srcLine, srcCol, nameIdx: segName });
        }
      }
      lines.push(segs);
    }
    return { sources, names, lines };
  }
  function lookupOriginalPosition(map, genLine1, genCol1) {
    let lineIdx = genLine1 - 1;
    if (lineIdx < 0 || lineIdx >= map.lines.length) return null;
    let segs = map.lines[lineIdx];
    if (!segs || segs.length === 0) return null;
    let targetCol0 = Math.max(0, genCol1 - 1), lo = 0, hi = segs.length - 1, best = -1;
    for (; lo <= hi; ) {
      let mid = lo + hi >> 1;
      segs[mid].genCol <= targetCol0 ? (best = mid, lo = mid + 1) : hi = mid - 1;
    }
    let hit = best >= 0 ? segs[best] : segs[0], source = map.sources[hit.srcIdx];
    return source ? {
      source,
      line: hit.srcLine + 1,
      column: hit.srcCol + 1,
      ...hit.nameIdx !== void 0 && map.names[hit.nameIdx] ? { name: map.names[hit.nameIdx] } : {}
    } : null;
  }
  function extractSourceMappingUrl(scriptText) {
    let matches = [...(scriptText.length > 4096 ? scriptText.slice(-4096) : scriptText).matchAll(/\/\/[#@]\s*sourceMappingURL=([^\s'"]+)/g)];
    return matches.length ? matches[matches.length - 1][1].trim() : null;
  }
  function decodeInlineSourceMap(dataUrl) {
    let m = /^data:application\/json(?:;charset=[^;,]+)?(;base64)?,(.*)$/i.exec(dataUrl.trim());
    if (!m) return null;
    try {
      let jsonText = m[1] ? atob(m[2]) : decodeURIComponent(m[2]), parsed = JSON.parse(jsonText);
      return parsed && typeof parsed == "object" ? parsed : null;
    } catch {
      return null;
    }
  }

  // src/background/tab-runtime.ts
  function clampCdpTimeoutMs(raw, fallback = 15e3) {
    let n = Number(raw);
    return Number.isFinite(n) && n > 0 ? Math.min(6e4, Math.max(1e3, Math.round(n))) : fallback;
  }
  function withTimeout(promise, ms, label) {
    return !Number.isFinite(ms) || ms <= 0 ? promise : new Promise((resolve, reject) => {
      let timer = setTimeout(() => {
        reject(new Error(`${label} \u8D85\u65F6\uFF08${Math.round(ms / 1e3)}s\uFF09`));
      }, ms);
      promise.then(
        (v) => {
          clearTimeout(timer), resolve(v);
        },
        (e) => {
          clearTimeout(timer), reject(e);
        }
      );
    });
  }
  function isTabFrozen(tab) {
    return !!(tab && tab.frozen === !0);
  }
  var isRestrictedTabUrl = (url) => !url || /^(chrome|edge|about|chrome-extension|extension|devtools|view-source|chrome-untrusted|edge-untrusted):|^https:\/\/(chromewebstore\.google\.com|chrome\.google\.com\/webstore|microsoftedge\.microsoft\.com\/addons|ntp\.msn\.(com|cn)\/)/i.test(url), effectiveTabUrl = (tab) => tab?.url || tab?.pendingUrl || "", isPendingNavigationTab = (tab) => !!(tab && !tab.url && tab.pendingUrl && !isRestrictedTabUrl(tab.pendingUrl));
  function isScriptRestrictionError(err) {
    let msg = err instanceof Error ? err.message : String(err ?? "");
    return /cannot be scripted|extensions gallery|Cannot access (?:a |contents of )|受保护|restricted/i.test(msg);
  }
  function isDebuggerConflictError(err) {
    let msg = err instanceof Error ? err.message : String(err ?? "");
    return /附加调试器失败|Another debugger is already attached|different extension|chrome-extension:\/\//i.test(msg);
  }
  var ALWAYS_READONLY_ACTIONS = /* @__PURE__ */ new Set([
    "state",
    "snapshot",
    "aria_snapshot",
    "find",
    "get_dom",
    "collect",
    "inspect",
    "cdp_targets",
    "cdp_detach",
    "tabs",
    "screenshot",
    "pdf",
    "console"
  ]);
  function isReadOnlyBrowserAction(action, args) {
    let act = action.toLowerCase();
    if (ALWAYS_READONLY_ACTIONS.has(act)) return !0;
    if (act === "performance") {
      let op = String(args?.op || "vitals").toLowerCase();
      return op === "vitals" || op === "metrics";
    }
    if (act === "heap") {
      let op = String(args?.op || "snapshot").toLowerCase();
      return op === "snapshot" || op === "diff";
    }
    if (act === "network") {
      if (args?.clear === !0) return !1;
      let op = String(args?.op || "list").toLowerCase();
      return op === "list" || op === "body";
    }
    return act === "cookies" || act === "storage" ? String(args?.op || "get").toLowerCase() === "get" : act === "downloads" ? String(args?.op || "list").toLowerCase() === "list" : act === "dialog" ? args?.status === !0 : !1;
  }
  function resolveCommandTimeoutMs(action, args) {
    let act = action.toLowerCase(), extraMs = 0;
    if ([
      "wait",
      "navigate",
      "open_url",
      "open_tab",
      "back",
      "forward",
      "reload",
      "download",
      "downloads",
      "screenshot",
      "evaluate",
      "eval",
      "cdp",
      "pdf",
      "batch",
      "fill_form",
      "performance",
      "heap",
      "network"
    ].includes(act)) {
      let candidate = Number(args?.timeoutMs ?? args?.ms ?? 0);
      Number.isFinite(candidate) && candidate > 0 && (extraMs = candidate);
    }
    return extraMs <= 0 && (act === "batch" || act === "heap" || act === "performance" && String(args?.op || "").toLowerCase() === "stop_trace" ? extraMs = 35e3 : (act === "screenshot" && args?.fullPage === !0 || act === "pdf") && (extraMs = 3e4)), extraMs > 0 ? Math.min(75e3, Math.max(2e4, extraMs + 12e3)) : 22e3;
  }
  function pickPreferredActiveTab(focused, normalActives, allNormalTabs, isRestricted) {
    let isUsable = (t) => !!(t && typeof t.id == "number" && !isRestricted(t.url)), isAwake = (t) => !isTabFrozen(t) && t.discarded !== !0;
    if (isUsable(focused) && isAwake(focused)) return focused;
    let awakeActive = normalActives.find((t) => isUsable(t) && isAwake(t));
    if (awakeActive) return awakeActive;
    if (isUsable(focused)) return focused;
    let anyActive = normalActives.find((t) => isUsable(t));
    if (anyActive) return anyActive;
    let anyAwake = allNormalTabs.find((t) => isUsable(t) && isAwake(t));
    if (anyAwake) return anyAwake;
    let anyUsable = allNormalTabs.find((t) => isUsable(t));
    return anyUsable || (focused ?? normalActives[0] ?? null);
  }
  function resolveTabContext(focused, normal, windowId) {
    let candidates = windowId === void 0 ? normal : normal.filter((t) => t.windowId === windowId), active = candidates.filter((t) => t.active), current = windowId === void 0 ? focused : active[0] ?? null, previous = current?.url?.startsWith("chrome-extension://") ? candidates.filter((t) => t.windowId === current.windowId && !isRestrictedTabUrl(t.url)).sort((a, b) => (b.lastAccessed ?? 0) - (a.lastAccessed ?? 0))[0] : void 0;
    return { target: pickPreferredActiveTab(previous ?? current, active, candidates, isRestrictedTabUrl), pages: normal.filter((t) => typeof t.id == "number" && !isRestrictedTabUrl(t.url)) };
  }
  async function reloadDiscardedTab(tabId, timeoutMs = 8e3) {
    let settled = !1, onUpdated = null, loaded = new Promise((resolve) => {
      let finish = () => {
        settled || (settled = !0, onUpdated && chrome.tabs.onUpdated.removeListener(onUpdated), resolve());
      };
      onUpdated = (id, change) => {
        id === tabId && change.status === "complete" && finish();
      }, chrome.tabs.onUpdated.addListener(onUpdated), setTimeout(finish, timeoutMs);
    });
    try {
      await chrome.tabs.reload(tabId), await loaded;
    } finally {
      onUpdated && chrome.tabs.onUpdated.removeListener(onUpdated);
    }
    return chrome.tabs.get(tabId).catch(() => null);
  }

  // src/background/devtools-insights.ts
  var sourceMapCache = /* @__PURE__ */ new Map(), MAX_SOURCEMAP_CACHE = 32;
  function cacheSet(key, val) {
    if (sourceMapCache.size >= MAX_SOURCEMAP_CACHE) {
      let oldest = sourceMapCache.keys().next().value;
      oldest !== void 0 && sourceMapCache.delete(oldest);
    }
    sourceMapCache.set(key, val);
  }
  async function fetchTextBounded(url, timeoutMs = 2500, maxBytes = 4e6) {
    if (!/^https?:\/\//i.test(url)) return null;
    let ac = new AbortController(), timer = setTimeout(() => ac.abort(), timeoutMs);
    try {
      let res = await fetch(url, { signal: ac.signal, credentials: "omit" });
      if (!res.ok || Number(res.headers.get("content-length") || 0) > maxBytes) return null;
      let text = await res.text();
      return text.length <= maxBytes ? text : null;
    } catch {
      return null;
    } finally {
      clearTimeout(timer);
    }
  }
  async function loadSourceMapForScript(scriptUrl) {
    if (!scriptUrl || !/^https?:\/\//i.test(scriptUrl)) return null;
    if (sourceMapCache.has(scriptUrl)) return sourceMapCache.get(scriptUrl) ?? null;
    let rawMap = null, jsText = await fetchTextBounded(scriptUrl, 2e3, 3e6);
    if (jsText) {
      let pragma = extractSourceMappingUrl(jsText);
      if (pragma)
        if (pragma.startsWith("data:"))
          rawMap = decodeInlineSourceMap(pragma);
        else
          try {
            let mapUrl = new URL(pragma, scriptUrl).href, mapText = await fetchTextBounded(mapUrl, 2500, 5e6);
            mapText && (rawMap = JSON.parse(mapText));
          } catch {
          }
    }
    if (!rawMap && !scriptUrl.includes("?")) {
      let mapText = await fetchTextBounded(`${scriptUrl}.map`, 1500, 5e6);
      if (mapText)
        try {
          rawMap = JSON.parse(mapText);
        } catch {
        }
    }
    let parsed = rawMap ? parseSourceMapV3(rawMap) : null;
    return cacheSet(scriptUrl, parsed), parsed;
  }
  async function resolveSourceMapFrame(url, line1, col1) {
    if (!url || typeof line1 != "number" || line1 <= 0) return null;
    let map = await loadSourceMapForScript(url);
    return map ? lookupOriginalPosition(map, line1, typeof col1 == "number" && col1 > 0 ? col1 : 1) : null;
  }
  var activeTraces = /* @__PURE__ */ new Map(), MAX_TRACE_EVENTS = 8e4;
  function handleTracingCdpEvent(tabId, method, params) {
    let st = activeTraces.get(tabId);
    if (st)
      if (method === "Tracing.dataCollected" && Array.isArray(params.value))
        for (let ev of params.value) {
          if (st.events.length >= MAX_TRACE_EVENTS) break;
          st.events.push(ev);
        }
      else method === "Tracing.tracingComplete" && st.completeResolve?.();
  }
  function clearTabInsightsState(tabId) {
    let tr = activeTraces.get(tabId);
    tr && (tr.completeResolve?.(), activeTraces.delete(tabId)), heapChunkCollectors.delete(tabId);
  }
  async function collectPerformanceVitals(tabId, timeoutMs) {
    await sendCdpCommand(tabId, "Performance.enable", {}, { timeoutMs }).catch(() => {
    });
    let [cdpMetricsRes, pageVitalsRes] = await Promise.all([
      sendCdpCommand(tabId, "Performance.getMetrics", {}, { timeoutMs }).catch(() => ({ metrics: [] })),
      sendCdpCommand(
        tabId,
        "Runtime.evaluate",
        {
          expression: `(() => {
          const nav = performance.getEntriesByType('navigation')[0];
          const paints = performance.getEntriesByType('paint');
          const fcp = paints.find(p => p.name === 'first-contentful-paint')?.startTime ?? null;
          const fp = paints.find(p => p.name === 'first-paint')?.startTime ?? null;
          const lcpEntries = (() => { try { return performance.getEntriesByType('largest-contentful-paint'); } catch { return []; } })();
          const lastLcp = lcpEntries.length ? lcpEntries[lcpEntries.length - 1] : null;
          const clsEntries = (() => { try { return performance.getEntriesByType('layout-shift'); } catch { return []; } })();
          const cls = clsEntries.reduce((sum, e) => sum + (!e.hadRecentInput ? (e.value || 0) : 0), 0);
          const longTasks = (() => { try { return performance.getEntriesByType('longtask'); } catch { return []; } })();
          const resources = performance.getEntriesByType('resource')
            .map(r => ({
              name: String(r.name || '').slice(0, 180),
              initiatorType: r.initiatorType,
              durationMs: Math.round(r.duration),
              transferSize: r.transferSize || 0
            }))
            .sort((a, b) => b.durationMs - a.durationMs)
            .slice(0, 15);
          return {
            url: location.href,
            title: document.title,
            navigation: nav ? {
              ttfbMs: Math.round(nav.responseStart - nav.requestStart),
              domInteractiveMs: Math.round(nav.domInteractive),
              domContentLoadedMs: Math.round(nav.domContentLoadedEventEnd),
              loadEventMs: Math.round(nav.loadEventEnd),
              transferSize: nav.transferSize || 0
            } : null,
            vitals: {
              fpMs: fp !== null ? Math.round(fp) : null,
              fcpMs: fcp !== null ? Math.round(fcp) : null,
              lcpMs: lastLcp ? Math.round(lastLcp.startTime) : null,
              lcpElement: lastLcp?.element ? (lastLcp.element.tagName.toLowerCase() + (lastLcp.element.id ? '#' + lastLcp.element.id : '')) : null,
              cls: Math.round(cls * 10000) / 10000,
              longTaskCount: longTasks.length,
              totalBlockingMs: Math.round(longTasks.reduce((s, t) => s + Math.max(0, t.duration - 50), 0))
            },
            domNodes: document.getElementsByTagName('*').length,
            slowestResources: resources
          };
        })()`,
          returnByValue: !0
        },
        { timeoutMs }
      )
    ]), metricMap = {}, wanted = /* @__PURE__ */ new Set(["JSHeapUsedSize", "JSHeapTotalSize", "Nodes", "Documents", "Frames", "JSEventListeners", "LayoutCount", "RecalcStyleCount", "ScriptDuration", "LayoutDuration", "TaskDuration"]);
    for (let m of cdpMetricsRes?.metrics ?? [])
      wanted.has(m.name) && (metricMap[m.name] = Math.round(m.value * 1e3) / 1e3);
    let page = pageVitalsRes?.result?.value ?? {};
    if (typeof page.url == "string" && (page.url = redactUrl(page.url)), Array.isArray(page.slowestResources))
      for (let r of page.slowestResources)
        typeof r.name == "string" && (r.name = redactUrl(r.name));
    return { ok: !0, tabId, cdpMetrics: metricMap, ...page };
  }
  async function startPerformanceTrace(tabId, opts) {
    if (activeTraces.has(tabId))
      throw new Error("\u5F53\u524D\u6807\u7B7E\u9875\u5DF2\u6709\u8FDB\u884C\u4E2D\u7684\u6027\u80FD Trace\uFF0C\u8BF7\u5148\u8C03\u7528 performance(op: 'stop_trace')\u3002");
    let categories = opts?.categories?.trim() || "devtools.timeline,disabled-by-default-devtools.timeline,loading,blink.user_timing,v8.execute";
    activeTraces.set(tabId, { startedAt: Date.now(), events: [] });
    try {
      return await sendCdpCommand(tabId, "Tracing.start", {
        categories,
        transferMode: "ReportEvents",
        options: "sampling-frequency=10000"
      }, { timeoutMs: opts?.timeoutMs }), opts?.reload === !0 && await sendCdpCommand(tabId, "Page.reload", { ignoreCache: !1 }, { timeoutMs: opts?.timeoutMs }), { ok: !0, tabId, tracing: !0, categories, reloaded: opts?.reload === !0 };
    } catch (err) {
      throw activeTraces.delete(tabId), err;
    }
  }
  function summarizeTraceEvents(events, elapsedMs) {
    let scriptingUs = 0, layoutUs = 0, paintUs = 0, gcUs = 0, longTasks = [];
    for (let ev of events) {
      if (ev.ph !== "X" || typeof ev.dur != "number" || ev.dur <= 0) continue;
      let name = ev.name || "";
      if (name === "EvaluateScript" || name === "FunctionCall" || name === "v8.run" || name === "v8.callFunction" ? scriptingUs += ev.dur : name === "Layout" || name === "UpdateLayoutTree" || name === "RecalculateStyles" ? layoutUs += ev.dur : name === "Paint" || name === "CompositeLayers" || name === "RasterTask" ? paintUs += ev.dur : (name.includes("GC") || name === "MinorGC" || name === "MajorGC") && (gcUs += ev.dur), ev.dur >= 5e4 && (name === "RunTask" || name === "EvaluateScript" || name === "FunctionCall" || name === "Layout" || name === "MajorGC")) {
        let data = ev.args?.data && typeof ev.args.data == "object" ? ev.args.data : {};
        longTasks.push({
          name,
          durationMs: Math.round(ev.dur / 100) / 10,
          ...typeof data.url == "string" && data.url ? { url: redactUrl(data.url) } : {},
          ...typeof data.functionName == "string" && data.functionName ? { functionName: data.functionName } : {}
        });
      }
    }
    return longTasks.sort((a, b) => b.durationMs - a.durationMs), {
      elapsedMs,
      eventCount: events.length,
      breakdownMs: {
        scripting: Math.round(scriptingUs / 100) / 10,
        layout: Math.round(layoutUs / 100) / 10,
        paint: Math.round(paintUs / 100) / 10,
        gc: Math.round(gcUs / 100) / 10
      },
      longTaskCount: longTasks.length,
      topLongTasks: longTasks.slice(0, 15)
    };
  }
  async function stopPerformanceTrace(tabId, timeoutMs) {
    let st = activeTraces.get(tabId);
    if (!st) throw new Error("\u5F53\u524D\u6807\u7B7E\u9875\u6CA1\u6709\u6B63\u5728\u8FDB\u884C\u7684\u6027\u80FD Trace\uFF0C\u8BF7\u5148\u8C03\u7528 performance(op: 'start_trace')\u3002");
    let budget = clampCdpTimeoutMs(timeoutMs, 3e4);
    try {
      let done = new Promise((resolve) => {
        st.completeResolve = resolve;
      });
      await sendCdpCommand(tabId, "Tracing.end", {}, { timeoutMs: budget }), await withTimeout(done, budget, "Tracing.tracingComplete");
      let elapsedMs = Date.now() - st.startedAt, summary = summarizeTraceEvents(st.events, elapsedMs), vitals = await collectPerformanceVitals(tabId, 8e3).catch(() => null);
      return {
        ok: !0,
        tabId,
        ...summary,
        ...vitals ? { vitals: vitals.vitals, cdpMetrics: vitals.cdpMetrics } : {}
      };
    } finally {
      activeTraces.delete(tabId);
    }
  }
  var heapChunkCollectors = /* @__PURE__ */ new Map(), heapBaselines = /* @__PURE__ */ new Map(), MAX_HEAP_CHARS = 48e6;
  function handleHeapChunkCdpEvent(tabId, params) {
    let col = heapChunkCollectors.get(tabId);
    if (!col || col.truncated) return;
    let chunk = typeof params.chunk == "string" ? params.chunk : "";
    if (chunk) {
      if (col.totalChars + chunk.length > MAX_HEAP_CHARS) {
        col.truncated = !0;
        return;
      }
      col.chunks.push(chunk), col.totalChars += chunk.length;
    }
  }
  function summarizeV8HeapSnapshot(rawJson, topN = 25) {
    let parsed = JSON.parse(rawJson), fields = parsed.snapshot?.meta?.node_fields ?? ["type", "name", "id", "self_size", "edge_count"], nodeTypes = Array.isArray(parsed.snapshot?.meta?.node_types?.[0]) ? parsed.snapshot.meta.node_types[0] : [], stride = fields.length || 5, typeOff = fields.indexOf("type"), nameOff = fields.indexOf("name"), sizeOff = fields.indexOf("self_size"), nodes = parsed.nodes ?? [], strings = parsed.strings ?? [], constructors = /* @__PURE__ */ new Map(), totalNodes = 0, totalSelfSizeBytes = 0, detachedDomCount = 0, detachedDomBytes = 0;
    for (let i = 0; i + stride <= nodes.length; i += stride) {
      totalNodes++;
      let selfSize = sizeOff >= 0 && nodes[i + sizeOff] || 0;
      totalSelfSizeBytes += selfSize;
      let typeIdx = typeOff >= 0 ? nodes[i + typeOff] : -1, typeName = typeIdx >= 0 && nodeTypes[typeIdx] || "unknown", nameIdx = nameOff >= 0 ? nodes[i + nameOff] : -1, rawName = nameIdx >= 0 && nameIdx < strings.length ? strings[nameIdx] : "", label = rawName || `(${typeName})`;
      rawName.startsWith("Detached ") && (detachedDomCount++, detachedDomBytes += selfSize);
      let cur = constructors.get(label);
      cur ? (cur.count++, cur.selfSizeBytes += selfSize) : constructors.set(label, { count: 1, selfSizeBytes: selfSize });
    }
    let topConstructors = [...constructors.entries()].map(([name, stat]) => ({ name, count: stat.count, selfSizeBytes: stat.selfSizeBytes })).sort((a, b) => b.selfSizeBytes - a.selfSizeBytes || b.count - a.count).slice(0, Math.max(5, Math.min(80, topN)));
    return {
      capturedAt: (/* @__PURE__ */ new Date()).toISOString(),
      totalNodes,
      totalSelfSizeBytes,
      detachedDomCount,
      detachedDomBytes,
      constructors,
      topConstructors
    };
  }
  function diffHeapSummaries(before, after, topN = 20) {
    let deltas = [];
    for (let [name, cur] of after.constructors.entries()) {
      let prev = before.constructors.get(name), countDelta = cur.count - (prev?.count ?? 0), bytesDelta = cur.selfSizeBytes - (prev?.selfSizeBytes ?? 0);
      (countDelta > 0 || bytesDelta > 0) && deltas.push({ name, countDelta, bytesDelta, afterCount: cur.count, afterBytes: cur.selfSizeBytes });
    }
    return deltas.sort((a, b) => b.bytesDelta - a.bytesDelta || b.countDelta - a.countDelta), {
      baselineCapturedAt: before.capturedAt,
      currentCapturedAt: after.capturedAt,
      totalNodesDelta: after.totalNodes - before.totalNodes,
      totalSelfSizeBytesDelta: after.totalSelfSizeBytes - before.totalSelfSizeBytes,
      detachedDomCountDelta: after.detachedDomCount - before.detachedDomCount,
      detachedDomBytesDelta: after.detachedDomBytes - before.detachedDomBytes,
      topGrowth: deltas.slice(0, Math.max(5, Math.min(60, topN)))
    };
  }
  async function runHeapAction(tabId, opts) {
    let op = (opts.op || "snapshot").toLowerCase(), timeoutMs = clampCdpTimeoutMs(opts.timeoutMs, 35e3);
    if (await sendCdpCommand(tabId, "HeapProfiler.enable", {}, { timeoutMs }), op === "gc")
      return await sendCdpCommand(tabId, "HeapProfiler.collectGarbage", {}, { timeoutMs }), { ok: !0, tabId, gcTriggered: !0 };
    opts.gc !== !1 && await sendCdpCommand(tabId, "HeapProfiler.collectGarbage", {}, { timeoutMs }).catch(() => {
    });
    let collector = { chunks: [], totalChars: 0, truncated: !1 };
    heapChunkCollectors.set(tabId, collector);
    try {
      await sendCdpCommand(tabId, "HeapProfiler.takeHeapSnapshot", { reportProgress: !1, treatGlobalObjectsAsRoots: !0 }, { timeoutMs });
    } finally {
      heapChunkCollectors.delete(tabId);
    }
    if (collector.truncated || collector.chunks.length === 0)
      throw new Error(collector.truncated ? "\u5806\u5FEB\u7167\u4F53\u91CF\u8D85\u8FC7 48MB \u5B89\u5168\u4E0A\u9650\uFF0C\u5EFA\u8BAE\u5148\u8C03\u7528 performance(op: 'vitals') \u68C0\u67E5 JSHeapUsedSize \u6216\u7CBE\u7B80\u6D4B\u8BD5\u9875\u3002" : "\u672A\u6536\u5230 V8 \u5806\u5FEB\u7167\u6570\u636E\u5757\u3002");
    let summary = summarizeV8HeapSnapshot(collector.chunks.join(""), opts.topN ?? 25), key = `${tabId}:${opts.label?.trim() || "default"}`, prev = heapBaselines.get(key);
    return heapBaselines.set(key, summary), op === "diff" ? prev ? {
      ok: !0,
      tabId,
      diff: diffHeapSummaries(prev, summary, opts.topN ?? 20),
      current: {
        totalNodes: summary.totalNodes,
        totalSelfSizeBytes: summary.totalSelfSizeBytes,
        detachedDomCount: summary.detachedDomCount,
        detachedDomBytes: summary.detachedDomBytes
      }
    } : {
      ok: !0,
      tabId,
      baselineSaved: !0,
      note: "\u9996\u6B21\u91C7\u96C6\u5DF2\u4FDD\u5B58\u4E3A\u57FA\u7EBF\u5FEB\u7167\uFF1B\u8BF7\u6267\u884C\u7591\u4F3C\u6CC4\u6F0F\u64CD\u4F5C\u540E\u518D\u6B21\u8C03\u7528 heap(op: 'diff') \u5BF9\u6BD4\u589E\u957F\u3002",
      totalNodes: summary.totalNodes,
      totalSelfSizeBytes: summary.totalSelfSizeBytes,
      detachedDomCount: summary.detachedDomCount,
      detachedDomBytes: summary.detachedDomBytes,
      topConstructors: summary.topConstructors
    } : {
      ok: !0,
      tabId,
      capturedAt: summary.capturedAt,
      totalNodes: summary.totalNodes,
      totalSelfSizeBytes: summary.totalSelfSizeBytes,
      detachedDomCount: summary.detachedDomCount,
      detachedDomBytes: summary.detachedDomBytes,
      topConstructors: summary.topConstructors
    };
  }

  // src/background/downloads.ts
  var willBeginQueue = [], downloadsById = /* @__PURE__ */ new Map(), downloadWaiters = /* @__PURE__ */ new Set(), pendingRenames = /* @__PURE__ */ new Map(), listenersReady = !1, onEventCallback = null;
  function setDownloadEventListener(cb) {
    onEventCallback = cb;
  }
  function recordDownloadWillBegin(tabId, guid, url, suggestedFilename) {
    let now = Date.now();
    for (; willBeginQueue.length > 32 || willBeginQueue[0] && now - willBeginQueue[0].at > 3e4; ) willBeginQueue.shift();
    willBeginQueue.push({ tabId, guid, url, suggestedFilename, at: now });
  }
  function pairWillBegin(url, filename) {
    let now = Date.now(), baseName = filename.split(/[\\/]/).pop() || "";
    for (let i = willBeginQueue.length - 1; i >= 0; i--) {
      let q = willBeginQueue[i];
      if (!(now - q.at > 3e4) && (q.url === url || q.suggestedFilename && baseName && baseName === q.suggestedFilename))
        return willBeginQueue.splice(i, 1), { tabId: q.tabId, guid: q.guid };
    }
    return {};
  }
  function resolveWaiters(item) {
    if (!(item.state !== "complete" && item.state !== "interrupted"))
      for (let w of [...downloadWaiters])
        typeof w.tabId == "number" && item.tabId !== void 0 && w.tabId !== item.tabId || w.filename && !item.filename.toLowerCase().includes(w.filename.toLowerCase()) || (clearTimeout(w.timer), downloadWaiters.delete(w), item.state === "interrupted" ? w.reject(new Error(`\u4E0B\u8F7D\u4E2D\u65AD\uFF1A${item.error || item.filename}`)) : w.resolve(item));
  }
  function initDownloadListeners() {
    listenersReady || !chrome.downloads || (listenersReady = !0, chrome.downloads.onCreated.addListener((item) => {
      let paired = pairWillBegin(item.finalUrl || item.url, item.filename || ""), tracked = {
        id: item.id,
        tabId: paired.tabId,
        guid: paired.guid,
        url: redactUrl(item.finalUrl || item.url),
        finalUrl: item.finalUrl ? redactUrl(item.finalUrl) : void 0,
        filename: item.filename || "",
        mime: item.mime,
        state: item.state || "in_progress",
        totalBytes: item.totalBytes >= 0 ? item.totalBytes : void 0,
        bytesReceived: item.bytesReceived,
        error: item.error,
        startedAt: item.startTime || (/* @__PURE__ */ new Date()).toISOString(),
        endedAt: item.endTime
      };
      if (downloadsById.set(item.id, tracked), downloadsById.size > 100) {
        let first = downloadsById.keys().next().value;
        first !== void 0 && downloadsById.delete(first);
      }
      onEventCallback?.("download", { phase: "created", ...tracked });
    }), chrome.downloads.onChanged.addListener((delta) => {
      let prev = downloadsById.get(delta.id);
      prev && (delta.filename?.current && (prev.filename = delta.filename.current), delta.state?.current && (prev.state = delta.state.current), delta.error?.current && (prev.error = delta.error.current), delta.endTime?.current && (prev.endedAt = delta.endTime.current), onEventCallback?.("download", { phase: "changed", ...prev }), resolveWaiters(prev));
    }), chrome.downloads.onDeterminingFilename && chrome.downloads.onDeterminingFilename.addListener((item, suggest) => {
      let now = Date.now(), target = pendingRenames.get(item.url) ?? pendingRenames.get("*");
      if (target && target.expiresAt > now) {
        pendingRenames.delete(item.url), target === pendingRenames.get("*") && pendingRenames.delete("*");
        let cleanName = target.filename.replace(/^([A-Za-z]:)?[\\/]+/, "").replace(/\.\.[\\/]/g, "");
        suggest({ filename: cleanName, conflictAction: "uniquify" });
        return;
      }
      suggest();
    }));
  }
  async function startTabDownload(tabId, url, opts) {
    if (initDownloadListeners(), !/^https?:\/\//i.test(url)) throw new Error("\u4E0B\u8F7D\u4EC5\u5141\u8BB8 http/https URL");
    let cleanName = opts?.filename?.replace(/^([A-Za-z]:)?[\\/]+/, "").replace(/\.\.[\\/]/g, ""), id = await chrome.downloads.download({
      url,
      filename: cleanName || void 0,
      conflictAction: opts?.conflictAction || "uniquify",
      saveAs: !1
    }), [info] = await chrome.downloads.search({ id }).catch(() => []), tracked = {
      id,
      tabId,
      url: redactUrl(url),
      filename: info?.filename || cleanName || "",
      mime: info?.mime,
      state: info?.state || "in_progress",
      totalBytes: info?.totalBytes,
      bytesReceived: info?.bytesReceived,
      error: info?.error,
      startedAt: info?.startTime || (/* @__PURE__ */ new Date()).toISOString(),
      endedAt: info?.endTime
    };
    return downloadsById.set(id, tracked), tracked;
  }
  async function listTrackedDownloads(tabId) {
    initDownloadListeners();
    let recent = await chrome.downloads.search({ limit: 30, orderBy: ["-startTime"] }).catch(() => []);
    for (let item of recent) {
      let existing = downloadsById.get(item.id);
      existing ? (existing.filename = item.filename || existing.filename, existing.state = item.state, existing.totalBytes = item.totalBytes >= 0 ? item.totalBytes : existing.totalBytes, existing.bytesReceived = item.bytesReceived, existing.error = item.error, existing.endedAt = item.endTime || existing.endedAt) : downloadsById.set(item.id, {
        id: item.id,
        url: redactUrl(item.finalUrl || item.url),
        filename: item.filename || "",
        mime: item.mime,
        state: item.state,
        totalBytes: item.totalBytes >= 0 ? item.totalBytes : void 0,
        bytesReceived: item.bytesReceived,
        error: item.error,
        startedAt: item.startTime || (/* @__PURE__ */ new Date()).toISOString(),
        endedAt: item.endTime
      });
    }
    let all = [...downloadsById.values()];
    return typeof tabId == "number" ? all.filter((d) => d.tabId === void 0 || d.tabId === tabId) : all;
  }
  function armNextDownloadFilename(filename, url = "*") {
    pendingRenames.set(url, { filename, expiresAt: Date.now() + 6e4 });
  }
  async function waitForTrackedDownload(tabId, opts) {
    initDownloadListeners();
    let timeoutMs = Math.min(6e4, Math.max(500, opts?.timeoutMs || 15e3));
    return new Promise((resolve, reject) => {
      let waiter = {
        tabId,
        filename: opts?.filename,
        resolve,
        reject,
        timer: setTimeout(() => {
          downloadWaiters.delete(waiter), reject(new Error(`\u7B49\u5F85\u4E0B\u8F7D\u8D85\u65F6 (${timeoutMs}ms)`));
        }, timeoutMs)
      };
      downloadWaiters.add(waiter);
    });
  }
  async function allowAutomaticDownloadsForOrigin(urlOrOrigin, allow = !0) {
    if (!chrome.contentSettings?.automaticDownloads)
      throw new Error("\u5F53\u524D\u6D4F\u89C8\u5668\u73AF\u5883\u4E0D\u652F\u6301 contentSettings.automaticDownloads \u6743\u9650\u3002");
    let pattern = `${new URL(urlOrOrigin).origin}/*`, setting = allow ? "allow" : "ask";
    return await new Promise((resolve, reject) => {
      chrome.contentSettings.automaticDownloads.set({ primaryPattern: pattern, setting }, () => {
        let err = chrome.runtime.lastError;
        err ? reject(new Error(err.message)) : resolve();
      });
    }), { ok: !0, pattern, setting };
  }

  // src/background/debugger-host.ts
  var AUTOMATION_IDLE_MS = 9e4, ATTACH_ERROR_HINT = "\u9644\u52A0\u8C03\u8BD5\u5668\u5931\u8D25\uFF1A\u5F53\u524D\u6807\u7B7E\u9875\u5DF2\u88AB F12 DevTools \u6216\u5176\u4ED6\u8C03\u8BD5\u5668\u5360\u7528\uFF0C\u8BF7\u5173\u95ED F12 \u540E\u91CD\u8BD5\u3002", ATTACH_FOREIGN_FRAME_HINT = "\u9644\u52A0\u8C03\u8BD5\u5668\u5931\u8D25\uFF1A\u9875\u9762\u542B\u5176\u4ED6\u6D4F\u89C8\u5668\u6269\u5C55\u6CE8\u5165\u7684 iframe\uFF0C\u963B\u585E\u4E86 debugger \u9644\u52A0\uFF1B\u82E5\u5DF2\u83B7\u6388\u6743\u53EF\u4F20 clearForeignFrames: true \u91CD\u8BD5\uFF08\u4EC5\u9690\u85CF\u51B2\u7A81\u6269\u5C55 iframe\uFF09\uFF0C\u6216\u6539\u7528 collect / state / get_dom \u8BFB\u53D6\u9875\u9762\u3002", tabs = /* @__PURE__ */ new Map(), tabQueues = /* @__PURE__ */ new Map(), childSessions = /* @__PURE__ */ new Map(), pendingDialogs = /* @__PURE__ */ new Map(), cErrs = /* @__PURE__ */ new Map(), nErrs = /* @__PURE__ */ new Map(), consoleLog = /* @__PURE__ */ new Map(), netLog = /* @__PURE__ */ new Map(), reqMap = /* @__PURE__ */ new Map(), inflightReqs = /* @__PURE__ */ new Map(), interceptRules = /* @__PURE__ */ new Map(), responseWaiters = /* @__PURE__ */ new Set(), cdpEventCallback = null, detachedCallback = null;
  function setDebuggerCallbacks(cb) {
    cdpEventCallback = cb.onCdpEvent ?? null, detachedCallback = cb.onDetached ?? null;
  }
  var pushCapped = (m, id, v, cap = 120) => {
    let l = m.get(id) ?? [];
    l.push(v), l.length > cap && l.shift(), m.set(id, l);
  };
  function serializeTab(tabId, fn) {
    let next = (tabQueues.get(tabId) ?? Promise.resolve()).then(fn, fn), settled = next.catch(() => {
    });
    return tabQueues.set(tabId, settled), settled.then(() => {
      tabQueues.get(tabId) === settled && tabQueues.delete(tabId);
    }), next;
  }
  function cleanupTabAttachment(tabId) {
    let st = tabs.get(tabId);
    st?.autoReleaseTimer && clearTimeout(st.autoReleaseTimer), tabs.delete(tabId);
    for (let [sid, info] of childSessions.entries())
      info.tabId === tabId && childSessions.delete(sid);
    pendingDialogs.delete(tabId), reqMap.delete(tabId), inflightReqs.delete(tabId), interceptRules.delete(tabId), clearTabInsightsState(tabId);
    for (let w of [...responseWaiters])
      w.tabId === tabId && (clearTimeout(w.timer), responseWaiters.delete(w), w.reject(new Error("\u76EE\u6807\u6807\u7B7E\u9875\u8C03\u8BD5\u5668\u5DF2\u65AD\u5F00\uFF0C\u7B49\u5F85\u7F51\u7EDC\u54CD\u5E94\u4E2D\u6B62\u3002")));
  }
  var isDebuggerAttached = (tabId) => tabs.has(tabId), listAttachedDebuggerTabs = () => [...tabs.keys()], getTabDiagnostics = (tabId) => ({
    attached: tabs.has(tabId),
    consoleErrors: [...cErrs.get(tabId) ?? []],
    networkFailures: [...nErrs.get(tabId) ?? []]
  }), getTabConsoleEntries = (tabId, level, limit = 100) => {
    let list = consoleLog.get(tabId) ?? [];
    return (level ? list.filter((x) => x.level.toLowerCase() === level.toLowerCase()) : list).slice(-Math.max(1, Math.min(200, limit)));
  }, clearTabConsoleEntries = (tabId) => {
    consoleLog.delete(tabId), cErrs.delete(tabId);
  }, getTabNetworkEntries = (tabId, opts) => {
    let list = [...netLog.get(tabId) ?? []];
    if (opts?.errorsOnly && (list = list.filter((x) => x.failed || x.status !== void 0 && x.status >= 400)), opts?.filter) {
      let f = opts.filter.toLowerCase();
      list = list.filter((x) => x.url.toLowerCase().includes(f) || x.method.toLowerCase().includes(f));
    }
    let sliced = list.slice(-Math.max(1, Math.min(250, opts?.limit ?? 100)));
    return opts?.includeHeaders ? sliced : sliced.map(({ requestHeaders: _rq, responseHeaders: _rs, ...rest }) => rest);
  }, clearTabNetworkEntries = (tabId) => {
    netLog.delete(tabId), nErrs.delete(tabId);
  };
  function matchesWildcardPattern(value, pattern) {
    if (!pattern || pattern === "*") return !0;
    let escaped = pattern.replace(/[.+?^${}()|[\]\\]/g, "\\$&").replace(/\*/g, ".*");
    return new RegExp(`^${escaped}$`, "i").test(value) || value.toLowerCase().includes(pattern.replace(/\*/g, "").toLowerCase());
  }
  function utf8ToBase64(text) {
    let bytes = new TextEncoder().encode(text), bin = "";
    for (let i = 0; i < bytes.length; i += 32768)
      bin += String.fromCharCode(...bytes.subarray(i, i + 32768));
    return btoa(bin);
  }
  async function getNetworkResponseBody(tabId, requestId, opts) {
    let rid = requestId?.trim() || "", entry, list = netLog.get(tabId) ?? [];
    if (rid)
      entry = reqMap.get(tabId)?.get(rid)?.entry ?? list.find((x) => x.requestId === rid);
    else if (opts?.url) {
      let needle = opts.url.toLowerCase();
      for (let i = list.length - 1; i >= 0; i--)
        if (list[i].url.toLowerCase().includes(needle)) {
          entry = list[i], rid = entry.requestId;
          break;
        }
    }
    if (!rid)
      throw new Error("\u672A\u627E\u5230\u5339\u914D\u7684\u7F51\u7EDC\u8BF7\u6C42\uFF1B\u8BF7\u5148\u8C03\u7528 network(op: 'list') \u83B7\u53D6 requestId\uFF0C\u6216\u4F20\u5165 url \u5B50\u4E32\u3002");
    let maxChars = Math.min(8e4, Math.max(500, Number(opts?.maxChars) || 24e3)), res = await sendCdpCommand(
      tabId,
      "Network.getResponseBody",
      { requestId: rid },
      { timeoutMs: opts?.timeoutMs }
    ), base64Encoded = !!res?.base64Encoded, rawBody = String(res?.body ?? ""), cleanBody = base64Encoded ? rawBody : redactText(rawBody), truncated = cleanBody.length > maxChars;
    return {
      requestId: rid,
      url: entry?.url,
      method: entry?.method,
      status: entry?.status,
      mimeType: entry?.mimeType,
      requestHeaders: entry?.requestHeaders,
      responseHeaders: entry?.responseHeaders,
      postDataPreview: entry?.postDataPreview,
      base64Encoded,
      body: truncated ? cleanBody.slice(0, maxChars) : cleanBody,
      totalChars: cleanBody.length,
      truncated
    };
  }
  async function addNetworkInterceptRule(tabId, rule) {
    let list = interceptRules.get(tabId) ?? [], next = {
      id: `ir_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`,
      urlPattern: rule.urlPattern?.trim() || "*",
      method: rule.method?.trim().toUpperCase() || void 0,
      mode: rule.mode,
      status: typeof rule.status == "number" ? rule.status : 200,
      body: rule.body ?? "",
      contentType: rule.contentType,
      headers: rule.headers,
      errorReason: rule.errorReason || "Failed"
    };
    return list.push(next), list.length > 32 && list.shift(), interceptRules.set(tabId, list), await sendCdpCommand(tabId, "Fetch.enable", {
      patterns: list.map((r) => ({ urlPattern: r.urlPattern, requestStage: "Request" }))
    }), { rule: next, ruleCount: list.length };
  }
  async function clearNetworkInterceptRules(tabId, ruleId) {
    let list = interceptRules.get(tabId) ?? [];
    if (ruleId) {
      let filtered = list.filter((r) => r.id !== ruleId);
      if (filtered.length > 0)
        return interceptRules.set(tabId, filtered), await sendCdpCommand(tabId, "Fetch.enable", {
          patterns: filtered.map((r) => ({ urlPattern: r.urlPattern, requestStage: "Request" }))
        }).catch(() => {
        }), { remaining: filtered.length };
    }
    return interceptRules.delete(tabId), isDebuggerAttached(tabId) && await sendCdpCommand(tabId, "Fetch.disable", {}).catch(() => {
    }), { remaining: 0 };
  }
  async function waitForNetworkResponse(tabId, opts) {
    await sendCdpCommand(tabId, "Network.enable").catch(() => {
    });
    let timeoutMs = clampCdpTimeoutMs(opts.timeoutMs, 15e3), started = Date.now();
    return new Promise((resolve, reject) => {
      let waiter = {
        tabId,
        urlNeedle: opts.url?.trim().toLowerCase() || void 0,
        method: opts.method?.trim().toUpperCase() || void 0,
        status: typeof opts.status == "number" ? opts.status : void 0,
        started,
        resolve,
        reject,
        timer: setTimeout(() => {
          responseWaiters.delete(waiter), reject(new Error(`\u7B49\u5F85\u7F51\u7EDC\u54CD\u5E94\u8D85\u65F6\uFF08${timeoutMs}ms${opts.url ? `\uFF0C\u76EE\u6807 ${opts.url}` : ""}\uFF09`));
        }, timeoutMs)
      };
      responseWaiters.add(waiter);
    });
  }
  function notifyResponseWaiters(tabId, entry) {
    for (let w of [...responseWaiters])
      w.tabId === tabId && (w.urlNeedle && !entry.url.toLowerCase().includes(w.urlNeedle) || w.method && entry.method.toUpperCase() !== w.method || w.status !== void 0 && entry.status !== w.status || (clearTimeout(w.timer), responseWaiters.delete(w), w.resolve({ ...entry, elapsedMs: Date.now() - w.started })));
  }
  async function handleFetchRequestPaused(tabId, sessionId, params) {
    let requestId = params.requestId;
    if (!requestId) return;
    let target = sessionId ? { tabId, sessionId } : { tabId }, url = params.request?.url || "", method = (params.request?.method || "GET").toUpperCase(), matched = [...interceptRules.get(tabId) ?? []].reverse().find(
      (r) => matchesWildcardPattern(url, r.urlPattern) && (!r.method || r.method === method)
    );
    try {
      if (!matched) {
        await chrome.debugger.sendCommand(target, "Fetch.continueRequest", { requestId });
        return;
      }
      if (matched.mode === "fail") {
        await chrome.debugger.sendCommand(target, "Fetch.failRequest", {
          requestId,
          errorReason: matched.errorReason || "Failed"
        });
        return;
      }
      if (matched.mode === "modify") {
        let merged = { ...params.request?.headers ?? {}, ...matched.headers ?? {} };
        await chrome.debugger.sendCommand(target, "Fetch.continueRequest", {
          requestId,
          headers: Object.entries(merged).map(([name, value]) => ({ name, value }))
        });
        return;
      }
      let headersObj = { ...matched.headers ?? {} };
      matched.contentType && !Object.keys(headersObj).some((k) => k.toLowerCase() === "content-type") && (headersObj["content-type"] = matched.contentType), await chrome.debugger.sendCommand(target, "Fetch.fulfillRequest", {
        requestId,
        responseCode: matched.status ?? 200,
        responseHeaders: Object.entries(headersObj).map(([name, value]) => ({ name, value })),
        body: utf8ToBase64(matched.body ?? "")
      });
    } catch {
      await chrome.debugger.sendCommand(target, "Fetch.continueRequest", { requestId }).catch(() => {
      });
    }
  }
  var getPendingDialog = (tabId) => pendingDialogs.get(tabId) ?? null, getInflightNetworkCount = (tabId) => inflightReqs.get(tabId)?.size ?? 0;
  function listChildCdpSessions(tabId) {
    let all = [...childSessions.values()];
    return typeof tabId == "number" ? all.filter((s) => s.tabId === tabId) : all;
  }
  var FOREIGN_FRAME_RETRIES_MS = [50, 100, 200, 400];
  async function clearForeignExtensionIframes(tabId) {
    try {
      return (await withTimeout(
        chrome.scripting.executeScript({
          target: { tabId, allFrames: !0 },
          injectImmediately: !0,
          args: [chrome.runtime.id],
          func: (selfId) => {
            let removed = 0, visit = (root) => {
              let walker = document.createTreeWalker(root, NodeFilter.SHOW_ELEMENT);
              for (let node = walker.nextNode(); node; node = walker.nextNode()) {
                let el = node, tag = el.tagName.toUpperCase();
                if (tag === "IFRAME" || tag === "FRAME") {
                  let src = el.getAttribute("src") || "";
                  src.startsWith("chrome-extension://") && !src.startsWith(`chrome-extension://${selfId}/`) && (tag === "FRAME" ? el.setAttribute("src", "about:blank") : el.getAttribute("srcdoc") === null && el.setAttribute("srcdoc", ""), el.style.setProperty("display", "none", "important"), removed++);
                }
                el.shadowRoot && visit(el.shadowRoot);
              }
            };
            return visit(document), removed;
          }
        }),
        3e3,
        "clearForeignExtensionIframes"
      ) ?? []).reduce((sum, item) => sum + Number(item?.result ?? 0), 0);
    } catch {
      return 0;
    }
  }
  async function enableBaseCdpDomains(tabId, st) {
    let target = { tabId }, commands = [
      ["Runtime.enable"],
      ["Log.enable"],
      ["Network.enable"],
      ["Page.enable"],
      ["Page.setLifecycleEventsEnabled", { enabled: !0 }],
      ["DOM.enable"]
    ];
    for (let [method, params] of commands)
      st.domainsEnabled.has(method) || (await withTimeout(chrome.debugger.sendCommand(target, method, params), 4e3, `CDP ${method}`).catch(() => {
      }), st.domainsEnabled.add(method));
    st.domainsEnabled.has("Target.setAutoAttach") || (await withTimeout(
      chrome.debugger.sendCommand(target, "Target.setAutoAttach", {
        autoAttach: !0,
        waitForDebuggerOnStart: !1,
        flatten: !0
      }),
      4e3,
      "CDP Target.setAutoAttach"
    ).catch(() => {
    }), st.domainsEnabled.add("Target.setAutoAttach"));
  }
  function scheduleAutomationIdleDetach(tabId, st) {
    st.autoReleaseTimer && clearTimeout(st.autoReleaseTimer), st.holders.has("automation") && (st.autoReleaseTimer = setTimeout(() => {
      detachDebuggerHolder(tabId, "automation");
    }, AUTOMATION_IDLE_MS));
  }
  async function ownsDebugger(tabId) {
    return withTimeout(chrome.debugger.sendCommand({ tabId }, "Target.getTargetInfo"), 2e3, "CDP Target.getTargetInfo").then(() => !0).catch(() => !1);
  }
  async function acquireDebuggerHolder(tabId, holderKey, opts) {
    return serializeTab(tabId, async () => {
      let st = tabs.get(tabId), target = { tabId };
      if (!st) {
        let attached = !1;
        try {
          await withTimeout(chrome.debugger.attach(target, "1.3"), 15e3, "chrome.debugger.attach"), attached = !0;
        } catch (e) {
          let raw = e instanceof Error ? e.message : String(e);
          if (/Another debugger is already attached/i.test(raw))
            if (await ownsDebugger(tabId)) attached = !0;
            else throw new Error(ATTACH_ERROR_HINT);
          else if (/different extension|chrome-extension:\/\//i.test(raw)) {
            if (opts?.clearForeignFrames === !0)
              for (let delay of FOREIGN_FRAME_RETRIES_MS) {
                if (await clearForeignExtensionIframes(tabId) <= 0) break;
                await new Promise((r) => setTimeout(r, delay));
                try {
                  await withTimeout(chrome.debugger.attach(target, "1.3"), 15e3, "chrome.debugger.attach"), attached = !0;
                  break;
                } catch {
                }
              }
            if (!attached) throw new Error(ATTACH_FOREIGN_FRAME_HINT);
          } else
            throw e instanceof Error ? e : new Error(raw);
        }
        st = { holders: /* @__PURE__ */ new Set(), domainsEnabled: /* @__PURE__ */ new Set(), lastLifecycle: /* @__PURE__ */ new Set() }, tabs.set(tabId, st);
      }
      return st.holders.add(holderKey), await enableBaseCdpDomains(tabId, st), opts?.focusEmulation && !st.domainsEnabled.has("Emulation.setFocusEmulationEnabled") && (await chrome.debugger.sendCommand(target, "Emulation.setFocusEmulationEnabled", { enabled: !0 }).catch(() => {
      }), st.domainsEnabled.add("Emulation.setFocusEmulationEnabled")), opts?.interceptFileChooser && !st.domainsEnabled.has("Page.setInterceptFileChooserDialog") && (await chrome.debugger.sendCommand(target, "Page.setInterceptFileChooserDialog", { enabled: !0 }).catch(() => {
      }), st.domainsEnabled.add("Page.setInterceptFileChooserDialog")), holderKey === "automation" && scheduleAutomationIdleDetach(tabId, st), st;
    });
  }
  async function attachDebuggerWithSweep(tabId, clearForeignFrames = !1) {
    await acquireDebuggerHolder(tabId, "manual", { clearForeignFrames });
  }
  async function detachDebuggerHolder(tabId, holderKey) {
    return serializeTab(tabId, async () => {
      let st = tabs.get(tabId);
      st && (st.holders.delete(holderKey), holderKey === "automation" && st.autoReleaseTimer && (clearTimeout(st.autoReleaseTimer), st.autoReleaseTimer = void 0), !(st.holders.size > 0) && (cleanupTabAttachment(tabId), await chrome.debugger.detach({ tabId }).catch(() => {
      })));
    });
  }
  async function detachDebugger(tabId) {
    return serializeTab(tabId, async () => {
      tabs.has(tabId) && (cleanupTabAttachment(tabId), await chrome.debugger.detach({ tabId }).catch(() => {
      }));
    });
  }
  async function detachAllHolders(holderKey) {
    await Promise.all([...tabs.keys()].map((id) => detachDebuggerHolder(id, holderKey)));
  }
  async function toggleErrorCapture(tabId) {
    return tabs.get(tabId)?.holders.has("manual") ? (await detachDebuggerHolder(tabId, "manual"), !1) : (await attachDebuggerWithSweep(tabId), !0);
  }
  async function sendCdpCommand(tabId, method, params = {}, opts) {
    let holder = opts?.holderKey || "automation";
    return await acquireDebuggerHolder(tabId, holder, {
      clearForeignFrames: opts?.clearForeignFrames,
      interceptFileChooser: opts?.interceptFileChooser,
      focusEmulation: opts?.focusEmulation
    }), serializeTab(tabId, async () => {
      let st = tabs.get(tabId);
      st && holder === "automation" && scheduleAutomationIdleDetach(tabId, st);
      let target = opts?.sessionId ? { tabId, sessionId: opts.sessionId } : { tabId }, timeoutMs = clampCdpTimeoutMs(opts?.timeoutMs, 15e3);
      return await withTimeout(
        chrome.debugger.sendCommand(target, method, params),
        timeoutMs,
        `CDP ${method}`
      );
    });
  }
  async function wakeFrozenTabViaCdp(tabId) {
    try {
      return await sendCdpCommand(tabId, "Page.setWebLifecycleState", { state: "active" }), !0;
    } catch {
      return !1;
    }
  }
  async function evaluateInTabViaDebugger(tabId, expression, opts) {
    let resolved = typeof opts == "string" ? { sessionId: opts } : opts ?? {}, res = await sendCdpCommand(
      tabId,
      "Runtime.evaluate",
      { expression, awaitPromise: !0, returnByValue: !0 },
      {
        sessionId: resolved.sessionId,
        timeoutMs: resolved.timeoutMs,
        clearForeignFrames: resolved.clearForeignFrames
      }
    );
    if (res.exceptionDetails)
      throw new Error(res.exceptionDetails.exception?.description || res.exceptionDetails.text || "evaluate \u6267\u884C\u5F02\u5E38");
    return res.result?.value ?? res.result?.description ?? null;
  }
  async function adoptOrphanDebuggers() {
    if (!chrome.debugger?.getTargets) return [];
    let targets = await chrome.debugger.getTargets().catch(() => []), adopted = [];
    for (let t of targets) {
      let id = t.tabId;
      !t.attached || id === void 0 || tabs.has(id) || await serializeTab(id, async () => {
        if (tabs.has(id) || !await ownsDebugger(id)) return;
        let st = { holders: /* @__PURE__ */ new Set(["automation"]), domainsEnabled: /* @__PURE__ */ new Set(), lastLifecycle: /* @__PURE__ */ new Set() };
        tabs.set(id, st), scheduleAutomationIdleDetach(id, st), await enableBaseCdpDomains(id, st), adopted.push(id);
      });
    }
    return adopted;
  }
  async function fetchResponseSnippet(tabId, requestId, mimeType) {
    if (!(mimeType && !/json|text|xml|javascript|html|x-www-form-urlencoded/i.test(mimeType)))
      try {
        let res = await chrome.debugger.sendCommand({ tabId }, "Network.getResponseBody", { requestId });
        return !res?.body || res.base64Encoded ? void 0 : redactText(res.body.slice(0, 1200));
      } catch {
        return;
      }
  }
  function initDebuggerListeners() {
    chrome.debugger.onDetach.addListener((s, reason) => {
      s.tabId && (cleanupTabAttachment(s.tabId), detachedCallback?.(s.tabId, reason || "detached"));
    }), chrome.tabs.onRemoved.addListener((id) => {
      cleanupTabAttachment(id), cErrs.delete(id), nErrs.delete(id), consoleLog.delete(id), netLog.delete(id);
    }), chrome.debugger.onEvent.addListener((src, method, raw) => {
      let id = src.tabId;
      if (!id || !tabs.has(id)) return;
      let p = raw ?? {}, ts = (/* @__PURE__ */ new Date()).toISOString(), sessionId = src.sessionId;
      if (method === "Fetch.requestPaused" ? handleFetchRequestPaused(id, sessionId, p) : method === "Tracing.dataCollected" || method === "Tracing.tracingComplete" ? handleTracingCdpEvent(id, method, p) : method === "HeapProfiler.addHeapSnapshotChunk" ? handleHeapChunkCdpEvent(id, p) : method === "Target.attachedToTarget" && p.sessionId ? (childSessions.set(String(p.sessionId), {
        sessionId: String(p.sessionId),
        tabId: id,
        targetId: String(p.targetInfo?.targetId || ""),
        type: String(p.targetInfo?.type || "iframe"),
        url: redactUrl(String(p.targetInfo?.url || ""))
      }), (p.targetInfo?.type === "iframe" || p.targetInfo?.type === "page") && (chrome.debugger.sendCommand({ tabId: id, sessionId: String(p.sessionId) }, "Runtime.enable").catch(() => {
      }), chrome.debugger.sendCommand({ tabId: id, sessionId: String(p.sessionId) }, "DOM.enable").catch(() => {
      }))) : method === "Target.detachedFromTarget" && p.sessionId ? childSessions.delete(String(p.sessionId)) : method === "Page.javascriptDialogOpening" ? pendingDialogs.set(id, {
        open: !0,
        type: p.type || "alert",
        message: redactText(String(p.message || "")),
        defaultPrompt: typeof p.defaultPrompt == "string" ? p.defaultPrompt : void 0,
        url: redactUrl(String(p.url || "")),
        hasBrowserHandler: !!p.hasBrowserHandler,
        timestamp: ts
      }) : method === "Page.javascriptDialogClosed" ? pendingDialogs.delete(id) : method === "Page.downloadWillBegin" && p.guid ? recordDownloadWillBegin(id, String(p.guid), String(p.url || ""), typeof p.suggestedFilename == "string" ? p.suggestedFilename : void 0) : method === "Page.lifecycleEvent" && p.name ? tabs.get(id)?.lastLifecycle.add(String(p.name)) : (method === "Page.frameStartedNavigating" || method === "Page.frameNavigated") && (!p.frameId || p.frame?.parentId === void 0) && tabs.get(id)?.lastLifecycle.clear(), method === "Network.requestWillBeSent" && p.requestId) {
        let rid = String(p.requestId), m = reqMap.get(id);
        m || (m = /* @__PURE__ */ new Map(), reqMap.set(id, m));
        let rawPost = typeof p.request?.postData == "string" ? p.request.postData : void 0, entry = {
          requestId: rid,
          method: p.request?.method || "GET",
          url: redactUrl(p.request?.url || ""),
          ...p.request?.hasPostData || rawPost ? { hasPostData: !0 } : {},
          ...rawPost ? { postDataPreview: redactText(rawPost).slice(0, 1500) } : {},
          ...p.request?.headers ? { requestHeaders: redactHeaders(p.request.headers) } : {},
          timestamp: ts
        };
        m.set(rid, { method: entry.method, url: entry.url, startTs: Date.now(), entry }), pushCapped(netLog, id, entry, 250);
        let inf = inflightReqs.get(id);
        if (inf || (inf = /* @__PURE__ */ new Set(), inflightReqs.set(id, inf)), inf.add(rid), m.size > 500) {
          let first = m.keys().next().value;
          first && m.delete(first);
        }
      } else if (method === "Network.loadingFinished" && p.requestId) {
        let rid = String(p.requestId);
        inflightReqs.get(id)?.delete(rid);
        let tracked = reqMap.get(id)?.get(rid);
        tracked?.entry && (tracked.entry.durationMs = Date.now() - tracked.startTs, notifyResponseWaiters(id, tracked.entry));
      } else if (method === "Runtime.exceptionThrown") {
        let text = redactText(p.exceptionDetails?.exception?.description || p.exceptionDetails?.text || "Exception"), rawUrl = String(p.exceptionDetails?.url || ""), url = redactUrl(rawUrl), line = typeof p.exceptionDetails?.lineNumber == "number" ? p.exceptionDetails.lineNumber + 1 : void 0, column = typeof p.exceptionDetails?.columnNumber == "number" ? p.exceptionDetails.columnNumber + 1 : void 0, frames = Array.isArray(p.exceptionDetails?.stackTrace?.callFrames) ? p.exceptionDetails.stackTrace.callFrames.filter((f) => typeof f?.url == "string" && f.url).slice(0, 6).map((f) => ({
          ...f.functionName ? { functionName: f.functionName } : {},
          url: String(f.url),
          line: (f.lineNumber ?? 0) + 1,
          column: (f.columnNumber ?? 0) + 1
        })) : rawUrl && line ? [{ url: rawUrl, line, column: column ?? 1 }] : [];
        pushCapped(consoleLog, id, { level: "exception", text, url, line, column, ...frames.length ? { stackFrames: frames } : {}, timestamp: ts }, 200), pushCapped(cErrs, id, { level: "exception", text, url, line, timestamp: ts }, 80);
      } else if (method === "Runtime.consoleAPICalled") {
        let text = redactText((p.args || []).map((a) => a?.value ?? a?.description ?? "").join(" ")).slice(0, 2e3), level = String(p.type || "log"), frames = (level === "error" || level === "assert" || level === "warning") && Array.isArray(p.stackTrace?.callFrames) ? p.stackTrace.callFrames.filter((f) => typeof f?.url == "string" && f.url).slice(0, 4).map((f) => ({
          ...f.functionName ? { functionName: f.functionName } : {},
          url: String(f.url),
          line: (f.lineNumber ?? 0) + 1,
          column: (f.columnNumber ?? 0) + 1
        })) : [];
        pushCapped(consoleLog, id, {
          level,
          text,
          ...frames[0] ? { url: redactUrl(frames[0].url), line: frames[0].line, column: frames[0].column } : {},
          ...frames.length ? { stackFrames: frames } : {},
          timestamp: ts
        }, 200), (level === "error" || level === "assert") && pushCapped(cErrs, id, { level, text, timestamp: ts }, 80);
      } else if (method === "Log.entryAdded" && p.entry) {
        let level = String(p.entry.level || "log"), text = redactText(String(p.entry.text || "")).slice(0, 2e3), url = redactUrl(p.entry.url || "");
        pushCapped(consoleLog, id, { level: `log.${level}`, text, url, timestamp: ts }, 200), level === "error" && pushCapped(cErrs, id, { level: "log.error", text, url, timestamp: ts }, 80);
      } else if (method === "Network.responseReceived" && p.requestId) {
        let rid = String(p.requestId), reqInfo = reqMap.get(id)?.get(rid);
        if (reqInfo?.entry && (reqInfo.entry.status = p.response?.status, reqInfo.entry.statusText = p.response?.statusText, reqInfo.entry.mimeType = p.response?.mimeType, reqInfo.entry.failed = (p.response?.status ?? 0) >= 400, p.response?.headers && (reqInfo.entry.responseHeaders = redactHeaders(p.response.headers))), (p.response?.status ?? 0) >= 400) {
          let item = {
            method: reqInfo?.method || "HTTP",
            url: redactUrl(p.response.url || reqInfo?.url || ""),
            status: p.response.status,
            statusText: p.response.statusText,
            mimeType: p.response.mimeType,
            requestHeaders: redactHeaders(p.response.requestHeaders),
            timestamp: ts
          };
          pushCapped(nErrs, id, item, 80), fetchResponseSnippet(id, rid, p.response.mimeType).then((snip) => {
            snip && (item.responseBodySnippet = snip);
          });
        }
      } else if (method === "Network.loadingFailed" && p.requestId) {
        let rid = String(p.requestId);
        inflightReqs.get(id)?.delete(rid);
        let reqInfo = reqMap.get(id)?.get(rid);
        reqInfo?.entry && (reqInfo.entry.failed = !0, reqInfo.entry.errorText = p.errorText || "Failed", reqInfo.entry.durationMs = Date.now() - reqInfo.startTs), pushCapped(nErrs, id, {
          method: reqInfo?.method || "NETWORK",
          url: reqInfo?.url || redactUrl(rid),
          status: 0,
          statusText: p.errorText || "Failed",
          timestamp: ts
        }, 80);
      }
      cdpEventCallback?.({ tabId: id, sessionId, method, params: p });
    });
  }

  // src/background/tab-groups.ts
  var TAB_STATE_KEY = "fufucode.tabState.v1", tabOwners = /* @__PURE__ */ new Map(), sessionLastTab = /* @__PURE__ */ new Map(), chatGroups = /* @__PURE__ */ new Map(), workingTabs = /* @__PURE__ */ new Map(), lockedTabs = /* @__PURE__ */ new Map(), userUnlockedTabs = /* @__PURE__ */ new Set(), lastNotifAt = 0, hydratePromise = null;
  function ensureTabStateHydrated() {
    return hydratePromise || (hydratePromise = (async () => {
      try {
        let stored = (await chrome.storage.session.get(TAB_STATE_KEY))[TAB_STATE_KEY];
        if (stored?.owners)
          for (let [k, v] of Object.entries(stored.owners)) {
            let id = Number(k);
            Number.isFinite(id) && typeof v == "string" && tabOwners.set(id, v);
          }
        if (stored?.lastTabs)
          for (let [k, v] of Object.entries(stored.lastTabs))
            typeof v == "number" && Number.isFinite(v) && sessionLastTab.set(k, v);
        if (stored?.groups)
          for (let [k, v] of Object.entries(stored.groups))
            typeof v == "number" && chatGroups.set(k, v);
        if (stored?.working) {
          let now = Date.now();
          for (let [k, v] of Object.entries(stored.working)) {
            let id = Number(k);
            Number.isFinite(id) && v && now - (v.at || 0) < 12e4 && workingTabs.set(id, v);
          }
        }
        if (stored?.locks) {
          let now = Date.now();
          for (let [k, v] of Object.entries(stored.locks)) {
            let id = Number(k);
            Number.isFinite(id) && v?.owner && now - (v.at || 0) < 6e5 && lockedTabs.set(id, v);
          }
        }
      } catch {
      }
    })(), hydratePromise);
  }
  function persistTabState() {
    chrome.storage.session.set({
      [TAB_STATE_KEY]: {
        owners: Object.fromEntries([...tabOwners.entries()].map(([k, v]) => [String(k), v])),
        lastTabs: Object.fromEntries(sessionLastTab.entries()),
        groups: Object.fromEntries(chatGroups.entries()),
        working: Object.fromEntries([...workingTabs.entries()].map(([k, v]) => [String(k), v])),
        locks: Object.fromEntries([...lockedTabs.entries()].map(([k, v]) => [String(k), v]))
      }
    }).catch(() => {
    });
  }
  async function notifyUser(title, message, priority = 1, id) {
    let now = Date.now();
    if (!id && now - lastNotifAt < 1200 && priority < 2) return null;
    lastNotifAt = now;
    let notifId = id || `fufu-${now}-${Math.random().toString(36).slice(2, 6)}`;
    return chrome.notifications.create(notifId, {
      type: "basic",
      iconUrl: chrome.runtime.getURL("icons/icon-128.png"),
      title,
      message: message.slice(0, 300),
      priority
    }, () => void chrome.runtime.lastError), notifId;
  }
  async function waitForTabUrlCommit(tabId, timeoutMs = 6e3) {
    let initial = await chrome.tabs.get(tabId).catch(() => null);
    if (!initial || !isPendingNavigationTab(initial)) return initial;
    let budget = Math.min(2e4, Math.max(500, timeoutMs)), settled = !1, onUpdated = null, onRemoved = null, timer = null;
    return await new Promise((resolve) => {
      let finish = () => {
        settled || (settled = !0, timer && clearTimeout(timer), onUpdated && chrome.tabs.onUpdated.removeListener(onUpdated), onRemoved && chrome.tabs.onRemoved.removeListener(onRemoved), resolve());
      };
      onUpdated = (id, change, t) => {
        id === tabId && (change.url || t.url || change.status === "complete") && finish();
      }, onRemoved = (id) => {
        id === tabId && finish();
      }, chrome.tabs.onUpdated.addListener(onUpdated), chrome.tabs.onRemoved.addListener(onRemoved), timer = setTimeout(finish, budget), chrome.tabs.get(tabId).then((fresh) => {
        (!fresh || !isPendingNavigationTab(fresh)) && finish();
      }).catch(finish);
    }), chrome.tabs.get(tabId).catch(() => null);
  }
  async function ensureTabReadyForScript(tabId) {
    let tab = await chrome.tabs.get(tabId);
    if (isPendingNavigationTab(tab)) {
      let committed = await waitForTabUrlCommit(tabId, 6e3);
      if (!committed) throw new Error(`\u6807\u7B7E\u9875 ${tabId} \u5DF2\u5173\u95ED`);
      if (tab = committed, isPendingNavigationTab(tab))
        throw new Error(`\u6807\u7B7E\u9875 ${tabId} \u4ECD\u5728\u52A0\u8F7D\uFF08${redactUrl(tab.pendingUrl || "")}\uFF09\uFF0C\u5C1A\u672A\u63D0\u4EA4\u9875\u9762\u6587\u6863\uFF1B\u53EF\u8C03\u7528 wait(loadState: "domcontentloaded") \u7B49\u5F85\u52A0\u8F7D\u5B8C\u6210\u3002`);
    }
    if (isRestrictedTabUrl(tab.url)) throw new Error(`\u7CFB\u7EDF\u9875\u9762\u53D7\u4FDD\u62A4\uFF0C\u65E0\u6CD5\u6CE8\u5165\uFF1A${tab.url || "(empty)"}`);
    if (tab.discarded === !0) {
      let reloaded = await reloadDiscardedTab(tabId);
      reloaded && (tab = reloaded);
    }
    return isTabFrozen(tab) && await wakeFrozenTabViaCdp(tabId), tab;
  }
  async function executeScriptSafe(tabId, injection, timeoutOrOpts = 8e3) {
    await ensureTabReadyForScript(tabId);
    let timeoutMs = typeof timeoutOrOpts == "number" ? timeoutOrOpts : timeoutOrOpts?.timeoutMs ?? 8e3, documentId = typeof timeoutOrOpts == "object" && typeof timeoutOrOpts?.documentId == "string" && timeoutOrOpts.documentId.trim() ? timeoutOrOpts.documentId.trim() : void 0, target = documentId ? { tabId, documentIds: [documentId] } : { tabId }, run = (ms) => withTimeout(
      chrome.scripting.executeScript({
        target,
        ...injection
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
      }),
      ms,
      "scripting.executeScript"
    );
    try {
      return await run(timeoutMs);
    } catch (err) {
      let msg = err instanceof Error ? err.message : String(err);
      if (documentId && /No document|documentId|invalid document|frame/i.test(msg))
        throw new Error("\u76EE\u6807\u9875\u9762\u6587\u6863\u5DF2\u5BFC\u822A\u6216\u5237\u65B0\uFF08documentId \u5DF2\u5931\u6548\uFF09\uFF0C\u8BF7\u91CD\u65B0\u8C03\u7528 state / aria_snapshot \u5B9A\u4F4D\u5143\u7D20\u3002");
      if (!msg.includes("\u8D85\u65F6") || !await wakeFrozenTabViaCdp(tabId)) throw err;
      return await run(Math.min(timeoutMs, 6e3));
    }
  }
  async function ensureScriptInjected(tabId, files, documentId) {
    await executeScriptSafe(tabId, { files }, documentId ? { documentId } : 8e3);
  }
  async function overlayIfPresent(tabId, msg, timeoutMs = 800) {
    try {
      return await withTimeout(chrome.tabs.sendMessage(tabId, msg, { frameId: 0 }), timeoutMs, "overlayIfPresent");
    } catch {
      return null;
    }
  }
  async function ensureOverlay(tabId, timeoutMs = 800) {
    (await overlayIfPresent(tabId, { t: "overlay:ping" }, timeoutMs))?.ok || await executeScriptSafe(tabId, { files: ["content/overlay.js"] }, Math.max(timeoutMs, 2500));
  }
  var overlayCall = async (tabId, msg, timeoutMs = 800) => {
    try {
      let tab = await chrome.tabs.get(tabId).catch(() => null);
      return !tab || isRestrictedTabUrl(tab.url) || tab.discarded === !0 || isTabFrozen(tab) ? null : (await ensureOverlay(tabId, timeoutMs), await withTimeout(chrome.tabs.sendMessage(tabId, msg, { frameId: 0 }), timeoutMs, "overlayCall"));
    } catch {
      return null;
    }
  }, getTabOwner = (tabId) => tabOwners.get(tabId) ?? null, touchSessionTab = (tabId, chatKey) => {
    chatKey && sessionLastTab.get(chatKey) !== tabId && (sessionLastTab.set(chatKey, tabId), persistTabState());
  }, setTabOwner = (tabId, chatKey) => {
    tabOwners.delete(tabId), tabOwners.set(tabId, chatKey), sessionLastTab.set(chatKey, tabId), persistTabState();
  }, findSessionTab = async (chatKey) => {
    await ensureTabStateHydrated();
    let lastId = sessionLastTab.get(chatKey);
    if (typeof lastId == "number") {
      let lastTab = await chrome.tabs.get(lastId).catch(() => null);
      if (lastTab && !isRestrictedTabUrl(effectiveTabUrl(lastTab))) {
        let owner = tabOwners.get(lastId);
        if (!owner || owner === chatKey) return lastTab;
      }
      lastTab || (sessionLastTab.delete(chatKey), tabOwners.delete(lastId), persistTabState());
    }
    let entries = [...tabOwners.entries()].reverse();
    for (let [id, owner] of entries) {
      if (owner !== chatKey) continue;
      let t = await chrome.tabs.get(id).catch(() => null);
      if (t && !isRestrictedTabUrl(effectiveTabUrl(t)))
        return sessionLastTab.set(chatKey, id), persistTabState(), t;
      t || (tabOwners.delete(id), persistTabState());
    }
    return null;
  };
  async function ensureTabInChatGroup(tabId, chatKey, label) {
    await ensureTabStateHydrated();
    try {
      let tab = await chrome.tabs.get(tabId);
      if (isRestrictedTabUrl(effectiveTabUrl(tab)) || tab.pinned) return;
      tabOwners.delete(tabId), tabOwners.set(tabId, chatKey), sessionLastTab.set(chatKey, tabId);
      let groupKey = `${chatKey}:${tab.windowId}`, gid = chatGroups.get(groupKey);
      if (gid !== void 0)
        try {
          (await chrome.tabGroups.get(gid)).windowId !== tab.windowId ? (gid = void 0, chatGroups.delete(groupKey)) : await chrome.tabs.group({ tabIds: [tabId], groupId: gid });
        } catch {
          gid = void 0, chatGroups.delete(groupKey);
        }
      return gid === void 0 && (gid = await chrome.tabs.group({ tabIds: [tabId], createProperties: { windowId: tab.windowId } }), await chrome.tabGroups.update(gid, { title: `FuFuCode \xB7 ${(label || "\u534F\u540C").slice(0, 18)}`, color: "cyan" }), chatGroups.set(groupKey, gid)), persistTabState(), (await chrome.tabGroups.get(gid)).title || "FuFuCode";
    } catch {
      persistTabState();
      return;
    }
  }
  async function setWorkingTab(tabId, label, groupLabel) {
    workingTabs.set(tabId, { label, groupLabel, at: Date.now() }), persistTabState();
    let tab = await chrome.tabs.get(tabId).catch(() => null);
    !tab?.active || tab.discarded || isTabFrozen(tab) || await overlayCall(tabId, { t: "overlay:showWorking", label, groupLabel });
  }
  async function clearWorkingTab(tabId) {
    workingTabs.delete(tabId), persistTabState(), await overlayIfPresent(tabId, { t: "overlay:hideWorking" });
  }
  var getTabLock = (tabId) => lockedTabs.get(tabId) ?? null, consumeUserUnlocked = (tabId) => userUnlockedTabs.delete(tabId);
  function clearTabLockFromUser(tabId) {
    lockedTabs.delete(tabId) && (userUnlockedTabs.add(tabId), persistTabState());
  }
  async function lockTabForSession(tabId, owner, label) {
    await ensureTabStateHydrated();
    let existing = lockedTabs.get(tabId);
    if (existing && existing.owner !== owner)
      throw new Error(`\u6807\u7B7E\u9875 ${tabId} \u5DF2\u88AB\u4F1A\u8BDD (${existing.owner}) \u72EC\u5360\u9501\u5B9A\u3002`);
    userUnlockedTabs.delete(tabId), lockedTabs.set(tabId, { owner, label, at: Date.now() }), persistTabState(), await overlayCall(tabId, { t: "overlay:lock", label: label || "\u72EC\u5360\u64CD\u4F5C" });
  }
  async function unlockTabForSession(tabId, owner) {
    await ensureTabStateHydrated();
    let existing = lockedTabs.get(tabId);
    if (existing && owner && existing.owner !== owner)
      throw new Error(`\u6807\u7B7E\u9875 ${tabId} \u7531\u4F1A\u8BDD (${existing.owner}) \u9501\u5B9A\uFF0C\u65E0\u6CD5\u7531\u5F53\u524D\u4F1A\u8BDD\u89E3\u9501\u3002`);
    lockedTabs.delete(tabId), userUnlockedTabs.delete(tabId), persistTabState(), await overlayIfPresent(tabId, { t: "overlay:unlock" });
  }
  async function restoreWorkingOverlayIfNeeded(tabId) {
    await ensureTabStateHydrated();
    let lock = lockedTabs.get(tabId);
    lock && (Date.now() - lock.at > 6e5 ? (lockedTabs.delete(tabId), persistTabState()) : await overlayCall(tabId, { t: "overlay:lock", label: lock.label || "\u72EC\u5360\u64CD\u4F5C" }));
    let state = workingTabs.get(tabId);
    if (state) {
      if (Date.now() - state.at > 12e4) {
        workingTabs.delete(tabId), persistTabState();
        return;
      }
      await overlayCall(tabId, { t: "overlay:showWorking", label: state.label, groupLabel: state.groupLabel });
    }
  }
  async function groupTabsExplicit(tabIds, title, color) {
    let validIds = [...new Set(tabIds.filter((id) => Number.isFinite(id)))];
    if (!validIds.length) throw new Error("\u7F3A\u5C11\u6709\u6548\u7684 tabIds");
    let tabs2 = (await Promise.all(validIds.map((id) => chrome.tabs.get(id).catch(() => null)))).filter((t) => !!t?.id), byWindow = /* @__PURE__ */ new Map();
    for (let t of tabs2) {
      let wid = t.windowId ?? -1, arr = byWindow.get(wid) ?? [];
      arr.push(t.id), byWindow.set(wid, arr);
    }
    let groupIds = [];
    for (let [windowId, ids] of byWindow.entries()) {
      let gid = await chrome.tabs.group(windowId >= 0 ? { tabIds: ids, createProperties: { windowId } } : { tabIds: ids });
      (title || color) && await chrome.tabGroups.update(gid, {
        ...title ? { title: title.slice(0, 32) } : {},
        ...color ? { color } : {}
      }).catch(() => {
      }), groupIds.push(gid);
    }
    return { ok: !0, groupIds, tabIds: tabs2.map((t) => t.id) };
  }
  async function ungroupTabsExplicit(tabIds) {
    let validIds = [...new Set(tabIds.filter((id) => Number.isFinite(id)))];
    if (!validIds.length) throw new Error("\u7F3A\u5C11\u6709\u6548\u7684 tabIds");
    return await chrome.tabs.ungroup(validIds), { ok: !0, ungrouped: validIds };
  }
  async function removeTabClean(tabId) {
    await chrome.tabs.ungroup(tabId).catch(() => {
    });
    let lastErr;
    for (let i = 0; i < 3; i++)
      try {
        await chrome.tabs.remove(tabId), workingTabs.delete(tabId), tabOwners.delete(tabId), persistTabState();
        return;
      } catch (e) {
        lastErr = e, i < 2 && await new Promise((r) => setTimeout(r, 80 * (i + 1)));
      }
    throw lastErr instanceof Error ? lastErr : new Error(String(lastErr));
  }
  function tabToBrief(t) {
    let url = effectiveTabUrl(t);
    return {
      tabId: t.id ?? -1,
      title: t.title || url || `Tab ${t.id}`,
      url: redactUrl(url),
      favIconUrl: t.favIconUrl,
      active: t.active,
      windowId: t.windowId,
      pinned: t.pinned,
      discarded: t.discarded,
      frozen: isTabFrozen(t),
      groupId: t.groupId,
      status: t.status,
      openerTabId: t.openerTabId,
      inChatKey: typeof t.id == "number" ? tabOwners.get(t.id) ?? null : null
    };
  }
  async function listOpenTabs() {
    return await ensureTabStateHydrated(), (await chrome.tabs.query({})).filter((t) => typeof t.id == "number").map(tabToBrief);
  }
  async function openOrFocusFullTab(windowId) {
    let url = chrome.runtime.getURL("panel.html?mode=fulltab");
    windowId ??= (await chrome.windows.getLastFocused()).id;
    let hit = (await chrome.tabs.query({ url, windowId }))[0];
    if (hit?.id !== void 0) {
      let tab = await chrome.tabs.update(hit.id, { active: !0 });
      return tab?.windowId !== void 0 && await chrome.windows.update(tab.windowId, { focused: !0 }).catch(() => {
      }), tab;
    }
    return chrome.tabs.create({ url, windowId, active: !0 });
  }
  chrome.tabs.onRemoved.addListener((id) => {
    let changed = tabOwners.delete(id) || workingTabs.delete(id) || lockedTabs.delete(id);
    userUnlockedTabs.delete(id);
    for (let [k, v] of sessionLastTab.entries())
      v === id && (sessionLastTab.delete(k), changed = !0);
    changed && persistTabState();
  });

  // src/background/page-context.ts
  function collectOptions(args) {
    let scope = args.scope === void 0 ? "page" : args.scope;
    if (scope !== "page" && scope !== "selection" && scope !== "element") throw new Error("scope \u5FC5\u987B\u662F page\u3001selection \u6216 element");
    let offset = typeof args.offset == "number" && Number.isFinite(args.offset) && args.offset > 0 ? Math.floor(args.offset) : 0, maxChars = typeof args.maxChars == "number" && Number.isFinite(args.maxChars) && args.maxChars >= 200 ? Math.min(48e3, Math.floor(args.maxChars)) : void 0, sessionId = typeof args.sessionId == "string" && args.sessionId.trim() ? args.sessionId.trim() : void 0;
    if (scope !== "element") {
      if (args.selector !== void 0) throw new Error('\u6307\u5B9A selector \u65F6\u8BF7\u4F7F\u7528 scope="element"');
      return { scope, ...offset > 0 ? { offset } : {}, ...maxChars ? { maxChars } : {}, ...sessionId ? { sessionId } : {} };
    }
    if (typeof args.selector != "string" || !args.selector.trim()) throw new Error("\u91C7\u96C6\u5143\u7D20\u9700\u8981 CSS selector");
    return { scope, selector: args.selector.trim(), ...offset > 0 ? { offset } : {}, ...maxChars ? { maxChars } : {}, ...sessionId ? { sessionId } : {} };
  }
  async function collectFrameViaCdp(tabId, options) {
    let expr = `((scope, sel) => {
    if (scope === 'selection') {
      const s = (window.getSelection?.()?.toString() || '').trim();
      if (!s) return { error: 'collect: \u5F53\u524D\u5B50\u5E27\u6CA1\u6709\u9009\u4E2D\u6587\u672C\uFF08scope="selection"\uFF09' };
      return { value: { title: document.title || location.hostname, url: location.href, content: s, devErrors: [] } };
    }
    const root = scope === 'element' ? document.querySelector(sel) : (document.querySelector('article,main,[role="main"]') || document.body || document.documentElement);
    if (!root) return { error: scope === 'element' ? ('collect: \u5B50\u5E27\u4E2D\u672A\u547D\u4E2D\u9009\u62E9\u5668 ' + sel) : 'collect: \u5B50\u5E27\u5C1A\u65E0 DOM \u6839\u8282\u70B9' };
    const text = (root.innerText || root.textContent || '').replace(/\\n{3,}/g, '\\n\\n').trim();
    if (!text) return { error: 'collect: \u5B50\u5E27\u5185\u5BB9\u4E3A\u7A7A' };
    return { value: { title: document.title || location.hostname, url: location.href, content: text, devErrors: [] } };
  })(${JSON.stringify(options.scope ?? "page")}, ${JSON.stringify(options.selector ?? "")})`, payload = (await sendCdpCommand(
      tabId,
      "Runtime.evaluate",
      { expression: expr, returnByValue: !0 },
      { sessionId: options.sessionId }
    ))?.result?.value;
    if (!payload?.value) throw new Error(payload?.error || "\u8DE8\u6E90\u5B50\u5E27\u91C7\u96C6\u5931\u8D25");
    return {
      title: payload.value.title,
      url: redactUrl(payload.value.url),
      content: redactText(payload.value.content),
      devErrors: payload.value.devErrors
    };
  }
  async function collectTabMd(tabId, options, authorizedUrl) {
    if (options?.sessionId) {
      let raw = await collectFrameViaCdp(tabId, options);
      return applyPagination(raw, options);
    }
    let tab = await chrome.tabs.get(tabId);
    if (authorizedUrl && authorizedUrl !== tab.url) throw new Error("\u76EE\u6807\u7F51\u9875\u5DF2\u5207\u6362\uFF0C\u8BF7\u91CD\u65B0\u91C7\u96C6");
    if (isRestrictedTabUrl(tab.url)) throw new Error("\u65E0\u6CD5\u91C7\u96C6\u6D4F\u89C8\u5668\u53D7\u4FDD\u62A4\u9875\u9762");
    await ensureScriptInjected(tabId, ["content/collector.js"]);
    let coreOpts = options ? { scope: options.scope, ...options.selector ? { selector: options.selector } : {} } : null, [{ result } = {}] = await executeScriptSafe(tabId, {
      args: [coreOpts, tab.url],
      func: (spec, expectedUrl) => {
        try {
          return location.href !== expectedUrl ? { error: "\u76EE\u6807\u7F51\u9875\u5DF2\u5207\u6362\uFF0C\u8BF7\u91CD\u65B0\u91C7\u96C6" } : { value: window.__fufucodeCollect?.(spec ?? void 0) };
        } catch (err) {
          return { error: err instanceof Error ? err.message : String(err) };
        }
      }
    }), col = result?.value;
    if (!col) throw new Error(result?.error || "\u9875\u9762\u63D0\u7EAF\u5931\u8D25");
    let content = options?.scope === "selection" ? col.selection : options ? col.markdown : [
      col.devErrors.length ? `## \u5F00\u53D1\u670D\u52A1\u5668\u62A5\u9519
` + col.devErrors.join(`
`) : "",
      col.selection ? `## \u9009\u4E2D\u6587\u672C
` + col.selection : "",
      col.markdown ? `## \u6B63\u6587 Markdown
` + col.markdown : ""
    ].filter(Boolean).join(`

`);
    return applyPagination({ title: col.title, url: col.url, content, devErrors: col.devErrors }, options);
  }
  function applyPagination(data, options) {
    let offset = options?.offset ?? 0, maxChars = options?.maxChars;
    if (offset <= 0 && !maxChars) return data;
    let totalChars = data.content.length, end = maxChars ? offset + maxChars : totalChars, sliced = data.content.slice(offset, end), truncated = end < totalChars;
    return {
      ...data,
      content: sliced,
      totalChars,
      offset,
      truncated,
      ...truncated ? { nextOffset: end } : {}
    };
  }

  // src/background/reverse-host.ts
  function isReverseCapableHost(host) {
    return !!(host && host.hostType !== "native" && /^https?:\/\//i.test(host.url || ""));
  }
  function reverseHostKey(host) {
    return isReverseCapableHost(host) ? `${host.id}|${host.url}|${host.token || ""}` : null;
  }
  function pickReverseHost(hosts, preferredHostId) {
    let candidates = hosts.filter(isReverseCapableHost);
    if (!candidates.length) return null;
    if (preferredHostId) {
      let preferred = candidates.find((h) => h.id === preferredHostId);
      if (preferred) return preferred;
    }
    return candidates.find((h) => h.hostType === "host") ?? candidates.find((h) => h.hostType === "app" || h.hostType === "fui") ?? candidates[0] ?? null;
  }

  // src/background/capture.ts
  var GIF_FRAMES_KEY = "fufucode.gifFrames.v1", gifFrames = /* @__PURE__ */ new Map(), gifHydrate = null, offscreenInit = null;
  async function ensureGifHydrated() {
    return gifHydrate || (gifHydrate = (async () => {
      try {
        let s = (await chrome.storage.session.get(GIF_FRAMES_KEY))[GIF_FRAMES_KEY];
        if (s && typeof s == "object")
          for (let [k, arr] of Object.entries(s))
            Array.isArray(arr) && gifFrames.set(k, arr.filter((x) => typeof x == "string"));
      } catch {
      }
    })(), gifHydrate);
  }
  function persistGifFrames() {
    let totalChars = 0;
    for (let arr of gifFrames.values()) for (let f of arr) totalChars += f.length;
    if (totalChars > 65e5)
      for (let arr of gifFrames.values())
        for (; totalChars > 6e6 && arr.length > 1; ) totalChars -= arr.shift().length;
    chrome.storage.session.set({ [GIF_FRAMES_KEY]: Object.fromEntries(gifFrames.entries()) }).catch(() => {
    });
  }
  async function recordRunScreenshot(key, url) {
    await ensureGifHydrated();
    let arr = gifFrames.get(key) ?? [];
    arr.push(url), arr.length > 30 && arr.shift(), gifFrames.set(key, arr), persistGifFrames();
  }
  async function getRunScreenshots(key) {
    return await ensureGifHydrated(), [...gifFrames.get(key) ?? []];
  }
  async function captureVisibleTabPng(tabId) {
    let tab = await chrome.tabs.get(tabId);
    if (tab.windowId === void 0) throw new Error("\u6807\u7B7E\u9875\u7F3A\u5C11\u6240\u5C5E\u7A97\u53E3");
    await overlayIfPresent(tabId, { t: "overlay:conceal" });
    let verify = async () => {
      let now = await chrome.tabs.get(tabId);
      if (!now.active || now.windowId !== tab.windowId || now.url !== tab.url || isRestrictedTabUrl(now.url))
        throw new Error("\u622A\u56FE\u76EE\u6807\u5DF2\u5207\u6362\uFF0C\u8BF7\u91CD\u65B0\u9009\u62E9");
    };
    try {
      await verify();
      let image = await chrome.tabs.captureVisibleTab(tab.windowId, { format: "png" });
      return await verify(), image;
    } finally {
      await overlayIfPresent(tabId, { t: "overlay:reveal" });
    }
  }
  async function cropAndAnnotate(srcUrl, rect, strokes) {
    let bmp = await createImageBitmap(await (await fetch(srcUrl)).blob());
    try {
      let scaleX = rect.vw && rect.vw > 0 ? bmp.width / rect.vw : rect.dpr && rect.dpr > 0 ? rect.dpr : 1, scaleY = rect.vh && rect.vh > 0 ? bmp.height / rect.vh : scaleX, sx = Math.max(0, Math.min(bmp.width - 1, Math.round(rect.x * scaleX))), sy = Math.max(0, Math.min(bmp.height - 1, Math.round(rect.y * scaleY))), sw = Math.max(1, Math.min(bmp.width - sx, Math.round(rect.width * scaleX))), sh = Math.max(1, Math.min(bmp.height - sy, Math.round(rect.height * scaleY))), cv = new OffscreenCanvas(sw, sh), ctx = cv.getContext("2d");
      if (ctx.drawImage(bmp, sx, sy, sw, sh, 0, 0, sw, sh), strokes?.length) {
        let avgScale = (scaleX + scaleY) / 2;
        ctx.lineCap = "round", ctx.lineJoin = "round", ctx.lineWidth = Math.max(2, 3 * avgScale);
        for (let s of strokes)
          if (ctx.strokeStyle = s.color || "#4BBCE0", ctx.fillStyle = s.color || "#4BBCE0", s.kind === "pen" && s.points.length)
            ctx.beginPath(), s.points.forEach((p, i) => ctx[i ? "lineTo" : "moveTo"](p.x * scaleX - sx, p.y * scaleY - sy)), ctx.stroke();
          else if (s.kind === "rect" && s.points.length >= 2) {
            let [a, b] = s.points;
            ctx.strokeRect(
              Math.min(a.x, b.x) * scaleX - sx,
              Math.min(a.y, b.y) * scaleY - sy,
              Math.abs(b.x - a.x) * scaleX,
              Math.abs(b.y - a.y) * scaleY
            );
          } else if (s.kind === "text" && s.text && s.points.length) {
            let tx = s.points[0].x * scaleX - sx, ty = s.points[0].y * scaleY - sy;
            ctx.font = `600 ${Math.round(14 * avgScale)}px "Segoe UI", system-ui, sans-serif`, ctx.lineWidth = Math.max(2.5, 3.5 * avgScale), ctx.strokeStyle = "rgba(15, 23, 34, 0.9)", ctx.strokeText(s.text, tx, ty), ctx.fillText(s.text, tx, ty), ctx.lineWidth = Math.max(2, 3 * avgScale);
          }
      }
      let buf = await (await cv.convertToBlob({ type: "image/png" })).arrayBuffer(), bytes = new Uint8Array(buf), bin = "";
      for (let i = 0; i < bytes.length; i += 32768) bin += String.fromCharCode(...bytes.subarray(i, i + 32768));
      return `data:image/png;base64,${btoa(bin)}`;
    } finally {
      bmp.close?.();
    }
  }
  async function probeMainWorldFramework(tabId, x, y, selector) {
    try {
      return (await chrome.scripting.executeScript({
        target: { tabId },
        world: "MAIN",
        args: [x, y, selector || ""],
        func: (px, py, sel) => {
          let el = ((cx, cy) => {
            let doc = document, lx = cx, ly = cy;
            for (let d = 0; d < 8; d++) {
              let hit = doc.elementFromPoint(lx, ly);
              if (!hit || hit.tagName === "FUFUCODE-RELAY-OVERLAY") return null;
              if (hit.shadowRoot) {
                let inner = hit.shadowRoot.elementFromPoint(lx, ly);
                if (inner && inner !== hit) {
                  doc = hit.shadowRoot;
                  continue;
                }
              }
              if (hit.tagName === "IFRAME")
                try {
                  let idoc = hit.contentDocument;
                  if (idoc) {
                    let ir = hit.getBoundingClientRect();
                    lx -= ir.left, ly -= ir.top, doc = idoc;
                    continue;
                  }
                } catch {
                }
              return hit;
            }
            return null;
          })(px, py) || (sel ? (() => {
            try {
              return document.querySelector(sel);
            } catch {
              return null;
            }
          })() : null);
          if (!el) return { kind: "unknown", componentChain: [] };
          let chain = [], sourceFile, lineNumber, fk = Object.keys(el).find((k) => k.startsWith("__reactFiber$") || k.startsWith("__reactInternalInstance$")), f = fk ? el[fk] : null;
          if (f) {
            for (let i = 0; i < 24 && f; i++, f = f.return) {
              let t = f.type, n = typeof t == "function" ? t.displayName || t.name : t?.displayName || t?.type?.displayName || t?.type?.name || t?.render?.displayName || t?.render?.name;
              if (n && !chain.includes(n) && chain.push(n), !sourceFile && f._debugSource && (sourceFile = f._debugSource.fileName, lineNumber = f._debugSource.lineNumber), !sourceFile && typeof f._debugStack?.stack == "string") {
                let m = /\((?:https?:\/\/[^/]+)?([^():\s]+):(\d+):\d+\)/.exec(f._debugStack.stack);
                m && (sourceFile = m[1], lineNumber = Number(m[2]));
              }
            }
            return { kind: "react", componentName: chain[0], componentChain: chain, sourceFile, lineNumber };
          }
          let v = el.__vueParentComponent || el.__vue__;
          if (v) {
            for (let i = 0; i < 16 && v; i++, v = v.parent || v.$parent) {
              let opts = v.type || v.$options, n = opts?.name || opts?.__name;
              n && !chain.includes(n) && chain.push(n), !sourceFile && opts?.__file && (sourceFile = opts.__file);
            }
            return { kind: "vue", componentName: chain[0], componentChain: chain, sourceFile, lineNumber };
          }
          return { kind: "unknown", componentChain: [] };
        }
      }))?.[0]?.result ?? { kind: "unknown", componentChain: [] };
    } catch {
      return { kind: "unknown", componentChain: [] };
    }
  }
  async function pickOnPage(tabId, from, pick) {
    let page = await chrome.tabs.get(tabId);
    if (isRestrictedTabUrl(page.url)) throw new Error("\u65E0\u6CD5\u5728\u53D7\u4FDD\u62A4\u7684\u6807\u7B7E\u9875\u4E0A\u62FE\u53D6");
    page.active || await chrome.tabs.update(tabId, { active: !0 }), await chrome.windows.update(page.windowId, { focused: !0 });
    try {
      return await pick(tabId);
    } finally {
      if (from?.id && from.active && from.url?.startsWith(chrome.runtime.getURL("panel.html"))) {
        let [current, origin] = await Promise.all([chrome.tabs.get(tabId).catch(() => null), chrome.tabs.get(from.id).catch(() => null)]);
        current?.active && origin?.url === from.url && (await chrome.windows.getLastFocused()).id === page.windowId && (await chrome.tabs.update(from.id, { active: !0 }).catch(() => {
        }), from.windowId !== page.windowId && await chrome.windows.update(from.windowId, { focused: !0 }).catch(() => {
        }));
      }
    }
  }
  async function runInspectProPick(tabId) {
    await ensureOverlay(tabId);
    let picked = await chrome.tabs.sendMessage(tabId, { t: "overlay:pickElement" });
    if (!picked || picked.cancelled || !picked.rect || !picked.point) return { cancelled: !0 };
    await ensureScriptInjected(tabId, ["content/inspect-pro.js"]);
    let base = (await chrome.scripting.executeScript({ target: { tabId }, args: [{ x: picked.point.x, y: picked.point.y, selector: picked.selector }], func: (p) => window.__fufucodeInspectPro?.(p) ?? null }))?.[0]?.result;
    if (!base) return { cancelled: !0 };
    let [framework, shot] = await Promise.all([probeMainWorldFramework(tabId, picked.point.x, picked.point.y, base.selector), captureVisibleTabPng(tabId)]), screenshotDataUrl = await cropAndAnnotate(shot, {
      x: Math.max(0, picked.rect.x - 10),
      y: Math.max(0, picked.rect.y - 10),
      width: picked.rect.width + 20,
      height: picked.rect.height + 20,
      dpr: picked.rect.dpr,
      vw: picked.rect.vw,
      vh: picked.rect.vh
    });
    return { ...base, framework, screenshotDataUrl, screenshotMimeType: "image/png" };
  }
  async function runRegionCapturePick(tabId) {
    await ensureOverlay(tabId);
    let picked = await chrome.tabs.sendMessage(tabId, { t: "overlay:pickRegion" });
    if (!picked || picked.cancelled || !picked.rect) return { cancelled: !0 };
    let shot = await captureVisibleTabPng(tabId);
    return { dataUrl: picked.fullViewport && !picked.strokes?.length ? shot : await cropAndAnnotate(shot, picked.rect, picked.strokes), note: picked.note, rect: picked.rect };
  }
  async function encodeFramesToGif(frames, delayMs = 700, maxWidth = 960) {
    if (!frames.length) throw new Error("\u6682\u65E0\u8FD0\u884C\u622A\u56FE\u53EF\u751F\u6210 GIF");
    await chrome.offscreen.hasDocument() || await (offscreenInit ??= chrome.offscreen.createDocument({ url: "offscreen.html", reasons: [chrome.offscreen.Reason.DOM_SCRAPING], justification: "GIF encode" }).finally(() => {
      offscreenInit = null;
    }));
    let r = await chrome.runtime.sendMessage({ target: "offscreen", t: "gif:encode", frames, delayMs, maxWidth });
    if (!r?.ok || !r.dataUrl) throw new Error(r?.error || "GIF \u7F16\u7801\u5931\u8D25");
    return r.dataUrl;
  }

  // src/background/cdp-actions.ts
  var VK_MAP = {
    backspace: { code: "Backspace", vk: 8 },
    tab: { code: "Tab", vk: 9 },
    enter: { code: "Enter", vk: 13, text: "\r" },
    return: { code: "Enter", vk: 13, text: "\r" },
    escape: { code: "Escape", vk: 27 },
    esc: { code: "Escape", vk: 27 },
    space: { code: "Space", vk: 32, text: " " },
    " ": { code: "Space", vk: 32, text: " " },
    pageup: { code: "PageUp", vk: 33 },
    pagedown: { code: "PageDown", vk: 34 },
    end: { code: "End", vk: 35 },
    home: { code: "Home", vk: 36 },
    arrowleft: { code: "ArrowLeft", vk: 37 },
    left: { code: "ArrowLeft", vk: 37 },
    arrowup: { code: "ArrowUp", vk: 38 },
    up: { code: "ArrowUp", vk: 38 },
    arrowright: { code: "ArrowRight", vk: 39 },
    right: { code: "ArrowRight", vk: 39 },
    arrowdown: { code: "ArrowDown", vk: 40 },
    down: { code: "ArrowDown", vk: 40 },
    insert: { code: "Insert", vk: 45 },
    delete: { code: "Delete", vk: 46 }
  };
  for (let i = 1; i <= 12; i++) VK_MAP[`f${i}`] = { code: `F${i}`, vk: 111 + i };
  function modifierMask(a) {
    return (a.alt ? 1 : 0) | (a.ctrl ? 2 : 0) | (a.meta ? 4 : 0) | (a.shift ? 8 : 0);
  }
  function resolveKeyDef(rawKey) {
    let mapped = VK_MAP[rawKey.trim().toLowerCase()];
    if (mapped)
      return {
        key: mapped.code === "Space" ? " " : mapped.code,
        code: mapped.code,
        windowsVirtualKeyCode: mapped.vk,
        text: mapped.text ?? ""
      };
    if (rawKey.length === 1) {
      let ch = rawKey, upper = ch.toUpperCase(), isAlpha = upper >= "A" && upper <= "Z", isDigit = ch >= "0" && ch <= "9";
      return {
        key: ch,
        code: isAlpha ? `Key${upper}` : isDigit ? `Digit${ch}` : "",
        windowsVirtualKeyCode: ch.charCodeAt(0) <= 127 ? upper.charCodeAt(0) : 0,
        text: ch
      };
    }
    return { key: rawKey, code: rawKey, windowsVirtualKeyCode: 0, text: "" };
  }
  async function dispatchCdpKey(tabId, rawKey, modifiers = 0) {
    let def = resolveKeyDef(rawKey), text = (modifiers & 7) === 0 ? def.text : "";
    await sendCdpCommand(tabId, "Input.dispatchKeyEvent", {
      type: text ? "keyDown" : "rawKeyDown",
      key: def.key,
      code: def.code || void 0,
      windowsVirtualKeyCode: def.windowsVirtualKeyCode,
      modifiers,
      ...text ? { text, unmodifiedText: text } : {}
    }, { focusEmulation: !0 }), await sendCdpCommand(tabId, "Input.dispatchKeyEvent", {
      type: "keyUp",
      key: def.key,
      code: def.code || void 0,
      windowsVirtualKeyCode: def.windowsVirtualKeyCode,
      modifiers
    }, { focusEmulation: !0 });
  }
  function throwIfDialogOpen(tabId, action) {
    let dlg = getPendingDialog(tabId);
    if (dlg?.open)
      throw new Error(`${action}: \u9875\u9762\u5B58\u5728\u672A\u5904\u7406\u7684 ${dlg.type} \u5F39\u7A97 ("${dlg.message.slice(0, 100)}")\uFF0C\u8BF7\u5148\u8C03\u7528 dialog \u52A8\u4F5C\u5904\u7406\u3002`);
  }
  async function resolveTargetInDom(tabId, args, opts) {
    let documentId = typeof args.documentId == "string" && args.documentId.trim() ? args.documentId.trim() : void 0, explicitSessionId = typeof args.sessionId == "string" && args.sessionId.trim() ? args.sessionId.trim() : void 0;
    if (!explicitSessionId) {
      await ensureScriptInjected(tabId, ["content/dom-agent.js"], documentId);
      let probeArgs = { ...args, ...opts?.focus ? { focus: !0 } : {}, ...opts?.selectAll ? { selectAll: !0 } : {}, ...opts?.collapseEnd ? { collapseEnd: !0 } : {} }, res = (await executeScriptSafe(tabId, {
        args: [probeArgs],
        func: (a) => window.__fufucodeDomAgent?.prepareTarget(a) ?? { found: !1 }
      }, documentId ? { documentId } : void 0))?.[0]?.result;
      if (res?.found && typeof res.x == "number" && typeof res.y == "number") return res;
    }
    let selector = typeof args.selector == "string" ? args.selector.trim() : "";
    if (selector && !/^(aria-ref=|xpath\/|e\d+$)/i.test(selector)) {
      let allChildren = listChildCdpSessions(tabId), children = explicitSessionId ? allChildren.filter((c) => c.sessionId === explicitSessionId) : allChildren, targets = children.length ? children : explicitSessionId ? [{ sessionId: explicitSessionId, targetId: "" }] : [];
      for (let child of targets) {
        let val = (await sendCdpCommand(
          tabId,
          "Runtime.evaluate",
          {
            expression: `((s,f)=>{
            let el=null;
            if(s.startsWith('text/')){
              const needle=s.slice(5).trim().replace(/^["']|["']$/g,'').toLowerCase();
              for(const n of document.querySelectorAll('button,a,input,select,textarea,[role],label,span,div,p,li')){
                const t=(n.getAttribute('aria-label')||n.innerText||n.textContent||n.value||'').replace(/\\s+/g,' ').trim().toLowerCase();
                if(t && t.includes(needle)){ el=n; break; }
              }
            } else if(s.startsWith('aria/')){
              const needle=s.slice(5).trim().toLowerCase();
              for(const n of document.querySelectorAll('*')){
                const t=(n.getAttribute('aria-label')||n.getAttribute('title')||n.getAttribute('placeholder')||'').trim().toLowerCase();
                if(t && t.includes(needle)){ el=n; break; }
              }
            } else {
              try { el=document.querySelector(s); } catch { el=null; }
            }
            if(!el)return {found:false};
            el.scrollIntoView({block:'center',inline:'center',behavior:'instant'});
            if(f)el.focus?.();
            const r=el.getBoundingClientRect();
            return {found:r.width>0&&r.height>0,x:r.left+r.width/2,y:r.top+r.height/2,width:r.width,height:r.height,text:(el.innerText||el.textContent||'').trim().slice(0,80)};
          })(${JSON.stringify(selector)},${opts?.focus ? "true" : "false"})`,
            returnByValue: !0
          },
          { sessionId: child.sessionId }
        ).catch(() => null))?.result?.value;
        if (val?.found && typeof val.x == "number" && typeof val.y == "number") {
          if (child.targetId) {
            let owner = await sendCdpCommand(tabId, "DOM.getFrameOwner", { frameId: child.targetId }).catch(() => null);
            if (owner?.backendNodeId) {
              let q = (await sendCdpCommand(tabId, "DOM.getBoxModel", { backendNodeId: owner.backendNodeId }).catch(() => null))?.model?.content;
              if (q && q.length >= 2) return { ...val, x: val.x + q[0], y: val.y + q[1] };
            }
          }
          return val;
        }
      }
    }
    return null;
  }
  async function resolvePointerCoordinates(tabId, args, suffix) {
    let scoped = suffix ? {
      selector: args[`${suffix}Selector`],
      ref: args[`${suffix}Ref`],
      x: args[`${suffix}X`],
      y: args[`${suffix}Y`]
    } : args;
    if (scoped.selector === void 0 && scoped.ref === void 0 && typeof scoped.x == "number" && typeof scoped.y == "number")
      return { x: scoped.x, y: scoped.y };
    let hit = await resolveTargetInDom(tabId, scoped);
    if (!hit || typeof hit.x != "number" || typeof hit.y != "number")
      throw new Error(`\u672A\u627E\u5230\u76EE\u6807\u9875\u9762\u5143\u7D20${suffix ? ` (${suffix})` : ""}\uFF0C\u8BF7\u5237\u65B0\u72B6\u6001\u6216 aria_snapshot\u3002`);
    return { x: hit.x, y: hit.y, text: hit.text };
  }
  async function waitForTabNavigation(tabId, waitUntil = "load", timeoutMs = 15e3) {
    let deadline = Date.now() + Math.min(3e4, Math.max(500, timeoutMs)), target = waitUntil.toLowerCase(), quietSince = 0;
    for (; Date.now() < deadline; ) {
      throwIfDialogOpen(tabId, "wait");
      let t = await chrome.tabs.get(tabId).catch(() => null);
      if (!t) throw new Error(`\u6807\u7B7E\u9875 ${tabId} \u5DF2\u5173\u95ED`);
      if (target === "domcontentloaded") {
        let rs = await executeScriptSafe(tabId, { func: () => document.readyState }, 2e3).then((r) => r?.[0]?.result).catch(() => "");
        if (rs === "interactive" || rs === "complete") return;
      } else if (t.status === "complete") {
        if (!target.startsWith("networkidle")) return;
        if ((isDebuggerAttached(tabId) ? getInflightNetworkCount(tabId) : 0) <= (target === "networkidle2" ? 2 : 0)) {
          if (quietSince || (quietSince = Date.now()), Date.now() - quietSince >= 450) return;
        } else
          quietSince = 0;
      } else
        quietSince = 0;
      await new Promise((r) => setTimeout(r, 80));
    }
  }
  async function resolveFileInputObjectId(tabId, args) {
    let selector = typeof args.selector == "string" ? args.selector : "", expr = selector ? `document.querySelector(${JSON.stringify(selector)})` : `(function(){const list=document.querySelectorAll('input[type="file"]');return list.length===1?list[0]:null;})()`, evalRes = await sendCdpCommand(
      tabId,
      "Runtime.evaluate",
      { expression: expr, returnByValue: !1 }
    ), objectId = evalRes?.result?.objectId;
    if (!objectId || evalRes.result?.subtype === "null")
      throw new Error(selector ? `\u672A\u627E\u5230\u5339\u914D\u6587\u4EF6\u8F93\u5165\u6846\uFF1A${selector}` : "\u672A\u627E\u5230\u552F\u4E00\u7684 input[type=file] \u5143\u7D20\uFF0C\u8BF7\u63D0\u4F9B selector\u3002");
    return objectId;
  }
  async function runCdpEnhancedAction(tab, action, args, sessionKey) {
    let tabId = tab.id, act = action.toLowerCase();
    if (act === "cdp_targets")
      return {
        ok: !0,
        tabId,
        attached: isDebuggerAttached(tabId),
        attachedTabIds: listAttachedDebuggerTabs(),
        childSessions: listChildCdpSessions(tabId)
      };
    if (act === "cdp_detach")
      return await detachDebuggerHolder(tabId, "automation"), { ok: !0, detachedTabId: tabId, stillAttached: isDebuggerAttached(tabId) };
    if (act === "cdp") {
      let method = typeof args.method == "string" ? args.method.trim() : "";
      if (!method) return { ok: !1, error: "cdp \u52A8\u4F5C\u7F3A\u5C11 method \u53C2\u6570" };
      let params = args.params && typeof args.params == "object" && !Array.isArray(args.params) ? args.params : {}, sessionId = typeof args.sessionId == "string" && args.sessionId ? args.sessionId : void 0, result = await sendCdpCommand(tabId, method, params, {
        sessionId,
        clearForeignFrames: args.clearForeignFrames === !0,
        timeoutMs: typeof args.timeoutMs == "number" ? args.timeoutMs : void 0
      });
      return { ok: !0, method, sessionId, result };
    }
    if (act === "state" || act === "snapshot") {
      await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
      let inj = (await executeScriptSafe(tabId, {
        func: () => window.__fufucodeDomAgent?.getState() ?? null
      }))?.[0], raw = inj?.result, documentId2 = inj?.documentId;
      if (!raw) return { ok: !1, error: "\u8BFB\u53D6\u9875\u9762\u72B6\u6001\u5931\u8D25" };
      let zoom = await chrome.tabs.getZoom(tabId).catch(() => 1), vp = raw.viewport && typeof raw.viewport == "object" ? raw.viewport : {}, pendingDialog = getPendingDialog(tabId), diag = getTabDiagnostics(tabId), frames = listChildCdpSessions(tabId), aria;
      return args.aria === !0 && (aria = (await executeScriptSafe(tabId, {
        args: [args],
        func: (a) => window.__fufucodeDomAgent?.ariaSnapshot(a) ?? null
      }))?.[0]?.result), {
        ok: !0,
        state: {
          ...raw,
          tabId,
          ...documentId2 ? { documentId: documentId2 } : {},
          viewport: { ...vp, zoom },
          cdpAttached: diag.attached,
          pendingDialog,
          consoleErrorCount: diag.consoleErrors.length,
          networkFailureCount: diag.networkFailures.length,
          childFrames: frames.length,
          ...frames.length > 0 ? { frames: frames.map((f) => ({ sessionId: f.sessionId, type: f.type, url: f.url })) } : {},
          ...aria ? { ariaSnapshot: aria } : {}
        }
      };
    }
    if (act === "aria_snapshot") {
      if (throwIfDialogOpen(tabId, act), typeof args.sessionId == "string" && args.sessionId.trim()) {
        let sid = args.sessionId.trim(), maxDepth = Math.min(18, Math.max(2, Number(args.maxDepth ?? args.depth) || 10)), rootSel = typeof args.selector == "string" ? args.selector : "", val = (await sendCdpCommand(
          tabId,
          "Runtime.evaluate",
          {
            expression: `((sel,maxD)=>{
            const root=(sel?document.querySelector(sel):null)||document.body||document.documentElement;
            if(!root)return null;
            const lines=[];let idx=0;
            const walk=(el,d)=>{
              if(d>maxD||lines.length>=220)return;
              const tag=el.tagName;
              if(tag==='SCRIPT'||tag==='STYLE'||tag==='NOSCRIPT')return;
              const r=el.getBoundingClientRect();
              if(r.width<=0||r.height<=0)return;
              const role=el.getAttribute('role')||(tag==='A'&&el.hasAttribute('href')?'link':tag==='BUTTON'?'button':tag==='INPUT'?'textbox':tag==='SELECT'?'combobox':tag==='TEXTAREA'?'textbox':/^H[1-6]$/.test(tag)?'heading':null);
              let nd=d;
              if(role){
                const ref='e'+(++idx);
                const name=(el.getAttribute('aria-label')||el.innerText||el.textContent||el.value||'').replace(/\\s+/g,' ').trim().slice(0,90);
                lines.push('  '.repeat(d)+'- '+role+(name?' '+JSON.stringify(name):'')+' [ref='+ref+']');
                nd=d+1;
              }
              for(const ch of Array.from(el.children))walk(ch,nd);
            };
            walk(root,0);
            return {url:location.href,title:document.title,snapshot:lines.join('\\n'),refCount:idx};
          })(${JSON.stringify(rootSel)},${maxDepth})`,
            returnByValue: !0
          },
          { sessionId: sid }
        ))?.result?.value;
        return val ? { ok: !0, tabId, sessionId: sid, url: redactUrl(val.url), title: val.title, snapshot: redactText(val.snapshot), refCount: val.refCount } : { ok: !1, error: "\u8DE8\u6E90\u5B50\u5E27 aria_snapshot \u751F\u6210\u5931\u8D25" };
      }
      await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
      let inj = (await executeScriptSafe(tabId, {
        args: [args],
        func: (a) => window.__fufucodeDomAgent?.ariaSnapshot(a) ?? null
      }))?.[0], aria = inj?.result, documentId2 = inj?.documentId;
      if (!aria) return { ok: !1, error: "aria_snapshot \u751F\u6210\u5931\u8D25" };
      let frames = listChildCdpSessions(tabId);
      return {
        ok: !0,
        tabId,
        ...documentId2 ? { documentId: documentId2 } : {},
        pendingDialog: getPendingDialog(tabId),
        ...frames.length > 0 ? { frames: frames.map((f) => ({ sessionId: f.sessionId, type: f.type, url: f.url })) } : {},
        ...aria
      };
    }
    if (act === "find") {
      let documentId2 = typeof args.documentId == "string" && args.documentId.trim() ? args.documentId.trim() : void 0;
      await ensureScriptInjected(tabId, ["content/dom-agent.js"], documentId2);
      let inj = (await executeScriptSafe(tabId, {
        args: [args],
        func: (a) => window.__fufucodeDomAgent?.findElements(a) ?? null
      }, documentId2 ? { documentId: documentId2 } : void 0))?.[0], found = inj?.result;
      if (!found) return { ok: !1, error: "find \u6267\u884C\u5931\u8D25" };
      let foundDocId = inj?.documentId;
      if (found.matches.length === 0 && typeof args.query == "string" && args.query.trim()) {
        let needle = args.query.trim().toLowerCase(), childHits = [];
        for (let child of listChildCdpSessions(tabId)) {
          let res2 = await sendCdpCommand(
            tabId,
            "Runtime.evaluate",
            {
              expression: `((q)=>{const out=[];for(const el of document.querySelectorAll('a[href],button,input,select,textarea,[role],h1,h2,h3,label')){const t=(el.getAttribute('aria-label')||el.innerText||el.textContent||el.value||'').replace(/\\s+/g,' ').trim();if(t&&t.toLowerCase().includes(q)){out.push({tag:el.tagName.toLowerCase(),text:t.slice(0,100)});if(out.length>=10)break;}}return out;})(${JSON.stringify(needle)})`,
              returnByValue: !0
            },
            { sessionId: child.sessionId }
          ).catch(() => null);
          for (let h of res2?.result?.value ?? [])
            childHits.push({ sessionId: child.sessionId, url: child.url, tag: h.tag, text: redactText(h.text) });
        }
        if (childHits.length > 0)
          return { ok: !0, tabId, ...foundDocId ? { documentId: foundDocId } : {}, ...found, childFrameMatches: childHits };
      }
      return { ok: !0, tabId, ...foundDocId ? { documentId: foundDocId } : {}, ...found };
    }
    if (act === "performance") {
      let op = String(args.op || "vitals").toLowerCase(), timeoutMs = typeof args.timeoutMs == "number" ? args.timeoutMs : void 0;
      return op === "start_trace" ? await startPerformanceTrace(tabId, {
        reload: args.reload === !0,
        categories: typeof args.categories == "string" ? args.categories : void 0,
        timeoutMs
      }) : op === "stop_trace" ? await stopPerformanceTrace(tabId, timeoutMs) : await collectPerformanceVitals(tabId, timeoutMs);
    }
    if (act === "heap")
      return await runHeapAction(tabId, {
        op: typeof args.op == "string" ? args.op : "snapshot",
        label: typeof args.label == "string" ? args.label : void 0,
        gc: args.gc !== !1,
        topN: typeof args.topN == "number" ? args.topN : void 0,
        timeoutMs: typeof args.timeoutMs == "number" ? args.timeoutMs : void 0
      });
    if (act === "lock") {
      let label = typeof args.label == "string" ? args.label : typeof args.reason == "string" ? args.reason : void 0;
      return await lockTabForSession(tabId, sessionKey, label), { ok: !0, tabId, locked: !0, owner: sessionKey };
    }
    if (act === "unlock")
      return await unlockTabForSession(tabId, sessionKey), { ok: !0, tabId, locked: !1 };
    if (act === "inspect") {
      let documentId2 = typeof args.documentId == "string" && args.documentId.trim() ? args.documentId.trim() : void 0, x = typeof args.x == "number" ? args.x : void 0, y = typeof args.y == "number" ? args.y : void 0, resolvedSelector = typeof args.selector == "string" ? args.selector.trim() : void 0;
      if (x === void 0 || y === void 0) {
        let hit = await resolveTargetInDom(tabId, args);
        hit && typeof hit.x == "number" && typeof hit.y == "number" && (x = hit.x, y = hit.y, !resolvedSelector && hit.selector && (resolvedSelector = hit.selector));
      }
      await ensureScriptInjected(tabId, ["content/inspect-pro.js"], documentId2);
      let base = (await executeScriptSafe(tabId, {
        args: [{ x, y, selector: resolvedSelector }],
        func: (p) => window.__fufucodeInspectPro?.(p) ?? null
      }, documentId2 ? { documentId: documentId2 } : void 0))?.[0]?.result;
      if (!base) return { ok: !1, error: "inspect \u672A\u627E\u5230\u5339\u914D\u5143\u7D20\uFF0C\u8BF7\u63D0\u4F9B\u6709\u6548 selector\u3001ref \u6216 (x, y) \u5750\u6807\u3002" };
      let rect = base.rect, probeX = x ?? (rect?.x ?? 0) + (rect?.width ?? 0) / 2, probeY = y ?? (rect?.y ?? 0) + (rect?.height ?? 0) / 2, framework = await probeMainWorldFramework(tabId, probeX, probeY, typeof base.selector == "string" ? base.selector : resolvedSelector);
      return { ok: !0, tabId, url: redactUrl(tab.url || ""), ...base, framework };
    }
    if (act === "get_dom" && typeof args.sessionId == "string" && args.sessionId.trim()) {
      let sid = args.sessionId.trim(), maxText = Math.max(200, Math.min(5e4, Number(args.maxText) || 8e3)), maxHtml = Math.max(200, Math.min(8e4, Number(args.maxHtml) || 2e4)), sel = typeof args.selector == "string" ? args.selector : "", v = (await sendCdpCommand(
        tabId,
        "Runtime.evaluate",
        {
          expression: `((s,mt,mh)=>{const root=(s?document.querySelector(s):null)||document.body||document.documentElement;if(!root)return null;return {url:location.href,title:document.title,text:(root.innerText||root.textContent||'').slice(0,mt),html:root.outerHTML.slice(0,mh)};})(${JSON.stringify(sel)},${maxText},${maxHtml})`,
          returnByValue: !0
        },
        { sessionId: sid }
      ))?.result?.value;
      return v ? { ok: !0, tabId, sessionId: sid, url: redactUrl(v.url), title: v.title, text: redactText(v.text), html: redactText(v.html) } : { ok: !1, error: "\u8DE8\u6E90\u5B50\u5E27\u8BFB\u53D6 DOM \u5931\u8D25" };
    }
    if (act === "back" || act === "forward" || act === "reload") {
      act === "back" ? await chrome.tabs.goBack(tabId) : act === "forward" ? await chrome.tabs.goForward(tabId) : await chrome.tabs.reload(tabId, { bypassCache: args.bypassCache === !0 }), await waitForTabNavigation(tabId, String(args.waitUntil || "load"), Number(args.timeoutMs) || 15e3).catch(() => {
      });
      let updated = await chrome.tabs.get(tabId).catch(() => tab);
      return { ok: !0, action: act, tabId, url: redactUrl(updated.url || ""), title: updated.title || "" };
    }
    if (act === "dialog") {
      let dlg = getPendingDialog(tabId);
      if (args.status === !0) return { ok: !0, dialog: dlg ?? { open: !1 } };
      let accept = args.accept !== void 0 ? args.accept !== !1 : String(args.decision || "accept").toLowerCase() !== "dismiss", promptText = typeof args.promptText == "string" ? args.promptText : typeof args.text == "string" ? args.text : void 0;
      try {
        await sendCdpCommand(tabId, "Page.handleJavaScriptDialog", {
          accept,
          ...promptText !== void 0 ? { promptText } : {}
        });
      } catch (e) {
        let msg = e instanceof Error ? e.message : String(e);
        if (/No dialog is showing/i.test(msg)) return { ok: !1, error: "\u5F53\u524D\u6807\u7B7E\u9875\u6CA1\u6709\u6253\u5F00\u7684 JS \u5F39\u7A97\uFF08\u6CE8\u610F\uFF1A\u82E5\u5F39\u7A97\u5728 CDP \u9644\u52A0\u524D\u5DF2\u5F39\u51FA\uFF0C\u9700\u624B\u52A8\u5173\u95ED\u540E\u64CD\u4F5C\uFF09\u3002" };
        throw e;
      }
      return { ok: !0, accepted: accept, previousDialog: dlg };
    }
    if (act === "upload" || act === "file_upload") {
      throwIfDialogOpen(tabId, act);
      let files = Array.isArray(args.files) ? args.files.map(String).filter(Boolean) : [], payloads = Array.isArray(args.filePayloads) ? args.filePayloads : [];
      if (!files.length && !payloads.length) return { ok: !1, error: "upload \u9700\u8981 files\uFF08\u672C\u5730\u8DEF\u5F84\u6570\u7EC4\uFF09\u6216 filePayloads \u53C2\u6570\u3002" };
      let objectId = await resolveFileInputObjectId(tabId, args);
      return files.length ? (await sendCdpCommand(tabId, "DOM.setFileInputFiles", { objectId, files }), { ok: !0, tabId, uploadedCount: files.length, files }) : (await sendCdpCommand(tabId, "Runtime.callFunctionOn", {
        objectId,
        arguments: [{ value: payloads }],
        functionDeclaration: "function(items){const dt=new DataTransfer();for(const it of items){const bin=atob(it.dataBase64||'');const u8=new Uint8Array(bin.length);for(let i=0;i<bin.length;i++)u8[i]=bin.charCodeAt(i);dt.items.add(new File([u8],it.name||'upload.bin',{type:it.mimeType||'application/octet-stream'}));}this.files=dt.files;this.dispatchEvent(new Event('input',{bubbles:true}));this.dispatchEvent(new Event('change',{bubbles:true}));return this.files.length;}"
      }), { ok: !0, tabId, uploadedCount: payloads.length });
    }
    if (act === "screenshot") {
      let format = String(args.format || "png").toLowerCase() === "jpeg" ? "jpeg" : "png", quality = typeof args.quality == "number" ? Math.min(100, Math.max(10, args.quality)) : 85, withLabels = args.labels === !0;
      await ensureTabReadyForScript(tabId).catch(() => {
      });
      let labelLegend;
      if (withLabels) {
        await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
        let markers = ((await executeScriptSafe(tabId, {
          func: () => window.__fufucodeDomAgent?.getState() ?? null
        }))?.[0]?.result?.elements ?? []).filter((e) => e.ariaRef && e.rect && e.rect.width > 1 && e.rect.height > 1).slice(0, 90).map((e) => ({
          ref: e.ariaRef,
          x: e.rect.x,
          y: e.rect.y,
          width: e.rect.width,
          height: e.rect.height,
          role: e.role ?? void 0,
          text: e.text
        }));
        labelLegend = markers.map(({ ref, role, text }) => ({ ref, ...role ? { role } : {}, ...text ? { text } : {} })), await overlayCall(tabId, { t: "overlay:showLabels", items: markers });
      } else
        await overlayIfPresent(tabId, { t: "overlay:conceal" });
      try {
        let dataUrl;
        if (args.fullPage === !0 || !!(args.selector || args.ref || args.clip) || typeof args.tabId == "number" || !tab.active) {
          let clip = args.clip;
          if (!clip && (args.selector || args.ref)) {
            let hit = await resolveTargetInDom(tabId, args);
            if (!hit || typeof hit.x != "number" || typeof hit.y != "number")
              return { ok: !1, error: "\u672A\u627E\u5230\u8981\u622A\u56FE\u7684\u76EE\u6807\u5143\u7D20\u3002" };
            let scroll = await sendCdpCommand(
              tabId,
              "Runtime.evaluate",
              { expression: "({sx:window.scrollX,sy:window.scrollY})", returnByValue: !0 }
            ), sx = scroll?.result?.value?.sx ?? 0, sy = scroll?.result?.value?.sy ?? 0, w = Math.max(1, hit.width || 100), h = Math.max(1, hit.height || 40);
            clip = { x: Math.max(0, hit.x - w / 2 + sx), y: Math.max(0, hit.y - h / 2 + sy), width: w, height: h, scale: 1 };
          }
          try {
            let shotTimeout = clampCdpTimeoutMs(args.timeoutMs, args.fullPage === !0 ? 3e4 : 15e3), shot = await sendCdpCommand(tabId, "Page.captureScreenshot", {
              format,
              ...format === "jpeg" ? { quality } : {},
              fromSurface: !0,
              captureBeyondViewport: args.fullPage === !0 || !!clip,
              ...clip ? { clip: { ...clip, scale: clip.scale || 1 } } : {}
            }, { timeoutMs: shotTimeout });
            dataUrl = `data:image/${format};base64,${shot.data}`;
          } catch (cdpErr) {
            if (!(!args.fullPage && !args.selector && !args.ref && !args.clip && !!tab.active)) throw cdpErr;
            dataUrl = await captureVisibleTabPng(tabId);
          }
        } else
          dataUrl = await captureVisibleTabPng(tabId);
        return await recordRunScreenshot(sessionKey, dataUrl), {
          ok: !0,
          tabId,
          url: redactUrl(tab.url || ""),
          title: tab.title || "",
          image: dataUrl,
          ...labelLegend ? { labels: labelLegend } : {}
        };
      } finally {
        withLabels && await overlayIfPresent(tabId, { t: "overlay:clearLabels" }), await overlayIfPresent(tabId, { t: "overlay:reveal" });
      }
    }
    if (act === "pdf") {
      let res2 = await sendCdpCommand(tabId, "Page.printToPDF", {
        landscape: args.landscape === !0,
        printBackground: args.printBackground !== !1,
        preferCSSPageSize: args.preferCSSPageSize === !0,
        ...typeof args.scale == "number" ? { scale: Math.min(2, Math.max(0.1, args.scale)) } : {}
      }, { timeoutMs: clampCdpTimeoutMs(args.timeoutMs, 3e4) });
      return { ok: !0, url: redactUrl(tab.url || ""), mimeType: "application/pdf", base64: res2.data };
    }
    if (act === "console") {
      if (args.clear === !0)
        return clearTabConsoleEntries(tabId), { ok: !0, cleared: !0 };
      await sendCdpCommand(tabId, "Runtime.enable").catch(() => {
      });
      let rawEntries = getTabConsoleEntries(tabId, typeof args.level == "string" ? args.level : void 0, typeof args.limit == "number" ? args.limit : 100);
      if (!(args.resolveSourceMaps !== !1))
        return { ok: !0, tabId, attached: isDebuggerAttached(tabId), entries: rawEntries };
      let budget = 8, mappedEntries = await Promise.all(
        rawEntries.map(async (entry, idx) => {
          if (!(entry.level === "exception" || entry.level === "error" || entry.level === "assert") || !entry.stackFrames?.length || idx < rawEntries.length - budget) {
            let { stackFrames: _sf2, ...plain2 } = entry;
            return plain2;
          }
          let resolvedFrames = await Promise.all(
            entry.stackFrames.slice(0, 3).map(async (f) => {
              let mapped = await resolveSourceMapFrame(f.url, f.line, f.column);
              return mapped ? {
                ...f.functionName || mapped.name ? { functionName: mapped.name || f.functionName } : {},
                source: mapped.source,
                line: mapped.line,
                column: mapped.column,
                generatedUrl: redactUrl(f.url)
              } : { ...f.functionName ? { functionName: f.functionName } : {}, url: redactUrl(f.url), line: f.line, column: f.column };
            })
          ), firstMapped = resolvedFrames.find((f) => "source" in f), { stackFrames: _sf, ...plain } = entry;
          return {
            ...plain,
            ...firstMapped ? { mappedLocation: `${firstMapped.source}:${firstMapped.line}:${firstMapped.column}` } : {},
            mappedStack: resolvedFrames
          };
        })
      );
      return { ok: !0, tabId, attached: isDebuggerAttached(tabId), entries: mappedEntries };
    }
    if (act === "network") {
      let op = String(args.op || (args.clear === !0 ? "clear" : args.requestId ? "body" : "list")).toLowerCase();
      if (op === "clear")
        return clearTabNetworkEntries(tabId), { ok: !0, cleared: !0 };
      if (op === "body") {
        let data = await getNetworkResponseBody(
          tabId,
          typeof args.requestId == "string" ? args.requestId : void 0,
          {
            url: typeof args.url == "string" ? args.url : typeof args.filter == "string" ? args.filter : void 0,
            maxChars: typeof args.maxChars == "number" ? args.maxChars : void 0,
            timeoutMs: typeof args.timeoutMs == "number" ? args.timeoutMs : void 0
          }
        );
        return { ok: !0, tabId, ...data };
      }
      if (op === "intercept") {
        let modeRaw = String(args.mode || (args.errorReason ? "fail" : args.body !== void 0 || args.status !== void 0 ? "fulfill" : "modify")).toLowerCase(), mode = modeRaw === "fail" ? "fail" : modeRaw === "modify" ? "modify" : "fulfill", headers = args.headers && typeof args.headers == "object" && !Array.isArray(args.headers) ? Object.fromEntries(Object.entries(args.headers).map(([k, v]) => [k, String(v)])) : void 0, bodyStr = args.body === void 0 ? "" : typeof args.body == "string" ? args.body : JSON.stringify(args.body), added = await addNetworkInterceptRule(tabId, {
          urlPattern: typeof args.urlPattern == "string" ? args.urlPattern : typeof args.url == "string" ? args.url : "*",
          method: typeof args.method == "string" ? args.method : void 0,
          mode,
          status: typeof args.status == "number" ? args.status : 200,
          body: bodyStr,
          contentType: typeof args.contentType == "string" ? args.contentType : typeof args.body == "object" && args.body !== null ? "application/json; charset=utf-8" : void 0,
          headers,
          errorReason: typeof args.errorReason == "string" ? args.errorReason : void 0
        });
        return { ok: !0, tabId, ...added };
      }
      if (op === "clear_intercept") {
        let res2 = await clearNetworkInterceptRules(tabId, typeof args.ruleId == "string" ? args.ruleId : void 0);
        return { ok: !0, tabId, ...res2 };
      }
      return await sendCdpCommand(tabId, "Network.enable").catch(() => {
      }), {
        ok: !0,
        tabId,
        attached: isDebuggerAttached(tabId),
        entries: getTabNetworkEntries(tabId, {
          errorsOnly: args.errorsOnly === !0,
          filter: typeof args.filter == "string" ? args.filter : void 0,
          limit: typeof args.limit == "number" ? args.limit : 100,
          includeHeaders: args.includeHeaders === !0
        })
      };
    }
    if (act === "cookies") {
      let op = String(args.op || "get").toLowerCase();
      if (op === "get") {
        let urls = Array.isArray(args.urls) ? args.urls.map(String) : tab.url ? [tab.url] : void 0;
        return { ok: !0, cookies: (await sendCdpCommand(tabId, "Network.getCookies", urls ? { urls } : {})).cookies };
      }
      if (op === "set") {
        let cookies = Array.isArray(args.cookies) ? args.cookies : args.name ? [args] : [];
        return cookies.length ? (await sendCdpCommand(tabId, "Network.setCookies", { cookies }), { ok: !0, setCount: cookies.length }) : { ok: !1, error: "cookies set \u9700\u8981 cookies \u6570\u7EC4\u6216 name/value\u3002" };
      }
      if (op === "delete") {
        let name = String(args.name || "");
        return name ? (await sendCdpCommand(tabId, "Network.deleteCookies", {
          name,
          ...typeof args.url == "string" ? { url: args.url } : tab.url ? { url: tab.url } : {},
          ...typeof args.domain == "string" ? { domain: args.domain } : {}
        }), { ok: !0, deleted: name }) : { ok: !1, error: "cookies delete \u9700\u8981 name\u3002" };
      }
      return op === "clear" ? (await sendCdpCommand(tabId, "Network.clearBrowserCookies", {}), { ok: !0, cleared: !0 }) : { ok: !1, error: `\u672A\u77E5 cookies \u64CD\u4F5C\uFF1A${op}` };
    }
    if (act === "storage") {
      let kind = String(args.kind || "local").toLowerCase() === "session" ? "sessionStorage" : "localStorage", op = String(args.op || "get").toLowerCase(), key = typeof args.key == "string" ? args.key : null, val = args.value !== void 0 ? String(args.value) : null, expr = `((knd,op,k,v)=>{const st=window[knd];if(op==='get'){if(k!==null)return {[k]:st.getItem(k)};const o={};for(let i=0;i<st.length;i++){const x=st.key(i);if(x!==null)o[x]=st.getItem(x);}return o;}if(op==='set'&&k!==null){st.setItem(k,v??'');return {ok:true};}if(op==='remove'&&k!==null){st.removeItem(k);return {ok:true};}if(op==='clear'){st.clear();return {ok:true};}return {error:'invalid op'};})(${JSON.stringify(kind)},${JSON.stringify(op)},${JSON.stringify(key)},${JSON.stringify(val)})`, r = await sendCdpCommand(tabId, "Runtime.evaluate", { expression: expr, returnByValue: !0 });
      return { ok: !0, kind, op, data: r?.result?.value ?? null };
    }
    if (act === "emulate") {
      if (args.viewport && typeof args.viewport == "object") {
        let v = args.viewport;
        await sendCdpCommand(tabId, "Emulation.setDeviceMetricsOverride", {
          width: v.width || 1280,
          height: v.height || 800,
          deviceScaleFactor: v.deviceScaleFactor ?? v.scale ?? 1,
          mobile: v.mobile === !0
        });
      } else args.viewport === null && await sendCdpCommand(tabId, "Emulation.clearDeviceMetricsOverride", {});
      if (typeof args.userAgent == "string" && await sendCdpCommand(tabId, "Emulation.setUserAgentOverride", {
        userAgent: args.userAgent,
        ...typeof args.locale == "string" ? { acceptLanguage: args.locale } : {}
      }), typeof args.timezone == "string" && await sendCdpCommand(tabId, "Emulation.setTimezoneOverride", { timezoneId: args.timezone }), typeof args.locale == "string" && await sendCdpCommand(tabId, "Emulation.setLocaleOverride", { locale: args.locale }), args.geolocation && typeof args.geolocation == "object") {
        let g = args.geolocation;
        await sendCdpCommand(tabId, "Emulation.setGeolocationOverride", { latitude: g.latitude, longitude: g.longitude, accuracy: g.accuracy ?? 50 });
      } else args.geolocation === null && await sendCdpCommand(tabId, "Emulation.clearGeolocationOverride", {});
      if (typeof args.colorScheme == "string" && await sendCdpCommand(tabId, "Emulation.setEmulatedMedia", {
        features: [{ name: "prefers-color-scheme", value: args.colorScheme }]
      }), typeof args.offline == "boolean" || args.network !== void 0) {
        let preset = args.network === "slow3g" ? { downloadThroughput: 5e4, uploadThroughput: 2e4, latency: 400 } : args.network === "fast3g" ? { downloadThroughput: 18e4, uploadThroughput: 8e4, latency: 150 } : { downloadThroughput: -1, uploadThroughput: -1, latency: 0 };
        await sendCdpCommand(tabId, "Network.emulateNetworkConditions", {
          offline: args.offline === !0,
          ...preset
        });
      }
      return { ok: !0, emulated: !0 };
    }
    if (act === "download") {
      let url = String(args.url || "");
      if (!url) return { ok: !1, error: "download \u9700\u8981 url\u3002" };
      let dl = await startTabDownload(tabId, url, { filename: typeof args.filename == "string" ? args.filename : void 0 });
      return args.wait === !0 ? { ok: !0, download: await waitForTrackedDownload(tabId, { timeoutMs: Number(args.timeoutMs) || 15e3, filename: typeof args.filename == "string" ? args.filename : void 0 }) } : { ok: !0, download: dl };
    }
    if (act === "downloads") {
      let op = String(args.op || "list").toLowerCase();
      if (op === "list") return { ok: !0, downloads: await listTrackedDownloads(args.allTabs === !0 ? void 0 : tabId) };
      if (op === "start")
        return { ok: !0, download: await startTabDownload(tabId, String(args.url || ""), { filename: typeof args.filename == "string" ? args.filename : void 0 }) };
      if (op === "wait")
        return { ok: !0, download: await waitForTrackedDownload(tabId, { timeoutMs: Number(args.timeoutMs) || 15e3, filename: typeof args.filename == "string" ? args.filename : void 0 }) };
      if (op === "rename" && typeof args.filename == "string")
        return armNextDownloadFilename(args.filename, typeof args.url == "string" ? args.url : "*"), { ok: !0, armedFilename: args.filename };
      if (op === "allow_automatic") {
        let origin = typeof args.origin == "string" && args.origin ? args.origin : tab.url || "";
        return await allowAutomaticDownloadsForOrigin(origin, args.allow !== !1);
      }
      return { ok: !1, error: `\u672A\u77E5 downloads \u64CD\u4F5C\uFF1A${op}` };
    }
    if (act === "wait") {
      throwIfDialogOpen(tabId, act);
      let responseUrl = typeof args.responseUrl == "string" ? args.responseUrl : typeof args.waitForResponse == "string" ? args.waitForResponse : typeof args.networkUrl == "string" ? args.networkUrl : "";
      if (responseUrl) {
        let entry = await waitForNetworkResponse(tabId, {
          url: responseUrl,
          method: typeof args.method == "string" ? args.method : void 0,
          status: typeof args.responseStatus == "number" ? args.responseStatus : typeof args.status == "number" ? args.status : void 0,
          timeoutMs: typeof args.timeoutMs == "number" ? args.timeoutMs : void 0
        });
        return { ok: !0, tabId, response: entry };
      }
      if (typeof args.loadState == "string" && args.loadState) {
        await waitForTabNavigation(tabId, args.loadState, Number(args.timeoutMs) || 15e3);
        let updated = await chrome.tabs.get(tabId).catch(() => tab);
        return { ok: !0, loadState: args.loadState, tabId, url: redactUrl(updated?.url || updated?.pendingUrl || "") };
      }
      let waitMs = Number(args.timeoutMs ?? args.ms) || 5e3, hasDomCondition = !!(args.selector || args.ref || args.text || args.waitForText || args.url || args.waitForUrl);
      if (isPendingNavigationTab(tab)) {
        let started = Date.now(), committed = await waitForTabUrlCommit(tabId, waitMs);
        if (!committed) return { ok: !1, error: `\u6807\u7B7E\u9875 ${tabId} \u5DF2\u5173\u95ED` };
        if (!hasDomCondition) {
          let remaining = waitMs - (Date.now() - started);
          return remaining > 50 && await new Promise((r) => setTimeout(r, remaining)), { ok: !0, tabId, waitedMs: Date.now() - started, url: redactUrl(committed.url || committed.pendingUrl || "") };
        }
        if (isPendingNavigationTab(committed))
          return { ok: !1, error: `\u7B49\u5F85\u8D85\u65F6\uFF08${waitMs}ms\uFF09\uFF1A\u6807\u7B7E\u9875 ${tabId} \u4ECD\u5728\u52A0\u8F7D ${redactUrl(committed.pendingUrl || "")}` };
      }
      let documentId2 = typeof args.documentId == "string" && args.documentId.trim() ? args.documentId.trim() : void 0;
      await ensureScriptInjected(tabId, ["content/dom-agent.js"], documentId2);
      let waitBudget = Math.min(35e3, Math.max(8e3, waitMs + 4e3));
      return (await executeScriptSafe(tabId, {
        args: [args],
        func: (a) => window.__fufucodeDomAgent?.waitCondition(a)
      }, { timeoutMs: waitBudget, documentId: documentId2 }))?.[0]?.result ?? { ok: !1, error: "wait \u6267\u884C\u5931\u8D25" };
    }
    throwIfDialogOpen(tabId, act);
    let mods = modifierMask(args), documentId = typeof args.documentId == "string" && args.documentId.trim() ? args.documentId.trim() : void 0, fallbackDomPerform = async () => {
      await ensureScriptInjected(tabId, ["content/dom-agent.js"], documentId);
      let res2 = (await executeScriptSafe(tabId, {
        args: [action, args],
        func: (a, b) => window.__fufucodeDomAgent?.performAction(a, b)
      }, documentId ? { documentId } : void 0))?.[0]?.result;
      return res2?.point && await overlayCall(tabId, { t: "overlay:pointerClick", x: res2.point.x, y: res2.point.y, label: act }), { ok: res2?.ok !== !1, fallback: "dom", ...res2 ?? {} };
    }, withLockPassThrough = async (fn) => {
      if (!!!getTabLock(tabId)) return await fn();
      await overlayIfPresent(tabId, { t: "overlay:passThrough", enabled: !0 });
      try {
        return await fn();
      } finally {
        await overlayIfPresent(tabId, { t: "overlay:passThrough", enabled: !1 });
      }
    };
    if (act === "fill_form") {
      let fields = Array.isArray(args.fields) ? args.fields : [];
      if (!fields.length) return { ok: !1, error: "fill_form \u9700\u8981\u975E\u7A7A\u7684 fields \u6570\u7EC4\uFF08\u6BCF\u9879\u542B selector/ref \u4E0E value\uFF09\u3002" };
      let results = [];
      for (let i = 0; i < Math.min(30, fields.length); i++) {
        let f = fields[i] || {}, label = String(f.selector ?? f.ref ?? `#${i}`), kind = String(f.kind || f.type || "auto").toLowerCase(), baseTarget = {
          ...f.selector !== void 0 ? { selector: f.selector } : {},
          ...f.ref !== void 0 ? { ref: f.ref } : {},
          ...documentId ? { documentId } : {}
        }, stepRes;
        if (kind === "select")
          stepRes = await runCdpEnhancedAction(tab, "select", { ...baseTarget, value: f.value, values: f.values }, sessionKey);
        else if (kind === "checkbox" || kind === "radio") {
          let wantChecked = f.value !== !1 && f.checked !== !1;
          await ensureScriptInjected(tabId, ["content/dom-agent.js"], documentId);
          let curState = (await executeScriptSafe(tabId, {
            args: [baseTarget],
            func: (a) => window.__fufucodeDomAgent?.peekTarget(a)?.found ? { found: !0, checked: !!(typeof a.selector == "string" ? document.querySelector(a.selector) : null)?.checked } : { found: !1 }
          }, documentId ? { documentId } : void 0))?.[0]?.result;
          curState?.found ? curState.checked === wantChecked ? stepRes = { ok: !0 } : stepRes = await runCdpEnhancedAction(tab, "click", baseTarget, sessionKey) : stepRes = { ok: !1, error: "\u672A\u627E\u5230\u590D\u9009\u6846/\u5355\u9009\u6846\u5143\u7D20" };
        } else
          stepRes = await runCdpEnhancedAction(tab, "fill", { ...baseTarget, text: String(f.value ?? f.text ?? ""), clear: f.clear !== !1 }, sessionKey);
        if (results.push({ index: i, target: label, ok: stepRes.ok !== !1, ...stepRes.error ? { error: stepRes.error } : {} }), stepRes.ok === !1 && args.stopOnError !== !1)
          return { ok: !1, tabId, completedCount: i, totalCount: fields.length, results, error: stepRes.error };
      }
      return args.submit === !0 && await runCdpEnhancedAction(tab, "key", { key: "Enter", ...documentId ? { documentId } : {} }, sessionKey), { ok: !0, tabId, completedCount: results.length, totalCount: fields.length, results };
    }
    if (act === "click" || act === "dblclick" || act === "rightclick" || act === "hover")
      try {
        return await withLockPassThrough(async () => {
          tab.active || await acquireDebuggerHolder(tabId, "automation", { focusEmulation: !0 });
          let pt = await resolvePointerCoordinates(tabId, args);
          if (await overlayCall(tabId, { t: "overlay:pointerMove", x: pt.x, y: pt.y, label: act }), await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseMoved", x: pt.x, y: pt.y, modifiers: mods }, { focusEmulation: !0 }), act === "hover") return { ok: !0, point: { x: pt.x, y: pt.y } };
          let button = act === "rightclick" ? "right" : typeof args.button == "string" ? args.button : "left", clicks = act === "dblclick" ? 2 : typeof args.clickCount == "number" ? Math.max(1, Math.min(3, args.clickCount)) : 1;
          for (let c = 1; c <= clicks; c++)
            await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mousePressed", x: pt.x, y: pt.y, button, clickCount: c, modifiers: mods }, { focusEmulation: !0 }), await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseReleased", x: pt.x, y: pt.y, button, clickCount: c, modifiers: mods }, { focusEmulation: !0 });
          return await overlayCall(tabId, { t: "overlay:pointerClick", x: pt.x, y: pt.y, label: act }), { ok: !0, point: { x: pt.x, y: pt.y }, text: pt.text, ...getPendingDialog(tabId) ? { pendingDialog: getPendingDialog(tabId) } : {} };
        });
      } catch (err) {
        if (!isDebuggerConflictError(err)) throw err;
        return await fallbackDomPerform();
      }
    if (act === "drag")
      return await withLockPassThrough(async () => {
        tab.active || await acquireDebuggerHolder(tabId, "automation", { focusEmulation: !0 });
        let from = await resolvePointerCoordinates(tabId, args, "from"), to = await resolvePointerCoordinates(tabId, args, "to");
        await overlayCall(tabId, { t: "overlay:pointerMove", x: from.x, y: from.y, label: "drag" }), await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseMoved", x: from.x, y: from.y, modifiers: mods }, { focusEmulation: !0 }), await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mousePressed", x: from.x, y: from.y, button: "left", clickCount: 1, modifiers: mods }, { focusEmulation: !0 });
        for (let i = 1; i <= 6; i++) {
          let ix = from.x + (to.x - from.x) * i / 6, iy = from.y + (to.y - from.y) * i / 6;
          await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseMoved", x: ix, y: iy, button: "left", modifiers: mods }, { focusEmulation: !0 });
        }
        return await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseReleased", x: to.x, y: to.y, button: "left", clickCount: 1, modifiers: mods }, { focusEmulation: !0 }), await overlayCall(tabId, { t: "overlay:pointerClick", x: to.x, y: to.y, label: "drag" }), { ok: !0, from: { x: from.x, y: from.y }, to: { x: to.x, y: to.y } };
      });
    if (act === "scroll" || act === "wheel") {
      let dx = Number(args.deltaX ?? args.dx ?? args.x ?? 0), dy = Number(args.deltaY ?? args.dy ?? args.y ?? (args.direction === "up" ? -480 : 480));
      if (args.selector || args.ref || typeof args.atX == "number" && typeof args.atY == "number")
        return await withLockPassThrough(async () => {
          let pt = typeof args.atX == "number" && typeof args.atY == "number" ? { x: args.atX, y: args.atY } : await resolvePointerCoordinates(tabId, args);
          await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseWheel", x: pt.x, y: pt.y, deltaX: dx, deltaY: dy });
          let pos = await sendCdpCommand(
            tabId,
            "Runtime.evaluate",
            { expression: "({scrollX:window.scrollX,scrollY:window.scrollY})", returnByValue: !0 }
          );
          return { ok: !0, deltaX: dx, deltaY: dy, ...pos?.result?.value ?? {} };
        });
      await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
      let res2 = (await executeScriptSafe(tabId, {
        args: [args],
        func: (a) => window.__fufucodeDomAgent?.performAction("scroll", a)
      }))?.[0]?.result;
      return { ok: res2?.ok !== !1, ...res2 ?? {} };
    }
    if (act === "type" || act === "fill" || act === "input" || act === "clear")
      try {
        tab.active || await acquireDebuggerHolder(tabId, "automation", { focusEmulation: !0 });
        let shouldClear = act === "clear" || args.clear === !0 || act === "fill" && args.clear !== !1, text = act === "clear" ? "" : String(args.text ?? args.value ?? ""), target = await resolveTargetInDom(tabId, args, { focus: !0, selectAll: shouldClear, collapseEnd: !shouldClear });
        return !target || typeof target.x != "number" || typeof target.y != "number" ? { ok: !1, error: "\u672A\u627E\u5230\u76EE\u6807\u8F93\u5165\u5143\u7D20\uFF0C\u8BF7\u5237\u65B0\u72B6\u6001\u3002" } : target.disabled || target.readOnly ? { ok: !1, error: "\u76EE\u6807\u8F93\u5165\u5143\u7D20\u5904\u4E8E disabled \u6216 readonly \u72B6\u6001\u3002" } : (await overlayCall(tabId, { t: "overlay:pointerMove", x: target.x, y: target.y, label: act }), shouldClear && (target.valueLength ?? 0) > 0 && await dispatchCdpKey(tabId, "Backspace"), text.length > 0 && await sendCdpCommand(tabId, "Input.insertText", { text }, { focusEmulation: !0 }), args.submit === !0 && await dispatchCdpKey(tabId, "Enter"), { ok: !0, point: { x: target.x, y: target.y }, ...getPendingDialog(tabId) ? { pendingDialog: getPendingDialog(tabId) } : {} });
      } catch (err) {
        if (!isDebuggerConflictError(err)) throw err;
        return await fallbackDomPerform();
      }
    if (act === "key" || act === "press_key")
      try {
        tab.active || await acquireDebuggerHolder(tabId, "automation", { focusEmulation: !0 });
        let key = String(args.key ?? "Enter");
        return (args.selector !== void 0 || args.ref !== void 0) && !await resolveTargetInDom(tabId, args, { focus: !0 }) ? { ok: !1, error: "\u672A\u627E\u5230\u6309\u952E\u76EE\u6807\u5143\u7D20\u3002" } : (await dispatchCdpKey(tabId, key, mods), { ok: !0, key, ...getPendingDialog(tabId) ? { pendingDialog: getPendingDialog(tabId) } : {} });
      } catch (err) {
        if (!isDebuggerConflictError(err)) throw err;
        return await fallbackDomPerform();
      }
    await ensureScriptInjected(tabId, ["content/dom-agent.js"], documentId);
    let res = (await executeScriptSafe(tabId, {
      args: [action, args],
      func: (a, b) => window.__fufucodeDomAgent?.performAction(a, b)
    }, documentId ? { documentId } : void 0))?.[0]?.result;
    return res?.point && await overlayCall(tabId, { t: "overlay:pointerClick", x: res.point.x, y: res.point.y, label: act }), { ok: res?.ok !== !1, ...res ?? {} };
  }

  // src/shared/schedules.ts
  var parseHm = (s) => {
    let m = /^(\d{1,2}):(\d{2})$/.exec(s.trim());
    return m ? [Math.min(23, +m[1]), Math.min(59, +m[2])] : [9, 0];
  }, maxDay = (y, m0) => new Date(y, m0 + 1, 0).getDate();
  function computeNextRunMs(s, nowMs = Date.now()) {
    if (!s.enabled) return null;
    if (s.mode === "once" && s.runAtMs && s.runAtMs > nowMs) return s.runAtMs;
    let [h, m] = parseHm(s.time), base = new Date(nowMs);
    if (base.setHours(h, m, 0, 0), s.mode === "once" || s.mode === "daily")
      return base.getTime() <= nowMs && base.setDate(base.getDate() + 1), base.getTime();
    if (s.mode === "weekly") {
      let diff = ((s.dayOfWeek ?? base.getDay()) - base.getDay() + 7) % 7;
      return diff === 0 && base.getTime() <= nowMs && (diff = 7), base.setDate(base.getDate() + diff), base.getTime();
    }
    if (s.mode === "monthly") {
      let dom = Math.min(31, Math.max(1, s.dayOfMonth ?? 1)), cur = new Date(nowMs);
      for (let k = 0; k < 24; k++) {
        let y = cur.getFullYear() + Math.floor((cur.getMonth() + k) / 12), mo = (cur.getMonth() + k) % 12, c = new Date(y, mo, Math.min(dom, maxDay(y, mo)), h, m, 0, 0);
        if (c.getTime() > nowMs) return c.getTime();
      }
    }
    if (s.mode === "yearly") {
      let mo = Math.min(11, Math.max(0, (s.month ?? 1) - 1)), dom = Math.min(31, Math.max(1, s.dayOfMonth ?? 1));
      for (let y = new Date(nowMs).getFullYear(), end = y + 5; y < end; y++) {
        let c = new Date(y, mo, Math.min(dom, maxDay(y, mo)), h, m, 0, 0);
        if (c.getTime() > nowMs) return c.getTime();
      }
    }
    return null;
  }

  // src/background/teach.ts
  var ALARM_PREFIX = "fufucode:sched:", TEACH_STATE_KEY = "fufucode.teachState.v1", recording = !1, recTabId = null, steps = [], onTeachUpdate = null, teachHydrate = null;
  function ensureTeachHydrated() {
    return teachHydrate || (teachHydrate = (async () => {
      try {
        let s = (await chrome.storage.session.get(TEACH_STATE_KEY))[TEACH_STATE_KEY];
        s && (recording = !!s.recording, recTabId = typeof s.recordingTabId == "number" ? s.recordingTabId : null, steps = Array.isArray(s.steps) ? s.steps : []);
      } catch {
      }
    })(), teachHydrate);
  }
  function persistTeachState() {
    chrome.storage.session.set({
      [TEACH_STATE_KEY]: { recording, recordingTabId: recTabId, steps }
    }).catch(() => {
    });
  }
  var setTeachListener = (cb) => {
    onTeachUpdate = cb;
  }, getTeachState = () => ({ recording, recordingTabId: recTabId, steps: [...steps] });
  async function startTeachRecording(tabId) {
    await ensureTeachHydrated(), steps = [], recTabId = tabId, recording = !0, persistTeachState(), await ensureScriptInjected(tabId, ["content/recorder.js"]), await chrome.tabs.sendMessage(tabId, { t: "recorder:start" }), onTeachUpdate?.();
  }
  async function stopTeachRecording() {
    return await ensureTeachHydrated(), recording = !1, recTabId !== null && await chrome.tabs.sendMessage(recTabId, { t: "recorder:stop" }).catch(() => {
    }), recTabId = null, persistTeachState(), onTeachUpdate?.(), [...steps];
  }
  var clearTeachRecording = async () => {
    await ensureTeachHydrated(), steps = [], persistTeachState(), onTeachUpdate?.();
  }, appendRecordedStep = async (s) => {
    await ensureTeachHydrated(), recording && (steps.push(s), steps.length > 200 && steps.shift(), persistTeachState(), onTeachUpdate?.());
  };
  chrome.tabs.onUpdated.addListener((tabId, changeInfo, tab) => {
    (async () => {
      if (await ensureTeachHydrated(), !recording || recTabId !== tabId || changeInfo.status !== "complete" || !tab.url || isRestrictedTabUrl(tab.url)) return;
      let clean = redactUrl(tab.url), prev = steps[steps.length - 1];
      (!prev || prev.kind !== "navigate" || prev.url !== clean) && (steps.push({ kind: "navigate", timestamp: Date.now(), url: clean }), steps.length > 200 && steps.shift(), persistTeachState(), onTeachUpdate?.()), await ensureScriptInjected(tabId, ["content/recorder.js"]).catch(() => {
      }), await chrome.tabs.sendMessage(tabId, { t: "recorder:start" }).catch(() => {
      });
    })();
  });
  chrome.tabs.onRemoved.addListener((tabId) => {
    (async () => (await ensureTeachHydrated(), recording && recTabId === tabId && (recording = !1, recTabId = null, persistTeachState(), onTeachUpdate?.())))();
  });
  var synthesizeShortcutPrompt = (arr, narration) => [
    ...narration.trim() ? ["\u4EFB\u52A1\u8BF4\u660E\uFF1A", narration.trim(), ""] : [],
    "\u8BF7\u6309\u5F55\u5236\u6B65\u9AA4\u5728\u6D4F\u89C8\u5668\u4E2D\u590D\u73B0\u5E76\u9A8C\u8BC1\uFF1A",
    ...arr.map((s, i) => `${i + 1}. ${s.kind} ${s.name ? `"${s.name}" ` : ""}${s.selector ? `(\`${s.selector}\`)` : s.url}${s.value ? ` = \`${s.value}\`` : ""}`)
  ].join(`
`), listShortcuts = async () => (await chrome.storage.local.get(STORAGE_KEYS.shortcuts))[STORAGE_KEYS.shortcuts] ?? [];
  async function saveShortcut(wf) {
    let next = [wf, ...(await listShortcuts()).filter((w) => w.id !== wf.id)];
    return await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: next }), await syncAllShortcutAlarms(), next;
  }
  async function deleteShortcut(id) {
    let next = (await listShortcuts()).filter((w) => w.id !== id);
    return await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: next }), await syncAllShortcutAlarms(), next;
  }
  async function syncAllShortcutAlarms() {
    let list = await listShortcuts(), keep = /* @__PURE__ */ new Set();
    for (let sc of list) {
      if (!sc.schedule?.enabled) continue;
      let next = computeNextRunMs(sc.schedule);
      if (!next) continue;
      let name = `${ALARM_PREFIX}${sc.id}`;
      keep.add(name), sc.schedule.nextRunMs = next, await chrome.alarms.create(name, { when: next });
    }
    await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: list });
    for (let al of await chrome.alarms.getAll())
      al.name.startsWith(ALARM_PREFIX) && !keep.has(al.name) && await chrome.alarms.clear(al.name);
  }
  function initScheduleListener(onRun) {
    chrome.alarms.onAlarm.addListener(async (alarm) => {
      if (!alarm.name.startsWith(ALARM_PREFIX)) return;
      let sc = (await listShortcuts()).find((w) => `${ALARM_PREFIX}${w.id}` === alarm.name);
      if (!sc?.schedule?.enabled) return;
      let ok = !1;
      try {
        await notifyUser("FuFuCode \u5B9A\u65F6\u4EFB\u52A1\u89E6\u53D1", `/${sc.slash} \xB7 ${sc.title}`, 1), await onRun(sc), sc.schedule.lastRunMs = Date.now(), sc.schedule.lastError = void 0, ok = !0;
      } catch (e) {
        sc.schedule.lastError = e instanceof Error ? e.message : String(e), await notifyUser("\u5B9A\u65F6\u4EFB\u52A1\u5931\u8D25", sc.schedule.lastError, 2);
      }
      ok && sc.schedule.mode === "once" && (sc.schedule.enabled = !1), await saveShortcut(sc);
    });
  }

  // src/background/main.ts
  var draftInbox = new PendingDrafts(chrome.storage.session), KEEPALIVE_ALARM = "fufucode-relay-keepalive", RELOAD_PROTOCOL_VERSION = 1, RELAY_CAPS = ["dom", "collect", "cdp", "aria", "screenshot", "labels", "batch", "devtools-insights", "lock", "debugger", "downloads", "emulation", "cookies", "inspect-pro", "tab-groups", "tabs"], extensionVersion = () => typeof FUFUCODE_EXT_VERSION == "string" ? FUFUCODE_EXT_VERSION : chrome.runtime.getManifest().version, extensionBuild = () => typeof FUFUCODE_EXT_BUILD == "string" ? FUFUCODE_EXT_BUILD : void 0;
  async function setReverseBadge(connected) {
    try {
      await chrome.action.setBadgeText({ text: connected ? "on" : "" }), await chrome.action.setBadgeBackgroundColor({ color: connected ? "#1a7f37" : "#8b8b8b" }), await chrome.action.setTitle({ title: connected ? "FuFuCode \xB7 \u5DF2\u8FDE\u63A5 FUMO \u6D4F\u89C8\u5668\u4E2D\u7EE7" : "FuFuCode \xB7 \u6253\u5F00\u534F\u540C\u4FA7\u680F" });
    } catch {
    }
  }
  var nativeRelay = new NativeRelayClient(), panelPorts = /* @__PURE__ */ new Map(), hostsCache = [], selectedHostId = null, activeSessionId = null, activeProjectPath = null, reverseWs = null, reverseHostId = null, reverseConnKey = null, lpAbort = null, reverseReconnectTimer = null, reverseBackoffMs = 1e3, hydrateOnce = null, lastFocusedWindowId = null, pendingConfirms = /* @__PURE__ */ new Map(), notifActions = /* @__PURE__ */ new Map();
  function closeNativeIfUnused(id) {
    [...panelPorts.values()].some(({ view }) => view.hostId === "native:local" && view.sessionId === id) || nativeRelay.isConnected && nativeRelay.request("closeSession", { sessionId: id }).catch(() => {
    });
  }
  function disconnectPanel(id, port) {
    let entry = panelPorts.get(id);
    entry?.port === port && (panelPorts.delete(id), entry.view.dispose());
  }
  function postToPanel(panel, message) {
    try {
      return panel.port.postMessage(message), !0;
    } catch {
      return disconnectPanel(panel.port.sender?.documentId ?? "default", panel.port), !1;
    }
  }
  function broadcast(message) {
    for (let panel of panelPorts.values()) postToPanel(panel, message);
  }
  function draftPanel(windowId) {
    return [...panelPorts.values()].reverse().find((p) => p.windowId === windowId);
  }
  function ownsApproval(view, target) {
    return !view || view.sessionId !== target.sessionId ? !1 : view.hostId === target.hostId || view.hostId === "native:local" && hostsCache.some((h) => h.id === target.hostId && h.hostType === "host");
  }
  function showConfirmations(view) {
    let panel = [...panelPorts.values()].find((p) => p.view === view);
    if (panel)
      for (let { target, request } of pendingConfirms.values())
        ownsApproval(view, target) && postToPanel(panel, { t: "reverse:confirmRequested", request });
  }
  async function tabContext() {
    let [focused, normal] = await Promise.all([
      chrome.tabs.query({ active: !0, lastFocusedWindow: !0 }).catch(() => []),
      chrome.tabs.query({ windowType: "normal" }).catch(() => [])
    ]);
    return resolveTabContext(focused[0] ?? null, normal);
  }
  var activeTab = async () => (await tabContext()).target;
  async function readPanelTabs() {
    await ensureTabStateHydrated();
    let normal = await chrome.tabs.query({ windowType: "normal" }), pages = normal.filter((t) => typeof t.id == "number" && !isRestrictedTabUrl(t.url)).map((t) => {
      let brief = tabToBrief(t);
      return { ...brief, siteContext: detectDevSiteContext(brief.url) };
    });
    return (windowId) => {
      let target = windowId === void 0 ? null : resolveTabContext(null, normal, windowId).target;
      return pages.map((t) => ({ ...t, active: t.tabId === target?.id }));
    };
  }
  var tabRevision = 0;
  function updatePanelTabs() {
    if (!panelPorts.size) return;
    let revision = ++tabRevision;
    readPanelTabs().then((forWindow) => {
      if (tabRevision === revision)
        for (let panel of panelPorts.values()) postToPanel(panel, { t: "tab:activeChanged", tabs: forWindow(panel.windowId) });
    }).catch(() => {
    });
  }
  var getHost = () => selectedHostId ? hostsCache.find((h) => h.id === selectedHostId) ?? null : hostsCache[0] ?? null, getReverseHost = () => {
    let host = pickReverseHost(hostsCache);
    return reverseHostId?.startsWith("host:local:") && host?.hostType !== "host" ? null : host;
  }, webHost = ({ id, hostType, label, url, sessionId, sessionTitle }) => ({ id, hostType, label, url, sessionId, sessionTitle }), getSensitiveDomains = async () => (await chrome.storage.local.get(STORAGE_KEYS.sensitiveDomains))[STORAGE_KEYS.sensitiveDomains] ?? [];
  async function getClientInstanceId() {
    let existing = (await chrome.storage.local.get(STORAGE_KEYS.clientId))[STORAGE_KEYS.clientId];
    if (typeof existing == "string" && existing.length >= 6) return existing;
    let generated = `${navigator.userAgent.includes("Edg/") ? "edge" : "chrome"}-${crypto.randomUUID().slice(0, 8)}`;
    return await chrome.storage.local.set({ [STORAGE_KEYS.clientId]: generated }), generated;
  }
  function persistActiveTarget() {
    chrome.storage.local.set({
      [STORAGE_KEYS.activeTarget]: { hostId: selectedHostId, sessionId: activeSessionId, projectPath: activeProjectPath }
    }).catch(() => {
    });
  }
  async function ensureHydrated() {
    hydrateOnce || (hydrateOnce = (async () => {
      await Promise.all([ensureTabStateHydrated(), ensureTeachHydrated()]);
      try {
        let saved = (await chrome.storage.local.get(STORAGE_KEYS.activeTarget))[STORAGE_KEYS.activeTarget];
        saved && (selectedHostId === null && saved.hostId && (selectedHostId = saved.hostId), activeSessionId === null && saved.sessionId && (activeSessionId = saved.sessionId), activeProjectPath === null && saved.projectPath && (activeProjectPath = saved.projectPath));
      } catch {
      }
      hostsCache.length || await refreshHosts();
    })().catch((error) => {
      throw hydrateOnce = null, error;
    })), await hydrateOnce;
  }
  async function proxyRpcWithHost(host, method, httpPath, nativeAction, nativeParams = {}, httpBody) {
    if (!host) throw new Error("\u5C1A\u672A\u8FDE\u63A5 FuFuCode \u5BBF\u4E3B");
    return host.hostType === "native" ? nativeRelay.request(nativeAction, nativeParams) : callHostHttp(host, method, httpPath, httpBody);
  }
  async function refreshHosts() {
    hostsCache = await discoverAllHosts(nativeRelay);
    for (let { view } of panelPorts.values()) view.refreshLocalEndpoint(hostsCache.find((h) => h.id === view.hostId));
    let revHost = getReverseHost();
    if (revHost) connectReverse(revHost);
    else if (reverseHostId?.startsWith("host:local:")) {
      if (disconnectReverseSocket(), scheduleReverseReconnect(reverseHostId), selectedHostId === reverseHostId) return hostsCache;
    } else closeReverse();
    let desired = (await chrome.storage.local.get(STORAGE_KEYS.activeTarget))[STORAGE_KEYS.activeTarget], savedHost = desired?.hostId ? hostsCache.find((h) => h.id === desired.hostId || h.hostId === desired.hostId) : void 0;
    return (!selectedHostId || !hostsCache.some((h) => h.id === selectedHostId)) && (selectedHostId = savedHost?.id ?? hostsCache.find((h) => h.hostType === "host")?.id ?? hostsCache.find((h) => h.hostType === "app" || h.hostType === "fui")?.id ?? hostsCache[0]?.id ?? null), savedHost?.id === selectedHostId ? (activeSessionId ??= desired?.sessionId ?? null, activeProjectPath ??= desired?.projectPath ?? null) : activeSessionId = activeProjectPath = null, hostsCache;
  }
  function disconnectReverseSocket() {
    reverseConnKey = null;
    let previous = reverseWs;
    reverseWs = null, previous?.close(), lpAbort?.abort(), lpAbort = null;
  }
  function closeReverse() {
    disconnectReverseSocket(), reverseHostId = null, reverseReconnectTimer && (clearTimeout(reverseReconnectTimer), reverseReconnectTimer = null), reverseBackoffMs = 1e3;
  }
  function pushReverseTelemetry(t, payload) {
    if (reverseWs?.readyState === WebSocket.OPEN)
      try {
        reverseWs.send(JSON.stringify({ t, ...payload }));
      } catch {
      }
  }
  function scheduleReverseReconnect(hostId) {
    if (reverseHostId !== hostId || reverseReconnectTimer) return;
    let delay = reverseBackoffMs;
    reverseBackoffMs = Math.min(1e4, reverseBackoffMs * 2), reverseReconnectTimer = setTimeout(() => {
      reverseReconnectTimer = null, reverseHostId === hostId && (!reverseWs || reverseWs.readyState > WebSocket.OPEN) && refreshHosts().catch(() => scheduleReverseReconnect(hostId));
    }, delay);
  }
  async function connectReverse(host) {
    let nextKey = reverseHostKey(host);
    if (!nextKey || reverseConnKey === nextKey && reverseWs && reverseWs.readyState <= WebSocket.OPEN) return;
    reverseHostId === host.id && reverseConnKey === nextKey || (reverseBackoffMs = 1e3), reverseReconnectTimer && (clearTimeout(reverseReconnectTimer), reverseReconnectTimer = null), disconnectReverseSocket(), reverseHostId = host.id, reverseConnKey = nextKey;
    try {
      let clientId = await getClientInstanceId();
      if (reverseConnKey !== nextKey || reverseWs && reverseWs.readyState <= WebSocket.OPEN) return;
      let ws = new WebSocket(toWebSocketUrl(host.url, "/api/reverse-browser"), host.token ? ["fufucode", host.token] : ["fufucode"]);
      reverseWs = ws, ws.onopen = async () => {
        let tabs2 = await listOpenTabs().catch(() => []);
        reverseWs !== ws || ws.readyState !== WebSocket.OPEN || (reverseBackoffMs = 1e3, setReverseBadge(!0), ws.send(JSON.stringify({
          t: "handshake",
          clientId,
          browser: navigator.userAgent.includes("Edg/") ? "Edge" : "Chrome",
          browserVersion: "MV3",
          extensionVersion: extensionVersion(),
          extensionBuild: extensionBuild(),
          reloadProtocol: RELOAD_PROTOCOL_VERSION,
          tabCount: tabs2.length,
          activeUrl: tabs2.find((t) => t.active && !isRestrictedTabUrl(t.url))?.url || tabs2.find((t) => t.active)?.url || "",
          capabilities: RELAY_CAPS,
          tabs: tabs2
        })), broadcast({ t: "host:reverseState", connected: !0 }));
      }, ws.onmessage = (e) => {
        if (reverseWs !== ws) return;
        let m = JSON.parse(String(e.data));
        if (m?.t === "reload") {
          chrome.runtime.reload();
          return;
        }
        m?.t === "command" && runReverseCommand(host.id, m.action, m.arguments ?? {}, async (ok, result, error) => {
          ws.readyState === WebSocket.OPEN ? ws.send(JSON.stringify({ t: "result", id: m.id, ok, result, error })) : await callHostHttp(host, "POST", "/api/result", { id: m.id, ok, result, error }).catch(() => {
          });
        });
      }, ws.onclose = () => {
        reverseWs === ws && (reverseWs = null, setReverseBadge(!1), broadcast({ t: "host:reverseState", connected: !1 }), reverseConnKey === nextKey && (scheduleReverseReconnect(host.id), startLongPoll(host)));
      };
    } catch {
      if (reverseConnKey !== nextKey) return;
      scheduleReverseReconnect(host.id), startLongPoll(host);
    }
  }
  async function startLongPoll(host) {
    lpAbort?.abort();
    let ac = lpAbort = new AbortController(), clientId = await getClientInstanceId();
    if (ac.signal.aborted) return;
    let browserName = navigator.userAgent.includes("Edg/") ? "Edge" : "Chrome";
    try {
      await callHostHttp(host, "POST", "/api/extension/handshake", {
        clientId,
        browser: browserName,
        browserVersion: "MV3",
        extensionVersion: extensionVersion(),
        extensionBuild: extensionBuild(),
        reloadProtocol: RELOAD_PROTOCOL_VERSION,
        capabilities: RELAY_CAPS
      });
    } catch {
      return;
    }
    for (; !ac.signal.aborted && reverseHostId === host.id && reverseWs?.readyState !== WebSocket.OPEN; )
      try {
        let r = await fetch(`${host.url}/api/next`, { headers: host.token ? { Authorization: `Bearer ${host.token}` } : {}, signal: ac.signal }), cmd = r.ok ? JSON.parse(await r.text() || "null") : null;
        if (ac.signal.aborted) break;
        cmd?.id && await runReverseCommand(host.id, cmd.action, cmd.arguments ?? {}, async (ok, result, error) => {
          await callHostHttp(host, "POST", "/api/result", { id: cmd.id, ok, result, error }).catch(() => {
          });
        });
      } catch {
        if (ac.signal.aborted) break;
        await new Promise((r) => setTimeout(r, 2e3));
      }
  }
  async function openPanelOrFocus(windowId, tabId) {
    try {
      if (typeof tabId == "number") {
        let t = await chrome.tabs.update(tabId, { active: !0 }).catch(() => null);
        t?.windowId !== void 0 && await chrome.windows.update(t.windowId, { focused: !0 }).catch(() => {
        });
      }
      if (typeof windowId == "number" && chrome.sidePanel?.open) {
        await chrome.sidePanel.open({ windowId });
        return;
      }
    } catch {
    }
    await openOrFocusFullTab(windowId);
  }
  async function waitConfirm(target, tabId, windowId, url, action, reason, summary, deadline) {
    let confirmId = `c_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`, domain = (() => {
      try {
        return new URL(url).hostname;
      } catch {
        return "unknown";
      }
    })(), request = { confirmId, tabId, url: redactUrl(url), domain, action, reason, summary, createdAtMs: Date.now() };
    await overlayCall(tabId, { t: "overlay:needsYou", label: `\u9700\u8981\u786E\u8BA4\uFF1A${action}` });
    let notifId = await notifyUser("FuFuCode \u5B89\u5168\u786E\u8BA4", `${domain}: ${reason}\uFF08\u70B9\u51FB\u6253\u5F00\u4FA7\u680F\u786E\u8BA4\uFF09`, 2);
    notifId && notifActions.set(notifId, { windowId, tabId });
    try {
      return await new Promise((resolve) => {
        let recipients = [...panelPorts.values()].filter((p) => ownsApproval(p.view, target));
        if (!recipients.length) return resolve(!1);
        let timer = setTimeout(() => {
          pendingConfirms.delete(confirmId), broadcast({ t: "reverse:confirmClosed", confirmId }), resolve(!1);
        }, Math.max(0, deadline - Date.now()));
        pendingConfirms.set(confirmId, { target, request, resolve, timer });
        for (let panel of recipients) postToPanel(panel, { t: "reverse:confirmRequested", request });
      });
    } finally {
      notifId && notifActions.delete(notifId), await overlayIfPresent(tabId, { t: "overlay:clearNeedsYou" });
    }
  }
  async function runReverseCommand(hostId, action, rawArgs, rawReply) {
    let replied = !1, reply = async (ok, res, err) => {
      replied || (replied = !0, await rawReply(ok, res, err));
    }, deadlineMs = resolveCommandTimeoutMs(action, rawArgs), deadline = Date.now() + deadlineMs, watchdog = setTimeout(() => {
      reply(!1, null, `\u6269\u5C55\u6267\u884C '${action}' \u8D85\u65F6\uFF08${Math.round(deadlineMs / 1e3)}s\uFF09\uFF0C\u76EE\u6807\u6807\u7B7E\u9875\u53EF\u80FD\u65E0\u54CD\u5E94\u6216\u5DF2\u4F11\u7720\u3002`);
    }, deadlineMs);
    try {
      await ensureHydrated();
      let args = { ...rawArgs || {} }, owner = typeof args.__owner == "string" ? args.__owner : void 0, caller = typeof args.__sessionId == "string" ? args.__sessionId.trim() : "";
      delete args.__sessionId;
      let preApproved = args.__preApproved === !0, hostActionApproved = args.__actionApproved === !0, hostConfirmed = args.__confirmed === !0 || args.confirmed === !0;
      delete args.__owner, delete args.__preApproved, delete args.__actionApproved, delete args.__confirmed, delete args.confirmed;
      let act = action.toLowerCase(), isHostAgent = owner !== "browser-extension", sessionKey = caller || (isHostAgent ? "agent" : activeSessionId || "default"), respectOwner = !!caller || !isHostAgent;
      if (act === "collect" && args.tabId !== void 0 && (!Number.isInteger(args.tabId) || Number(args.tabId) <= 0))
        return reply(!1, null, "\u65E0\u6548\u7684 tabId");
      if (act === "tabs")
        return await reply(!0, { ok: !0, tabs: await listOpenTabs() });
      if (act === "cdp_targets") {
        let explicitTabId2 = typeof args.tabId == "number" ? args.tabId : null, targetTab = explicitTabId2 !== null ? await chrome.tabs.get(explicitTabId2).catch(() => null) : await activeTab(), tid = targetTab?.id && !isRestrictedTabUrl(targetTab.url) ? targetTab.id : null;
        return await reply(!0, {
          ok: !0,
          tabId: tid,
          attached: tid !== null ? isDebuggerAttached(tid) : !1,
          attachedTabIds: listAttachedDebuggerTabs(),
          childSessions: tid !== null ? listChildCdpSessions(tid) : listChildCdpSessions()
        });
      }
      if (act === "cdp_detach" && args.all === !0)
        return await detachAllHolders("automation"), await reply(!0, { ok: !0, detachedAll: !0, attachedTabIds: listAttachedDebuggerTabs() });
      if (act === "group_tabs") {
        let ids = Array.isArray(args.tabIds) ? args.tabIds.map(Number) : [];
        return reply(!0, await groupTabsExplicit(ids, typeof args.title == "string" ? args.title : void 0, typeof args.color == "string" ? args.color : void 0));
      }
      if (act === "ungroup_tabs") {
        let ids = Array.isArray(args.tabIds) ? args.tabIds.map(Number) : [];
        return reply(!0, await ungroupTabsExplicit(ids));
      }
      if (act === "open_tab") {
        let url = String(args.url || "");
        if (!/^https?:\/\//i.test(url))
          return reply(!1, null, "\u4EC5\u5141\u8BB8 http/https \u5730\u5740\uFF08\u4E0D\u652F\u6301 edge://\u3001chrome://\u3001file:// \u6216 about:blank\uFF1B\u672C\u5730\u9884\u89C8\u53EF\u5148\u542F\u52A8 127.0.0.1 HTTP \u670D\u52A1\uFF09\u3002");
        let created = await chrome.tabs.create({ url, active: args.active !== !1 });
        created.id && (await ensureTabInChatGroup(created.id, sessionKey), args.wait !== !1 && await waitForTabNavigation(created.id, String(args.waitUntil || "load"), Number(args.timeoutMs) || 8e3));
        let finalTab = created.id ? await chrome.tabs.get(created.id).catch(() => created) : created, resolvedUrl = effectiveTabUrl(finalTab) || url;
        return reply(!0, {
          ok: !0,
          tabId: finalTab?.id,
          url: redactUrl(resolvedUrl),
          title: finalTab?.title || "",
          status: finalTab?.status,
          ...isPendingNavigationTab(finalTab) ? { loading: !0 } : {}
        });
      }
      if (act === "activate_tab") {
        let tid = Number(args.tabId);
        if (!Number.isFinite(tid)) return reply(!1, null, "\u7F3A\u5C11\u6709\u6548\u7684 tabId");
        let tabOwner = getTabOwner(tid);
        if (respectOwner && tabOwner && tabOwner !== sessionKey) return reply(!1, null, `\u6807\u7B7E\u9875\u6B63\u88AB\u53E6\u4E00\u4F1A\u8BDD (${tabOwner}) \u5360\u7528`);
        let t = await chrome.tabs.update(tid, { active: !0 }).catch(() => null);
        return t ? (t.id && (!tabOwner || tabOwner === sessionKey) && touchSessionTab(t.id, sessionKey), t.windowId !== void 0 && await chrome.windows.update(t.windowId, { focused: !0 }).catch(() => {
        }), reply(!0, { ok: !0, tabId: t.id, title: t.title || "", url: redactUrl(effectiveTabUrl(t)) })) : reply(!1, null, `\u672A\u627E\u5230\u6807\u7B7E\u9875 ${tid}`);
      }
      if (act === "close_tab") {
        let tid = Number(args.tabId);
        if (!Number.isFinite(tid)) return reply(!1, null, "\u7F3A\u5C11\u6709\u6548\u7684 tabId");
        let tabOwner = getTabOwner(tid);
        return respectOwner && tabOwner && tabOwner !== sessionKey ? reply(!1, null, `\u6807\u7B7E\u9875\u6B63\u88AB\u53E6\u4E00\u4F1A\u8BDD (${tabOwner}) \u5360\u7528`) : (await detachDebugger(tid).catch(() => {
        }), await removeTabClean(tid), reply(!0, { ok: !0, closedTabId: tid }));
      }
      let explicitTabId = typeof args.tabId == "number" ? args.tabId : null, tab = null, focusedUserTab = null;
      if (explicitTabId !== null) {
        if (tab = await chrome.tabs.get(explicitTabId).catch(() => null), !tab?.id)
          return reply(!1, null, `\u672A\u627E\u5230\u6807\u7B7E\u9875 ${explicitTabId}\uFF08\u53EF\u80FD\u5DF2\u5173\u95ED\uFF09\uFF0C\u8BF7\u8C03\u7528 tabs \u67E5\u770B\u5F53\u524D\u6807\u7B7E\u9875\u6216\u4F7F\u7528 open_tab \u65B0\u5EFA\u3002`);
      } else {
        focusedUserTab = await activeTab(), tab = focusedUserTab;
        let ownTab = await findSessionTab(sessionKey);
        if (ownTab?.id) {
          let focusedOwner = tab?.id ? getTabOwner(tab.id) : null;
          (!tab?.id || isRestrictedTabUrl(effectiveTabUrl(tab)) || !!(respectOwner && focusedOwner && focusedOwner !== sessionKey) || caller && focusedOwner !== sessionKey) && (tab = ownTab);
        }
      }
      if (act === "open_url" || act === "navigate") {
        let navDir = String(args.direction || args.action || (args.url ? "goto" : "")).toLowerCase();
        if (navDir === "back" || navDir === "forward" || navDir === "reload") {
          if (!tab?.id || isRestrictedTabUrl(effectiveTabUrl(tab))) return reply(!1, null, "\u65E0\u53EF\u7528\u7684\u975E\u53D7\u4FDD\u62A4\u6807\u7B7E\u9875");
          let activeOwner2 = getTabOwner(tab.id);
          if (respectOwner && activeOwner2 && activeOwner2 !== sessionKey) return reply(!1, null, `\u76EE\u6807\u6807\u7B7E\u9875\u6B63\u88AB\u53E6\u4E00\u4F1A\u8BDD (${activeOwner2}) \u5360\u7528`);
          let gLabel = await ensureTabInChatGroup(tab.id, sessionKey);
          await setWorkingTab(tab.id, `FuFuCode \xB7 ${navDir}`, gLabel);
          try {
            let res = await runCdpEnhancedAction(tab, navDir, args, sessionKey);
            return reply(res.ok !== !1, res, res.error);
          } finally {
            await clearWorkingTab(tab.id);
          }
        }
        let url = String(args.url || "");
        if (!/^https?:\/\//i.test(url))
          return reply(!1, null, "\u4EC5\u5141\u8BB8 http/https \u5730\u5740\uFF08\u4E0D\u652F\u6301 edge://\u3001chrome://\u3001file:// \u6216 about:blank\uFF1B\u672C\u5730\u9884\u89C8\u53EF\u5148\u542F\u52A8 127.0.0.1 HTTP \u670D\u52A1\uFF09\u3002");
        let activeOwner = tab?.id ? getTabOwner(tab.id) : null;
        if (tab = !tab?.id || isRestrictedTabUrl(effectiveTabUrl(tab)) || respectOwner && activeOwner && activeOwner !== sessionKey ? await chrome.tabs.create({ url, active: !0 }) : await chrome.tabs.update(tab.id, { url }) ?? tab, tab?.id) {
          let navTabId = tab.id, gLabel = await ensureTabInChatGroup(navTabId, sessionKey);
          await setWorkingTab(navTabId, "FuFuCode \xB7 navigate", gLabel);
          try {
            await waitForTabNavigation(navTabId, String(args.waitUntil || "load"), Number(args.timeoutMs) || 12e3), tab = await chrome.tabs.get(navTabId).catch(() => tab);
          } finally {
            await clearWorkingTab(navTabId);
          }
        }
        return reply(!0, {
          ok: !0,
          tabId: tab?.id,
          url: redactUrl(effectiveTabUrl(tab) || url),
          title: tab?.title || "",
          status: tab?.status,
          ...isPendingNavigationTab(tab) ? { loading: !0 } : {}
        });
      }
      if (tab?.id && isPendingNavigationTab(tab) && act !== "wait") {
        let waitBudget = Math.min(8e3, Math.max(1500, deadline - Date.now() - 2e3)), committed = await waitForTabUrlCommit(tab.id, waitBudget);
        if (!committed?.id)
          return reply(!1, null, `\u6807\u7B7E\u9875 ${tab.id} \u5DF2\u5173\u95ED\u3002`);
        tab = committed;
      }
      if (tab?.id && isPendingNavigationTab(tab) && act !== "wait") {
        let pendingUrl = redactUrl(tab.pendingUrl || "");
        return act === "state" || act === "snapshot" ? reply(!0, {
          ok: !0,
          state: {
            loading: !0,
            tabId: tab.id,
            url: pendingUrl,
            title: tab.title || "",
            message: "\u76EE\u6807\u6807\u7B7E\u9875\u4ECD\u5728\u52A0\u8F7D\uFF0C\u5C1A\u672A\u63D0\u4EA4\u9875\u9762\u6587\u6863\uFF1B\u53EF\u8C03\u7528 wait\uFF08loadState: 'domcontentloaded'\uFF09\u7B49\u5F85\u52A0\u8F7D\u5B8C\u6210\u3002",
            tabs: await listOpenTabs()
          }
        }) : reply(!1, null, `\u6807\u7B7E\u9875 ${tab.id} \u4ECD\u5728\u52A0\u8F7D\uFF08${pendingUrl}\uFF09\uFF0C\u5C1A\u672A\u63D0\u4EA4\u9875\u9762\u6587\u6863\uFF1B\u53EF\u8C03\u7528 wait\uFF08tabId: ${tab.id}, loadState: "domcontentloaded"\uFF09\u7B49\u5F85\u52A0\u8F7D\u5B8C\u6210\u540E\u91CD\u8BD5\u3002`);
      }
      let effectiveUrl = effectiveTabUrl(tab);
      if (!tab?.id || (act !== "wait" ? isRestrictedTabUrl(tab.url) : isRestrictedTabUrl(effectiveUrl)))
        return act === "state" || act === "snapshot" ? reply(!0, {
          ok: !0,
          state: {
            restrictedActiveTab: !0,
            tabId: tab?.id ?? null,
            url: tab?.url || "",
            title: tab?.title || "",
            message: "\u5F53\u524D\u6D3B\u52A8\u6807\u7B7E\u9875\u4E3A\u6D4F\u89C8\u5668\u53D7\u4FDD\u62A4\u9875\u9762\uFF08\u65E0\u6CD5\u6CE8\u5165\u811A\u672C\uFF09\uFF1B\u8BF7\u8C03\u7528 navigate \u6253\u5F00\u7F51\u9875\uFF0C\u6216\u6307\u5B9A\u4E0B\u65B9\u666E\u901A\u6807\u7B7E\u9875\u7684 tabId\u3002",
            tabs: await listOpenTabs()
          }
        }) : reply(!1, null, "\u65E0\u53EF\u7528\u7684\u975E\u53D7\u4FDD\u62A4\u6807\u7B7E\u9875\uFF08\u8BF7\u5148\u8C03\u7528 navigate / open_tab \u6216\u6307\u5B9A\u666E\u901A\u7F51\u9875\u7684 tabId\uFF09");
      let existingOwner = getTabOwner(tab.id);
      if (respectOwner && existingOwner && existingOwner !== sessionKey)
        return reply(!1, null, `\u76EE\u6807\u6807\u7B7E\u9875\u6B63\u88AB\u53E6\u4E00\u4F1A\u8BDD (${existingOwner}) \u5360\u7528\uFF0C\u8BF7\u4F7F\u7528 open_tab \u65B0\u5EFA\u6807\u7B7E\u9875\u6216\u5728\u9762\u677F\u70B9\u51FB\u300C\u63A5\u7BA1\u300D\u3002`);
      let tabLock = getTabLock(tab.id);
      if (tabLock && tabLock.owner !== sessionKey && act !== "unlock")
        return reply(!1, null, `\u76EE\u6807\u6807\u7B7E\u9875\u5DF2\u88AB\u4F1A\u8BDD (${tabLock.owner}) \u72EC\u5360\u9501\u5B9A\uFF0C\u8BF7\u7B49\u5F85\u89E3\u9501\u6216\u6362\u7528 open_tab\u3002`);
      if (consumeUserUnlocked(tab.id) && act !== "lock" && act !== "unlock" && !isReadOnlyBrowserAction(act, args))
        return reply(!1, null, "\u7528\u6237\u5728\u9501\u5B9A\u671F\u95F4\u70B9\u51FB\u4E86\u300C\u63A5\u7BA1\u89E3\u9501\u300D\uFF0C\u5DF2\u4E2D\u6B62\u540E\u7EED\u81EA\u52A8\u5199\u5165\uFF1B\u8BF7\u5148\u8C03\u7528 state \u786E\u8BA4\u5F53\u524D\u9875\u9762\u72B6\u6001\u540E\u518D\u7EE7\u7EED\u3002");
      existingOwner === sessionKey && touchSessionTab(tab.id, sessionKey);
      let documentId = typeof args.documentId == "string" && args.documentId.trim() ? args.documentId.trim() : void 0, peek;
      if (["click", "dblclick", "rightclick", "drag", "type", "fill", "input", "press_key", "key", "submit"].includes(act)) {
        await ensureScriptInjected(tab.id, ["content/dom-agent.js"], documentId);
        let targetArgs = act === "drag" ? { selector: args.fromSelector ?? args.toSelector, ref: args.fromRef ?? args.toRef, x: args.fromX ?? args.toX, y: args.fromY ?? args.toY } : args;
        peek = (await executeScriptSafe(tab.id, { args: [targetArgs], func: (b) => window.__fufucodeDomAgent?.peekTarget(b) ?? { found: !1 } }, documentId ? { documentId } : void 0))?.[0]?.result;
      }
      let risk = requiresExtensionConfirmation({
        action,
        argumentsObj: args,
        url: effectiveUrl,
        selector: args.selector || peek?.selector,
        targetText: args.targetText || peek?.text,
        targetType: peek?.type,
        isSubmitLike: peek?.isSubmitLike,
        customSensitiveDomains: await getSensitiveDomains()
      });
      if (risk.required && !hostConfirmed) {
        if (isHostAgent) {
          if (!(risk.source === "action" && hostActionApproved))
            return await reply(!0, { ok: !1, needsConfirmation: !0, reason: risk.reason, text: peek?.text || risk.reason, tabId: tab.id, url: redactUrl(effectiveUrl) });
        } else if (!preApproved || risk.highRisk) {
          let summary = typeof args.method == "string" ? `${action} ${args.method} ${JSON.stringify(args.params ?? {}).slice(0, 80)}` : Array.isArray(args.files) ? `${action} ${args.files.join(", ").slice(0, 100)}` : `${action} ${JSON.stringify(args).slice(0, 120)}`, approved = await waitConfirm({ hostId, sessionId: sessionKey }, tab.id, tab.windowId, effectiveUrl, action, risk.reason, summary, deadline);
          if (replied || Date.now() >= deadline) return reply(!1, null, "\u5B89\u5168\u786E\u8BA4\u5DF2\u8D85\u65F6");
          if (!approved) return await reply(!1, null, `\u6269\u5C55\u4FA7\u5B89\u5168\u62E6\u622A\uFF1A${risk.reason}`);
          if (effectiveTabUrl(await chrome.tabs.get(tab.id)) !== effectiveUrl || getTabOwner(tab.id) !== existingOwner)
            return reply(!1, null, "\u786E\u8BA4\u671F\u95F4\u76EE\u6807\u7F51\u9875\u6216\u6240\u5C5E\u4F1A\u8BDD\u5DF2\u5207\u6362\uFF0C\u8BF7\u91CD\u8BD5");
        }
      }
      let readOnly = isReadOnlyBrowserAction(act, args);
      if (!readOnly) {
        let gLabel = await ensureTabInChatGroup(tab.id, sessionKey);
        await setWorkingTab(tab.id, `FuFuCode \xB7 ${action}`, gLabel);
      }
      try {
        if (act === "batch") {
          let rawSteps = Array.isArray(args.actions) ? args.actions : [];
          if (!rawSteps.length) return await reply(!1, null, "batch \u9700\u8981\u975E\u7A7A\u7684 actions \u6570\u7EC4\u3002");
          if (rawSteps.length > 25) return await reply(!1, null, "batch \u5355\u6B21\u6700\u591A 25 \u4E2A\u52A8\u4F5C\uFF0C\u8BF7\u62C6\u6279\u6267\u884C\u3002");
          let stopOnError = args.stopOnError !== !1, customSensitiveDomains = await getSensitiveDomains(), stepResults = [], abortedReason, startUrl = effectiveUrl;
          for (let i = 0; i < rawSteps.length; i++) {
            let item = rawSteps[i] || {}, subAct = String(item.action || "").trim().toLowerCase();
            if (!subAct || subAct === "batch") {
              abortedReason = subAct ? "\u7981\u6B62\u5728 batch \u5185\u5D4C\u5957 batch" : `\u7B2C ${i + 1} \u6B65\u7F3A\u5C11 action`, stepResults.push({ index: i, action: subAct || "(empty)", ok: !1, error: abortedReason });
              break;
            }
            let subArgs = {
              ...item.arguments && typeof item.arguments == "object" && !Array.isArray(item.arguments) ? item.arguments : {},
              ...item
            };
            delete subArgs.action, delete subArgs.arguments, documentId && subArgs.documentId === void 0 && (subArgs.documentId = documentId);
            let latestTab = await chrome.tabs.get(tab.id).catch(() => null);
            if (!latestTab?.id) {
              abortedReason = `\u6807\u7B7E\u9875 ${tab.id} \u5728\u7B2C ${i + 1} \u6B65\u524D\u5DF2\u5173\u95ED`;
              break;
            }
            let curUrl = effectiveTabUrl(latestTab);
            if (i > 0 && curUrl && curUrl !== startUrl && !["wait", "state", "aria_snapshot", "collect", "screenshot"].includes(subAct)) {
              abortedReason = `\u68C0\u6D4B\u5230\u4E3B\u5E27\u5BFC\u822A\u53D8\u66F4\uFF08${redactUrl(startUrl)} \u2192 ${redactUrl(curUrl)}\uFF09\uFF0C\u5DF2\u6309\u5B89\u5168\u7B56\u7565\u5728\u7B2C ${i + 1} \u6B65\u524D\u4E2D\u6B62\u6279\u5904\u7406\uFF0C\u8BF7\u5237\u65B0\u72B6\u6001\u540E\u7EE7\u7EED\u3002`;
              break;
            }
            if (getPendingDialog(tab.id)?.open && subAct !== "dialog") {
              abortedReason = `\u7B2C ${i + 1} \u6B65\u524D\u68C0\u6D4B\u5230\u672A\u5904\u7406\u7684 JS \u5F39\u7A97\uFF0C\u5DF2\u4E2D\u6B62\u6279\u5904\u7406\u3002`;
              break;
            }
            let subPeek;
            ["click", "dblclick", "rightclick", "drag", "type", "fill", "input", "press_key", "key", "submit"].includes(subAct) && (await ensureScriptInjected(tab.id, ["content/dom-agent.js"], documentId), subPeek = (await executeScriptSafe(tab.id, { args: [subArgs], func: (b) => window.__fufucodeDomAgent?.peekTarget(b) ?? { found: !1 } }, documentId ? { documentId } : void 0))?.[0]?.result);
            let subRisk = requiresExtensionConfirmation({
              action: subAct,
              argumentsObj: subArgs,
              url: curUrl,
              selector: subArgs.selector || subPeek?.selector,
              targetText: subArgs.targetText || subPeek?.text,
              targetType: subPeek?.type,
              isSubmitLike: subPeek?.isSubmitLike,
              customSensitiveDomains
            });
            if (subRisk.required && !hostConfirmed && !(subRisk.source === "action" && hostActionApproved)) {
              if (isHostAgent && i === 0)
                return await reply(!0, { ok: !1, needsConfirmation: !0, reason: `batch[0] ${subRisk.reason}`, text: subPeek?.text || subRisk.reason, tabId: tab.id, url: redactUrl(curUrl) });
              abortedReason = `\u7B2C ${i + 1} \u6B65 (${subAct}) \u89E6\u53D1\u5B89\u5168\u786E\u8BA4\uFF1A${subRisk.reason}\uFF1B\u5DF2\u4E2D\u6B62\u5269\u4F59\u6279\u5904\u7406\uFF0C\u8BF7\u5355\u72EC\u6267\u884C\u8BE5\u654F\u611F\u6B65\u9AA4\u3002`, stepResults.push({ index: i, action: subAct, ok: !1, error: abortedReason });
              break;
            }
            let stepOut;
            try {
              if (subAct === "collect") {
                let options = collectOptions(subArgs), data = await collectTabMd(tab.id, options, latestTab.url);
                stepOut = { ok: !0, tabId: tab.id, scope: options.scope, ...data };
              } else if (subAct === "evaluate") {
                let value = await evaluateInTabViaDebugger(tab.id, String(subArgs.script || subArgs.expression || ""), {
                  sessionId: typeof subArgs.sessionId == "string" ? subArgs.sessionId : void 0,
                  timeoutMs: typeof subArgs.timeoutMs == "number" ? subArgs.timeoutMs : void 0,
                  clearForeignFrames: subArgs.clearForeignFrames === !0
                });
                stepOut = { ok: !0, tabId: tab.id, value };
              } else
                stepOut = await runCdpEnhancedAction(latestTab, subAct, subArgs, sessionKey);
            } catch (stepErr) {
              stepOut = { ok: !1, error: stepErr instanceof Error ? stepErr.message : String(stepErr) };
            }
            if (stepResults.push({
              index: i,
              action: subAct,
              ok: stepOut.ok !== !1,
              ...stepOut.ok === !1 ? { error: stepOut.error || "\u6267\u884C\u5931\u8D25" } : { result: stepOut }
            }), stepOut.ok === !1 && stopOnError) {
              abortedReason = `\u7B2C ${i + 1} \u6B65 (${subAct}) \u5931\u8D25\uFF1A${stepOut.error || "\u6267\u884C\u5931\u8D25"}`;
              break;
            }
          }
          let finalTab = await chrome.tabs.get(tab.id).catch(() => tab), completedCount = stepResults.filter((s) => s.ok).length, skippedCount = Math.max(0, rawSteps.length - stepResults.length);
          return await reply(!0, {
            ok: !abortedReason,
            tabId: tab.id,
            url: redactUrl(effectiveTabUrl(finalTab)),
            completedCount,
            totalCount: rawSteps.length,
            skippedCount,
            ...abortedReason ? { abortedReason } : {},
            results: stepResults
          });
        }
        if (act === "collect") {
          let options = collectOptions(args), data = await collectTabMd(tab.id, options, tab.url);
          return await reply(!0, { ok: !0, tabId: tab.id, scope: options.scope, ...data });
        }
        if (act === "evaluate") {
          let script = String(args.script || args.expression || ""), evalSessionId = typeof args.sessionId == "string" ? args.sessionId : void 0, evalTimeout = typeof args.timeoutMs == "number" ? args.timeoutMs : void 0;
          try {
            let value = await evaluateInTabViaDebugger(tab.id, script, {
              sessionId: evalSessionId,
              timeoutMs: evalTimeout,
              clearForeignFrames: args.clearForeignFrames === !0
            });
            return await reply(!0, { ok: !0, tabId: tab.id, value });
          } catch (evalErr) {
            if (evalSessionId || !isDebuggerConflictError(evalErr)) throw evalErr;
            let payload = (await executeScriptSafe(tab.id, {
              world: "MAIN",
              args: [script],
              func: async (code) => {
                try {
                  return { ok: !0, value: await (0, eval)(code) };
                } catch (e) {
                  let msg = e instanceof Error ? e.message : String(e), cspBlocked = /unsafe-eval|Content Security Policy|EvalError/i.test(msg);
                  return { ok: !1, error: msg, cspBlocked };
                }
              }
            }, { timeoutMs: evalTimeout ?? 15e3, documentId }).catch(() => null))?.[0]?.result;
            if (payload?.ok)
              return await reply(!0, { ok: !0, tabId: tab.id, fallback: "scripting-main", value: payload.value ?? null });
            throw payload && !payload.cspBlocked && payload.error ? new Error(payload.error) : evalErr;
          }
        }
        try {
          let res = await runCdpEnhancedAction(tab, action, args, sessionKey);
          return (act === "state" || act === "snapshot") && res.ok !== !1 && focusedUserTab?.id && focusedUserTab.id !== tab.id && !isRestrictedTabUrl(effectiveTabUrl(focusedUserTab)) && res.state && typeof res.state == "object" && (res.state.otherFocusedTab = {
            tabId: focusedUserTab.id,
            title: focusedUserTab.title || "",
            url: redactUrl(effectiveTabUrl(focusedUserTab))
          }), await reply(res.ok !== !1, res, res.error);
        } catch (actionErr) {
          if ((act === "state" || act === "snapshot") && typeof args.tabId != "number" && isScriptRestrictionError(actionErr)) {
            let allNormal = await chrome.tabs.query({ windowType: "normal" }).catch(() => []), customSensitiveDomains = await getSensitiveDomains(), alt = allNormal.find((t) => {
              if (!t.id || t.id === tab.id || isRestrictedTabUrl(t.url) || t.discarded) return !1;
              let tabOwner = getTabOwner(t.id);
              return respectOwner && tabOwner && tabOwner !== sessionKey ? !1 : !requiresExtensionConfirmation({ action, argumentsObj: args, url: t.url, customSensitiveDomains }).required;
            });
            if (alt?.id)
              try {
                let altRes = await runCdpEnhancedAction(alt, action, args, sessionKey);
                return await reply(altRes.ok !== !1, altRes, altRes.error);
              } catch {
              }
            return await reply(!0, {
              ok: !0,
              state: {
                restrictedActiveTab: !0,
                tabId: tab.id,
                url: tab.url || "",
                title: tab.title || "",
                message: "\u5F53\u524D\u6D3B\u52A8\u6807\u7B7E\u9875\u4E3A\u6D4F\u89C8\u5668\u53D7\u4FDD\u62A4\u9875\u9762\uFF08\u65E0\u6CD5\u6CE8\u5165\u811A\u672C\uFF09\uFF1B\u8BF7\u8C03\u7528 navigate \u6253\u5F00\u7F51\u9875\uFF0C\u6216\u6307\u5B9A\u4E0B\u65B9\u666E\u901A\u6807\u7B7E\u9875\u7684 tabId\u3002",
                tabs: await listOpenTabs()
              }
            });
          }
          throw actionErr;
        }
      } finally {
        readOnly || await clearWorkingTab(tab.id);
      }
    } catch (e) {
      await reply(!1, null, e instanceof Error ? e.message : String(e));
    } finally {
      clearTimeout(watchdog);
    }
  }
  async function deliverCollect(p, view) {
    let hostId = view?.hostId, sessionId = view?.sessionId;
    if (view && (!hostId || !sessionId)) throw new Error("\u8BF7\u5148\u65B0\u5EFA\u6216\u6253\u5F00\u4F1A\u8BDD");
    if (await ensureHydrated(), view && (view.hostId !== hostId || view.sessionId !== sessionId)) throw new Error("\u76EE\u6807\u4F1A\u8BDD\u5DF2\u5207\u6362\uFF0C\u8BF7\u91CD\u65B0\u91C7\u96C6");
    let host = view ? hostsCache.find((h) => h.id === hostId) : getHost();
    if (!host) throw new Error("\u5F53\u524D\u65E0\u53EF\u7528\u5BBF\u4E3B");
    let body = { ...p, url: p.url || "", targetSessionId: (view ? sessionId : activeSessionId) || void 0 };
    return proxyRpcWithHost(host, "POST", "/api/extension/collect", "collect", body, body);
  }
  function createRpcHandlers(panel, from) {
    let view = panel?.view, windowId = () => from?.windowId ?? panel?.windowId, panelTabs = async () => (await readPanelTabs())(windowId()), targetTabId = async (tabId) => {
      let id = tabId ?? (await panelTabs()).find((t) => t.active)?.tabId;
      if (!id) throw new Error("\u65E0\u6D3B\u52A8\u6807\u7B7E\u9875");
      return id;
    }, currentHost = () => view ? hostsCache.find((h) => h.id === view.hostId) ?? null : getHost(), proxyRpc = (method, path, action, params = {}, body) => proxyRpcWithHost(currentHost(), method, path, action, params, body), activate = async (method, path, action, params, expectedId) => {
      let host = currentHost();
      if (!view || !host) throw new Error("\u4F1A\u8BDD\u9762\u677F\u5DF2\u65AD\u5F00\uFF0C\u8BF7\u5237\u65B0\u540E\u91CD\u8BD5");
      let snap = await view.open(host, () => proxyRpcWithHost(host, method, path, action, params, method === "GET" ? void 0 : params), expectedId);
      return selectedHostId = host.id, activeSessionId = view.sessionId, activeProjectPath = view.projectPath, persistActiveTarget(), showConfirmations(view), snap;
    };
    return {
      initPanel: async (receiveDrafts = !0, documentWindowId) => {
        panel && typeof documentWindowId == "number" && (panel.windowId = from?.windowId ?? documentWindowId), await ensureHydrated();
        let hosts = (await refreshHosts()).map(webHost), [tabs2, shortcuts, sensitiveDomains, pendingDrafts] = await Promise.all([
          panelTabs(),
          listShortcuts(),
          getSensitiveDomains(),
          draftInbox.drain(receiveDrafts && view ? windowId() : void 0)
        ]), h = currentHost() ?? getHost();
        view && view.hostId !== h?.id && view.select(h?.id ?? null);
        let saved = h?.id === selectedHostId ? activeSessionId : null;
        return { hosts, selectedHostId: h?.id ?? null, activeSessionId: view?.sessionId ?? saved, activeProjectPath: view?.projectPath ?? h?.projectPath, nativeConnected: nativeRelay.isConnected, nativeError: nativeRelay.error, tabs: tabs2, teachState: getTeachState(), shortcuts, customSensitiveDomains: sensitiveDomains, pendingDrafts };
      },
      refreshHosts: async () => (await ensureHydrated(), (await refreshHosts()).map(webHost)),
      selectHost: async (hostId) => {
        await ensureHydrated();
        let host = hostsCache.find((h) => h.id === hostId);
        if (!view || !host) throw new Error("\u672A\u627E\u5230\u6307\u5B9A\u5BBF\u4E3B");
        return view.select(host.id), selectedHostId = host.id, activeSessionId = activeProjectPath = null, persistActiveTarget(), webHost(host);
      },
      pairRemote: async (url, code, label) => {
        let clean = url.trim().replace(/\/+$/, ""), r = await pairHostWithCode({ url: clean, code, label });
        if (!r.ok || !r.token) return { ok: !1, error: r.error || "\u914D\u5BF9\u5931\u8D25" };
        let prof = { id: `remote:${r.deviceId || Date.now()}`, label: label || clean, url: clean, token: r.token, deviceId: r.deviceId, createdAtUtc: (/* @__PURE__ */ new Date()).toISOString() };
        return await saveRemoteProfiles([prof, ...(await loadRemoteProfiles()).filter((x) => x.url !== clean)]), await refreshHosts(), view?.select(prof.id), selectedHostId = prof.id, activeSessionId = activeProjectPath = null, persistActiveTarget(), { ok: !0 };
      },
      removeRemote: async (id) => {
        await saveRemoteProfiles((await loadRemoteProfiles()).filter((x) => x.id !== id)), await refreshHosts();
      },
      workspaceTree: () => proxyRpc("GET", "/api/workspace/tree", "workspaceTree"),
      getModels: (sessionId) => proxyRpc("GET", `/api/models?sessionId=${encodeURIComponent(sessionId || "")}`, "getModels", { sessionId }),
      createSession: (project, name, backend) => activate("POST", "/api/sessions", "createSession", { project, backend, name }),
      openSession: (sessionId) => activate("GET", `/api/sessions/${encodeURIComponent(sessionId)}/snapshot`, "openSession", { sessionId }, sessionId),
      getSnapshot: (sessionId) => proxyRpc("GET", `/api/sessions/${encodeURIComponent(sessionId)}/snapshot`, "getSnapshot", { sessionId }),
      forkSession: (sessionId, entryId) => activate("POST", `/api/sessions/${encodeURIComponent(sessionId)}/fork`, "forkSession", { sessionId, entryId }),
      getEntries: (sessionId, before = "", limit = 30) => proxyRpc("GET", `/api/sessions/${encodeURIComponent(sessionId)}/entries?before=${encodeURIComponent(before)}&limit=${limit}`, "getEntries", { sessionId, before, limit }),
      patchSession: (sessionId, name, archived) => proxyRpc("PATCH", `/api/sessions/${encodeURIComponent(sessionId)}`, "patchSession", { sessionId, name, archived }, { name, archived }),
      deleteSession: async (sessionId) => {
        let host = currentHost(), result = await proxyRpc("DELETE", `/api/sessions/${encodeURIComponent(sessionId)}`, "deleteSession", { sessionId });
        for (let panel2 of panelPorts.values()) {
          let target = panel2.view;
          target.hostId === host?.id && (target.sessionId === sessionId && target.select(target.hostId), target !== view && postToPanel(panel2, { t: "session:deleted", hostId: target.hostId, sessionId }));
        }
        return selectedHostId === host?.id && activeSessionId === sessionId && (activeSessionId = null, persistActiveTarget()), result;
      },
      sendPrompt: (sessionId, text, images = [], steer = !1, followUp = !1) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/${steer ? "steer" : "prompt"}`, steer ? "steer" : "prompt", { sessionId, text, images, steer, followUp }, { text, images, steer, followUp }),
      stopSession: (sessionId) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/stop`, "stop", { sessionId }),
      dequeueLast: (sessionId) => proxyRpc("DELETE", `/api/sessions/${encodeURIComponent(sessionId)}/queue/last`, "dequeueLast", { sessionId }),
      setModel: (sessionId, provider, modelId) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/model`, "setModel", { sessionId, provider, modelId }, { provider, modelId }),
      setThinking: (sessionId, level) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/thinking`, "setThinking", { sessionId, level }, { level }),
      setMode: (sessionId, mode) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/mode`, "setMode", { sessionId, mode }, { mode }),
      addDirectory: (sessionId, path, access, alias) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/directories`, "addDirectory", { sessionId, path, access, alias }, { path, access, alias }),
      removeDirectory: (sessionId, pathOrAlias) => proxyRpc("DELETE", `/api/sessions/${encodeURIComponent(sessionId)}/directories?pathOrAlias=${encodeURIComponent(pathOrAlias)}`, "removeDirectory", { sessionId, pathOrAlias }),
      compactSession: (sessionId, force = !1) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/compact`, "compact", { sessionId, force }, { force }),
      uiResponse: (sessionId, requestId, decision, value, cancelled = !1) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/ui-response`, "uiResponse", { sessionId, requestId, decision, value, cancelled }, { requestId, decision, value, cancelled }),
      gitChanges: (project) => proxyRpc("GET", `/api/git/changes?project=${encodeURIComponent(project)}`, "gitChanges", { project }),
      gitDiff: (project, file) => proxyRpc("GET", `/api/git/diff?project=${encodeURIComponent(project)}&file=${encodeURIComponent(file)}`, "gitDiff", { project, file }),
      listTabs: panelTabs,
      takeOverTab: async (tabId, chatKey, label) => {
        if (!view?.sessionId || view.sessionId !== chatKey) throw new Error("\u8BF7\u9009\u62E9\u63A5\u7BA1\u6807\u7B7E\u9875\u7684\u4F1A\u8BDD");
        return setTabOwner(tabId, chatKey), await ensureTabInChatGroup(tabId, chatKey, label), updatePanelTabs(), panelTabs();
      },
      inspectPro: async (tabId) => pickOnPage(await targetTabId(tabId), from, runInspectProPick),
      captureRegion: async (tabId) => pickOnPage(await targetTabId(tabId), from, runRegionCapturePick),
      collectMarkdown: async (tabId, scope) => collectTabMd(await targetTabId(tabId), scope ? { scope } : void 0),
      toggleErrorCapture: async (tabId) => {
        let id = await targetTabId(tabId);
        return { attached: await toggleErrorCapture(id), diagnostics: getTabDiagnostics(id) };
      },
      getDiagnostics: async (tabId) => getTabDiagnostics(await targetTabId(tabId)),
      panelCollect: (draft) => deliverCollect(draft, view),
      startTeach: async () => (await startTeachRecording(await targetTabId()), getTeachState()),
      stopTeach: stopTeachRecording,
      clearTeach: clearTeachRecording,
      saveShortcut: async (sc) => (await ensureHydrated(), saveShortcut({
        id: sc.id || `sc_${Date.now().toString(36)}`,
        slash: String(sc.slash || "workflow").replace(/^\/+/, ""),
        title: sc.title || "\u5DE5\u4F5C\u6D41",
        domain: sc.domain || "*",
        prompt: sc.prompt || synthesizeShortcutPrompt(sc.steps || [], sc.narration || ""),
        hostId: sc.hostId ?? (view ? view.hostId : selectedHostId) ?? void 0,
        projectPath: sc.projectPath ?? (view ? view.projectPath : activeProjectPath) ?? void 0,
        sessionId: sc.sessionId ?? (view ? view.sessionId : activeSessionId) ?? void 0,
        steps: sc.steps,
        narration: sc.narration,
        schedule: sc.schedule,
        createdAtMs: sc.createdAtMs || Date.now(),
        updatedAtMs: Date.now()
      })),
      deleteShortcut,
      exportGif: async (sessionKey) => {
        let frames = await getRunScreenshots(sessionKey || "default");
        return { dataUrl: await encodeFramesToGif(frames), frameCount: frames.length };
      },
      decideConfirm: (confirmId, approved) => {
        let p = pendingConfirms.get(confirmId);
        return !p || !ownsApproval(view, p.target) ? !1 : (clearTimeout(p.timer), pendingConfirms.delete(confirmId), broadcast({ t: "reverse:confirmClosed", confirmId }), p.resolve(approved), !0);
      },
      setSensitiveDomains: (patterns) => chrome.storage.local.set({ [STORAGE_KEYS.sensitiveDomains]: patterns }),
      openFullTab: () => openOrFocusFullTab(windowId())
    };
  }
  chrome.sidePanel?.setPanelBehavior?.({ openPanelOnActionClick: !0 }).catch(() => {
  });
  initDebuggerListeners();
  initDownloadListeners();
  setDebuggerCallbacks({
    onCdpEvent: (ev) => pushReverseTelemetry("cdpEvent", ev),
    onDetached: (tabId, reason) => pushReverseTelemetry("cdpDetached", { tabId, reason })
  });
  setDownloadEventListener((event, payload) => pushReverseTelemetry(event, { payload }));
  adoptOrphanDebuggers();
  chrome.alarms?.create?.(KEEPALIVE_ALARM, { periodInMinutes: 0.5 });
  chrome.alarms?.onAlarm?.addListener((alarm) => {
    alarm.name === KEEPALIVE_ALARM && ensureHydrated().then(async () => {
      if (reverseWs?.readyState === WebSocket.OPEN) {
        pushReverseTelemetry("ping", { ts: Date.now() });
        return;
      }
      await refreshHosts();
    });
  });
  setTeachListener(() => broadcast({ t: "teach:state", state: getTeachState() }));
  nativeRelay.onStateChanged = (connected, error) => broadcast({ t: "native:state", connected, error });
  nativeRelay.onEvent = (ev) => {
    for (let { view } of panelPorts.values()) view.nativeFrame(ev);
  };
  nativeRelay.onReverseCommand = (cmd) => void runReverseCommand("native:local", cmd.action, cmd.arguments ?? {}, async (ok, res, err) => nativeRelay.sendReverseResult(cmd.id, ok ? res : { ok: !1, error: err }));
  chrome.notifications.onClicked.addListener((notifId) => {
    let act = notifActions.get(notifId);
    act && notifActions.delete(notifId), chrome.notifications.clear(notifId, () => {
    }), openPanelOrFocus(act?.windowId, act?.tabId);
  });
  chrome.runtime.onConnect.addListener((port) => {
    if (port.name !== "fufucode-panel") return;
    let id = port.sender?.documentId ?? "default", old = panelPorts.get(id);
    old && disconnectPanel(id, old.port);
    let view = new PanelSession((message) => {
      try {
        port.postMessage(message);
      } catch {
        disconnectPanel(id, port);
      }
    }, closeNativeIfUnused), panel = { port, view, windowId: port.sender?.tab?.windowId };
    panelPorts.set(id, panel), port.onMessage.addListener((message) => {
      message?.t !== "panel:focus" || panelPorts.get(id) !== panel || (typeof message.windowId == "number" && panel.windowId !== message.windowId && (panel.windowId = message.windowId, updatePanelTabs()), panelPorts.delete(id), panelPorts.set(id, panel));
    }), port.onDisconnect.addListener(() => disconnectPanel(id, port));
  });
  chrome.windows?.getLastFocused?.().then((w) => {
    typeof w?.id == "number" && w.id !== chrome.windows.WINDOW_ID_NONE && (lastFocusedWindowId = w.id);
  }).catch(() => {
  });
  chrome.tabs.onCreated.addListener(updatePanelTabs);
  chrome.tabs.onRemoved.addListener(updatePanelTabs);
  chrome.tabs.onActivated.addListener((info) => {
    updatePanelTabs(), chrome.tabs.get(info.tabId).then((t) => {
      let windowFocused = lastFocusedWindowId === null || t.windowId === lastFocusedWindowId;
      pushReverseTelemetry("tabUpdated", { tab: tabToBrief(t), windowFocused });
    }).catch(() => {
    });
  });
  chrome.windows.onFocusChanged.addListener((windowId) => {
    windowId !== chrome.windows.WINDOW_ID_NONE && (lastFocusedWindowId = windowId), updatePanelTabs();
  });
  chrome.tabs.onCreated.addListener((t) => {
    let windowFocused = lastFocusedWindowId === null || t.windowId === lastFocusedWindowId;
    pushReverseTelemetry("tabCreated", { tab: tabToBrief(t), windowFocused });
  });
  chrome.tabs.onRemoved.addListener((tabId) => pushReverseTelemetry("tabRemoved", { tabId }));
  chrome.tabs.onUpdated.addListener((tabId, info, t) => {
    if (info.status === "complete" && restoreWorkingOverlayIfNeeded(tabId), (info.url || info.title || info.discarded !== void 0 || info.groupId !== void 0) && updatePanelTabs(), info.status || info.url || info.title || info.discarded !== void 0) {
      let windowFocused = lastFocusedWindowId === null || t.windowId === lastFocusedWindowId;
      pushReverseTelemetry("tabUpdated", { tab: tabToBrief(t), windowFocused });
    }
  });
  attachRpcServer((sender) => createRpcHandlers(panelPorts.get(sender.documentId ?? "default"), sender.tab), async (msg, sender) => {
    if (msg.t === "overlay:stopRequested") {
      await ensureHydrated();
      let id = sender.tab?.id ? getTabOwner(sender.tab.id) : null, host = getReverseHost();
      return id && host && await proxyRpcWithHost(host, "POST", `/api/sessions/${encodeURIComponent(id)}/stop`, "stop", { sessionId: id }).catch(() => {
      }), { ok: !0 };
    }
    if (msg.t === "overlay:viewConfirmRequested")
      return await openPanelOrFocus(sender.tab?.windowId, sender.tab?.id), { ok: !0 };
    if (msg.t === "overlay:userUnlocked")
      return sender.tab?.id && clearTabLockFromUser(sender.tab.id), { ok: !0 };
    if (msg.t === "recorder:step")
      return await appendRecordedStep(msg.step), { ok: !0 };
  });
  var triggerCmdOrMenu = async (kind, tab, selText) => {
    if (!tab.id || isRestrictedTabUrl(tab.url)) return;
    let panel = draftPanel(tab.windowId), sessionId = panel?.view.sessionId, hostId = panel?.view.hostId, sameTarget = () => panel?.view.sessionId === sessionId && panel?.view.hostId === hostId, postDraft = (message) => {
      if (!panel) return !1;
      if (!sameTarget() || !postToPanel(panel, { ...message, hostId, sessionId }))
        throw new Error("\u76EE\u6807\u4F1A\u8BDD\u5DF2\u5207\u6362\u6216\u5173\u95ED\uFF0C\u8BF7\u91CD\u65B0\u62FE\u53D6");
      return !0;
    };
    if (kind === "capture-region") {
      let c = await pickOnPage(tab.id, void 0, runRegionCapturePick);
      if (!c.cancelled && c.dataUrl) {
        let att = { dataUrl: c.dataUrl, note: c.note || "", title: tab.title || "", url: redactUrl(tab.url || "") };
        if (!postDraft({ t: "draft:attachment", ...att })) {
          await draftInbox.enqueue(tab.windowId, { attachment: att });
          let opened = !1;
          if (tab.windowId !== void 0 && chrome.sidePanel?.open && (opened = await chrome.sidePanel.open({ windowId: tab.windowId }).then(() => !0).catch(() => !1)), !opened) {
            let nid = await notifyUser("\u622A\u56FE\u5DF2\u653E\u5165\u5F85\u53D1\u8349\u7A3F", "\u70B9\u51FB\u901A\u77E5\u6253\u5F00 FuFuCode \u4FA7\u680F\u67E5\u770B\u5E76\u53D1\u9001", 1);
            nid && notifActions.set(nid, { windowId: tab.windowId, tabId: tab.id });
          }
        }
      }
    } else if (kind === "inspect-element") {
      let i = await pickOnPage(tab.id, void 0, runInspectProPick);
      if (!("cancelled" in i) && !postDraft({ t: "draft:inspect", inspect: i })) {
        await draftInbox.enqueue(tab.windowId, { inspect: i });
        let opened = !1;
        if (tab.windowId !== void 0 && chrome.sidePanel?.open && (opened = await chrome.sidePanel.open({ windowId: tab.windowId }).then(() => !0).catch(() => !1)), !opened) {
          let nid = await notifyUser("\u5143\u7D20\u62FE\u53D6\u5DF2\u653E\u5165\u5F85\u53D1\u8349\u7A3F", `<${i.tagName}> ${i.selector}\uFF08\u70B9\u51FB\u901A\u77E5\u6253\u5F00\u4FA7\u680F\uFF09`, 1);
          nid && notifActions.set(nid, { windowId: tab.windowId, tabId: tab.id });
        }
      }
    } else if (kind === "send-selection" && selText) await deliverCollect({ title: tab.title || "\u9009\u4E2D", url: redactUrl(tab.url || ""), kind: "\u5212\u8BCD", content: redactText(selText) }, panel?.view);
    else if (kind === "collect-page") {
      let page = await collectTabMd(tab.id);
      if (!sameTarget()) throw new Error("\u76EE\u6807\u4F1A\u8BDD\u5DF2\u5207\u6362\uFF0C\u8BF7\u91CD\u65B0\u91C7\u96C6");
      await deliverCollect({ ...page, kind: "\u6574\u9875 Markdown" }, panel?.view);
    }
  };
  chrome.commands.onCommand.addListener(async (cmd) => {
    if (cmd === "open-fulltab") return void openOrFocusFullTab();
    let t = await activeTab();
    t && triggerCmdOrMenu(cmd, t).catch((e) => notifyUser("\u64CD\u4F5C\u5931\u8D25", String(e), 2));
  });
  var regMenus = () => chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({ id: "send-selection", title: "\u53D1\u9001\u9009\u4E2D\u5185\u5BB9\u5230 FuFuCode", contexts: ["selection"] }), chrome.contextMenus.create({ id: "collect-page", title: "\u91C7\u96C6\u6574\u9875 Markdown \u5230 FuFuCode", contexts: ["page"] }), chrome.contextMenus.create({ id: "inspect-element", title: "Inspect Pro \u62FE\u53D6\u5143\u7D20", contexts: ["page", "selection"] }), chrome.contextMenus.create({ id: "capture-region", title: "\u533A\u57DF\u622A\u56FE\u4E0E\u6807\u6CE8", contexts: ["page"] });
  }), onBootOrInstall = () => {
    regMenus(), chrome.alarms?.create?.(KEEPALIVE_ALARM, { periodInMinutes: 0.5 }), ensureHydrated().then(() => refreshHosts());
  };
  chrome.runtime.onInstalled.addListener(onBootOrInstall);
  chrome.runtime.onStartup.addListener(onBootOrInstall);
  chrome.contextMenus.onClicked.addListener((info, tab) => tab && void triggerCmdOrMenu(String(info.menuItemId), tab, info.selectionText).catch((e) => notifyUser("\u91C7\u96C6\u5931\u8D25", String(e), 2)));
  initScheduleListener(async (sc) => {
    await ensureHydrated(), await refreshHosts();
    let host = sc.hostId ? hostsCache.find((h) => h.id === sc.hostId || h.hostId === sc.hostId) : getHost(), sid = sc.sessionId || activeSessionId;
    if (!host) throw new Error("\u672A\u627E\u5230\u53EF\u7528\u7684 FuFuCode \u5BBF\u4E3B\uFF08\u8BF7\u68C0\u67E5\u8FDE\u63A5\u72B6\u6001\uFF09");
    if (!sid) throw new Error("\u672A\u7ED1\u5B9A\u6216\u6253\u5F00\u4EFB\u4F55\u76EE\u6807\u4F1A\u8BDD\uFF08\u8BF7\u5728\u4FA7\u680F\u6253\u5F00\u4E00\u6B21\u4F1A\u8BDD\u540E\u91CD\u65B0\u4FDD\u5B58\u5B9A\u65F6\u4EFB\u52A1\uFF09");
    let t = await activeTab(), pre = t && !isRestrictedTabUrl(t.url) ? `<chrome-tab id="${t.id}" title="${t.title || ""}" url="${redactUrl(t.url || "")}" />

` : "";
    await proxyRpcWithHost(host, "POST", `/api/sessions/${encodeURIComponent(sid)}/prompt`, "prompt", {
      sessionId: sid,
      text: pre + sc.prompt,
      images: [],
      steer: !1,
      followUp: !1
    }, { text: pre + sc.prompt, images: [], steer: !1, followUp: !1 });
  });
  syncAllShortcutAlarms();
  ensureHydrated();
})();
