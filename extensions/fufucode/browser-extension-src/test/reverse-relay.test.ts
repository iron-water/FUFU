import { describe, expect, it } from "bun:test";
import { isReverseCapableHost, pickReverseHost, reverseHostKey } from "../src/background/reverse-host";
import {
  clampCdpTimeoutMs,
  effectiveTabUrl,
  isDebuggerConflictError,
  isPendingNavigationTab,
  isReadOnlyBrowserAction,
  isRestrictedTabUrl,
  pickPreferredActiveTab,
  resolveCommandTimeoutMs,
  resolveTabContext,
  withTimeout
} from "../src/background/tab-runtime";
import { requiresExtensionConfirmation } from "../src/shared/redaction";
import type { RelayHostEndpoint } from "../src/shared/protocol";

const makeHost = (patch: Partial<RelayHostEndpoint>): RelayHostEndpoint => ({
  id: "h1",
  hostType: "host",
  label: "Host",
  url: "http://127.0.0.1:54321",
  token: "tok-1",
  capabilities: ["remote", "reverse-browser"],
  ...patch
});

describe("reverse browser host selection", () => {
  it("never picks native:local even when selectedHostId points to native:local", () => {
    const nativeOnly = makeHost({ id: "native:local", hostType: "native", url: "native://sh.fufucode.browser", token: "" });
    const daemonHost = makeHost({ id: "host-100-54321", hostType: "host", url: "http://127.0.0.1:54321", token: "tok-a" });

    expect(isReverseCapableHost(nativeOnly)).toBe(false);
    expect(isReverseCapableHost(daemonHost)).toBe(true);
    expect(pickReverseHost([nativeOnly], "native:local")).toBeNull();
    expect(pickReverseHost([nativeOnly, daemonHost], "native:local")?.id).toBe("host-100-54321");
  });

  it("prefers FumoHost gateway over legacy app/fui/remote endpoints when no valid preference", () => {
    const remote = makeHost({ id: "remote:1", hostType: "remote", url: "http://10.0.0.2:54321", token: "r" });
    const app = makeHost({ id: "app:1", hostType: "app", url: "http://127.0.0.1:54322", token: "a" });
    const daemon = makeHost({ id: "host-200-54321", hostType: "host", url: "http://127.0.0.1:54321", token: "h" });

    expect(pickReverseHost([remote, app, daemon])?.id).toBe("host-200-54321");
    expect(pickReverseHost([remote, app, daemon], "remote:1")?.id).toBe("remote:1");
  });

  it("changes reverseHostKey when FumoHost rotates token or port on restart", () => {
    const oldHost = makeHost({ id: "host-1-54321", token: "tok-old" });
    const rotatedToken = makeHost({ id: "host-1-54321", token: "tok-new" });
    const rotatedPort = makeHost({ id: "host-1-54321", url: "http://127.0.0.1:54399", token: "tok-old" });

    expect(reverseHostKey(oldHost)).not.toBe(reverseHostKey(rotatedToken));
    expect(reverseHostKey(oldHost)).not.toBe(reverseHostKey(rotatedPort));
  });
});

