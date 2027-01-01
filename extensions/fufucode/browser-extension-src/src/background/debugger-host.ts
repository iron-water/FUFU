import { redactHeaders, redactText, redactUrl } from "../shared/redaction";
import type { DiagnosticConsoleError, DiagnosticNetworkFailure } from "../shared/protocol";
import { clearTabInsightsState, handleHeapChunkCdpEvent, handleTracingCdpEvent } from "./devtools-insights";
import { recordDownloadWillBegin } from "./downloads";
import { clampCdpTimeoutMs, DEFAULT_CDP_TIMEOUT_MS, withTimeout } from "./tab-runtime";

export interface ConsoleStackFrame {
  functionName?: string;
  url: string;
  line: number; // 1-based
  column: number; // 1-based
}

export interface ConsoleEntry {
  level: string;
  text: string;
  url?: string;
  line?: number;
  column?: number;
  stackFrames?: ConsoleStackFrame[];
  timestamp: string;
}

export interface NetworkEntry {
  requestId: string;
  method: string;
  url: string;
  status?: number;
  statusText?: string;
  mimeType?: string;
  failed?: boolean;
  errorText?: string;
  durationMs?: number;
  hasPostData?: boolean;
  postDataPreview?: string;
  requestHeaders?: Record<string, string>;
  responseHeaders?: Record<string, string>;
  timestamp: string;
}

export interface NetworkInterceptRule {
  id: string;
  urlPattern: string;
  method?: string;
  mode: "fulfill" | "fail" | "modify";
  status?: number;
  body?: string;
  contentType?: string;
  headers?: Record<string, string>;
  errorReason?: string;
}

interface NetworkResponseWaiter {
  tabId: number;
  urlNeedle?: string;
  method?: string;
  status?: number;
  started: number;
  resolve: (entry: NetworkEntry & { elapsedMs: number }) => void;
  reject: (err: Error) => void;
  timer: ReturnType<typeof setTimeout>;
}

export interface PendingDialogState {
  open: boolean;
  type: "alert" | "confirm" | "prompt" | "beforeunload";
  message: string;
  defaultPrompt?: string;
  url?: string;
  hasBrowserHandler?: boolean;
  timestamp: string;
}

export interface ChildCdpSession {
  sessionId: string;
  tabId: number;
  targetId: string;
  type: string;
  url: string;
}

interface TabAttachState {
  holders: Set<string>;
  autoReleaseTimer?: ReturnType<typeof setTimeout>;
  domainsEnabled: Set<string>;
  lastLifecycle: Set<string>;
}

const AUTOMATION_IDLE_MS = 90_000;
const ATTACH_ERROR_HINT = "附加调试器失败：当前标签页已被 F12 DevTools 或其他调试器占用，请关闭 F12 后重试。";
const ATTACH_FOREIGN_FRAME_HINT = "附加调试器失败：页面含其他浏览器扩展注入的 iframe，阻塞了 debugger 附加；若已获授权可传 clearForeignFrames: true 重试（仅隐藏冲突扩展 iframe），或改用 collect / state / get_dom 读取页面。";

const tabs = new Map<number, TabAttachState>();
const tabQueues = new Map<number, Promise<unknown>>();
const childSessions = new Map<string, ChildCdpSession>();
const pendingDialogs = new Map<number, PendingDialogState>();
const cErrs = new Map<number, DiagnosticConsoleError[]>();
const nErrs = new Map<number, DiagnosticNetworkFailure[]>();
const consoleLog = new Map<number, ConsoleEntry[]>();
const netLog = new Map<number, NetworkEntry[]>();
const reqMap = new Map<number, Map<string, { method: string; url: string; startTs: number; entry?: NetworkEntry }>>();
const inflightReqs = new Map<number, Set<string>>();
const interceptRules = new Map<number, NetworkInterceptRule[]>();
const responseWaiters = new Set<NetworkResponseWaiter>();

let cdpEventCallback: ((event: { tabId: number; sessionId?: string; method: string; params: unknown }) => void) | null = null;
let detachedCallback: ((tabId: number, reason: string) => void) | null = null;

export function setDebuggerCallbacks(cb: {
  onCdpEvent?: (event: { tabId: number; sessionId?: string; method: string; params: unknown }) => void;
  onDetached?: (tabId: number, reason: string) => void;
}) {
  cdpEventCallback = cb.onCdpEvent ?? null;
  detachedCallback = cb.onDetached ?? null;
}

const pushCapped = <T>(m: Map<number, T[]>, id: number, v: T, cap = 120) => {
  const l = m.get(id) ?? [];
  l.push(v);
  if (l.length > cap) l.shift();
  m.set(id, l);
};

