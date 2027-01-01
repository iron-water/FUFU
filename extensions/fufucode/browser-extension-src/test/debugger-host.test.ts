import { expect, it } from "bun:test";
import {
  addNetworkInterceptRule,
  adoptOrphanDebuggers,
  clearNetworkInterceptRules,
  detachDebugger,
  getNetworkResponseBody,
  initDebuggerListeners,
  isDebuggerAttached,
  sendCdpCommand,
  waitForNetworkResponse
} from "../src/background/debugger-host";

it("adopts only debugging sessions still owned by this extension after a worker restart", async () => {
  const old = globalThis.chrome;
  const calls: string[] = [];
  const mock = {
    debugger: {
      getTargets: async () => [{ tabId: 41, attached: true }, { tabId: 42, attached: true }, { tabId: 43, attached: false }],
      sendCommand: async ({ tabId }: { tabId: number }, method: string) => {
        calls.push(`${tabId}:${method}`);
        if (tabId === 41) throw new Error("Debugger is not attached to the tab");
      },
      detach: async () => {}
    }
  };
  globalThis.chrome = mock as unknown as typeof chrome;
  try {
    expect(await adoptOrphanDebuggers()).toEqual([42]);
    expect(isDebuggerAttached(41)).toBe(false);
    expect(isDebuggerAttached(42)).toBe(true);
    expect(calls.filter(c => !c.startsWith("42:"))).toEqual(["41:Target.getTargetInfo"]);
    expect(calls).toContain("42:Runtime.enable");
  } finally {
    await detachDebugger(42);
    globalThis.chrome = old;
  }
});

it("honors custom timeoutMs on sendCdpCommand instead of failing with hardcoded timeout", async () => {
  const old = globalThis.chrome;
  const mock = {
    debugger: {
      attach: async () => {},
      sendCommand: async (_target: unknown, method: string) => {
        if (method === "Page.captureScreenshot") {
          return await new Promise((resolve) => setTimeout(() => resolve({ data: "ok-shot" }), 120));
        }
        return {};
      },
      detach: async () => {}
    }
  };
  globalThis.chrome = mock as unknown as typeof chrome;
  try {
    const res = await sendCdpCommand<{ data: string }>(77, "Page.captureScreenshot", {}, { timeoutMs: 2_000 });
    expect(res.data).toBe("ok-shot");
  } finally {
    await detachDebugger(77);
    globalThis.chrome = old;
  }
});

it("supports network response body read (redacted), Fetch intercept fulfill, and waitForNetworkResponse", async () => {
  const old = globalThis.chrome;
  const listeners: Array<(src: { tabId?: number }, method: string, params: unknown) => void> = [];
  const emit = (src: { tabId?: number }, method: string, params: unknown) => {
    for (const fn of listeners) fn(src, method, params);
  };
  const sent: Array<{ method: string; params: any }> = [];
  const mock = {
    tabs: { onRemoved: { addListener: () => {} } },
    debugger: {
      attach: async () => {},
      detach: async () => {},
      onDetach: { addListener: () => {} },
      onEvent: { addListener: (cb: (src: { tabId?: number }, method: string, params: unknown) => void) => { listeners.push(cb); } },
      sendCommand: async (_target: unknown, method: string, params: any) => {
        sent.push({ method, params });
        if (method === "Network.getResponseBody") {
          return { body: '{"ok":true,"token":"secret-abc"}', base64Encoded: false };
        }
        return {};
      }
    }
  };
  globalThis.chrome = mock as unknown as typeof chrome;
  initDebuggerListeners();
  try {
    await addNetworkInterceptRule(88, {
      urlPattern: "*api/mock*",
      mode: "fulfill",
      status: 201,
      body: '{"mocked":true}',
      contentType: "application/json"
    });
    expect(sent.some((s) => s.method === "Fetch.enable")).toBe(true);

    emit({ tabId: 88 }, "Fetch.requestPaused", {
      requestId: "fp-1",
      request: { url: "https://app.test/api/mock?x=1", method: "GET", headers: {} }
    });
    await new Promise((r) => setTimeout(r, 20));
    const fulfill = sent.find((s) => s.method === "Fetch.fulfillRequest");
    expect(Boolean(fulfill)).toBe(true);
    expect(fulfill?.params.responseCode).toBe(201);

    const waitP = waitForNetworkResponse(88, { url: "/api/items", status: 200, timeoutMs: 2_000 });
    await new Promise((r) => setTimeout(r, 15));
    emit({ tabId: 88 }, "Network.requestWillBeSent", {
      requestId: "req-1",
      request: { url: "https://app.test/api/items", method: "POST", postData: '{"password":"p1"}' }
    });
    emit({ tabId: 88 }, "Network.responseReceived", {
      requestId: "req-1",
      response: { url: "https://app.test/api/items", status: 200, statusText: "OK", mimeType: "application/json", headers: { "x-req": "1" } }
    });
    emit({ tabId: 88 }, "Network.loadingFinished", { requestId: "req-1" });
    const waited = await waitP;
    expect(waited.requestId).toBe("req-1");
    expect(waited.postDataPreview).toContain("[REDACTED]");

    const bodyRes = await getNetworkResponseBody(88, "req-1");
    expect(bodyRes.body).toContain("[REDACTED]");
    expect(bodyRes.body).not.toContain("secret-abc");
    expect(bodyRes.status).toBe(200);

    await clearNetworkInterceptRules(88);
    expect(sent.some((s) => s.method === "Fetch.disable")).toBe(true);
  } finally {
    await detachDebugger(88);
    globalThis.chrome = old;
  }
});
