import type { CollectOptions, CollectResult } from "../content/collector";
import { redactText, redactUrl } from "../shared/redaction";
import { sendCdpCommand } from "./debugger-host";
import { ensureScriptInjected, executeScriptSafe, isRestrictedTabUrl } from "./tab-groups";

export interface ExtendedCollectOptions extends CollectOptions {
  offset?: number;
  maxChars?: number;
  sessionId?: string;
}

export function collectOptions(args: Record<string, unknown>): ExtendedCollectOptions {
  const scope = args.scope === undefined ? "page" : args.scope;
  if (scope !== "page" && scope !== "selection" && scope !== "element") throw new Error("scope 必须是 page、selection 或 element");
  const offset = typeof args.offset === "number" && Number.isFinite(args.offset) && args.offset > 0 ? Math.floor(args.offset) : 0;
  const maxChars = typeof args.maxChars === "number" && Number.isFinite(args.maxChars) && args.maxChars >= 200
    ? Math.min(48_000, Math.floor(args.maxChars))
    : undefined;
  const sessionId = typeof args.sessionId === "string" && args.sessionId.trim() ? args.sessionId.trim() : undefined;
  if (scope !== "element") {
    if (args.selector !== undefined) throw new Error('指定 selector 时请使用 scope="element"');
    return { scope, ...(offset > 0 ? { offset } : {}), ...(maxChars ? { maxChars } : {}), ...(sessionId ? { sessionId } : {}) };
  }
  if (typeof args.selector !== "string" || !args.selector.trim()) throw new Error("采集元素需要 CSS selector");
  return { scope, selector: args.selector.trim(), ...(offset > 0 ? { offset } : {}), ...(maxChars ? { maxChars } : {}), ...(sessionId ? { sessionId } : {}) };
}

async function collectFrameViaCdp(tabId: number, options: ExtendedCollectOptions) {
  const expr = `((scope, sel) => {
    if (scope === 'selection') {
      const s = (window.getSelection?.()?.toString() || '').trim();
      if (!s) return { error: 'collect: 当前子帧没有选中文本（scope="selection"）' };
      return { value: { title: document.title || location.hostname, url: location.href, content: s, devErrors: [] } };
    }
    const root = scope === 'element' ? document.querySelector(sel) : (document.querySelector('article,main,[role="main"]') || document.body || document.documentElement);
    if (!root) return { error: scope === 'element' ? ('collect: 子帧中未命中选择器 ' + sel) : 'collect: 子帧尚无 DOM 根节点' };
    const text = (root.innerText || root.textContent || '').replace(/\\n{3,}/g, '\\n\\n').trim();
    if (!text) return { error: 'collect: 子帧内容为空' };
    return { value: { title: document.title || location.hostname, url: location.href, content: text, devErrors: [] } };
  })(${JSON.stringify(options.scope ?? "page")}, ${JSON.stringify(options.selector ?? "")})`;
  const r = await sendCdpCommand<{ result?: { value?: { value?: { title: string; url: string; content: string; devErrors: string[] }; error?: string } } }>(
    tabId, "Runtime.evaluate", { expression: expr, returnByValue: true }, { sessionId: options.sessionId }
  );
  const payload = r?.result?.value;
  if (!payload?.value) throw new Error(payload?.error || "跨源子帧采集失败");
  return {
    title: payload.value.title,
    url: redactUrl(payload.value.url),
    content: redactText(payload.value.content),
    devErrors: payload.value.devErrors
  };
}

// The agent and explicit user actions use the same isolated-world collector. No panel is needed.
export async function collectTabMd(tabId: number, options?: ExtendedCollectOptions, authorizedUrl?: string) {
  if (options?.sessionId) {
    const raw = await collectFrameViaCdp(tabId, options);
    return applyPagination(raw, options);
  }
  const tab = await chrome.tabs.get(tabId);
  if (authorizedUrl && authorizedUrl !== tab.url) throw new Error("目标网页已切换，请重新采集");
  if (isRestrictedTabUrl(tab.url)) throw new Error("无法采集浏览器受保护页面");
  await ensureScriptInjected(tabId, ["content/collector.js"]);
  const coreOpts: CollectOptions | null = options ? { scope: options.scope, ...(options.selector ? { selector: options.selector } : {}) } : null;
  const [{ result } = {}] = await executeScriptSafe<{ value?: CollectResult; error?: string }>(tabId, {
    args: [coreOpts, tab.url],
    func: (spec: CollectOptions | null, expectedUrl: string) => {
      try {
        if (location.href !== expectedUrl) return { error: "目标网页已切换，请重新采集" };
        return { value: window.__fufucodeCollect?.(spec ?? undefined) };
      } catch (err) {
        return { error: err instanceof Error ? err.message : String(err) };
      }
    }
  });
  const col = result?.value;
  if (!col) throw new Error(result?.error || "页面提纯失败");
  const content = options?.scope === "selection" ? col.selection : options ? col.markdown : [
    col.devErrors.length ? "## 开发服务器报错\n" + col.devErrors.join("\n") : "",
    col.selection ? "## 选中文本\n" + col.selection : "",
    col.markdown ? "## 正文 Markdown\n" + col.markdown : ""
  ].filter(Boolean).join("\n\n");
  return applyPagination({ title: col.title, url: col.url, content, devErrors: col.devErrors }, options);
}

function applyPagination(
  data: { title: string; url: string; content: string; devErrors: string[] },
  options?: ExtendedCollectOptions
) {
  const offset = options?.offset ?? 0;
  const maxChars = options?.maxChars;
  if (offset <= 0 && !maxChars) return data;
  const totalChars = data.content.length;
  const end = maxChars ? offset + maxChars : totalChars;
  const sliced = data.content.slice(offset, end);
  const truncated = end < totalChars;
  return {
    ...data,
    content: sliced,
    totalChars,
    offset,
    truncated,
    ...(truncated ? { nextOffset: end } : {})
  };
}
