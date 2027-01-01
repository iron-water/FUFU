import { describe, expect, it } from "bun:test";
import {
  decodeInlineSourceMap,
  extractSourceMappingUrl,
  lookupOriginalPosition,
  parseSourceMapV3
} from "../src/shared/sourcemap";
import {
  diffHeapSummaries,
  summarizeTraceEvents,
  summarizeV8HeapSnapshot
} from "../src/background/devtools-insights";
import { isReadOnlyBrowserAction, resolveCommandTimeoutMs } from "../src/background/tab-runtime";

describe("S+A tier: SourceMap v3 decoder, Performance trace summary, Heap diff, and DOM diff/find", () => {
  it("decodes SourceMap v3 VLQ mappings and inline data URLs accurately", () => {
    // Mappings: line 1 col 0 -> source 0, line 11 (1-based 12), col 4 (1-based 5), name 0 ("onClick")
    // VLQ: 0='A', 0='A', +11=22='W', +4=8='I', 0='A' => "AAWIA"
    const rawMap = {
      version: 3,
      sources: ["src/components/App.tsx"],
      names: ["onClick"],
      mappings: "AAWIA"
    };
    const b64 = btoa(JSON.stringify(rawMap));
    const script = `function a(){throw new Error("boom")}\n//# sourceMappingURL=data:application/json;base64,${b64}\n`;
    const pragma = extractSourceMappingUrl(script);
    expect(pragma?.startsWith("data:application/json;base64,")).toBe(true);

    const decoded = decodeInlineSourceMap(pragma!);
    expect(decoded?.sources?.[0]).toBe("src/components/App.tsx");

    const parsed = parseSourceMapV3(decoded!);
    const loc = lookupOriginalPosition(parsed, 1, 1);
    expect(loc).toEqual({
      source: "src/components/App.tsx",
      line: 12,
      column: 5,
      name: "onClick"
    });
  });

  it("summarizes CDP Tracing events into breakdown and long tasks (>= 50ms)", () => {
    const summary = summarizeTraceEvents(
      [
        { ph: "X", name: "EvaluateScript", dur: 75_000, args: { data: { url: "https://app.test/main.js?token=abc" } } },
        { ph: "X", name: "Layout", dur: 60_000 },
        { ph: "X", name: "Paint", dur: 12_000 },
        { ph: "X", name: "MajorGC", dur: 55_000 },
        { ph: "X", name: "FunctionCall", dur: 10_000 }
      ],
      500
    );
    expect(summary.breakdownMs.scripting).toBe(85);
    expect(summary.breakdownMs.layout).toBe(60);
    expect(summary.breakdownMs.paint).toBe(12);
    expect(summary.breakdownMs.gc).toBe(55);
    expect(summary.longTaskCount).toBe(3);
    expect(summary.topLongTasks[0].name).toBe("EvaluateScript");
    expect(summary.topLongTasks[0].url).toContain("%5BREDACTED%5D");
  });

  it("summarizes and diffs V8 heap snapshots including Detached DOM growth", () => {
    const snap1 = JSON.stringify({
      snapshot: { meta: { node_fields: ["type", "name", "id", "self_size", "edge_count"], node_types: [["hidden", "object", "native"]] } },
      nodes: [
        1, 1, 1, 1000, 0, // CacheEntry
        2, 2, 2, 400, 0   // Detached HTMLDivElement
      ],
      strings: ["", "CacheEntry", "Detached HTMLDivElement"]
    });
    const snap2 = JSON.stringify({
      snapshot: { meta: { node_fields: ["type", "name", "id", "self_size", "edge_count"], node_types: [["hidden", "object", "native"]] } },
      nodes: [
        1, 1, 1, 1000, 0,
        1, 1, 2, 2500, 0,
        2, 2, 3, 400, 0,
        2, 2, 4, 800, 0
      ],
      strings: ["", "CacheEntry", "Detached HTMLDivElement"]
    });
    const s1 = summarizeV8HeapSnapshot(snap1);
    const s2 = summarizeV8HeapSnapshot(snap2);
    expect(s1.detachedDomCount).toBe(1);
    expect(s2.detachedDomCount).toBe(2);

    const delta = diffHeapSummaries(s1, s2);
    expect(delta.detachedDomCountDelta).toBe(1);
    expect(delta.detachedDomBytesDelta).toBe(800);
    expect(delta.topGrowth[0].name).toBe("CacheEntry");
    expect(delta.topGrowth[0].bytesDelta).toBe(2500);
  });

  it("supports ariaSnapshot incremental diff ([new]) and full-page findElements with fN refs", async () => {
    class FakeEl {
      tagName = "DIV";
      id = "";
      isContentEditable = false;
      textContent = "";
      shadowRoot = null;
      children: FakeEl[] = [];
      private attrs = new Map<string, string>();
      ownerDocument = { defaultView: null as unknown };
      get innerText() { return this.textContent; }
      get outerHTML() { return `<${this.tagName.toLowerCase()}>${this.textContent}</${this.tagName.toLowerCase()}>`; }
      closest() { return null; }
      getAttribute(k: string) { return this.attrs.get(k) ?? null; }
      setAttribute(k: string, v: string) { this.attrs.set(k, v); }
      hasAttribute(k: string) { return this.attrs.has(k); }
      getBoundingClientRect() { return { left: 10, top: 20, right: 130, bottom: 60, width: 120, height: 40 }; }
      scrollIntoView() {}
      focus() {}
    }
    const b1 = new FakeEl(); b1.tagName = "BUTTON"; b1.id = "save"; b1.textContent = "Save Changes";
    const b2 = new FakeEl(); b2.tagName = "BUTTON"; b2.id = "toast"; b2.textContent = "Saved Toast Action";
    const body = new FakeEl(); body.tagName = "BODY"; body.children = [b1];
    let allEls: FakeEl[] = [b1];

    delete (globalThis as any).window?.__fufucodeDomAgent;
    Object.assign(globalThis, {
      window: globalThis,
      location: { href: "https://app.example/editor" },
      innerWidth: 1280,
      innerHeight: 800,
      scrollX: 0,
      scrollY: 0,
      CSS: { escape: (s: string) => s },
      HTMLInputElement: class {},
      HTMLTextAreaElement: class {},
      Element: FakeEl,
      getComputedStyle: () => ({ visibility: "visible", display: "block" }),
      document: {
        activeElement: body,
        body,
        documentElement: body,
        querySelector: (s: string) => (s === "#save" ? b1 : s === "#toast" ? b2 : null),
        querySelectorAll: () => allEls
      }
    });

    await import("../src/content/dom-agent");
    const agent = (globalThis as any).window.__fufucodeDomAgent;

    const first = agent.ariaSnapshot({ diff: true });
    expect(first.diffReset).toBe("first_snapshot");
    expect(first.snapshot).toContain('button "Save Changes"');

    // Add a new button dynamically and run incremental diff
    body.children = [b1, b2];
    allEls = [b1, b2];
    const second = agent.ariaSnapshot({ diff: true });
    expect(second.diff).toBe(true);
    expect(second.addedCount).toBe(1);
    expect(second.unchangedCount).toBe(1);
    expect(second.snapshot).toContain('button "Saved Toast Action"');
    expect(second.snapshot).toContain("[new]");
    expect(second.snapshot).not.toContain('button "Save Changes"');

    // findElements issues f1 ref without clobbering ariaSnapshot e1 ref
    const found = agent.findElements({ query: "toast", role: "button" });
    expect(found.totalMatches).toBe(1);
    expect(found.matches[0].ref).toBe("f1");
    expect(agent.prepareTarget({ ref: "f1" }).found).toBe(true);
    expect(agent.prepareTarget({ ref: "e1" }).found).toBe(true);
  });

  it("classifies read-only flags and timeout budgets for S+A tier actions", () => {
    expect(isReadOnlyBrowserAction("find")).toBe(true);
    expect(isReadOnlyBrowserAction("performance", { op: "vitals" })).toBe(true);
    expect(isReadOnlyBrowserAction("performance", { op: "start_trace" })).toBe(false);
    expect(isReadOnlyBrowserAction("heap", { op: "diff" })).toBe(true);
    expect(isReadOnlyBrowserAction("heap", { op: "gc" })).toBe(false);
    expect(isReadOnlyBrowserAction("batch")).toBe(false);
    expect(isReadOnlyBrowserAction("lock")).toBe(false);
    expect(resolveCommandTimeoutMs("batch")).toBe(47_000);
    expect(resolveCommandTimeoutMs("heap")).toBe(47_000);
    expect(resolveCommandTimeoutMs("performance", { op: "stop_trace" })).toBe(47_000);
  });
});
