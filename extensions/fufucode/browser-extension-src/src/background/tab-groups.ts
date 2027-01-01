import type { TabBrief } from "../shared/protocol";
import { redactUrl } from "../shared/redaction";
import { wakeFrozenTabViaCdp } from "./debugger-host";
import {
  DEFAULT_OVERLAY_TIMEOUT_MS,
  DEFAULT_SCRIPT_TIMEOUT_MS,
  effectiveTabUrl,
  isPendingNavigationTab,
  isRestrictedTabUrl,
  isTabFrozen,
  reloadDiscardedTab,
  withTimeout
} from "./tab-runtime";
export { effectiveTabUrl, isPendingNavigationTab, isRestrictedTabUrl };

const TAB_STATE_KEY = "fufucode.tabState.v1";
const tabOwners = new Map<number, string>();
const sessionLastTab = new Map<string, number>();
const chatGroups = new Map<string, number>();
const workingTabs = new Map<number, { label: string; groupLabel?: string; at: number }>();
const lockedTabs = new Map<number, { owner: string; label?: string; at: number }>();
const userUnlockedTabs = new Set<number>();
let lastNotifAt = 0;
let hydratePromise: Promise<void> | null = null;

export function ensureTabStateHydrated(): Promise<void> {
  if (hydratePromise) return hydratePromise;
  hydratePromise = (async () => {
    try {
      const stored = (await chrome.storage.session.get(TAB_STATE_KEY))[TAB_STATE_KEY] as {
        owners?: Record<string, string>;
        lastTabs?: Record<string, number>;
        groups?: Record<string, number>;
        working?: Record<string, { label: string; groupLabel?: string; at: number }>;
        locks?: Record<string, { owner: string; label?: string; at: number }>;
      } | undefined;
      if (stored?.owners) {
        for (const [k, v] of Object.entries(stored.owners)) {
          const id = Number(k);
          if (Number.isFinite(id) && typeof v === "string") tabOwners.set(id, v);
        }
      }
      if (stored?.lastTabs) {
        for (const [k, v] of Object.entries(stored.lastTabs)) {
          if (typeof v === "number" && Number.isFinite(v)) sessionLastTab.set(k, v);
        }
      }
      if (stored?.groups) {
        for (const [k, v] of Object.entries(stored.groups)) {
          if (typeof v === "number") chatGroups.set(k, v);
        }
      }
      if (stored?.working) {
        const now = Date.now();
        for (const [k, v] of Object.entries(stored.working)) {
          const id = Number(k);
          if (Number.isFinite(id) && v && now - (v.at || 0) < 120_000) workingTabs.set(id, v);
        }
      }
      if (stored?.locks) {
        const now = Date.now();
        for (const [k, v] of Object.entries(stored.locks)) {
          const id = Number(k);
          if (Number.isFinite(id) && v?.owner && now - (v.at || 0) < 600_000) lockedTabs.set(id, v);
        }
      }
    } catch { /* ignore */ }
  })();
  return hydratePromise;
}

function persistTabState() {
  void chrome.storage.session.set({
    [TAB_STATE_KEY]: {
      owners: Object.fromEntries([...tabOwners.entries()].map(([k, v]) => [String(k), v])),
      lastTabs: Object.fromEntries(sessionLastTab.entries()),
      groups: Object.fromEntries(chatGroups.entries()),
      working: Object.fromEntries([...workingTabs.entries()].map(([k, v]) => [String(k), v])),
      locks: Object.fromEntries([...lockedTabs.entries()].map(([k, v]) => [String(k), v]))
    }
  }).catch(() => {});
}

export async function notifyUser(title: string, message: string, priority: 0 | 1 | 2 = 1, id?: string): Promise<string | null> {
  const now = Date.now();
  if (!id && now - lastNotifAt < 1200 && priority < 2) return null;
  lastNotifAt = now;
  const notifId = id || `fufu-${now}-${Math.random().toString(36).slice(2, 6)}`;
  chrome.notifications.create(notifId, {
    type: "basic", iconUrl: chrome.runtime.getURL("icons/icon-128.png"), title, message: message.slice(0, 300), priority
  }, () => void chrome.runtime.lastError);
  return notifId;
}

