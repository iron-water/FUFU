import { redactText, redactUrl } from "../shared/redaction";
import { captureVisibleTabPng, probeMainWorldFramework, recordRunScreenshot } from "./capture";
import {
  acquireDebuggerHolder,
  addNetworkInterceptRule,
  clearNetworkInterceptRules,
  clearTabConsoleEntries,
  clearTabNetworkEntries,
  detachDebuggerHolder,
  getInflightNetworkCount,
  getNetworkResponseBody,
  getPendingDialog,
  getTabConsoleEntries,
  getTabDiagnostics,
  getTabNetworkEntries,
  isDebuggerAttached,
  listAttachedDebuggerTabs,
  listChildCdpSessions,
  sendCdpCommand,
  waitForNetworkResponse
} from "./debugger-host";
import {
  allowAutomaticDownloadsForOrigin,
  armNextDownloadFilename,
  listTrackedDownloads,
  startTabDownload,
  waitForTrackedDownload
} from "./downloads";
import {
  collectPerformanceVitals,
  resolveSourceMapFrame,
  runHeapAction,
  startPerformanceTrace,
  stopPerformanceTrace
} from "./devtools-insights";
import {
  ensureScriptInjected,
  ensureTabReadyForScript,
  executeScriptSafe,
  getTabLock,
  isPendingNavigationTab,
  lockTabForSession,
  overlayCall,
  overlayIfPresent,
  unlockTabForSession,
  waitForTabUrlCommit
} from "./tab-groups";
import { clampCdpTimeoutMs, DEFAULT_CDP_TIMEOUT_MS, isDebuggerConflictError } from "./tab-runtime";

const VK_MAP: Record<string, { code: string; vk: number; text?: string }> = {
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

function modifierMask(a: Record<string, unknown>): number {
  return (a.alt ? 1 : 0) | (a.ctrl ? 2 : 0) | (a.meta ? 4 : 0) | (a.shift ? 8 : 0);
}

function resolveKeyDef(rawKey: string) {
  const mapped = VK_MAP[rawKey.trim().toLowerCase()];
  if (mapped) {
    return {
      key: mapped.code === "Space" ? " " : mapped.code,
      code: mapped.code,
      windowsVirtualKeyCode: mapped.vk,
      text: mapped.text ?? ""
    };
  }
  if (rawKey.length === 1) {
    const ch = rawKey;
    const upper = ch.toUpperCase();
    const isAlpha = upper >= "A" && upper <= "Z";
    const isDigit = ch >= "0" && ch <= "9";
    return {
      key: ch,
      code: isAlpha ? `Key${upper}` : isDigit ? `Digit${ch}` : "",
      windowsVirtualKeyCode: ch.charCodeAt(0) <= 127 ? upper.charCodeAt(0) : 0,
      text: ch
    };
  }
  return { key: rawKey, code: rawKey, windowsVirtualKeyCode: 0, text: "" };
}

async function dispatchCdpKey(tabId: number, rawKey: string, modifiers = 0) {
  const def = resolveKeyDef(rawKey);
  const noCtrlMetaAlt = (modifiers & 7) === 0;
  const text = noCtrlMetaAlt ? def.text : "";
  await sendCdpCommand(tabId, "Input.dispatchKeyEvent", {
    type: text ? "keyDown" : "rawKeyDown",
    key: def.key,
    code: def.code || undefined,
    windowsVirtualKeyCode: def.windowsVirtualKeyCode,
    modifiers,
    ...(text ? { text, unmodifiedText: text } : {})
  }, { focusEmulation: true });
  await sendCdpCommand(tabId, "Input.dispatchKeyEvent", {
    type: "keyUp",
    key: def.key,
    code: def.code || undefined,
    windowsVirtualKeyCode: def.windowsVirtualKeyCode,
    modifiers
  }, { focusEmulation: true });
}

function throwIfDialogOpen(tabId: number, action: string) {
  const dlg = getPendingDialog(tabId);
  if (dlg?.open) {
    throw new Error(`${action}: 页面存在未处理的 ${dlg.type} 弹窗 ("${dlg.message.slice(0, 100)}")，请先调用 dialog 动作处理。`);
  }
}

interface ResolvedTarget {
  found: boolean;
  selector?: string;
  x?: number;
  y?: number;
  width?: number;
  height?: number;
  disabled?: boolean;
  readOnly?: boolean;
  isContentEditable?: boolean;
  valueLength?: number;
  tagName?: string;
  text?: string;
}

async function resolveTargetInDom(tabId: number, args: Record<string, unknown>, opts?: { focus?: boolean; selectAll?: boolean; collapseEnd?: boolean }): Promise<ResolvedTarget | null> {
  const documentId = typeof args.documentId === "string" && args.documentId.trim() ? args.documentId.trim() : undefined;
  const explicitSessionId = typeof args.sessionId === "string" && args.sessionId.trim() ? args.sessionId.trim() : undefined;

  if (!explicitSessionId) {
    await ensureScriptInjected(tabId, ["content/dom-agent.js"], documentId);
    const probeArgs = { ...args, ...(opts?.focus ? { focus: true } : {}), ...(opts?.selectAll ? { selectAll: true } : {}), ...(opts?.collapseEnd ? { collapseEnd: true } : {}) };
    const res = (await executeScriptSafe(tabId, {
      args: [probeArgs],
      func: (a: Record<string, unknown>) => window.__fufucodeDomAgent?.prepareTarget(a) ?? { found: false }
    }, documentId ? { documentId } : undefined))?.[0]?.result as ResolvedTarget | undefined;
    if (res?.found && typeof res.x === "number" && typeof res.y === "number") return res;
  }

  // Cross-origin OOPIF fallback: supports CSS, text/, and aria/ selectors (or explicit sessionId).
  const selector = typeof args.selector === "string" ? args.selector.trim() : "";
  if (selector && !/^(aria-ref=|xpath\/|e\d+$)/i.test(selector)) {
    const allChildren = listChildCdpSessions(tabId);
    const children = explicitSessionId
      ? allChildren.filter((c) => c.sessionId === explicitSessionId)
      : allChildren;
    const targets = children.length ? children : (explicitSessionId ? [{ sessionId: explicitSessionId, targetId: "" }] : []);
    for (const child of targets) {
      const evalRes = await sendCdpCommand<{ result?: { value?: ResolvedTarget } }>(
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
          returnByValue: true
        },
        { sessionId: child.sessionId }
      ).catch(() => null);
      const val = evalRes?.result?.value;
      if (val?.found && typeof val.x === "number" && typeof val.y === "number") {
        // Adjust child coordinates by the iframe's bounding box in parent document
        if (child.targetId) {
          const owner = await sendCdpCommand<{ backendNodeId?: number }>(tabId, "DOM.getFrameOwner", { frameId: child.targetId }).catch(() => null);
          if (owner?.backendNodeId) {
            const box = await sendCdpCommand<{ model?: { content?: number[] } }>(tabId, "DOM.getBoxModel", { backendNodeId: owner.backendNodeId }).catch(() => null);
            const q = box?.model?.content;
            if (q && q.length >= 2) return { ...val, x: val.x + q[0], y: val.y + q[1] };
          }
        }
        return val;
      }
    }
  }
  return null;
}

