import { redactUrl } from "../shared/redaction";
import {
  decodeInlineSourceMap,
  extractSourceMappingUrl,
  lookupOriginalPosition,
  parseSourceMapV3,
  type MappedLocation,
  type ParsedSourceMap,
  type RawSourceMapV3
} from "../shared/sourcemap";
import { sendCdpCommand } from "./debugger-host";
import { clampCdpTimeoutMs, withTimeout } from "./tab-runtime";

/* -------------------------------------------------------------------------- *
 * 1. SourceMap cache & stack frame resolution (chrome-devtools-mcp parity)
 * -------------------------------------------------------------------------- */

const sourceMapCache = new Map<string, ParsedSourceMap | null>();
const MAX_SOURCEMAP_CACHE = 32;

function cacheSet(key: string, val: ParsedSourceMap | null) {
  if (sourceMapCache.size >= MAX_SOURCEMAP_CACHE) {
    const oldest = sourceMapCache.keys().next().value;
    if (oldest !== undefined) sourceMapCache.delete(oldest);
  }
  sourceMapCache.set(key, val);
}

async function fetchTextBounded(url: string, timeoutMs = 2_500, maxBytes = 4_000_000): Promise<string | null> {
  if (!/^https?:\/\//i.test(url)) return null;
  const ac = new AbortController();
  const timer = setTimeout(() => ac.abort(), timeoutMs);
  try {
    const res = await fetch(url, { signal: ac.signal, credentials: "omit" });
    if (!res.ok) return null;
    const lenHeader = Number(res.headers.get("content-length") || 0);
    if (lenHeader > maxBytes) return null;
    const text = await res.text();
    return text.length <= maxBytes ? text : null;
  } catch {
    return null;
  } finally {
    clearTimeout(timer);
  }
}

async function loadSourceMapForScript(scriptUrl: string): Promise<ParsedSourceMap | null> {
  if (!scriptUrl || !/^https?:\/\//i.test(scriptUrl)) return null;
  if (sourceMapCache.has(scriptUrl)) return sourceMapCache.get(scriptUrl) ?? null;

  let rawMap: RawSourceMapV3 | null = null;
  const jsText = await fetchTextBounded(scriptUrl, 2_000, 3_000_000);
  if (jsText) {
    const pragma = extractSourceMappingUrl(jsText);
    if (pragma) {
      if (pragma.startsWith("data:")) {
        rawMap = decodeInlineSourceMap(pragma);
      } else {
        try {
          const mapUrl = new URL(pragma, scriptUrl).href;
          const mapText = await fetchTextBounded(mapUrl, 2_500, 5_000_000);
          if (mapText) rawMap = JSON.parse(mapText) as RawSourceMapV3;
        } catch { /* ignore */ }
      }
    }
  }
  // Fallback: try <scriptUrl>.map when no inline pragma was present
  if (!rawMap && !scriptUrl.includes("?")) {
    const mapText = await fetchTextBounded(`${scriptUrl}.map`, 1_500, 5_000_000);
    if (mapText) {
      try { rawMap = JSON.parse(mapText) as RawSourceMapV3; } catch { /* ignore */ }
    }
  }
  const parsed = rawMap ? parseSourceMapV3(rawMap) : null;
  cacheSet(scriptUrl, parsed);
  return parsed;
}

export async function resolveSourceMapFrame(url?: string, line1?: number, col1?: number): Promise<MappedLocation | null> {
  if (!url || typeof line1 !== "number" || line1 <= 0) return null;
  const map = await loadSourceMapForScript(url);
  if (!map) return null;
  return lookupOriginalPosition(map, line1, typeof col1 === "number" && col1 > 0 ? col1 : 1);
}

/* -------------------------------------------------------------------------- *
 * 2. Performance Vitals & CDP Tracing (LCP / FCP / CLS / TTFB / Long Tasks)
 * -------------------------------------------------------------------------- */

interface ActiveTraceState {
  startedAt: number;
  events: Array<{ name?: string; cat?: string; ph?: string; dur?: number; ts?: number; args?: Record<string, unknown> }>;
  completeResolve?: () => void;
}

const activeTraces = new Map<number, ActiveTraceState>();
const MAX_TRACE_EVENTS = 80_000;

export function handleTracingCdpEvent(tabId: number, method: string, params: Record<string, unknown>) {
  const st = activeTraces.get(tabId);
  if (!st) return;
  if (method === "Tracing.dataCollected" && Array.isArray(params.value)) {
    for (const ev of params.value as ActiveTraceState["events"]) {
      if (st.events.length >= MAX_TRACE_EVENTS) break;
      st.events.push(ev);
    }
  } else if (method === "Tracing.tracingComplete") {
    st.completeResolve?.();
  }
}

export function clearTabInsightsState(tabId: number) {
  const tr = activeTraces.get(tabId);
  if (tr) {
    tr.completeResolve?.();
    activeTraces.delete(tabId);
  }
  heapChunkCollectors.delete(tabId);
}

export async function collectPerformanceVitals(tabId: number, timeoutMs?: number) {
  await sendCdpCommand(tabId, "Performance.enable", {}, { timeoutMs }).catch(() => {});
  const [cdpMetricsRes, pageVitalsRes] = await Promise.all([
    sendCdpCommand<{ metrics?: Array<{ name: string; value: number }> }>(tabId, "Performance.getMetrics", {}, { timeoutMs }).catch(() => ({ metrics: [] })),
    sendCdpCommand<{ result?: { value?: Record<string, unknown> } }>(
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
        returnByValue: true
      },
      { timeoutMs }
    )
  ]);

  const metricMap: Record<string, number> = {};
  const wanted = new Set(["JSHeapUsedSize", "JSHeapTotalSize", "Nodes", "Documents", "Frames", "JSEventListeners", "LayoutCount", "RecalcStyleCount", "ScriptDuration", "LayoutDuration", "TaskDuration"]);
  for (const m of cdpMetricsRes?.metrics ?? []) {
    if (wanted.has(m.name)) metricMap[m.name] = Math.round(m.value * 1000) / 1000;
  }
  const page = pageVitalsRes?.result?.value ?? {};
  if (typeof page.url === "string") page.url = redactUrl(page.url);
  if (Array.isArray(page.slowestResources)) {
    for (const r of page.slowestResources as Array<{ name?: string }>) {
      if (typeof r.name === "string") r.name = redactUrl(r.name);
    }
  }
  return { ok: true, tabId, cdpMetrics: metricMap, ...page };
}

export async function startPerformanceTrace(tabId: number, opts?: { reload?: boolean; categories?: string; timeoutMs?: number }) {
  if (activeTraces.has(tabId)) {
    throw new Error("当前标签页已有进行中的性能 Trace，请先调用 performance(op: 'stop_trace')。");
  }
  const categories = opts?.categories?.trim() || "devtools.timeline,disabled-by-default-devtools.timeline,loading,blink.user_timing,v8.execute";
  activeTraces.set(tabId, { startedAt: Date.now(), events: [] });
  try {
    await sendCdpCommand(tabId, "Tracing.start", {
      categories,
      transferMode: "ReportEvents",
      options: "sampling-frequency=10000"
    }, { timeoutMs: opts?.timeoutMs });
    if (opts?.reload === true) {
      await sendCdpCommand(tabId, "Page.reload", { ignoreCache: false }, { timeoutMs: opts?.timeoutMs });
    }
    return { ok: true, tabId, tracing: true, categories, reloaded: opts?.reload === true };
  } catch (err) {
    activeTraces.delete(tabId);
    throw err;
  }
}

export function summarizeTraceEvents(
  events: ActiveTraceState["events"],
  elapsedMs: number
) {
  let scriptingUs = 0;
  let layoutUs = 0;
  let paintUs = 0;
  let gcUs = 0;
  const longTasks: Array<{ name: string; durationMs: number; url?: string; functionName?: string }> = [];

  for (const ev of events) {
    if (ev.ph !== "X" || typeof ev.dur !== "number" || ev.dur <= 0) continue;
    const name = ev.name || "";
    if (name === "EvaluateScript" || name === "FunctionCall" || name === "v8.run" || name === "v8.callFunction") {
      scriptingUs += ev.dur;
    } else if (name === "Layout" || name === "UpdateLayoutTree" || name === "RecalculateStyles") {
      layoutUs += ev.dur;
    } else if (name === "Paint" || name === "CompositeLayers" || name === "RasterTask") {
      paintUs += ev.dur;
    } else if (name.includes("GC") || name === "MinorGC" || name === "MajorGC") {
      gcUs += ev.dur;
    }
    if (ev.dur >= 50_000 && (name === "RunTask" || name === "EvaluateScript" || name === "FunctionCall" || name === "Layout" || name === "MajorGC")) {
      const data = (ev.args?.data && typeof ev.args.data === "object" ? ev.args.data : {}) as Record<string, unknown>;
      longTasks.push({
        name,
        durationMs: Math.round(ev.dur / 100) / 10,
        ...(typeof data.url === "string" && data.url ? { url: redactUrl(data.url) } : {}),
        ...(typeof data.functionName === "string" && data.functionName ? { functionName: data.functionName } : {})
      });
    }
  }
  longTasks.sort((a, b) => b.durationMs - a.durationMs);
  return {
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

export async function stopPerformanceTrace(tabId: number, timeoutMs?: number) {
  const st = activeTraces.get(tabId);
  if (!st) throw new Error("当前标签页没有正在进行的性能 Trace，请先调用 performance(op: 'start_trace')。");
  const budget = clampCdpTimeoutMs(timeoutMs, 30_000);
  try {
    const done = new Promise<void>((resolve) => { st.completeResolve = resolve; });
    await sendCdpCommand(tabId, "Tracing.end", {}, { timeoutMs: budget });
    await withTimeout(done, budget, "Tracing.tracingComplete");
    const elapsedMs = Date.now() - st.startedAt;
    const summary = summarizeTraceEvents(st.events, elapsedMs);
    const vitals = await collectPerformanceVitals(tabId, 8_000).catch(() => null);
    return {
      ok: true,
      tabId,
      ...summary,
      ...(vitals ? { vitals: (vitals as Record<string, unknown>).vitals, cdpMetrics: (vitals as Record<string, unknown>).cdpMetrics } : {})
    };
  } finally {
    activeTraces.delete(tabId);
  }
}

/* -------------------------------------------------------------------------- *
 * 3. V8 Heap Snapshot Summary & Diff (Memory Leak Detection)
 * -------------------------------------------------------------------------- */

export interface HeapConstructorStat {
  name: string;
  count: number;
  selfSizeBytes: number;
}

export interface HeapSnapshotSummary {
  capturedAt: string;
  totalNodes: number;
  totalSelfSizeBytes: number;
  detachedDomCount: number;
  detachedDomBytes: number;
  constructors: Map<string, { count: number; selfSizeBytes: number }>;
  topConstructors: HeapConstructorStat[];
}

const heapChunkCollectors = new Map<number, { chunks: string[]; totalChars: number; truncated: boolean }>();
const heapBaselines = new Map<string, HeapSnapshotSummary>();
const MAX_HEAP_CHARS = 48_000_000;

export function handleHeapChunkCdpEvent(tabId: number, params: Record<string, unknown>) {
  const col = heapChunkCollectors.get(tabId);
  if (!col || col.truncated) return;
  const chunk = typeof params.chunk === "string" ? params.chunk : "";
  if (!chunk) return;
  if (col.totalChars + chunk.length > MAX_HEAP_CHARS) {
    col.truncated = true;
    return;
  }
  col.chunks.push(chunk);
  col.totalChars += chunk.length;
}

export function summarizeV8HeapSnapshot(rawJson: string, topN = 25): HeapSnapshotSummary {
  const parsed = JSON.parse(rawJson) as {
    snapshot?: { meta?: { node_fields?: string[]; node_types?: Array<string[] | string> } };
    nodes?: number[];
    strings?: string[];
  };
  const fields = parsed.snapshot?.meta?.node_fields ?? ["type", "name", "id", "self_size", "edge_count"];
  const nodeTypes = Array.isArray(parsed.snapshot?.meta?.node_types?.[0]) ? (parsed.snapshot!.meta!.node_types![0] as string[]) : [];
  const stride = fields.length || 5;
  const typeOff = fields.indexOf("type");
  const nameOff = fields.indexOf("name");
  const sizeOff = fields.indexOf("self_size");
  const nodes = parsed.nodes ?? [];
  const strings = parsed.strings ?? [];

  const constructors = new Map<string, { count: number; selfSizeBytes: number }>();
  let totalNodes = 0;
  let totalSelfSizeBytes = 0;
  let detachedDomCount = 0;
  let detachedDomBytes = 0;

  for (let i = 0; i + stride <= nodes.length; i += stride) {
    totalNodes++;
    const selfSize = sizeOff >= 0 ? (nodes[i + sizeOff] || 0) : 0;
    totalSelfSizeBytes += selfSize;
    const typeIdx = typeOff >= 0 ? nodes[i + typeOff] : -1;
    const typeName = typeIdx >= 0 ? (nodeTypes[typeIdx] || "unknown") : "unknown";
    const nameIdx = nameOff >= 0 ? nodes[i + nameOff] : -1;
    const rawName = nameIdx >= 0 && nameIdx < strings.length ? strings[nameIdx] : "";
    const label = rawName || `(${typeName})`;

    if (rawName.startsWith("Detached ")) {
      detachedDomCount++;
      detachedDomBytes += selfSize;
    }
    const cur = constructors.get(label);
    if (cur) {
      cur.count++;
      cur.selfSizeBytes += selfSize;
    } else {
      constructors.set(label, { count: 1, selfSizeBytes: selfSize });
    }
  }

  const topConstructors: HeapConstructorStat[] = [...constructors.entries()]
    .map(([name, stat]) => ({ name, count: stat.count, selfSizeBytes: stat.selfSizeBytes }))
    .sort((a, b) => b.selfSizeBytes - a.selfSizeBytes || b.count - a.count)
    .slice(0, Math.max(5, Math.min(80, topN)));

  return {
    capturedAt: new Date().toISOString(),
    totalNodes,
    totalSelfSizeBytes,
    detachedDomCount,
    detachedDomBytes,
    constructors,
    topConstructors
  };
}

export function diffHeapSummaries(before: HeapSnapshotSummary, after: HeapSnapshotSummary, topN = 20) {
  const deltas: Array<{ name: string; countDelta: number; bytesDelta: number; afterCount: number; afterBytes: number }> = [];
  for (const [name, cur] of after.constructors.entries()) {
    const prev = before.constructors.get(name);
    const countDelta = cur.count - (prev?.count ?? 0);
    const bytesDelta = cur.selfSizeBytes - (prev?.selfSizeBytes ?? 0);
    if (countDelta > 0 || bytesDelta > 0) {
      deltas.push({ name, countDelta, bytesDelta, afterCount: cur.count, afterBytes: cur.selfSizeBytes });
    }
  }
  deltas.sort((a, b) => b.bytesDelta - a.bytesDelta || b.countDelta - a.countDelta);
  return {
    baselineCapturedAt: before.capturedAt,
    currentCapturedAt: after.capturedAt,
    totalNodesDelta: after.totalNodes - before.totalNodes,
    totalSelfSizeBytesDelta: after.totalSelfSizeBytes - before.totalSelfSizeBytes,
    detachedDomCountDelta: after.detachedDomCount - before.detachedDomCount,
    detachedDomBytesDelta: after.detachedDomBytes - before.detachedDomBytes,
    topGrowth: deltas.slice(0, Math.max(5, Math.min(60, topN)))
  };
}

export async function runHeapAction(
  tabId: number,
  opts: { op?: string; label?: string; gc?: boolean; topN?: number; timeoutMs?: number }
) {
  const op = (opts.op || "snapshot").toLowerCase();
  const timeoutMs = clampCdpTimeoutMs(opts.timeoutMs, 35_000);
  await sendCdpCommand(tabId, "HeapProfiler.enable", {}, { timeoutMs });

  if (op === "gc") {
    await sendCdpCommand(tabId, "HeapProfiler.collectGarbage", {}, { timeoutMs });
    return { ok: true, tabId, gcTriggered: true };
  }
  if (opts.gc !== false) {
    await sendCdpCommand(tabId, "HeapProfiler.collectGarbage", {}, { timeoutMs }).catch(() => {});
  }

  const collector = { chunks: [] as string[], totalChars: 0, truncated: false };
  heapChunkCollectors.set(tabId, collector);
  try {
    await sendCdpCommand(tabId, "HeapProfiler.takeHeapSnapshot", { reportProgress: false, treatGlobalObjectsAsRoots: true }, { timeoutMs });
  } finally {
    heapChunkCollectors.delete(tabId);
  }
  if (collector.truncated || collector.chunks.length === 0) {
    throw new Error(collector.truncated
      ? "堆快照体量超过 48MB 安全上限，建议先调用 performance(op: 'vitals') 检查 JSHeapUsedSize 或精简测试页。"
      : "未收到 V8 堆快照数据块。");
  }

  const summary = summarizeV8HeapSnapshot(collector.chunks.join(""), opts.topN ?? 25);
  const key = `${tabId}:${opts.label?.trim() || "default"}`;
  const prev = heapBaselines.get(key);
  heapBaselines.set(key, summary);

  if (op === "diff") {
    if (!prev) {
      return {
        ok: true,
        tabId,
        baselineSaved: true,
        note: "首次采集已保存为基线快照；请执行疑似泄漏操作后再次调用 heap(op: 'diff') 对比增长。",
        totalNodes: summary.totalNodes,
        totalSelfSizeBytes: summary.totalSelfSizeBytes,
        detachedDomCount: summary.detachedDomCount,
        detachedDomBytes: summary.detachedDomBytes,
        topConstructors: summary.topConstructors
      };
    }
    return {
      ok: true,
      tabId,
      diff: diffHeapSummaries(prev, summary, opts.topN ?? 20),
      current: {
        totalNodes: summary.totalNodes,
        totalSelfSizeBytes: summary.totalSelfSizeBytes,
        detachedDomCount: summary.detachedDomCount,
        detachedDomBytes: summary.detachedDomBytes
      }
    };
  }

  return {
    ok: true,
    tabId,
    capturedAt: summary.capturedAt,
    totalNodes: summary.totalNodes,
    totalSelfSizeBytes: summary.totalSelfSizeBytes,
    detachedDomCount: summary.detachedDomCount,
    detachedDomBytes: summary.detachedDomBytes,
    topConstructors: summary.topConstructors
  };
}