export async function waitForTabUrlCommit(tabId: number, timeoutMs = 6_000): Promise<chrome.tabs.Tab | null> {
  const initial = await chrome.tabs.get(tabId).catch(() => null);
  if (!initial || !isPendingNavigationTab(initial)) return initial;
  const budget = Math.min(20_000, Math.max(500, timeoutMs));
  let settled = false;
  let onUpdated: ((id: number, change: chrome.tabs.TabChangeInfo, t: chrome.tabs.Tab) => void) | null = null;
  let onRemoved: ((id: number) => void) | null = null;
  let timer: ReturnType<typeof setTimeout> | null = null;

  await new Promise<void>((resolve) => {
    const finish = () => {
      if (settled) return;
      settled = true;
      if (timer) clearTimeout(timer);
      if (onUpdated) chrome.tabs.onUpdated.removeListener(onUpdated);
      if (onRemoved) chrome.tabs.onRemoved.removeListener(onRemoved);
      resolve();
    };
    onUpdated = (id, change, t) => {
      if (id !== tabId) return;
      if (change.url || t.url || change.status === "complete") finish();
    };
    onRemoved = (id) => {
      if (id === tabId) finish();
    };
    chrome.tabs.onUpdated.addListener(onUpdated);
    chrome.tabs.onRemoved.addListener(onRemoved);
    timer = setTimeout(finish, budget);
    void chrome.tabs.get(tabId).then((fresh) => {
      if (!fresh || !isPendingNavigationTab(fresh)) finish();
    }).catch(finish);
  });
  return chrome.tabs.get(tabId).catch(() => null);
}

export async function ensureTabReadyForScript(tabId: number): Promise<chrome.tabs.Tab> {
  let tab = await chrome.tabs.get(tabId);
  if (isPendingNavigationTab(tab)) {
    const committed = await waitForTabUrlCommit(tabId, 6_000);
    if (!committed) throw new Error(`标签页 ${tabId} 已关闭`);
    tab = committed;
    if (isPendingNavigationTab(tab)) {
      throw new Error(`标签页 ${tabId} 仍在加载（${redactUrl(tab.pendingUrl || "")}），尚未提交页面文档；可调用 wait(loadState: "domcontentloaded") 等待加载完成。`);
    }
  }
  if (isRestrictedTabUrl(tab.url)) throw new Error(`系统页面受保护，无法注入：${tab.url || "(empty)"}`);
  if (tab.discarded === true) {
    const reloaded = await reloadDiscardedTab(tabId);
    if (reloaded) tab = reloaded;
  }
  if (isTabFrozen(tab)) {
    await wakeFrozenTabViaCdp(tabId);
  }
  return tab;
}

export async function executeScriptSafe<T = unknown>(
  tabId: number,
  injection:
    | { files: string[]; world?: chrome.scripting.ExecutionWorld }
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    | { func: (...args: any[]) => T; args?: any[]; world?: chrome.scripting.ExecutionWorld },
  timeoutOrOpts: number | { timeoutMs?: number; documentId?: string } = DEFAULT_SCRIPT_TIMEOUT_MS
): Promise<chrome.scripting.InjectionResult<chrome.scripting.Awaited<T>>[]> {
  await ensureTabReadyForScript(tabId);
  const timeoutMs = typeof timeoutOrOpts === "number" ? timeoutOrOpts : (timeoutOrOpts?.timeoutMs ?? DEFAULT_SCRIPT_TIMEOUT_MS);
  const documentId = typeof timeoutOrOpts === "object" && typeof timeoutOrOpts?.documentId === "string" && timeoutOrOpts.documentId.trim()
    ? timeoutOrOpts.documentId.trim()
    : undefined;
  const target: chrome.scripting.InjectionTarget = documentId ? { tabId, documentIds: [documentId] } : { tabId };
  const run = (ms: number) =>
    withTimeout(
      chrome.scripting.executeScript({
        target,
        ...injection
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
      } as any),
      ms,
      "scripting.executeScript"
    ) as Promise<chrome.scripting.InjectionResult<chrome.scripting.Awaited<T>>[]>;

  try {
    return await run(timeoutMs);
  } catch (err) {
    const msg = err instanceof Error ? err.message : String(err);
    if (documentId && /No document|documentId|invalid document|frame/i.test(msg)) {
      throw new Error("目标页面文档已导航或刷新（documentId 已失效），请重新调用 state / aria_snapshot 定位元素。");
    }
    if (!msg.includes("超时")) throw err;
    // 若在查询与注入间隙被 Edge 冻结，经 CDP 唤醒后重试一次。
    const woke = await wakeFrozenTabViaCdp(tabId);
    if (!woke) throw err;
    return await run(Math.min(timeoutMs, 6_000));
  }
}