async function resolvePointerCoordinates(tabId: number, args: Record<string, unknown>, suffix?: "from" | "to"): Promise<{ x: number; y: number; text?: string }> {
  const scoped = suffix
    ? {
        selector: args[`${suffix}Selector`],
        ref: args[`${suffix}Ref`],
        x: args[`${suffix}X`],
        y: args[`${suffix}Y`]
      }
    : args;
  if (scoped.selector === undefined && scoped.ref === undefined && typeof scoped.x === "number" && typeof scoped.y === "number") {
    return { x: scoped.x, y: scoped.y };
  }
  const hit = await resolveTargetInDom(tabId, scoped);
  if (!hit || typeof hit.x !== "number" || typeof hit.y !== "number") {
    throw new Error(`未找到目标页面元素${suffix ? ` (${suffix})` : ""}，请刷新状态或 aria_snapshot。`);
  }
  return { x: hit.x, y: hit.y, text: hit.text };
}

export async function waitForTabNavigation(tabId: number, waitUntil: string = "load", timeoutMs = 15_000): Promise<void> {
  const deadline = Date.now() + Math.min(30_000, Math.max(500, timeoutMs));
  const target = waitUntil.toLowerCase();
  let quietSince = 0;

  while (Date.now() < deadline) {
    throwIfDialogOpen(tabId, "wait");
    const t = await chrome.tabs.get(tabId).catch(() => null);
    if (!t) throw new Error(`标签页 ${tabId} 已关闭`);
    if (target === "domcontentloaded") {
      const rs = await executeScriptSafe(tabId, { func: () => document.readyState }, 2_000).then((r) => r?.[0]?.result).catch(() => "");
      if (rs === "interactive" || rs === "complete") return;
    } else if (t.status === "complete") {
      if (!target.startsWith("networkidle")) return;
      const inflight = isDebuggerAttached(tabId) ? getInflightNetworkCount(tabId) : 0;
      if (inflight <= (target === "networkidle2" ? 2 : 0)) {
        if (!quietSince) quietSince = Date.now();
        if (Date.now() - quietSince >= 450) return;
      } else {
        quietSince = 0;
      }
    } else {
      quietSince = 0;
    }
    await new Promise((r) => setTimeout(r, 80));
  }
}

async function resolveFileInputObjectId(tabId: number, args: Record<string, unknown>): Promise<string> {
  const selector = typeof args.selector === "string" ? args.selector : "";
  const expr = selector
    ? `document.querySelector(${JSON.stringify(selector)})`
    : `(function(){const list=document.querySelectorAll('input[type="file"]');return list.length===1?list[0]:null;})()`;
  const evalRes = await sendCdpCommand<{ result?: { objectId?: string; subtype?: string }; exceptionDetails?: { text?: string } }>(
    tabId,
    "Runtime.evaluate",
    { expression: expr, returnByValue: false }
  );
  const objectId = evalRes?.result?.objectId;
  if (!objectId || evalRes.result?.subtype === "null") {
    throw new Error(selector ? `未找到匹配文件输入框：${selector}` : "未找到唯一的 input[type=file] 元素，请提供 selector。");
  }
  return objectId;
}