function serializeTab<T>(tabId: number, fn: () => Promise<T>): Promise<T> {
  const prev = tabQueues.get(tabId) ?? Promise.resolve();
  const next = prev.then(fn, fn);
  const settled = next.catch(() => {});
  tabQueues.set(tabId, settled);
  void settled.then(() => {
    if (tabQueues.get(tabId) === settled) tabQueues.delete(tabId);
  });
  return next;
}

function cleanupTabAttachment(tabId: number) {
  const st = tabs.get(tabId);
  if (st?.autoReleaseTimer) clearTimeout(st.autoReleaseTimer);
  tabs.delete(tabId);
  for (const [sid, info] of childSessions.entries()) {
    if (info.tabId === tabId) childSessions.delete(sid);
  }
  pendingDialogs.delete(tabId);
  reqMap.delete(tabId);
  inflightReqs.delete(tabId);
  interceptRules.delete(tabId);
  clearTabInsightsState(tabId);
  for (const w of [...responseWaiters]) {
    if (w.tabId !== tabId) continue;
    clearTimeout(w.timer);
    responseWaiters.delete(w);
    w.reject(new Error("目标标签页调试器已断开，等待网络响应中止。"));
  }
}

export const isDebuggerAttached = (tabId: number) => tabs.has(tabId);
export const listAttachedDebuggerTabs = (): number[] => [...tabs.keys()];

export const getTabDiagnostics = (tabId: number) => ({
  attached: tabs.has(tabId),
  consoleErrors: [...(cErrs.get(tabId) ?? [])],
  networkFailures: [...(nErrs.get(tabId) ?? [])]
});

export const getTabConsoleEntries = (tabId: number, level?: string, limit = 100): ConsoleEntry[] => {
  const list = consoleLog.get(tabId) ?? [];
  const filtered = level ? list.filter((x) => x.level.toLowerCase() === level.toLowerCase()) : list;
  return filtered.slice(-Math.max(1, Math.min(200, limit)));
};

export const clearTabConsoleEntries = (tabId: number) => {
  consoleLog.delete(tabId);
  cErrs.delete(tabId);
};

export const getTabNetworkEntries = (tabId: number, opts?: { errorsOnly?: boolean; filter?: string; limit?: number; includeHeaders?: boolean }): NetworkEntry[] => {
  let list = [...(netLog.get(tabId) ?? [])];
  if (opts?.errorsOnly) list = list.filter((x) => x.failed || (x.status !== undefined && x.status >= 400));
  if (opts?.filter) {
    const f = opts.filter.toLowerCase();
    list = list.filter((x) => x.url.toLowerCase().includes(f) || x.method.toLowerCase().includes(f));
  }
  const sliced = list.slice(-Math.max(1, Math.min(250, opts?.limit ?? 100)));
  if (opts?.includeHeaders) return sliced;
  return sliced.map(({ requestHeaders: _rq, responseHeaders: _rs, ...rest }) => rest);
};

export const clearTabNetworkEntries = (tabId: number) => {
  netLog.delete(tabId);
  nErrs.delete(tabId);
};

function matchesWildcardPattern(value: string, pattern: string): boolean {
  if (!pattern || pattern === "*") return true;
  const escaped = pattern.replace(/[.+?^${}()|[\]\\]/g, "\\$&").replace(/\*/g, ".*");
  return new RegExp(`^${escaped}$`, "i").test(value) || value.toLowerCase().includes(pattern.replace(/\*/g, "").toLowerCase());
}

function utf8ToBase64(text: string): string {
  const bytes = new TextEncoder().encode(text);
  let bin = "";
  for (let i = 0; i < bytes.length; i += 0x8000) {
    bin += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  }
  return btoa(bin);
}