export async function ensureScriptInjected(tabId: number, files: string[], documentId?: string) {
  await executeScriptSafe(tabId, { files }, documentId ? { documentId } : DEFAULT_SCRIPT_TIMEOUT_MS);
}

export async function overlayIfPresent(tabId: number, msg: Record<string, unknown>, timeoutMs = DEFAULT_OVERLAY_TIMEOUT_MS) {
  try {
    return await withTimeout(chrome.tabs.sendMessage(tabId, msg, { frameId: 0 }), timeoutMs, "overlayIfPresent");
  } catch {
    return null;
  }
}

export async function ensureOverlay(tabId: number, timeoutMs = DEFAULT_OVERLAY_TIMEOUT_MS) {
  const ok = await overlayIfPresent(tabId, { t: "overlay:ping" }, timeoutMs);
  if (!ok?.ok) await executeScriptSafe(tabId, { files: ["content/overlay.js"] }, Math.max(timeoutMs, 2_500));
}

export const overlayCall = async (tabId: number, msg: Record<string, unknown>, timeoutMs = DEFAULT_OVERLAY_TIMEOUT_MS) => {
  try {
    const tab = await chrome.tabs.get(tabId).catch(() => null);
    if (!tab || isRestrictedTabUrl(tab.url) || tab.discarded === true || isTabFrozen(tab)) return null;
    await ensureOverlay(tabId, timeoutMs);
    return await withTimeout(chrome.tabs.sendMessage(tabId, msg, { frameId: 0 }), timeoutMs, "overlayCall");
  } catch {
    return null;
  }
};

export const getTabOwner = (tabId: number): string | null => tabOwners.get(tabId) ?? null;

export const touchSessionTab = (tabId: number, chatKey: string) => {
  if (!chatKey) return;
  if (sessionLastTab.get(chatKey) === tabId) return;
  sessionLastTab.set(chatKey, tabId);
  persistTabState();
};

export const setTabOwner = (tabId: number, chatKey: string) => {
  tabOwners.delete(tabId);
  tabOwners.set(tabId, chatKey);
  sessionLastTab.set(chatKey, tabId);
  persistTabState();
};

export const findSessionTab = async (chatKey: string): Promise<chrome.tabs.Tab | null> => {
  await ensureTabStateHydrated();
  const lastId = sessionLastTab.get(chatKey);
  if (typeof lastId === "number") {
    const lastTab = await chrome.tabs.get(lastId).catch(() => null);
    if (lastTab && !isRestrictedTabUrl(effectiveTabUrl(lastTab))) {
      const owner = tabOwners.get(lastId);
      if (!owner || owner === chatKey) return lastTab;
    }
    if (!lastTab) {
      sessionLastTab.delete(chatKey);
      tabOwners.delete(lastId);
      persistTabState();
    }
  }
  const entries = [...tabOwners.entries()].reverse();
  for (const [id, owner] of entries) {
    if (owner !== chatKey) continue;
    const t = await chrome.tabs.get(id).catch(() => null);
    if (t && !isRestrictedTabUrl(effectiveTabUrl(t))) {
      sessionLastTab.set(chatKey, id);
      persistTabState();
      return t;
    }
    if (!t) { tabOwners.delete(id); persistTabState(); }
  }
  return null;
};