describe("tab runtime resilience (omp-inspired)", () => {
  it("prefers awake non-restricted tabs across multiple windows over restricted or frozen tabs", () => {
    const restricted = { id: 1, url: "edge://newtab/", active: true, frozen: false, discarded: false };
    const edgeAddons = { id: 4, url: "https://microsoftedge.microsoft.com/addons/detail/foo", active: true, frozen: false, discarded: false };
    const edgeNtp = { id: 5, url: "https://ntp.msn.com/edge/ntp?locale=zh-CN", active: true, frozen: false, discarded: false };
    const frozenActive = { id: 2, url: "https://github.com/org/repo", active: true, frozen: true, discarded: false };
    const awakeActive = { id: 3, url: "https://www.zhihu.com/", active: true, frozen: false, discarded: false };

    expect(isRestrictedTabUrl(edgeAddons.url)).toBe(true);
    expect(isRestrictedTabUrl(edgeNtp.url)).toBe(true);
    expect(pickPreferredActiveTab(edgeAddons, [edgeAddons, awakeActive], [edgeAddons, awakeActive], isRestrictedTabUrl)?.id).toBe(3);
    expect(pickPreferredActiveTab(edgeNtp, [edgeNtp, awakeActive], [edgeNtp, awakeActive], isRestrictedTabUrl)?.id).toBe(3);
    expect(pickPreferredActiveTab(restricted, [restricted, frozenActive, awakeActive], [restricted, frozenActive, awakeActive], isRestrictedTabUrl)?.id).toBe(3);
    expect(pickPreferredActiveTab(restricted, [restricted, frozenActive], [restricted, frozenActive], isRestrictedTabUrl)?.id).toBe(2);
    expect(pickPreferredActiveTab(restricted, [restricted], [restricted], isRestrictedTabUrl)?.id).toBe(1);
  });

  it("follows the last page in the WEB window and never offers protected tabs as context", () => {
    const panel = { id: 10, windowId: 1, active: true, url: "chrome-extension://fixture/panel.html" };
    const first = { id: 11, windowId: 1, active: false, url: "https://first.test/", lastAccessed: 10 };
    const last = { ...first, id: 12, lastAccessed: 20 };
    const other = { ...last, windowId: 2, active: true, id: 13, lastAccessed: 30 };
    const raw = [panel, first, other, last, { ...panel, id: 14, url: "edge://newtab" }];
    const { target, pages } = resolveTabContext(panel, raw);
    expect(target?.id).toBe(12);
    expect(pages.map(t => t.id)).toEqual([11, 13, 12]);
    expect(resolveTabContext(other, raw).target?.id).toBe(13);
    expect(resolveTabContext(panel, [panel]).pages).toEqual([]);
    expect(panel.active).toBe(true);
    expect(last.active).toBe(false);
  });

  it("keeps follow mode in the panel window while allowing explicit pins from other windows", () => {
    const panel = { id: 21, windowId: 3, active: true, url: "chrome-extension://fixture/panel.html" };
    const local = { ...panel, id: 22, active: false, url: "https://local.test/", lastAccessed: 20 };
    const focused = { ...local, id: 23, windowId: 4, active: true, lastAccessed: 50 };
    const all = [panel, local, focused];
    expect(resolveTabContext(focused, all, 3).target?.id).toBe(22);
    expect(resolveTabContext(focused, all, 4).target?.id).toBe(23);
    expect(resolveTabContext(focused, all, 3).pages.map(page => page.id)).toEqual([22, 23]);
    expect(resolveTabContext(focused, [panel, focused], 3).target?.id).not.toBe(23);
    expect(resolveTabContext(focused, all, 5).target).toBeNull();
    expect(resolveTabContext(focused, all).target?.id).toBe(23);
  });

  it("classifies read-only inspection actions without mutating tab groups or overlays", () => {
    expect(isReadOnlyBrowserAction("state")).toBe(true);
    expect(isReadOnlyBrowserAction("collect", { scope: "selection" })).toBe(true);
    expect(isReadOnlyBrowserAction("inspect")).toBe(true);
    expect(isReadOnlyBrowserAction("aria_snapshot")).toBe(true);
    expect(isReadOnlyBrowserAction("cdp_targets")).toBe(true);
    expect(isReadOnlyBrowserAction("screenshot")).toBe(true);
    expect(isReadOnlyBrowserAction("network", { op: "list" })).toBe(true);
    expect(isReadOnlyBrowserAction("network", { op: "body" })).toBe(true);
    expect(isReadOnlyBrowserAction("network", { op: "intercept" })).toBe(false);
    expect(isReadOnlyBrowserAction("cookies", { op: "get" })).toBe(true);
    expect(isReadOnlyBrowserAction("cookies", { op: "set" })).toBe(false);
    expect(isReadOnlyBrowserAction("click")).toBe(false);
    expect(isReadOnlyBrowserAction("fill")).toBe(false);
    expect(isDebuggerConflictError(new Error("Another debugger is already attached"))).toBe(true);
    expect(isDebuggerConflictError(new Error("附加调试器失败：F12"))).toBe(true);
    expect(isDebuggerConflictError(new Error("network timeout"))).toBe(false);
    expect(requiresExtensionConfirmation({ action: "network", argumentsObj: { op: "intercept" } }).required).toBe(true);
    expect(requiresExtensionConfirmation({ action: "network", argumentsObj: { op: "body" } }).required).toBe(false);
  });

  it("enforces bounded command timeouts and rejects hung promises via withTimeout", async () => {
    expect(resolveCommandTimeoutMs("state")).toBe(22_000);
    expect(resolveCommandTimeoutMs("wait", { timeoutMs: 30_000 })).toBe(42_000);
    expect(resolveCommandTimeoutMs("wait", { timeoutMs: 999_999 })).toBe(75_000);
    expect(resolveCommandTimeoutMs("screenshot", { fullPage: true })).toBe(42_000);
    expect(resolveCommandTimeoutMs("screenshot", { timeoutMs: 35_000 })).toBe(47_000);
    expect(resolveCommandTimeoutMs("evaluate", { timeoutMs: 40_000 })).toBe(52_000);
    expect(resolveCommandTimeoutMs("cdp", { timeoutMs: 30_000 })).toBe(42_000);
    expect(clampCdpTimeoutMs(35_000)).toBe(35_000);
    expect(clampCdpTimeoutMs(120_000)).toBe(60_000);
    expect(clampCdpTimeoutMs(undefined, 15_000)).toBe(15_000);

    await expect(withTimeout(new Promise(() => {}), 30, "hung-op")).rejects.toThrow(/超时/);
    await expect(withTimeout(Promise.resolve("ok"), 1000, "fast-op")).resolves.toBe("ok");
  });

  it("distinguishes pending navigation tabs from restricted browser tabs and classifies confirmation sources", () => {
    const loadingHttp = { id: 9, url: "", pendingUrl: "https://www.spaceship.com/zh/domain-search/?tab=pricing" };
    const loadingEdge = { id: 10, url: "", pendingUrl: "edge://extensions/" };
    const committed = { id: 11, url: "https://github.com/", pendingUrl: undefined };

    expect(effectiveTabUrl(loadingHttp)).toBe("https://www.spaceship.com/zh/domain-search/?tab=pricing");
    expect(isPendingNavigationTab(loadingHttp)).toBe(true);
    expect(isPendingNavigationTab(loadingEdge)).toBe(false);
    expect(isPendingNavigationTab(committed)).toBe(false);

    expect(requiresExtensionConfirmation({ action: "evaluate", url: "https://example.com" }).source).toBe("action");
    expect(requiresExtensionConfirmation({ action: "evaluate", url: "https://pay.alipay.com/checkout" }).source).toBe("domain");
    expect(requiresExtensionConfirmation({ action: "click", url: "https://example.com", targetText: "确认付款" }).source).toBe("target");
  });
});