export async function getNetworkResponseBody(
  tabId: number,
  requestId?: string,
  opts?: { url?: string; maxChars?: number; timeoutMs?: number }
): Promise<{
  requestId: string;
  url?: string;
  method?: string;
  status?: number;
  mimeType?: string;
  requestHeaders?: Record<string, string>;
  responseHeaders?: Record<string, string>;
  postDataPreview?: string;
  base64Encoded: boolean;
  body: string;
  totalChars: number;
  truncated: boolean;
}> {
  let rid = requestId?.trim() || "";
  let entry: NetworkEntry | undefined;
  const list = netLog.get(tabId) ?? [];
  if (rid) {
    entry = reqMap.get(tabId)?.get(rid)?.entry ?? list.find((x) => x.requestId === rid);
  } else if (opts?.url) {
    const needle = opts.url.toLowerCase();
    for (let i = list.length - 1; i >= 0; i--) {
      if (list[i].url.toLowerCase().includes(needle)) {
        entry = list[i];
        rid = entry.requestId;
        break;
      }
    }
  }
  if (!rid) {
    throw new Error("未找到匹配的网络请求；请先调用 network(op: 'list') 获取 requestId，或传入 url 子串。");
  }
  const maxChars = Math.min(80_000, Math.max(500, Number(opts?.maxChars) || 24_000));
  const res = await sendCdpCommand<{ body?: string; base64Encoded?: boolean }>(
    tabId,
    "Network.getResponseBody",
    { requestId: rid },
    { timeoutMs: opts?.timeoutMs }
  );
  const base64Encoded = Boolean(res?.base64Encoded);
  const rawBody = String(res?.body ?? "");
  const cleanBody = base64Encoded ? rawBody : redactText(rawBody);
  const truncated = cleanBody.length > maxChars;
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

export async function addNetworkInterceptRule(
  tabId: number,
  rule: Omit<NetworkInterceptRule, "id">
): Promise<{ rule: NetworkInterceptRule; ruleCount: number }> {
  const list = interceptRules.get(tabId) ?? [];
  const next: NetworkInterceptRule = {
    id: `ir_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`,
    urlPattern: rule.urlPattern?.trim() || "*",
    method: rule.method?.trim().toUpperCase() || undefined,
    mode: rule.mode,
    status: typeof rule.status === "number" ? rule.status : 200,
    body: rule.body ?? "",
    contentType: rule.contentType,
    headers: rule.headers,
    errorReason: rule.errorReason || "Failed"
  };
  list.push(next);
  if (list.length > 32) list.shift();
  interceptRules.set(tabId, list);
  await sendCdpCommand(tabId, "Fetch.enable", {
    patterns: list.map((r) => ({ urlPattern: r.urlPattern, requestStage: "Request" }))
  });
  return { rule: next, ruleCount: list.length };
}

export async function clearNetworkInterceptRules(tabId: number, ruleId?: string): Promise<{ remaining: number }> {
  const list = interceptRules.get(tabId) ?? [];
  if (ruleId) {
    const filtered = list.filter((r) => r.id !== ruleId);
    if (filtered.length > 0) {
      interceptRules.set(tabId, filtered);
      await sendCdpCommand(tabId, "Fetch.enable", {
        patterns: filtered.map((r) => ({ urlPattern: r.urlPattern, requestStage: "Request" }))
      }).catch(() => {});
      return { remaining: filtered.length };
    }
  }
  interceptRules.delete(tabId);
  if (isDebuggerAttached(tabId)) {
    await sendCdpCommand(tabId, "Fetch.disable", {}).catch(() => {});
  }
  return { remaining: 0 };
}

export async function waitForNetworkResponse(
  tabId: number,
  opts: { url?: string; method?: string; status?: number; timeoutMs?: number }
): Promise<NetworkEntry & { elapsedMs: number }> {
  await sendCdpCommand(tabId, "Network.enable").catch(() => {});
  const timeoutMs = clampCdpTimeoutMs(opts.timeoutMs, 15_000);
  const started = Date.now();
  return new Promise((resolve, reject) => {
    const waiter: NetworkResponseWaiter = {
      tabId,
      urlNeedle: opts.url?.trim().toLowerCase() || undefined,
      method: opts.method?.trim().toUpperCase() || undefined,
      status: typeof opts.status === "number" ? opts.status : undefined,
      started,
      resolve,
      reject,
      timer: setTimeout(() => {
        responseWaiters.delete(waiter);
        reject(new Error(`等待网络响应超时（${timeoutMs}ms${opts.url ? `，目标 ${opts.url}` : ""}）`));
      }, timeoutMs)
    };
    responseWaiters.add(waiter);
  });
}

function notifyResponseWaiters(tabId: number, entry: NetworkEntry) {
  for (const w of [...responseWaiters]) {
    if (w.tabId !== tabId) continue;
    if (w.urlNeedle && !entry.url.toLowerCase().includes(w.urlNeedle)) continue;
    if (w.method && entry.method.toUpperCase() !== w.method) continue;
    if (w.status !== undefined && entry.status !== w.status) continue;
    clearTimeout(w.timer);
    responseWaiters.delete(w);
    w.resolve({ ...entry, elapsedMs: Date.now() - w.started });
  }
}

async function handleFetchRequestPaused(tabId: number, sessionId: string | undefined, params: {
  requestId?: string;
  request?: { url?: string; method?: string; headers?: Record<string, string> };
}) {
  const requestId = params.requestId;
  if (!requestId) return;
  const target = (sessionId ? { tabId, sessionId } : { tabId }) as chrome.debugger.Debuggee;
  const url = params.request?.url || "";
  const method = (params.request?.method || "GET").toUpperCase();
  const rules = interceptRules.get(tabId) ?? [];
  const matched = [...rules].reverse().find((r) =>
    matchesWildcardPattern(url, r.urlPattern) && (!r.method || r.method === method)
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
      const merged: Record<string, string> = { ...(params.request?.headers ?? {}), ...(matched.headers ?? {}) };
      await chrome.debugger.sendCommand(target, "Fetch.continueRequest", {
        requestId,
        headers: Object.entries(merged).map(([name, value]) => ({ name, value }))
      });
      return;
    }
    const headersObj: Record<string, string> = { ...(matched.headers ?? {}) };
    if (matched.contentType && !Object.keys(headersObj).some((k) => k.toLowerCase() === "content-type")) {
      headersObj["content-type"] = matched.contentType;
    }
    await chrome.debugger.sendCommand(target, "Fetch.fulfillRequest", {
      requestId,
      responseCode: matched.status ?? 200,
      responseHeaders: Object.entries(headersObj).map(([name, value]) => ({ name, value })),
      body: utf8ToBase64(matched.body ?? "")
    });
  } catch {
    await chrome.debugger.sendCommand(target, "Fetch.continueRequest", { requestId }).catch(() => {});
  }
}