export async function ensureTabInChatGroup(tabId: number, chatKey: string, label?: string): Promise<string | undefined> {
  await ensureTabStateHydrated();
  try {
    const tab = await chrome.tabs.get(tabId);
    if (isRestrictedTabUrl(effectiveTabUrl(tab)) || tab.pinned) return undefined;
    tabOwners.delete(tabId);
    tabOwners.set(tabId, chatKey);
    sessionLastTab.set(chatKey, tabId);

    // 参照 OMP groupableByWindow：按窗口独立分组，绝不把标签页跨窗口拽走。
    const groupKey = `${chatKey}:${tab.windowId}`;
    let gid = chatGroups.get(groupKey);
    if (gid !== undefined) {
      try {
        const g = await chrome.tabGroups.get(gid);
        if (g.windowId !== tab.windowId) {
          gid = undefined;
          chatGroups.delete(groupKey);
        } else {
          await chrome.tabs.group({ tabIds: [tabId], groupId: gid });
        }
      } catch {
        gid = undefined;
        chatGroups.delete(groupKey);
      }
    }
    if (gid === undefined) {
      gid = await chrome.tabs.group({ tabIds: [tabId], createProperties: { windowId: tab.windowId } });
      await chrome.tabGroups.update(gid, { title: `FuFuCode · ${(label || "协同").slice(0, 18)}`, color: "cyan" });
      chatGroups.set(groupKey, gid);
    }
    persistTabState();
    return (await chrome.tabGroups.get(gid)).title || "FuFuCode";
  } catch { persistTabState(); return undefined; }
}

export async function setWorkingTab(tabId: number, label: string, groupLabel?: string) {
  workingTabs.set(tabId, { label, groupLabel, at: Date.now() });
  persistTabState();
  const tab = await chrome.tabs.get(tabId).catch(() => null);
  if (!tab?.active || tab.discarded || isTabFrozen(tab)) return;
  await overlayCall(tabId, { t: "overlay:showWorking", label, groupLabel });
}

export async function clearWorkingTab(tabId: number) {
  workingTabs.delete(tabId);
  persistTabState();
  await overlayIfPresent(tabId, { t: "overlay:hideWorking" });
}

export async function clearAllWorkingTabs() {
  const ids = [...workingTabs.keys()];
  workingTabs.clear();
  persistTabState();
  await Promise.all(ids.map((id) => overlayIfPresent(id, { t: "overlay:hideWorking" })));
}

export const getTabLock = (tabId: number) => lockedTabs.get(tabId) ?? null;

export const consumeUserUnlocked = (tabId: number): boolean => userUnlockedTabs.delete(tabId);

export function clearTabLockFromUser(tabId: number) {
  if (lockedTabs.delete(tabId)) {
    userUnlockedTabs.add(tabId);
    persistTabState();
  }
}

export async function lockTabForSession(tabId: number, owner: string, label?: string) {
  await ensureTabStateHydrated();
  const existing = lockedTabs.get(tabId);
  if (existing && existing.owner !== owner) {
    throw new Error(`标签页 ${tabId} 已被会话 (${existing.owner}) 独占锁定。`);
  }
  userUnlockedTabs.delete(tabId);
  lockedTabs.set(tabId, { owner, label, at: Date.now() });
  persistTabState();
  await overlayCall(tabId, { t: "overlay:lock", label: label || "独占操作" });
}

export async function unlockTabForSession(tabId: number, owner?: string) {
  await ensureTabStateHydrated();
  const existing = lockedTabs.get(tabId);
  if (existing && owner && existing.owner !== owner) {
    throw new Error(`标签页 ${tabId} 由会话 (${existing.owner}) 锁定，无法由当前会话解锁。`);
  }
  lockedTabs.delete(tabId);
  userUnlockedTabs.delete(tabId);
  persistTabState();
  await overlayIfPresent(tabId, { t: "overlay:unlock" });
}

export async function restoreWorkingOverlayIfNeeded(tabId: number) {
  await ensureTabStateHydrated();
  const lock = lockedTabs.get(tabId);
  if (lock) {
    if (Date.now() - lock.at > 600_000) {
      lockedTabs.delete(tabId);
      persistTabState();
    } else {
      await overlayCall(tabId, { t: "overlay:lock", label: lock.label || "独占操作" });
    }
  }
  const state = workingTabs.get(tabId);
  if (!state) return;
  if (Date.now() - state.at > 120_000) {
    workingTabs.delete(tabId);
    persistTabState();
    return;
  }
  await overlayCall(tabId, { t: "overlay:showWorking", label: state.label, groupLabel: state.groupLabel });
}