export async function runCdpEnhancedAction(
  tab: chrome.tabs.Tab & { id: number },
  action: string,
  args: Record<string, unknown>,
  sessionKey: string
): Promise<{ ok: boolean; error?: string; [k: string]: unknown }> {
  const tabId = tab.id;
  const act = action.toLowerCase();

  if (act === "cdp_targets") {
    return {
      ok: true,
      tabId,
      attached: isDebuggerAttached(tabId),
      attachedTabIds: listAttachedDebuggerTabs(),
      childSessions: listChildCdpSessions(tabId)
    };
  }

  if (act === "cdp_detach") {
    await detachDebuggerHolder(tabId, "automation");
    return { ok: true, detachedTabId: tabId, stillAttached: isDebuggerAttached(tabId) };
  }

  if (act === "cdp") {
    const method = typeof args.method === "string" ? args.method.trim() : "";
    if (!method) return { ok: false, error: "cdp 动作缺少 method 参数" };
    const params = args.params && typeof args.params === "object" && !Array.isArray(args.params)
      ? (args.params as Record<string, unknown>)
      : {};
    const sessionId = typeof args.sessionId === "string" && args.sessionId ? args.sessionId : undefined;
    const result = await sendCdpCommand(tabId, method, params, {
      sessionId,
      clearForeignFrames: args.clearForeignFrames === true,
      timeoutMs: typeof args.timeoutMs === "number" ? args.timeoutMs : undefined
    });
    return { ok: true, method, sessionId, result };
  }

  if (act === "state" || act === "snapshot") {
    await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
    const inj = (await executeScriptSafe(tabId, {
      func: () => window.__fufucodeDomAgent?.getState() ?? null
    }))?.[0];
    const raw = inj?.result as Record<string, unknown> | null;
    const documentId = (inj as { documentId?: string } | undefined)?.documentId;
    if (!raw) return { ok: false, error: "读取页面状态失败" };
    const zoom = await chrome.tabs.getZoom(tabId).catch(() => 1);
    const vp = (raw.viewport && typeof raw.viewport === "object" ? raw.viewport : {}) as Record<string, unknown>;
    const pendingDialog = getPendingDialog(tabId);
    const diag = getTabDiagnostics(tabId);
    const frames = listChildCdpSessions(tabId);
    let aria: unknown;
    if (args.aria === true) {
      aria = (await executeScriptSafe(tabId, {
        args: [args],
        func: (a: Record<string, unknown>) => window.__fufucodeDomAgent?.ariaSnapshot(a) ?? null
      }))?.[0]?.result;
    }
    return {
      ok: true,
      state: {
        ...raw,
        tabId,
        ...(documentId ? { documentId } : {}),
        viewport: { ...vp, zoom },
        cdpAttached: diag.attached,
        pendingDialog,
        consoleErrorCount: diag.consoleErrors.length,
        networkFailureCount: diag.networkFailures.length,
        childFrames: frames.length,
        ...(frames.length > 0 ? { frames: frames.map((f) => ({ sessionId: f.sessionId, type: f.type, url: f.url })) } : {}),
        ...(aria ? { ariaSnapshot: aria } : {})
      }
    };
  }

  if (act === "aria_snapshot") {
    throwIfDialogOpen(tabId, act);
    if (typeof args.sessionId === "string" && args.sessionId.trim()) {
      const sid = args.sessionId.trim();
      const maxDepth = Math.min(18, Math.max(2, Number(args.maxDepth ?? args.depth) || 10));
      const rootSel = typeof args.selector === "string" ? args.selector : "";
      const frameRes = await sendCdpCommand<{ result?: { value?: { url: string; title: string; snapshot: string; refCount: number } } }>(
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
          returnByValue: true
        },
        { sessionId: sid }
      );
      const val = frameRes?.result?.value;
      if (!val) return { ok: false, error: "跨源子帧 aria_snapshot 生成失败" };
      return { ok: true, tabId, sessionId: sid, url: redactUrl(val.url), title: val.title, snapshot: redactText(val.snapshot), refCount: val.refCount };
    }
    await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
    const inj = (await executeScriptSafe(tabId, {
      args: [args],
      func: (a: Record<string, unknown>) => window.__fufucodeDomAgent?.ariaSnapshot(a) ?? null
    }))?.[0];
    const aria = inj?.result as Record<string, unknown> | null;
    const documentId = (inj as { documentId?: string } | undefined)?.documentId;
    if (!aria) return { ok: false, error: "aria_snapshot 生成失败" };
    const frames = listChildCdpSessions(tabId);
    return {
      ok: true,
      tabId,
      ...(documentId ? { documentId } : {}),
      pendingDialog: getPendingDialog(tabId),
      ...(frames.length > 0 ? { frames: frames.map((f) => ({ sessionId: f.sessionId, type: f.type, url: f.url })) } : {}),
      ...aria
    };
  }

  if (act === "find") {
    const documentId = typeof args.documentId === "string" && args.documentId.trim() ? args.documentId.trim() : undefined;
    await ensureScriptInjected(tabId, ["content/dom-agent.js"], documentId);
    const inj = (await executeScriptSafe(tabId, {
      args: [args],
      func: (a: Record<string, unknown>) => window.__fufucodeDomAgent?.findElements(a) ?? null
    }, documentId ? { documentId } : undefined))?.[0];
    const found = inj?.result as { url: string; title: string; totalMatches: number; matches: unknown[] } | null;
    if (!found) return { ok: false, error: "find 执行失败" };
    const foundDocId = (inj as { documentId?: string } | undefined)?.documentId;
    if (found.matches.length === 0 && typeof args.query === "string" && args.query.trim()) {
      const needle = args.query.trim().toLowerCase();
      const childHits: Array<{ sessionId: string; url: string; tag: string; text: string }> = [];
      for (const child of listChildCdpSessions(tabId)) {
        const res = await sendCdpCommand<{ result?: { value?: Array<{ tag: string; text: string }> } }>(
          tabId,
          "Runtime.evaluate",
          {
            expression: `((q)=>{const out=[];for(const el of document.querySelectorAll('a[href],button,input,select,textarea,[role],h1,h2,h3,label')){const t=(el.getAttribute('aria-label')||el.innerText||el.textContent||el.value||'').replace(/\\s+/g,' ').trim();if(t&&t.toLowerCase().includes(q)){out.push({tag:el.tagName.toLowerCase(),text:t.slice(0,100)});if(out.length>=10)break;}}return out;})(${JSON.stringify(needle)})`,
            returnByValue: true
          },
          { sessionId: child.sessionId }
        ).catch(() => null);
        for (const h of res?.result?.value ?? []) {
          childHits.push({ sessionId: child.sessionId, url: child.url, tag: h.tag, text: redactText(h.text) });
        }
      }
      if (childHits.length > 0) {
        return { ok: true, tabId, ...(foundDocId ? { documentId: foundDocId } : {}), ...found, childFrameMatches: childHits };
      }
    }
    return { ok: true, tabId, ...(foundDocId ? { documentId: foundDocId } : {}), ...found };
  }

  if (act === "performance") {
    const op = String(args.op || "vitals").toLowerCase();
    const timeoutMs = typeof args.timeoutMs === "number" ? args.timeoutMs : undefined;
    if (op === "start_trace") {
      return await startPerformanceTrace(tabId, {
        reload: args.reload === true,
        categories: typeof args.categories === "string" ? args.categories : undefined,
        timeoutMs
      });
    }
    if (op === "stop_trace") {
      return await stopPerformanceTrace(tabId, timeoutMs);
    }
    return await collectPerformanceVitals(tabId, timeoutMs);
  }

  if (act === "heap") {
    return await runHeapAction(tabId, {
      op: typeof args.op === "string" ? args.op : "snapshot",
      label: typeof args.label === "string" ? args.label : undefined,
      gc: args.gc !== false,
      topN: typeof args.topN === "number" ? args.topN : undefined,
      timeoutMs: typeof args.timeoutMs === "number" ? args.timeoutMs : undefined
    });
  }

  if (act === "lock") {
    const label = typeof args.label === "string" ? args.label : (typeof args.reason === "string" ? args.reason : undefined);
    await lockTabForSession(tabId, sessionKey, label);
    return { ok: true, tabId, locked: true, owner: sessionKey };
  }

  if (act === "unlock") {
    await unlockTabForSession(tabId, sessionKey);
    return { ok: true, tabId, locked: false };
  }

  if (act === "inspect") {
    const documentId = typeof args.documentId === "string" && args.documentId.trim() ? args.documentId.trim() : undefined;
    let x = typeof args.x === "number" ? args.x : undefined;
    let y = typeof args.y === "number" ? args.y : undefined;
    let resolvedSelector = typeof args.selector === "string" ? args.selector.trim() : undefined;
    if (x === undefined || y === undefined) {
      const hit = await resolveTargetInDom(tabId, args);
      if (hit && typeof hit.x === "number" && typeof hit.y === "number") {
        x = hit.x;
        y = hit.y;
        if (!resolvedSelector && hit.selector) resolvedSelector = hit.selector;
      }
    }
    await ensureScriptInjected(tabId, ["content/inspect-pro.js"], documentId);
    const base = (await executeScriptSafe(tabId, {
      args: [{ x, y, selector: resolvedSelector }],
      func: (p: { x?: number; y?: number; selector?: string }) => window.__fufucodeInspectPro?.(p) ?? null
    }, documentId ? { documentId } : undefined))?.[0]?.result as Record<string, unknown> | null;
    if (!base) return { ok: false, error: "inspect 未找到匹配元素，请提供有效 selector、ref 或 (x, y) 坐标。" };
    const rect = base.rect as { x?: number; y?: number; width?: number; height?: number } | undefined;
    const probeX = x ?? ((rect?.x ?? 0) + (rect?.width ?? 0) / 2);
    const probeY = y ?? ((rect?.y ?? 0) + (rect?.height ?? 0) / 2);
    const framework = await probeMainWorldFramework(tabId, probeX, probeY, typeof base.selector === "string" ? base.selector : resolvedSelector);
    return { ok: true, tabId, url: redactUrl(tab.url || ""), ...base, framework };
  }

  if (act === "get_dom" && typeof args.sessionId === "string" && args.sessionId.trim()) {
    const sid = args.sessionId.trim();
    const maxText = Math.max(200, Math.min(50_000, Number(args.maxText) || 8000));
    const maxHtml = Math.max(200, Math.min(80_000, Number(args.maxHtml) || 20000));
    const sel = typeof args.selector === "string" ? args.selector : "";
    const r = await sendCdpCommand<{ result?: { value?: { url: string; title: string; text: string; html: string } } }>(
      tabId,
      "Runtime.evaluate",
      {
        expression: `((s,mt,mh)=>{const root=(s?document.querySelector(s):null)||document.body||document.documentElement;if(!root)return null;return {url:location.href,title:document.title,text:(root.innerText||root.textContent||'').slice(0,mt),html:root.outerHTML.slice(0,mh)};})(${JSON.stringify(sel)},${maxText},${maxHtml})`,
        returnByValue: true
      },
      { sessionId: sid }
    );
    const v = r?.result?.value;
    if (!v) return { ok: false, error: "跨源子帧读取 DOM 失败" };
    return { ok: true, tabId, sessionId: sid, url: redactUrl(v.url), title: v.title, text: redactText(v.text), html: redactText(v.html) };
  }

  if (act === "back" || act === "forward" || act === "reload") {
    if (act === "back") await chrome.tabs.goBack(tabId);
    else if (act === "forward") await chrome.tabs.goForward(tabId);
    else await chrome.tabs.reload(tabId, { bypassCache: args.bypassCache === true });
    await waitForTabNavigation(tabId, String(args.waitUntil || "load"), Number(args.timeoutMs) || 15_000).catch(() => {});
    const updated = await chrome.tabs.get(tabId).catch(() => tab);
    return { ok: true, action: act, tabId, url: redactUrl(updated.url || ""), title: updated.title || "" };
  }

  if (act === "dialog") {
    const dlg = getPendingDialog(tabId);
    if (args.status === true) return { ok: true, dialog: dlg ?? { open: false } };
    const accept = args.accept !== undefined ? args.accept !== false : String(args.decision || "accept").toLowerCase() !== "dismiss";
    const promptText = typeof args.promptText === "string" ? args.promptText : (typeof args.text === "string" ? args.text : undefined);
    try {
      await sendCdpCommand(tabId, "Page.handleJavaScriptDialog", {
        accept,
        ...(promptText !== undefined ? { promptText } : {})
      });
    } catch (e) {
      const msg = e instanceof Error ? e.message : String(e);
      if (/No dialog is showing/i.test(msg)) return { ok: false, error: "当前标签页没有打开的 JS 弹窗（注意：若弹窗在 CDP 附加前已弹出，需手动关闭后操作）。" };
      throw e;
    }
    return { ok: true, accepted: accept, previousDialog: dlg };
  }

  if (act === "upload" || act === "file_upload") {
    throwIfDialogOpen(tabId, act);
    const files = Array.isArray(args.files) ? args.files.map(String).filter(Boolean) : [];
    const payloads = Array.isArray(args.filePayloads) ? args.filePayloads as { name: string; mimeType?: string; dataBase64: string }[] : [];
    if (!files.length && !payloads.length) return { ok: false, error: "upload 需要 files（本地路径数组）或 filePayloads 参数。" };

    const objectId = await resolveFileInputObjectId(tabId, args);
    if (files.length) {
      await sendCdpCommand(tabId, "DOM.setFileInputFiles", { objectId, files });
      return { ok: true, tabId, uploadedCount: files.length, files };
    }
    await sendCdpCommand(tabId, "Runtime.callFunctionOn", {
      objectId,
      arguments: [{ value: payloads }],
      functionDeclaration: `function(items){const dt=new DataTransfer();for(const it of items){const bin=atob(it.dataBase64||'');const u8=new Uint8Array(bin.length);for(let i=0;i<bin.length;i++)u8[i]=bin.charCodeAt(i);dt.items.add(new File([u8],it.name||'upload.bin',{type:it.mimeType||'application/octet-stream'}));}this.files=dt.files;this.dispatchEvent(new Event('input',{bubbles:true}));this.dispatchEvent(new Event('change',{bubbles:true}));return this.files.length;}`
    });
    return { ok: true, tabId, uploadedCount: payloads.length };
  }

  if (act === "screenshot") {
    const format = String(args.format || "png").toLowerCase() === "jpeg" ? "jpeg" : "png";
    const quality = typeof args.quality === "number" ? Math.min(100, Math.max(10, args.quality)) : 85;
    const withLabels = args.labels === true;
    await ensureTabReadyForScript(tabId).catch(() => {});
    let labelLegend: Array<{ ref: string; role?: string | null; text?: string }> | undefined;
    if (withLabels) {
      await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
      const stateRes = (await executeScriptSafe(tabId, {
        func: () => window.__fufucodeDomAgent?.getState() ?? null
      }))?.[0]?.result as { elements?: Array<{ ariaRef?: string; role?: string | null; text?: string; rect?: { x: number; y: number; width: number; height: number } }> } | null;
      const markers = (stateRes?.elements ?? [])
        .filter((e) => e.ariaRef && e.rect && e.rect.width > 1 && e.rect.height > 1)
        .slice(0, 90)
        .map((e) => ({
          ref: e.ariaRef!,
          x: e.rect!.x,
          y: e.rect!.y,
          width: e.rect!.width,
          height: e.rect!.height,
          role: e.role ?? undefined,
          text: e.text
        }));
      labelLegend = markers.map(({ ref, role, text }) => ({ ref, ...(role ? { role } : {}), ...(text ? { text } : {}) }));
      await overlayCall(tabId, { t: "overlay:showLabels", items: markers });
    } else {
      await overlayIfPresent(tabId, { t: "overlay:conceal" });
    }
    try {
      let dataUrl: string;
      const needsCdp = args.fullPage === true || Boolean(args.selector || args.ref || args.clip) || typeof args.tabId === "number" || !tab.active;
      if (needsCdp) {
        let clip = args.clip as { x: number; y: number; width: number; height: number; scale?: number } | undefined;
        if (!clip && (args.selector || args.ref)) {
          const hit = await resolveTargetInDom(tabId, args);
          if (!hit || typeof hit.x !== "number" || typeof hit.y !== "number") {
            return { ok: false, error: "未找到要截图的目标元素。" };
          }
          const scroll = await sendCdpCommand<{ result?: { value?: { sx: number; sy: number } } }>(
            tabId, "Runtime.evaluate", { expression: "({sx:window.scrollX,sy:window.scrollY})", returnByValue: true }
          );
          const sx = scroll?.result?.value?.sx ?? 0;
          const sy = scroll?.result?.value?.sy ?? 0;
          const w = Math.max(1, hit.width || 100);
          const h = Math.max(1, hit.height || 40);
          clip = { x: Math.max(0, hit.x - w / 2 + sx), y: Math.max(0, hit.y - h / 2 + sy), width: w, height: h, scale: 1 };
        }
        try {
          const shotTimeout = clampCdpTimeoutMs(args.timeoutMs, args.fullPage === true ? 30_000 : DEFAULT_CDP_TIMEOUT_MS);
          const shot = await sendCdpCommand<{ data: string }>(tabId, "Page.captureScreenshot", {
            format,
            ...(format === "jpeg" ? { quality } : {}),
            fromSurface: true,
            captureBeyondViewport: args.fullPage === true || Boolean(clip),
            ...(clip ? { clip: { ...clip, scale: clip.scale || 1 } } : {})
          }, { timeoutMs: shotTimeout });
          dataUrl = `data:image/${format};base64,${shot.data}`;
        } catch (cdpErr) {
          const canFallbackVisible = !args.fullPage && !args.selector && !args.ref && !args.clip && Boolean(tab.active);
          if (!canFallbackVisible) throw cdpErr;
          dataUrl = await captureVisibleTabPng(tabId);
        }
      } else {
        dataUrl = await captureVisibleTabPng(tabId);
      }
      await recordRunScreenshot(sessionKey, dataUrl);
      return {
        ok: true,
        tabId,
        url: redactUrl(tab.url || ""),
        title: tab.title || "",
        image: dataUrl,
        ...(labelLegend ? { labels: labelLegend } : {})
      };
    } finally {
      if (withLabels) await overlayIfPresent(tabId, { t: "overlay:clearLabels" });
      await overlayIfPresent(tabId, { t: "overlay:reveal" });
    }
  }

  if (act === "pdf") {
    const res = await sendCdpCommand<{ data: string }>(tabId, "Page.printToPDF", {
      landscape: args.landscape === true,
      printBackground: args.printBackground !== false,
      preferCSSPageSize: args.preferCSSPageSize === true,
      ...(typeof args.scale === "number" ? { scale: Math.min(2, Math.max(0.1, args.scale)) } : {})
    }, { timeoutMs: clampCdpTimeoutMs(args.timeoutMs, 30_000) });
    return { ok: true, url: redactUrl(tab.url || ""), mimeType: "application/pdf", base64: res.data };
  }

  if (act === "console") {
    if (args.clear === true) { clearTabConsoleEntries(tabId); return { ok: true, cleared: true }; }
    await sendCdpCommand(tabId, "Runtime.enable").catch(() => {});
    const rawEntries = getTabConsoleEntries(tabId, typeof args.level === "string" ? args.level : undefined, typeof args.limit === "number" ? args.limit : 100);
    const resolveMaps = args.resolveSourceMaps !== false;
    if (!resolveMaps) {
      return { ok: true, tabId, attached: isDebuggerAttached(tabId), entries: rawEntries };
    }
    // Resolve SourceMap for the most recent error/exception entries (bounded to avoid latency spikes).
    let budget = 8;
    const mappedEntries = await Promise.all(
      rawEntries.map(async (entry, idx) => {
        const isErr = entry.level === "exception" || entry.level === "error" || entry.level === "assert";
        if (!isErr || !entry.stackFrames?.length || idx < rawEntries.length - budget) {
          const { stackFrames: _sf, ...plain } = entry;
          return plain;
        }
        const resolvedFrames = await Promise.all(
          entry.stackFrames.slice(0, 3).map(async (f) => {
            const mapped = await resolveSourceMapFrame(f.url, f.line, f.column);
            if (!mapped) return { ...(f.functionName ? { functionName: f.functionName } : {}), url: redactUrl(f.url), line: f.line, column: f.column };
            return {
              ...(f.functionName || mapped.name ? { functionName: mapped.name || f.functionName } : {}),
              source: mapped.source,
              line: mapped.line,
              column: mapped.column,
              generatedUrl: redactUrl(f.url)
            };
          })
        );
        const firstMapped = resolvedFrames.find((f) => "source" in f) as { source: string; line: number; column: number } | undefined;
        const { stackFrames: _sf, ...plain } = entry;
        return {
          ...plain,
          ...(firstMapped ? { mappedLocation: `${firstMapped.source}:${firstMapped.line}:${firstMapped.column}` } : {}),
          mappedStack: resolvedFrames
        };
      })
    );
    return { ok: true, tabId, attached: isDebuggerAttached(tabId), entries: mappedEntries };
  }

  if (act === "network") {
    const op = String(args.op || (args.clear === true ? "clear" : args.requestId ? "body" : "list")).toLowerCase();
    if (op === "clear") { clearTabNetworkEntries(tabId); return { ok: true, cleared: true }; }
    if (op === "body") {
      const data = await getNetworkResponseBody(
        tabId,
        typeof args.requestId === "string" ? args.requestId : undefined,
        {
          url: typeof args.url === "string" ? args.url : (typeof args.filter === "string" ? args.filter : undefined),
          maxChars: typeof args.maxChars === "number" ? args.maxChars : undefined,
          timeoutMs: typeof args.timeoutMs === "number" ? args.timeoutMs : undefined
        }
      );
      return { ok: true, tabId, ...data };
    }
    if (op === "intercept") {
      const modeRaw = String(args.mode || (args.errorReason ? "fail" : (args.body !== undefined || args.status !== undefined ? "fulfill" : "modify"))).toLowerCase();
      const mode = modeRaw === "fail" ? "fail" : modeRaw === "modify" ? "modify" : "fulfill";
      const headers = args.headers && typeof args.headers === "object" && !Array.isArray(args.headers)
        ? Object.fromEntries(Object.entries(args.headers as Record<string, unknown>).map(([k, v]) => [k, String(v)]))
        : undefined;
      const bodyStr = args.body === undefined ? "" : (typeof args.body === "string" ? args.body : JSON.stringify(args.body));
      const added = await addNetworkInterceptRule(tabId, {
        urlPattern: typeof args.urlPattern === "string" ? args.urlPattern : (typeof args.url === "string" ? args.url : "*"),
        method: typeof args.method === "string" ? args.method : undefined,
        mode,
        status: typeof args.status === "number" ? args.status : 200,
        body: bodyStr,
        contentType: typeof args.contentType === "string" ? args.contentType : (typeof args.body === "object" && args.body !== null ? "application/json; charset=utf-8" : undefined),
        headers,
        errorReason: typeof args.errorReason === "string" ? args.errorReason : undefined
      });
      return { ok: true, tabId, ...added };
    }
    if (op === "clear_intercept") {
      const res = await clearNetworkInterceptRules(tabId, typeof args.ruleId === "string" ? args.ruleId : undefined);
      return { ok: true, tabId, ...res };
    }
    await sendCdpCommand(tabId, "Network.enable").catch(() => {});
    return {
      ok: true,
      tabId,
      attached: isDebuggerAttached(tabId),
      entries: getTabNetworkEntries(tabId, {
        errorsOnly: args.errorsOnly === true,
        filter: typeof args.filter === "string" ? args.filter : undefined,
        limit: typeof args.limit === "number" ? args.limit : 100,
        includeHeaders: args.includeHeaders === true
      })
    };
  }

  if (act === "cookies") {
    const op = String(args.op || "get").toLowerCase();
    if (op === "get") {
      const urls = Array.isArray(args.urls) ? args.urls.map(String) : (tab.url ? [tab.url] : undefined);
      const res = await sendCdpCommand<{ cookies: unknown[] }>(tabId, "Network.getCookies", urls ? { urls } : {});
      return { ok: true, cookies: res.cookies };
    }
    if (op === "set") {
      const cookies = Array.isArray(args.cookies) ? args.cookies : (args.name ? [args] : []);
      if (!cookies.length) return { ok: false, error: "cookies set 需要 cookies 数组或 name/value。" };
      await sendCdpCommand(tabId, "Network.setCookies", { cookies });
      return { ok: true, setCount: cookies.length };
    }
    if (op === "delete") {
      const name = String(args.name || "");
      if (!name) return { ok: false, error: "cookies delete 需要 name。" };
      await sendCdpCommand(tabId, "Network.deleteCookies", {
        name,
        ...(typeof args.url === "string" ? { url: args.url } : tab.url ? { url: tab.url } : {}),
        ...(typeof args.domain === "string" ? { domain: args.domain } : {})
      });
      return { ok: true, deleted: name };
    }
    if (op === "clear") {
      await sendCdpCommand(tabId, "Network.clearBrowserCookies", {});
      return { ok: true, cleared: true };
    }
    return { ok: false, error: `未知 cookies 操作：${op}` };
  }

  if (act === "storage") {
    const kind = String(args.kind || "local").toLowerCase() === "session" ? "sessionStorage" : "localStorage";
    const op = String(args.op || "get").toLowerCase();
    const key = typeof args.key === "string" ? args.key : null;
    const val = args.value !== undefined ? String(args.value) : null;
    const expr = `((knd,op,k,v)=>{const st=window[knd];if(op==='get'){if(k!==null)return {[k]:st.getItem(k)};const o={};for(let i=0;i<st.length;i++){const x=st.key(i);if(x!==null)o[x]=st.getItem(x);}return o;}if(op==='set'&&k!==null){st.setItem(k,v??'');return {ok:true};}if(op==='remove'&&k!==null){st.removeItem(k);return {ok:true};}if(op==='clear'){st.clear();return {ok:true};}return {error:'invalid op'};})(${JSON.stringify(kind)},${JSON.stringify(op)},${JSON.stringify(key)},${JSON.stringify(val)})`;
    const r = await sendCdpCommand<{ result?: { value?: unknown } }>(tabId, "Runtime.evaluate", { expression: expr, returnByValue: true });
    return { ok: true, kind, op, data: r?.result?.value ?? null };
  }

  if (act === "emulate") {
    if (args.viewport && typeof args.viewport === "object") {
      const v = args.viewport as { width?: number; height?: number; scale?: number; deviceScaleFactor?: number; mobile?: boolean };
      await sendCdpCommand(tabId, "Emulation.setDeviceMetricsOverride", {
        width: v.width || 1280,
        height: v.height || 800,
        deviceScaleFactor: v.deviceScaleFactor ?? v.scale ?? 1,
        mobile: v.mobile === true
      });
    } else if (args.viewport === null) {
      await sendCdpCommand(tabId, "Emulation.clearDeviceMetricsOverride", {});
    }
    if (typeof args.userAgent === "string") {
      await sendCdpCommand(tabId, "Emulation.setUserAgentOverride", {
        userAgent: args.userAgent,
        ...(typeof args.locale === "string" ? { acceptLanguage: args.locale } : {})
      });
    }
    if (typeof args.timezone === "string") await sendCdpCommand(tabId, "Emulation.setTimezoneOverride", { timezoneId: args.timezone });
    if (typeof args.locale === "string") await sendCdpCommand(tabId, "Emulation.setLocaleOverride", { locale: args.locale });
    if (args.geolocation && typeof args.geolocation === "object") {
      const g = args.geolocation as { latitude: number; longitude: number; accuracy?: number };
      await sendCdpCommand(tabId, "Emulation.setGeolocationOverride", { latitude: g.latitude, longitude: g.longitude, accuracy: g.accuracy ?? 50 });
    } else if (args.geolocation === null) {
      await sendCdpCommand(tabId, "Emulation.clearGeolocationOverride", {});
    }
    if (typeof args.colorScheme === "string") {
      await sendCdpCommand(tabId, "Emulation.setEmulatedMedia", {
        features: [{ name: "prefers-color-scheme", value: args.colorScheme }]
      });
    }
    if (typeof args.offline === "boolean" || args.network !== undefined) {
      const preset = args.network === "slow3g"
        ? { downloadThroughput: 50_000, uploadThroughput: 20_000, latency: 400 }
        : args.network === "fast3g"
          ? { downloadThroughput: 180_000, uploadThroughput: 80_000, latency: 150 }
          : { downloadThroughput: -1, uploadThroughput: -1, latency: 0 };
      await sendCdpCommand(tabId, "Network.emulateNetworkConditions", {
        offline: args.offline === true,
        ...preset
      });
    }
    return { ok: true, emulated: true };
  }

  if (act === "download") {
    const url = String(args.url || "");
    if (!url) return { ok: false, error: "download 需要 url。" };
    const dl = await startTabDownload(tabId, url, { filename: typeof args.filename === "string" ? args.filename : undefined });
    if (args.wait === true) {
      const done = await waitForTrackedDownload(tabId, { timeoutMs: Number(args.timeoutMs) || 15_000, filename: typeof args.filename === "string" ? args.filename : undefined });
      return { ok: true, download: done };
    }
    return { ok: true, download: dl };
  }

  if (act === "downloads") {
    const op = String(args.op || "list").toLowerCase();
    if (op === "list") return { ok: true, downloads: await listTrackedDownloads(args.allTabs === true ? undefined : tabId) };
    if (op === "start") {
      const dl = await startTabDownload(tabId, String(args.url || ""), { filename: typeof args.filename === "string" ? args.filename : undefined });
      return { ok: true, download: dl };
    }
    if (op === "wait") {
      const done = await waitForTrackedDownload(tabId, { timeoutMs: Number(args.timeoutMs) || 15_000, filename: typeof args.filename === "string" ? args.filename : undefined });
      return { ok: true, download: done };
    }
    if (op === "rename" && typeof args.filename === "string") {
      armNextDownloadFilename(args.filename, typeof args.url === "string" ? args.url : "*");
      return { ok: true, armedFilename: args.filename };
    }
    if (op === "allow_automatic") {
      const origin = typeof args.origin === "string" && args.origin ? args.origin : (tab.url || "");
      return await allowAutomaticDownloadsForOrigin(origin, args.allow !== false);
    }
    return { ok: false, error: `未知 downloads 操作：${op}` };
  }

  if (act === "wait") {
    throwIfDialogOpen(tabId, act);
    const responseUrl = typeof args.responseUrl === "string" ? args.responseUrl
      : (typeof args.waitForResponse === "string" ? args.waitForResponse
        : (typeof args.networkUrl === "string" ? args.networkUrl : ""));
    if (responseUrl) {
      const entry = await waitForNetworkResponse(tabId, {
        url: responseUrl,
        method: typeof args.method === "string" ? args.method : undefined,
        status: typeof args.responseStatus === "number" ? args.responseStatus : (typeof args.status === "number" ? args.status : undefined),
        timeoutMs: typeof args.timeoutMs === "number" ? args.timeoutMs : undefined
      });
      return { ok: true, tabId, response: entry };
    }
    if (typeof args.loadState === "string" && args.loadState) {
      await waitForTabNavigation(tabId, args.loadState, Number(args.timeoutMs) || 15_000);
      const updated = await chrome.tabs.get(tabId).catch(() => tab);
      return { ok: true, loadState: args.loadState, tabId, url: redactUrl(updated?.url || updated?.pendingUrl || "") };
    }
    const waitMs = Number(args.timeoutMs ?? args.ms) || 5_000;
    const hasDomCondition = Boolean(args.selector || args.ref || args.text || args.waitForText || args.url || args.waitForUrl);
    if (isPendingNavigationTab(tab)) {
      const started = Date.now();
      const committed = await waitForTabUrlCommit(tabId, waitMs);
      if (!committed) return { ok: false, error: `标签页 ${tabId} 已关闭` };
      if (!hasDomCondition) {
        const remaining = waitMs - (Date.now() - started);
        if (remaining > 50) await new Promise((r) => setTimeout(r, remaining));
        return { ok: true, tabId, waitedMs: Date.now() - started, url: redactUrl(committed.url || committed.pendingUrl || "") };
      }
      if (isPendingNavigationTab(committed)) {
        return { ok: false, error: `等待超时（${waitMs}ms）：标签页 ${tabId} 仍在加载 ${redactUrl(committed.pendingUrl || "")}` };
      }
    }
    const documentId = typeof args.documentId === "string" && args.documentId.trim() ? args.documentId.trim() : undefined;
    await ensureScriptInjected(tabId, ["content/dom-agent.js"], documentId);
    const waitBudget = Math.min(35_000, Math.max(8_000, waitMs + 4_000));
    const res = (await executeScriptSafe(tabId, {
      args: [args],
      func: (a: Record<string, unknown>) => window.__fufucodeDomAgent?.waitCondition(a)
    }, { timeoutMs: waitBudget, documentId }))?.[0]?.result as { ok: boolean; error?: string; [k: string]: unknown } | undefined;
    return res ?? { ok: false, error: "wait 执行失败" };
  }

  // Interactive CDP-first actions (isTrusted: true), with graceful DOM fallback when F12 occupies chrome.debugger.
  throwIfDialogOpen(tabId, act);
  const mods = modifierMask(args);
  const documentId = typeof args.documentId === "string" && args.documentId.trim() ? args.documentId.trim() : undefined;

  const fallbackDomPerform = async () => {
    await ensureScriptInjected(tabId, ["content/dom-agent.js"], documentId);
    const res = (await executeScriptSafe(tabId, {
      args: [action, args],
      func: (a: string, b: Record<string, unknown>) => window.__fufucodeDomAgent?.performAction(a, b)
    }, documentId ? { documentId } : undefined))?.[0]?.result as { ok?: boolean; error?: string; point?: { x: number; y: number } } | undefined;
    if (res?.point) await overlayCall(tabId, { t: "overlay:pointerClick", x: res.point.x, y: res.point.y, label: act });
    return { ok: res?.ok !== false, fallback: "dom", ...(res ?? {}) };
  };

  const withLockPassThrough = async <T>(fn: () => Promise<T>): Promise<T> => {
    const isLocked = Boolean(getTabLock(tabId));
    if (!isLocked) return await fn();
    await overlayIfPresent(tabId, { t: "overlay:passThrough", enabled: true });
    try {
      return await fn();
    } finally {
      await overlayIfPresent(tabId, { t: "overlay:passThrough", enabled: false });
    }
  };

  if (act === "fill_form") {
    const fields = Array.isArray(args.fields) ? (args.fields as Array<Record<string, unknown>>) : [];
    if (!fields.length) return { ok: false, error: "fill_form 需要非空的 fields 数组（每项含 selector/ref 与 value）。" };
    const results: Array<{ index: number; target: string; ok: boolean; error?: string }> = [];
    for (let i = 0; i < Math.min(30, fields.length); i++) {
      const f = fields[i] || {};
      const label = String(f.selector ?? f.ref ?? `#${i}`);
      const kind = String(f.kind || f.type || "auto").toLowerCase();
      const baseTarget: Record<string, unknown> = {
        ...(f.selector !== undefined ? { selector: f.selector } : {}),
        ...(f.ref !== undefined ? { ref: f.ref } : {}),
        ...(documentId ? { documentId } : {})
      };
      let stepRes: { ok?: boolean; error?: string };
      if (kind === "select") {
        stepRes = await runCdpEnhancedAction(tab, "select", { ...baseTarget, value: f.value, values: f.values }, sessionKey);
      } else if (kind === "checkbox" || kind === "radio") {
        const wantChecked = f.value !== false && f.checked !== false;
        await ensureScriptInjected(tabId, ["content/dom-agent.js"], documentId);
        const curState = (await executeScriptSafe<{ found: boolean; checked?: boolean }>(tabId, {
          args: [baseTarget],
          func: (a: Record<string, unknown>) => {
            const p = window.__fufucodeDomAgent?.peekTarget(a);
            if (!p?.found) return { found: false };
            const el = typeof a.selector === "string" ? document.querySelector(a.selector) as HTMLInputElement | null : null;
            return { found: true, checked: Boolean(el?.checked) };
          }
        }, documentId ? { documentId } : undefined))?.[0]?.result;
        if (!curState?.found) stepRes = { ok: false, error: "未找到复选框/单选框元素" };
        else if (curState.checked === wantChecked) stepRes = { ok: true };
        else stepRes = await runCdpEnhancedAction(tab, "click", baseTarget, sessionKey);
      } else {
        stepRes = await runCdpEnhancedAction(tab, "fill", { ...baseTarget, text: String(f.value ?? f.text ?? ""), clear: f.clear !== false }, sessionKey);
      }
      results.push({ index: i, target: label, ok: stepRes.ok !== false, ...(stepRes.error ? { error: stepRes.error } : {}) });
      if (stepRes.ok === false && args.stopOnError !== false) {
        return { ok: false, tabId, completedCount: i, totalCount: fields.length, results, error: stepRes.error };
      }
    }
    if (args.submit === true) {
      await runCdpEnhancedAction(tab, "key", { key: "Enter", ...(documentId ? { documentId } : {}) }, sessionKey);
    }
    return { ok: true, tabId, completedCount: results.length, totalCount: fields.length, results };
  }

  if (act === "click" || act === "dblclick" || act === "rightclick" || act === "hover") {
    try {
      return await withLockPassThrough(async () => {
        if (!tab.active) await acquireDebuggerHolder(tabId, "automation", { focusEmulation: true });
        const pt = await resolvePointerCoordinates(tabId, args);
        await overlayCall(tabId, { t: "overlay:pointerMove", x: pt.x, y: pt.y, label: act });
        await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseMoved", x: pt.x, y: pt.y, modifiers: mods }, { focusEmulation: true });
        if (act === "hover") return { ok: true, point: { x: pt.x, y: pt.y } };

        const button = act === "rightclick" ? "right" : (typeof args.button === "string" ? args.button : "left");
        const clicks = act === "dblclick" ? 2 : (typeof args.clickCount === "number" ? Math.max(1, Math.min(3, args.clickCount)) : 1);
        for (let c = 1; c <= clicks; c++) {
          await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mousePressed", x: pt.x, y: pt.y, button, clickCount: c, modifiers: mods }, { focusEmulation: true });
          await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseReleased", x: pt.x, y: pt.y, button, clickCount: c, modifiers: mods }, { focusEmulation: true });
        }
        await overlayCall(tabId, { t: "overlay:pointerClick", x: pt.x, y: pt.y, label: act });
        return { ok: true, point: { x: pt.x, y: pt.y }, text: pt.text, ...(getPendingDialog(tabId) ? { pendingDialog: getPendingDialog(tabId) } : {}) };
      });
    } catch (err) {
      if (!isDebuggerConflictError(err)) throw err;
      return await fallbackDomPerform();
    }
  }

  if (act === "drag") {
    return await withLockPassThrough(async () => {
      if (!tab.active) await acquireDebuggerHolder(tabId, "automation", { focusEmulation: true });
      const from = await resolvePointerCoordinates(tabId, args, "from");
      const to = await resolvePointerCoordinates(tabId, args, "to");
      await overlayCall(tabId, { t: "overlay:pointerMove", x: from.x, y: from.y, label: "drag" });
      await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseMoved", x: from.x, y: from.y, modifiers: mods }, { focusEmulation: true });
      await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mousePressed", x: from.x, y: from.y, button: "left", clickCount: 1, modifiers: mods }, { focusEmulation: true });
      for (let i = 1; i <= 6; i++) {
        const ix = from.x + ((to.x - from.x) * i) / 6;
        const iy = from.y + ((to.y - from.y) * i) / 6;
        await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseMoved", x: ix, y: iy, button: "left", modifiers: mods }, { focusEmulation: true });
      }
      await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseReleased", x: to.x, y: to.y, button: "left", clickCount: 1, modifiers: mods }, { focusEmulation: true });
      await overlayCall(tabId, { t: "overlay:pointerClick", x: to.x, y: to.y, label: "drag" });
      return { ok: true, from: { x: from.x, y: from.y }, to: { x: to.x, y: to.y } };
    });
  }

  if (act === "scroll" || act === "wheel") {
    const dx = Number(args.deltaX ?? args.dx ?? args.x ?? 0);
    const dy = Number(args.deltaY ?? args.dy ?? args.y ?? (args.direction === "up" ? -480 : 480));
    if (args.selector || args.ref || (typeof args.atX === "number" && typeof args.atY === "number")) {
      return await withLockPassThrough(async () => {
        const pt = typeof args.atX === "number" && typeof args.atY === "number"
          ? { x: args.atX, y: args.atY }
          : await resolvePointerCoordinates(tabId, args);
        await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseWheel", x: pt.x, y: pt.y, deltaX: dx, deltaY: dy });
        const pos = await sendCdpCommand<{ result?: { value?: { scrollX: number; scrollY: number } } }>(
          tabId, "Runtime.evaluate", { expression: "({scrollX:window.scrollX,scrollY:window.scrollY})", returnByValue: true }
        );
        return { ok: true, deltaX: dx, deltaY: dy, ...(pos?.result?.value ?? {}) };
      });
    }
    await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
    const res = (await executeScriptSafe(tabId, {
      args: [args],
      func: (a: Record<string, unknown>) => window.__fufucodeDomAgent?.performAction("scroll", a)
    }))?.[0]?.result as { ok?: boolean; error?: string };
    return { ok: res?.ok !== false, ...(res ?? {}) };
  }

  if (act === "type" || act === "fill" || act === "input" || act === "clear") {
    try {
      if (!tab.active) await acquireDebuggerHolder(tabId, "automation", { focusEmulation: true });
      const shouldClear = act === "clear" || args.clear === true || (act === "fill" && args.clear !== false);
      const text = act === "clear" ? "" : String(args.text ?? args.value ?? "");
      const target = await resolveTargetInDom(tabId, args, { focus: true, selectAll: shouldClear, collapseEnd: !shouldClear });
      if (!target || typeof target.x !== "number" || typeof target.y !== "number") {
        return { ok: false, error: "未找到目标输入元素，请刷新状态。" };
      }
      if (target.disabled || target.readOnly) return { ok: false, error: "目标输入元素处于 disabled 或 readonly 状态。" };
      await overlayCall(tabId, { t: "overlay:pointerMove", x: target.x, y: target.y, label: act });
      if (shouldClear && (target.valueLength ?? 0) > 0) {
        await dispatchCdpKey(tabId, "Backspace");
      }
      if (text.length > 0) {
        await sendCdpCommand(tabId, "Input.insertText", { text }, { focusEmulation: true });
      }
      if (args.submit === true) await dispatchCdpKey(tabId, "Enter");
      return { ok: true, point: { x: target.x, y: target.y }, ...(getPendingDialog(tabId) ? { pendingDialog: getPendingDialog(tabId) } : {}) };
    } catch (err) {
      if (!isDebuggerConflictError(err)) throw err;
      return await fallbackDomPerform();
    }
  }

  if (act === "key" || act === "press_key") {
    try {
      if (!tab.active) await acquireDebuggerHolder(tabId, "automation", { focusEmulation: true });
      const key = String(args.key ?? "Enter");
      if (args.selector !== undefined || args.ref !== undefined) {
        const target = await resolveTargetInDom(tabId, args, { focus: true });
        if (!target) return { ok: false, error: "未找到按键目标元素。" };
      }
      await dispatchCdpKey(tabId, key, mods);
      return { ok: true, key, ...(getPendingDialog(tabId) ? { pendingDialog: getPendingDialog(tabId) } : {}) };
    } catch (err) {
      if (!isDebuggerConflictError(err)) throw err;
      return await fallbackDomPerform();
    }
  }

  // Fallback for select / get_dom / remaining DOM operations
  await ensureScriptInjected(tabId, ["content/dom-agent.js"], documentId);
  const res = (await executeScriptSafe(tabId, {
    args: [action, args],
    func: (a: string, b: Record<string, unknown>) => window.__fufucodeDomAgent?.performAction(a, b)
  }, documentId ? { documentId } : undefined))?.[0]?.result as { ok?: boolean; error?: string; point?: { x: number; y: number } } | undefined;
  if (res?.point) await overlayCall(tabId, { t: "overlay:pointerClick", x: res.point.x, y: res.point.y, label: act });
  return { ok: res?.ok !== false, ...(res ?? {}) };
}