export const getPendingDialog = (tabId: number): PendingDialogState | null => pendingDialogs.get(tabId) ?? null;
export const getInflightNetworkCount = (tabId: number): number => inflightReqs.get(tabId)?.size ?? 0;
export const hasLifecycleEvent = (tabId: number, name: string): boolean => tabs.get(tabId)?.lastLifecycle.has(name) ?? false;
export const resetLifecycleEvents = (tabId: number) => tabs.get(tabId)?.lastLifecycle.clear();

export function listChildCdpSessions(tabId?: number): ChildCdpSession[] {
  const all = [...childSessions.values()];
  return typeof tabId === "number" ? all.filter((s) => s.tabId === tabId) : all;
}

const FOREIGN_FRAME_RETRIES_MS = [50, 100, 200, 400];

async function clearForeignExtensionIframes(tabId: number): Promise<number> {
  try {
    const r = await withTimeout(
      chrome.scripting.executeScript({
        target: { tabId, allFrames: true },
        injectImmediately: true,
        args: [chrome.runtime.id],
        func: (selfId: string) => {
          let removed = 0;
          const visit = (root: Document | ShadowRoot) => {
            const walker = document.createTreeWalker(root, NodeFilter.SHOW_ELEMENT);
            for (let node = walker.nextNode(); node; node = walker.nextNode()) {
              const el = node as HTMLElement;
              const tag = el.tagName.toUpperCase();
              if (tag === "IFRAME" || tag === "FRAME") {
                const src = el.getAttribute("src") || "";
                if (src.startsWith("chrome-extension://") && !src.startsWith(`chrome-extension://${selfId}/`)) {
                  if (tag === "FRAME") el.setAttribute("src", "about:blank");
                  else if (el.getAttribute("srcdoc") === null) el.setAttribute("srcdoc", "");
                  el.style.setProperty("display", "none", "important");
                  removed++;
                }
              }
              if (el.shadowRoot) visit(el.shadowRoot);
            }
          };
          visit(document);
          return removed;
        }
      }),
      3_000,
      "clearForeignExtensionIframes"
    );
    return (r ?? []).reduce((sum, item) => sum + Number(item?.result ?? 0), 0);
  } catch {
    return 0;
  }
}

async function enableBaseCdpDomains(tabId: number, st: TabAttachState) {
  const target: chrome.debugger.Debuggee = { tabId };
  const commands: [string, Record<string, unknown>?][] = [
    ["Runtime.enable"],
    ["Log.enable"],
    ["Network.enable"],
    ["Page.enable"],
    ["Page.setLifecycleEventsEnabled", { enabled: true }],
    ["DOM.enable"]
  ];
  for (const [method, params] of commands) {
    if (st.domainsEnabled.has(method)) continue;
    await withTimeout(chrome.debugger.sendCommand(target, method, params), 4_000, `CDP ${method}`).catch(() => {});
    st.domainsEnabled.add(method);
  }
  if (!st.domainsEnabled.has("Target.setAutoAttach")) {
    await withTimeout(
      chrome.debugger.sendCommand(target, "Target.setAutoAttach", {
        autoAttach: true,
        waitForDebuggerOnStart: false,
        flatten: true
      }),
      4_000,
      "CDP Target.setAutoAttach"
    ).catch(() => {});
    st.domainsEnabled.add("Target.setAutoAttach");
  }
}