export type TabGroupColor = chrome.tabGroups.UpdateProperties["color"];

export async function groupTabsExplicit(tabIds: number[], title?: string, color?: TabGroupColor) {
  const validIds = [...new Set(tabIds.filter((id) => Number.isFinite(id)))];
  if (!validIds.length) throw new Error("缺少有效的 tabIds");
  const tabs = (await Promise.all(validIds.map((id) => chrome.tabs.get(id).catch(() => null)))).filter((t): t is chrome.tabs.Tab & { id: number } => Boolean(t?.id));
  const byWindow = new Map<number, number[]>();
  for (const t of tabs) {
    const wid = t.windowId ?? -1;
    const arr = byWindow.get(wid) ?? [];
    arr.push(t.id);
    byWindow.set(wid, arr);
  }
  const groupIds: number[] = [];
  for (const [windowId, ids] of byWindow.entries()) {
    const gid = await chrome.tabs.group(windowId >= 0 ? { tabIds: ids, createProperties: { windowId } } : { tabIds: ids });
    if (title || color) {
      await chrome.tabGroups.update(gid, {
        ...(title ? { title: title.slice(0, 32) } : {}),
        ...(color ? { color } : {})
      }).catch(() => {});
    }
    groupIds.push(gid);
  }
  return { ok: true, groupIds, tabIds: tabs.map((t) => t.id) };
}

export async function ungroupTabsExplicit(tabIds: number[]) {
  const validIds = [...new Set(tabIds.filter((id) => Number.isFinite(id)))];
  if (!validIds.length) throw new Error("缺少有效的 tabIds");
  await chrome.tabs.ungroup(validIds as [number, ...number[]]);
  return { ok: true, ungrouped: validIds };
}

export async function removeTabClean(tabId: number) {
  await chrome.tabs.ungroup(tabId).catch(() => {});
  let lastErr: unknown;
  for (let i = 0; i < 3; i++) {
    try {
      await chrome.tabs.remove(tabId);
      workingTabs.delete(tabId);
      tabOwners.delete(tabId);
      persistTabState();
      return;
    } catch (e) {
      lastErr = e;
      if (i < 2) await new Promise((r) => setTimeout(r, 80 * (i + 1)));
    }
  }
  throw lastErr instanceof Error ? lastErr : new Error(String(lastErr));
}

export function tabToBrief(t: chrome.tabs.Tab): TabBrief {
  const url = effectiveTabUrl(t);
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
    inChatKey: typeof t.id === "number" ? (tabOwners.get(t.id) ?? null) : null
  };
}

export async function listOpenTabs(): Promise<TabBrief[]> {
  await ensureTabStateHydrated();
  return (await chrome.tabs.query({}))
    .filter((t): t is chrome.tabs.Tab & { id: number } => typeof t.id === "number")
    .map(tabToBrief);
}

export async function openOrFocusFullTab(windowId?: number) {
  const url = chrome.runtime.getURL("panel.html?mode=fulltab");
  windowId ??= (await chrome.windows.getLastFocused()).id;
  const hit = (await chrome.tabs.query({ url, windowId }))[0];
  if (hit?.id !== undefined) {
    const tab = await chrome.tabs.update(hit.id, { active: true });
    if (tab?.windowId !== undefined) await chrome.windows.update(tab.windowId, { focused: true }).catch(() => {});
    return tab;
  }
  return chrome.tabs.create({ url, windowId, active: true });
}

chrome.tabs.onRemoved.addListener((id) => {
  let changed = tabOwners.delete(id) || workingTabs.delete(id) || lockedTabs.delete(id);
  userUnlockedTabs.delete(id);
  for (const [k, v] of sessionLastTab.entries()) {
    if (v === id) {
      sessionLastTab.delete(k);
      changed = true;
    }
  }
  if (changed) persistTabState();
});