function scheduleAutomationIdleDetach(tabId: number, st: TabAttachState) {
  if (st.autoReleaseTimer) clearTimeout(st.autoReleaseTimer);
  if (!st.holders.has("automation")) return;
  st.autoReleaseTimer = setTimeout(() => {
    void detachDebuggerHolder(tabId, "automation");
  }, AUTOMATION_IDLE_MS);
}

// getTargets().attached includes DevTools and other clients. Only our own debugger can send this probe.
async function ownsDebugger(tabId: number) {
  return withTimeout(chrome.debugger.sendCommand({ tabId }, "Target.getTargetInfo"), 2_000, "CDP Target.getTargetInfo")
    .then(() => true).catch(() => false);
}

export async function acquireDebuggerHolder(
  tabId: number,
  holderKey: string,
  opts?: { clearForeignFrames?: boolean; focusEmulation?: boolean; interceptFileChooser?: boolean }
) {
  return serializeTab(tabId, async () => {
    let st = tabs.get(tabId);
    const target: chrome.debugger.Debuggee = { tabId };
    if (!st) {
      let attached = false;
      try {
        await withTimeout(chrome.debugger.attach(target, "1.3"), DEFAULT_CDP_TIMEOUT_MS, "chrome.debugger.attach");
        attached = true;
      } catch (e) {
        const raw = e instanceof Error ? e.message : String(e);
        if (/Another debugger is already attached/i.test(raw)) {
          // 参照 OMP ownedDebuggerTabs：若实际由本扩展自己残留持有（如 SW 重启后），探活通过即直接接管。
          if (await ownsDebugger(tabId)) attached = true;
          else throw new Error(ATTACH_ERROR_HINT);
        } else if (/different extension|chrome-extension:\/\//i.test(raw)) {
          if (opts?.clearForeignFrames === true) {
            for (const delay of FOREIGN_FRAME_RETRIES_MS) {
              if ((await clearForeignExtensionIframes(tabId)) <= 0) break;
              await new Promise((r) => setTimeout(r, delay));
              try {
                await withTimeout(chrome.debugger.attach(target, "1.3"), DEFAULT_CDP_TIMEOUT_MS, "chrome.debugger.attach");
                attached = true;
                break;
              } catch { /* retry */ }
            }
          }
          if (!attached) throw new Error(ATTACH_FOREIGN_FRAME_HINT);
        } else {
          throw e instanceof Error ? e : new Error(raw);
        }
      }
      st = { holders: new Set(), domainsEnabled: new Set(), lastLifecycle: new Set() };
      tabs.set(tabId, st);
    }

    st.holders.add(holderKey);
    await enableBaseCdpDomains(tabId, st);
    if (opts?.focusEmulation && !st.domainsEnabled.has("Emulation.setFocusEmulationEnabled")) {
      await chrome.debugger.sendCommand(target, "Emulation.setFocusEmulationEnabled", { enabled: true }).catch(() => {});
      st.domainsEnabled.add("Emulation.setFocusEmulationEnabled");
    }
    if (opts?.interceptFileChooser && !st.domainsEnabled.has("Page.setInterceptFileChooserDialog")) {
      await chrome.debugger.sendCommand(target, "Page.setInterceptFileChooserDialog", { enabled: true }).catch(() => {});
      st.domainsEnabled.add("Page.setInterceptFileChooserDialog");
    }
    if (holderKey === "automation") scheduleAutomationIdleDetach(tabId, st);
    return st;
  });
}

export async function attachDebuggerWithSweep(tabId: number, clearForeignFrames = false) {
  await acquireDebuggerHolder(tabId, "manual", { clearForeignFrames });
}

export async function detachDebuggerHolder(tabId: number, holderKey: string) {
  return serializeTab(tabId, async () => {
    const st = tabs.get(tabId);
    if (!st) return;
    st.holders.delete(holderKey);
    if (holderKey === "automation" && st.autoReleaseTimer) {
      clearTimeout(st.autoReleaseTimer);
      st.autoReleaseTimer = undefined;
    }
    if (st.holders.size > 0) return;
    cleanupTabAttachment(tabId);
    await chrome.debugger.detach({ tabId }).catch(() => {});
  });
}

export async function detachDebugger(tabId: number) {
  return serializeTab(tabId, async () => {
    if (!tabs.has(tabId)) return;
    cleanupTabAttachment(tabId);
    await chrome.debugger.detach({ tabId }).catch(() => {});
  });
}

export async function detachAllHolders(holderKey: string) {
  await Promise.all([...tabs.keys()].map((id) => detachDebuggerHolder(id, holderKey)));
}

export async function toggleErrorCapture(tabId: number) {
  const st = tabs.get(tabId);
  if (st?.holders.has("manual")) {
    await detachDebuggerHolder(tabId, "manual");
    return false;
  }
  await attachDebuggerWithSweep(tabId);
  return true;
}

export async function sendCdpCommand<T = unknown>(
  tabId: number,
  method: string,
  params: Record<string, unknown> = {},
  opts?: { sessionId?: string; holderKey?: string; clearForeignFrames?: boolean; interceptFileChooser?: boolean; focusEmulation?: boolean; timeoutMs?: number }
): Promise<T> {
  const holder = opts?.holderKey || "automation";
  await acquireDebuggerHolder(tabId, holder, {
    clearForeignFrames: opts?.clearForeignFrames,
    interceptFileChooser: opts?.interceptFileChooser,
    focusEmulation: opts?.focusEmulation
  });
  return serializeTab(tabId, async () => {
    const st = tabs.get(tabId);
    if (st && holder === "automation") scheduleAutomationIdleDetach(tabId, st);
    const target = (opts?.sessionId ? { tabId, sessionId: opts.sessionId } : { tabId }) as chrome.debugger.Debuggee;
    const timeoutMs = clampCdpTimeoutMs(opts?.timeoutMs, DEFAULT_CDP_TIMEOUT_MS);
    return (await withTimeout(
      chrome.debugger.sendCommand(target, method, params),
      timeoutMs,
      `CDP ${method}`
    )) as T;
  });
}

/**
 * 唤醒 Edge Sleeping Tabs / Chromium 冻结标签页（不抢窗口焦点）：
 * 实测冻结标签页会令 chrome.scripting.executeScript 与 tabs.sendMessage 永久挂起，
 * 而 CDP attach + Page.setWebLifecycleState({ state: "active" }) 可在毫秒级解除冻结。
 */
export async function wakeFrozenTabViaCdp(tabId: number): Promise<boolean> {
  try {
    await sendCdpCommand(tabId, "Page.setWebLifecycleState", { state: "active" });
    return true;
  } catch {
    return false;
  }
}

export async function evaluateInTabViaDebugger(
  tabId: number,
  expression: string,
  opts?: string | { sessionId?: string; timeoutMs?: number; clearForeignFrames?: boolean }
) {
  const resolved = typeof opts === "string" ? { sessionId: opts } : (opts ?? {});
  const res = (await sendCdpCommand<{ result?: { value?: unknown; description?: string }; exceptionDetails?: { text?: string; exception?: { description?: string } } }>(
    tabId,
    "Runtime.evaluate",
    { expression, awaitPromise: true, returnByValue: true },
    {
      sessionId: resolved.sessionId,
      timeoutMs: resolved.timeoutMs,
      clearForeignFrames: resolved.clearForeignFrames
    }
  ));
  if (res.exceptionDetails) {
    throw new Error(res.exceptionDetails.exception?.description || res.exceptionDetails.text || "evaluate 执行异常");
  }
  return res.result?.value ?? res.result?.description ?? null;
}

export async function adoptOrphanDebuggers(): Promise<number[]> {
  if (!chrome.debugger?.getTargets) return [];
  const targets = await chrome.debugger.getTargets().catch(() => []);
  const adopted: number[] = [];
  for (const t of targets) {
    const id = t.tabId;
    if (!t.attached || id === undefined || tabs.has(id)) continue;
    await serializeTab(id, async () => {
      if (tabs.has(id) || !(await ownsDebugger(id))) return;
      const st: TabAttachState = { holders: new Set(["automation"]), domainsEnabled: new Set(), lastLifecycle: new Set() };
      tabs.set(id, st);
      scheduleAutomationIdleDetach(id, st);
      await enableBaseCdpDomains(id, st);
      adopted.push(id);
    });
  }
  return adopted;
}

async function fetchResponseSnippet(tabId: number, requestId: string, mimeType?: string): Promise<string | undefined> {
  if (mimeType && !/json|text|xml|javascript|html|x-www-form-urlencoded/i.test(mimeType)) return undefined;
  try {
    const res = (await chrome.debugger.sendCommand({ tabId }, "Network.getResponseBody", { requestId })) as { body?: string; base64Encoded?: boolean };
    if (!res?.body || res.base64Encoded) return undefined;
    return redactText(res.body.slice(0, 1200));
  } catch { return undefined; }
}

export function initDebuggerListeners() {
  chrome.debugger.onDetach.addListener((s, reason) => {
    if (!s.tabId) return;
    cleanupTabAttachment(s.tabId);
    detachedCallback?.(s.tabId, reason || "detached");
  });
  chrome.tabs.onRemoved.addListener((id) => {
    cleanupTabAttachment(id);
    cErrs.delete(id); nErrs.delete(id); consoleLog.delete(id); netLog.delete(id);
  });
  chrome.debugger.onEvent.addListener((src, method, raw) => {
    const id = src.tabId;
    if (!id || !tabs.has(id)) return;
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const p = (raw ?? {}) as any;
    const ts = new Date().toISOString();
    const sessionId = (src as chrome.debugger.Debuggee & { sessionId?: string }).sessionId;

    if (method === "Fetch.requestPaused") {
      void handleFetchRequestPaused(id, sessionId, p);
    } else if (method === "Tracing.dataCollected" || method === "Tracing.tracingComplete") {
      handleTracingCdpEvent(id, method, p);
    } else if (method === "HeapProfiler.addHeapSnapshotChunk") {
      handleHeapChunkCdpEvent(id, p);
    } else if (method === "Target.attachedToTarget" && p.sessionId) {
      childSessions.set(String(p.sessionId), {
        sessionId: String(p.sessionId),
        tabId: id,
        targetId: String(p.targetInfo?.targetId || ""),
        type: String(p.targetInfo?.type || "iframe"),
        url: redactUrl(String(p.targetInfo?.url || ""))
      });
      if (p.targetInfo?.type === "iframe" || p.targetInfo?.type === "page") {
        void chrome.debugger.sendCommand({ tabId: id, sessionId: String(p.sessionId) }, "Runtime.enable").catch(() => {});
        void chrome.debugger.sendCommand({ tabId: id, sessionId: String(p.sessionId) }, "DOM.enable").catch(() => {});
      }
    } else if (method === "Target.detachedFromTarget" && p.sessionId) {
      childSessions.delete(String(p.sessionId));
    } else if (method === "Page.javascriptDialogOpening") {
      pendingDialogs.set(id, {
        open: true,
        type: p.type || "alert",
        message: redactText(String(p.message || "")),
        defaultPrompt: typeof p.defaultPrompt === "string" ? p.defaultPrompt : undefined,
        url: redactUrl(String(p.url || "")),
        hasBrowserHandler: Boolean(p.hasBrowserHandler),
        timestamp: ts
      });
    } else if (method === "Page.javascriptDialogClosed") {
      pendingDialogs.delete(id);
    } else if (method === "Page.downloadWillBegin" && p.guid) {
      recordDownloadWillBegin(id, String(p.guid), String(p.url || ""), typeof p.suggestedFilename === "string" ? p.suggestedFilename : undefined);
    } else if (method === "Page.lifecycleEvent" && p.name) {
      tabs.get(id)?.lastLifecycle.add(String(p.name));
    } else if (method === "Page.frameStartedNavigating" || method === "Page.frameNavigated") {
      if (!p.frameId || p.frame?.parentId === undefined) tabs.get(id)?.lastLifecycle.clear();
    }

    if (method === "Network.requestWillBeSent" && p.requestId) {
      const rid = String(p.requestId);
      let m = reqMap.get(id);
      if (!m) { m = new Map(); reqMap.set(id, m); }
      const rawPost = typeof p.request?.postData === "string" ? p.request.postData : undefined;
      const entry: NetworkEntry = {
        requestId: rid,
        method: p.request?.method || "GET",
        url: redactUrl(p.request?.url || ""),
        ...(p.request?.hasPostData || rawPost ? { hasPostData: true } : {}),
        ...(rawPost ? { postDataPreview: redactText(rawPost).slice(0, 1500) } : {}),
        ...(p.request?.headers ? { requestHeaders: redactHeaders(p.request.headers) } : {}),
        timestamp: ts
      };
      m.set(rid, { method: entry.method, url: entry.url, startTs: Date.now(), entry });
      pushCapped(netLog, id, entry, 250);
      let inf = inflightReqs.get(id);
      if (!inf) { inf = new Set(); inflightReqs.set(id, inf); }
      inf.add(rid);
      if (m.size > 500) {
        const first = m.keys().next().value;
        if (first) m.delete(first);
      }
    } else if (method === "Network.loadingFinished" && p.requestId) {
      const rid = String(p.requestId);
      inflightReqs.get(id)?.delete(rid);
      const tracked = reqMap.get(id)?.get(rid);
      if (tracked?.entry) {
        tracked.entry.durationMs = Date.now() - tracked.startTs;
        notifyResponseWaiters(id, tracked.entry);
      }
    } else if (method === "Runtime.exceptionThrown") {
      const text = redactText(p.exceptionDetails?.exception?.description || p.exceptionDetails?.text || "Exception");
      const rawUrl = String(p.exceptionDetails?.url || "");
      const url = redactUrl(rawUrl);
      const line = typeof p.exceptionDetails?.lineNumber === "number" ? p.exceptionDetails.lineNumber + 1 : undefined;
      const column = typeof p.exceptionDetails?.columnNumber === "number" ? p.exceptionDetails.columnNumber + 1 : undefined;
      const frames: ConsoleStackFrame[] = Array.isArray(p.exceptionDetails?.stackTrace?.callFrames)
        ? (p.exceptionDetails.stackTrace.callFrames as Array<{ functionName?: string; url?: string; lineNumber?: number; columnNumber?: number }>)
            .filter((f) => typeof f?.url === "string" && f.url)
            .slice(0, 6)
            .map((f) => ({
              ...(f.functionName ? { functionName: f.functionName } : {}),
              url: String(f.url),
              line: (f.lineNumber ?? 0) + 1,
              column: (f.columnNumber ?? 0) + 1
            }))
        : (rawUrl && line ? [{ url: rawUrl, line, column: column ?? 1 }] : []);
      pushCapped(consoleLog, id, { level: "exception", text, url, line, column, ...(frames.length ? { stackFrames: frames } : {}), timestamp: ts }, 200);
      pushCapped(cErrs, id, { level: "exception", text, url, line, timestamp: ts }, 80);
    } else if (method === "Runtime.consoleAPICalled") {
      const text = redactText((p.args || []).map((a: { value?: unknown; description?: string }) => a?.value ?? a?.description ?? "").join(" ")).slice(0, 2000);
      const level = String(p.type || "log");
      const frames: ConsoleStackFrame[] = (level === "error" || level === "assert" || level === "warning") && Array.isArray(p.stackTrace?.callFrames)
        ? (p.stackTrace.callFrames as Array<{ functionName?: string; url?: string; lineNumber?: number; columnNumber?: number }>)
            .filter((f) => typeof f?.url === "string" && f.url)
            .slice(0, 4)
            .map((f) => ({
              ...(f.functionName ? { functionName: f.functionName } : {}),
              url: String(f.url),
              line: (f.lineNumber ?? 0) + 1,
              column: (f.columnNumber ?? 0) + 1
            }))
        : [];
      pushCapped(consoleLog, id, {
        level,
        text,
        ...(frames[0] ? { url: redactUrl(frames[0].url), line: frames[0].line, column: frames[0].column } : {}),
        ...(frames.length ? { stackFrames: frames } : {}),
        timestamp: ts
      }, 200);
      if (level === "error" || level === "assert") pushCapped(cErrs, id, { level, text, timestamp: ts }, 80);
    } else if (method === "Log.entryAdded" && p.entry) {
      const level = String(p.entry.level || "log");
      const text = redactText(String(p.entry.text || "")).slice(0, 2000);
      const url = redactUrl(p.entry.url || "");
      pushCapped(consoleLog, id, { level: `log.${level}`, text, url, timestamp: ts }, 200);
      if (level === "error") pushCapped(cErrs, id, { level: "log.error", text, url, timestamp: ts }, 80);
    } else if (method === "Network.responseReceived" && p.requestId) {
      const rid = String(p.requestId);
      const reqInfo = reqMap.get(id)?.get(rid);
      if (reqInfo?.entry) {
        reqInfo.entry.status = p.response?.status;
        reqInfo.entry.statusText = p.response?.statusText;
        reqInfo.entry.mimeType = p.response?.mimeType;
        reqInfo.entry.failed = (p.response?.status ?? 0) >= 400;
        if (p.response?.headers) reqInfo.entry.responseHeaders = redactHeaders(p.response.headers);
      }
      if ((p.response?.status ?? 0) >= 400) {
        const item: DiagnosticNetworkFailure = {
          method: reqInfo?.method || "HTTP",
          url: redactUrl(p.response.url || reqInfo?.url || ""),
          status: p.response.status,
          statusText: p.response.statusText,
          mimeType: p.response.mimeType,
          requestHeaders: redactHeaders(p.response.requestHeaders),
          timestamp: ts
        };
        pushCapped(nErrs, id, item, 80);
        void fetchResponseSnippet(id, rid, p.response.mimeType).then((snip) => {
          if (snip) item.responseBodySnippet = snip;
        });
      }
    } else if (method === "Network.loadingFailed" && p.requestId) {
      const rid = String(p.requestId);
      inflightReqs.get(id)?.delete(rid);
      const reqInfo = reqMap.get(id)?.get(rid);
      if (reqInfo?.entry) {
        reqInfo.entry.failed = true;
        reqInfo.entry.errorText = p.errorText || "Failed";
        reqInfo.entry.durationMs = Date.now() - reqInfo.startTs;
      }
      pushCapped(nErrs, id, {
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
