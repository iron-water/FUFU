import { redactText, redactUrl } from "../shared/redaction";

export interface TargetPeek {
  found: boolean;
  selector?: string;
  tagName?: string;
  type?: string;
  role?: string | null;
  text?: string;
  isSubmitLike?: boolean;
}

export interface PreparedTarget extends TargetPeek {
  x?: number;
  y?: number;
  width?: number;
  height?: number;
  disabled?: boolean;
  readOnly?: boolean;
  isContentEditable?: boolean;
  valueLength?: number;
}

declare global {
  interface Window {
    __fufucodeDomAgent?: {
      getState(): unknown;
      peekTarget(args: Record<string, unknown>): TargetPeek;
      prepareTarget(args: Record<string, unknown>): PreparedTarget;
      ariaSnapshot(args?: Record<string, unknown>): {
        url: string;
        title: string;
        viewport: { width: number; height: number; scrollX: number; scrollY: number };
        snapshot: string;
        hrefs: Record<string, string>;
        refCount: number;
        diff?: boolean;
        diffReset?: string;
        addedCount?: number;
        removedCount?: number;
        unchangedCount?: number;
        removed?: string[];
      };
      findElements(args?: Record<string, unknown>): {
        url: string;
        title: string;
        totalMatches: number;
        matches: Array<{
          ref: string;
          tag: string;
          role: string | null;
          text: string;
          selector?: string;
          visible: boolean;
          inViewport: boolean;
          rect: { x: number; y: number; width: number; height: number };
          href?: string;
          value?: string;
        }>;
      };
      waitCondition(args: Record<string, unknown>): Promise<unknown>;
      performAction(a: string, args: Record<string, unknown>): Promise<unknown>;
    };
  }
}

(() => {
  if (window.__fufucodeDomAgent) return;
  const refs = new Map<number, Element>();
  const ariaRefs = new Map<string, Element>();
  let lastAriaUrl = "";
  let lastAriaSigs = new Set<string>();
  const Q = 'a[href],button,input,select,textarea,[role="button"],[role="link"],[role="menuitem"],[role="tab"],[contenteditable="true"]';

  function collectRoots(root: Document | ShadowRoot, out: (Document | ShadowRoot)[] = []) {
    out.push(root);
    const els = root.querySelectorAll?.("*") ?? [];
    for (let i = 0; i < els.length && out.length < 64; i++) {
      const el = els[i];
      if (el.tagName === "FUFUCODE-RELAY-OVERLAY") continue;
      if (el.shadowRoot) collectRoots(el.shadowRoot, out);
      if (el.tagName === "IFRAME") {
        try {
          const doc = (el as HTMLIFrameElement).contentDocument;
          if (doc) collectRoots(doc, out);
        } catch { /* cross-origin iframe */ }
      }
    }
    return out;
  }

  function deepQuerySelectorAll(selector: string): Element[] {
    const out: Element[] = [];
    for (const r of collectRoots(document)) {
      try { out.push(...Array.from(r.querySelectorAll(selector))); } catch { /* ignore */ }
    }
    return out;
  }

  function deepQuerySelector(selector: string): Element | null {
    for (const r of collectRoots(document)) {
      try { const hit = r.querySelector(selector); if (hit) return hit; } catch { /* ignore */ }
    }
    return null;
  }

  function queryByXPath(expr: string): Element | null {
    if (typeof document.evaluate !== "function") return null;
    try {
      const res = document.evaluate(expr, document, null, 9 /* FIRST_ORDERED_NODE_TYPE */, null);
      return res.singleNodeValue instanceof Element ? res.singleNodeValue : null;
    } catch {
      return null;
    }
  }

  function normalizeText(raw: string | null | undefined): string {
    return (raw || "").replace(/\s+/g, " ").trim();
  }

  function isElementVisible(el: Element): boolean {
    const r = el.getBoundingClientRect();
    if (r.width <= 0 || r.height <= 0) return false;
    const cs = getComputedStyle(el);
    return cs.display !== "none" && cs.visibility !== "hidden";
  }

  function queryByText(rawNeedle: string): Element | null {
    const trimmed = rawNeedle.trim();
    const quoted = /^["'](.*)["']$/.exec(trimmed);
    const exact = quoted !== null;
    const needle = (quoted ? quoted[1] : trimmed).toLowerCase();
    if (!needle) return null;

    let fallback: Element | null = null;
    for (const el of deepQuerySelectorAll("button,a,input,select,textarea,[role],label,summary,h1,h2,h3,h4,p,span,div,li,td,th")) {
      const txt = normalizeText(
        el.getAttribute("aria-label") || (el as HTMLElement).innerText || el.textContent || (el as HTMLInputElement).value
      ).toLowerCase();
      if (!txt) continue;
      const hit = exact ? txt === needle : txt.includes(needle);
      if (!hit) continue;
      if (isElementVisible(el)) return el;
      fallback ??= el;
    }
    return fallback;
  }

  function queryByAria(spec: string): Element | null {
    const roleMatch = /^([a-z]+)\[name=["'](.+)["']\]$/i.exec(spec.trim());
    const wantRole = roleMatch?.[1]?.toLowerCase();
    const needle = (roleMatch ? roleMatch[2] : spec.trim()).toLowerCase();
    for (const el of deepQuerySelectorAll("*")) {
      const role = inferRole(el);
      if (wantRole && role !== wantRole) continue;
      const name = accessibleNameOf(el).toLowerCase();
      if (name && (name === needle || name.includes(needle))) return el;
    }
    return null;
  }

  function queryUnifiedSelector(selector: string): Element | null {
    const trimmed = selector.trim();
    const ariaRef = /^(?:(?:aria-ref=|aria-ref\/|ariaref\/)\s*|@?)([ef]\d+)$/i.exec(trimmed);
    if (ariaRef) return ariaRefs.get(ariaRef[1].toLowerCase()) ?? null;
    if (/^\d+$/.test(trimmed)) return refs.get(Number(trimmed)) ?? null;
    if (trimmed.startsWith("xpath/")) return queryByXPath(trimmed.slice(6));
    if (trimmed.startsWith("text/")) return queryByText(trimmed.slice(5));
    if (trimmed.startsWith("aria/")) return queryByAria(trimmed.slice(5));
    if (trimmed.startsWith("pierce/")) return deepQuerySelector(trimmed.slice(7));
    return deepQuerySelector(trimmed);
  }

  function deepElementFromPoint(x: number, y: number): Element | null {
    let doc: Document | ShadowRoot = document;
    let curX = x, curY = y;
    for (let d = 0; d < 8; d++) {
      let el: Element | null = doc.elementFromPoint(curX, curY);
      if (!el || el.tagName === "FUFUCODE-RELAY-OVERLAY") return null;
      if (el.shadowRoot) {
        const inner = el.shadowRoot.elementFromPoint(curX, curY);
        if (inner && inner !== el) { doc = el.shadowRoot; el = inner; continue; }
      }
      if (el.tagName === "IFRAME") {
        try {
          const idoc: Document | null = (el as HTMLIFrameElement).contentDocument;
          if (idoc) {
            const ir = el.getBoundingClientRect();
            curX -= ir.left; curY -= ir.top; doc = idoc; continue;
          }
        } catch { /* cross-origin */ }
      }
      return el;
    }
    return null;
  }

  function accessibleNameOf(el: Element): string {
    const inp = el as HTMLInputElement;
    return redactText(normalizeText(
      el.getAttribute("aria-label") ||
      el.getAttribute("alt") ||
      el.getAttribute("title") ||
      el.getAttribute("placeholder") ||
      (el.tagName === "INPUT" && /submit|button|reset/i.test(inp.type) ? inp.value : "") ||
      (el as HTMLElement).innerText ||
      el.textContent
    ).slice(0, 120));
  }

  function inferRole(el: Element): string | null {
    const explicit = el.getAttribute("role");
    if (explicit) return explicit.toLowerCase();
    const tag = el.tagName;
    if (tag === "A" && el.hasAttribute("href")) return "link";
    if (tag === "BUTTON" || tag === "SUMMARY") return "button";
    if (tag === "SELECT") return "combobox";
    if (tag === "TEXTAREA") return "textbox";
    if (tag === "IMG") return "img";
    if (tag === "NAV") return "navigation";
    if (tag === "MAIN") return "main";
    if (tag === "HEADER") return "banner";
    if (tag === "FOOTER") return "contentinfo";
    if (tag === "FORM") return "form";
    if (tag === "DIALOG") return "dialog";
    if (/^H[1-6]$/.test(tag)) return "heading";
    if (tag === "UL" || tag === "OL") return "list";
    if (tag === "LI") return "listitem";
    if (tag === "TABLE") return "table";
    if (tag === "TR") return "row";
    if (tag === "INPUT") {
      const t = ((el as HTMLInputElement).type || "text").toLowerCase();
      if (t === "checkbox") return "checkbox";
      if (t === "radio") return "radio";
      if (t === "submit" || t === "button" || t === "reset" || t === "image") return "button";
      if (t === "range") return "slider";
      if (t === "search") return "searchbox";
      return "textbox";
    }
    if ((el as HTMLElement).isContentEditable) return "textbox";
    return null;
  }

  function describeElement(el: Element) {
    const inp = el as HTMLInputElement;
    const text = redactText((el.getAttribute("aria-label") || (el as HTMLElement).innerText || el.textContent || inp.value || "").trim().replace(/\s+/g, " ").slice(0, 100));
    const type = el.tagName === "INPUT" || el.tagName === "BUTTON" ? inp.type || undefined : undefined;
    return {
      tagName: el.tagName.toLowerCase(),
      type,
      role: inferRole(el),
      text,
      selector: el.id ? `#${CSS.escape(el.id)}` : undefined,
      isSubmitLike: (el.tagName === "BUTTON" && (inp.type === "submit" || Boolean(el.closest("form")))) ||
        (el.tagName === "INPUT" && inp.type === "submit")
    };
  }

  function collectState() {
    refs.clear();
    const elements: unknown[] = [];
    for (const el of deepQuerySelectorAll(Q)) {
      if (elements.length >= 140) break;
      const r = el.getBoundingClientRect(), cs = getComputedStyle(el);
      if (r.width <= 1 || r.height <= 1 || r.bottom < -120 || r.top > innerHeight + 120 || cs.visibility === "hidden" || cs.display === "none") continue;
      const ref = elements.length + 1; refs.set(ref, el);
      ariaRefs.set(`e${ref}`, el);
      const inp = el as HTMLInputElement;
      const desc = describeElement(el);
      elements.push({
        ref, ariaRef: `e${ref}`, tag: desc.tagName, type: desc.type, role: desc.role,
        placeholder: el.getAttribute("placeholder") || undefined,
        name: el.getAttribute("name") || undefined,
        selector: desc.selector, text: desc.text,
        rect: { x: Math.round(r.left), y: Math.round(r.top), width: Math.round(r.width), height: Math.round(r.height) },
        isSubmitLike: desc.isSubmitLike,
        value: el.tagName === "SELECT" || el.tagName === "TEXTAREA" || (el.tagName === "INPUT" && !/password|hidden/i.test(inp.type))
          ? redactText(String(inp.value ?? "").slice(0, 100)) : undefined
      });
    }
    return {
      url: redactUrl(location.href), title: document.title,
      viewport: { width: innerWidth, height: innerHeight, scrollX, scrollY },
      interactiveCount: elements.length, elements, textPreview: redactText((document.body?.innerText || "").slice(0, 4000))
    };
  }

  function ariaSnapshot(a: Record<string, unknown> = {}) {
    for (const key of [...ariaRefs.keys()]) {
      if (key.startsWith("e")) ariaRefs.delete(key);
    }
    const rootSel = typeof a.selector === "string" && a.selector ? a.selector : null;
    const root = (rootSel ? queryUnifiedSelector(rootSel) : null) || document.body || document.documentElement;
    if (rootSel && !root) throw new Error(`aria_snapshot: 未找到根选择器 ${rootSel}`);
    const maxDepth = Math.min(18, Math.max(2, Number(a.maxDepth ?? a.depth) || 12));
    const lines: string[] = [];
    const entrySigs: Array<{ sig: string; line: string }> = [];
    const hrefs: Record<string, string> = {};
    let idx = 0;

    const interactiveRoles = new Set(["button", "link", "textbox", "searchbox", "checkbox", "radio", "combobox", "slider", "menuitem", "tab", "switch"]);
    const structuralRoles = new Set(["navigation", "main", "banner", "contentinfo", "form", "dialog", "heading", "list", "listitem", "table", "row", "region", "img"]);
    const interactiveOnly = a.interactiveOnly === true || a.interactive === true;

    const walk = (el: Element, depth: number) => {
      if (depth > maxDepth || lines.length >= 260) return;
      if (el.tagName === "FUFUCODE-RELAY-OVERLAY" || el.tagName === "SCRIPT" || el.tagName === "STYLE" || el.tagName === "NOSCRIPT") return;
      if (!isElementVisible(el)) return;

      const role = inferRole(el);
      const keep = role !== null && (interactiveOnly ? interactiveRoles.has(role) : (interactiveRoles.has(role) || structuralRoles.has(role)));
      let nextDepth = depth;
      if (keep && role) {
        const refId = `e${++idx}`;
        ariaRefs.set(refId, el);
        const name = accessibleNameOf(el).slice(0, 90);
        const inp = el as HTMLInputElement;
        const attrs: string[] = [`ref=${refId}`];
        const sigAttrs: string[] = [];
        if (role === "heading" && /^H([1-6])$/.test(el.tagName)) { attrs.push(`level=${el.tagName[1]}`); sigAttrs.push(`l${el.tagName[1]}`); }
        if (inp.disabled || el.getAttribute("aria-disabled") === "true") { attrs.push("disabled"); sigAttrs.push("disabled"); }
        if (typeof inp.checked === "boolean" && (role === "checkbox" || role === "radio")) {
          const chk = inp.checked ? "checked" : "unchecked";
          attrs.push(chk); sigAttrs.push(chk);
        }
        const expanded = el.getAttribute("aria-expanded");
        if (expanded === "true" || expanded === "false") { attrs.push(`expanded=${expanded}`); sigAttrs.push(`exp=${expanded}`); }
        if (el.tagName === "A" && (el as HTMLAnchorElement).href) hrefs[refId] = redactUrl((el as HTMLAnchorElement).href);
        const val = (el.tagName === "INPUT" && !/password|hidden|submit|button|checkbox|radio/i.test(inp.type)) || el.tagName === "TEXTAREA" || el.tagName === "SELECT"
          ? redactText(String(inp.value ?? "").slice(0, 80)) : "";
        const valPart = val ? `: ${JSON.stringify(val)}` : "";
        const namePart = name ? ` ${JSON.stringify(name)}` : "";
        const sig = `${role}|${name}|${sigAttrs.join(",")}|${val}`;
        const line = `${"  ".repeat(depth)}- ${role}${namePart} [${attrs.join(", ")}]${valPart}`;
        lines.push(line);
        entrySigs.push({ sig, line });
        nextDepth = depth + 1;
      }

      if (el.shadowRoot) {
        for (const ch of Array.from(el.shadowRoot.children)) walk(ch, nextDepth);
      }
      if (el.tagName === "IFRAME") {
        try {
          const doc = (el as HTMLIFrameElement).contentDocument;
          if (doc?.body) walk(doc.body, nextDepth);
        } catch { /* cross-origin iframe handled via CDP OOPIF */ }
      }
      for (const ch of Array.from(el.children)) walk(ch, nextDepth);
    };

    if (root) walk(root, 0);

    const curSigs = new Set(entrySigs.map((e) => e.sig));
    const wantDiff = a.diff === true;
    const markNew = a.markNew === true || wantDiff;
    const sameUrl = lastAriaUrl === location.href && lastAriaSigs.size > 0;

    let outSnapshot = lines.join("\n");
    let diffMeta: Record<string, unknown> = {};
    if (sameUrl && markNew) {
      const addedLines: string[] = [];
      let unchangedCount = 0;
      const markedLines = entrySigs.map((e) => {
        if (!lastAriaSigs.has(e.sig)) {
          const tagged = `${e.line} [new]`;
          addedLines.push(tagged);
          return tagged;
        }
        unchangedCount++;
        return e.line;
      });
      const removed = [...lastAriaSigs].filter((s) => !curSigs.has(s)).slice(0, 40);
      outSnapshot = wantDiff ? addedLines.join("\n") : markedLines.join("\n");
      diffMeta = {
        diff: wantDiff,
        addedCount: addedLines.length,
        removedCount: removed.length,
        unchangedCount,
        ...(removed.length ? { removed } : {})
      };
    } else if (wantDiff) {
      diffMeta = { diff: false, diffReset: lastAriaSigs.size === 0 ? "first_snapshot" : "url_changed" };
    }

    lastAriaUrl = location.href;
    lastAriaSigs = curSigs;

    return {
      url: redactUrl(location.href),
      title: document.title,
      viewport: { width: innerWidth, height: innerHeight, scrollX, scrollY },
      snapshot: outSnapshot,
      hrefs,
      refCount: idx,
      ...diffMeta
    };
  }

  function findElements(a: Record<string, unknown> = {}) {
    for (const key of [...ariaRefs.keys()]) {
      if (key.startsWith("f")) ariaRefs.delete(key);
    }
    const rawQuery = typeof a.query === "string" ? a.query : (typeof a.text === "string" ? a.text : "");
    const needle = rawQuery.trim().toLowerCase();
    const wantRole = typeof a.role === "string" && a.role.trim() ? a.role.trim().toLowerCase() : null;
    const wantTag = typeof a.tag === "string" && a.tag.trim() ? a.tag.trim().toLowerCase() : null;
    const cssSel = typeof a.selector === "string" && a.selector.trim() ? a.selector.trim() : null;
    const visibleOnly = a.visibleOnly !== false;
    const limit = Math.min(100, Math.max(1, Number(a.limit) || 30));

    const pool = cssSel
      ? deepQuerySelectorAll(cssSel)
      : deepQuerySelectorAll("a[href],button,input,select,textarea,[role],label,summary,h1,h2,h3,h4,h5,h6,li,td,th,span,div,p");

    const matches: Array<{
      ref: string;
      tag: string;
      role: string | null;
      text: string;
      selector?: string;
      visible: boolean;
      inViewport: boolean;
      rect: { x: number; y: number; width: number; height: number };
      href?: string;
      value?: string;
    }> = [];
    let totalMatches = 0;
    const seen = new Set<Element>();

    for (const el of pool) {
      if (seen.has(el) || el.tagName === "FUFUCODE-RELAY-OVERLAY") continue;
      seen.add(el);
      const visible = isElementVisible(el);
      if (visibleOnly && !visible) continue;
      const role = inferRole(el);
      if (wantRole && role !== wantRole) continue;
      if (wantTag && el.tagName.toLowerCase() !== wantTag) continue;
      const name = accessibleNameOf(el);
      if (needle) {
        const hay = `${name} ${el.getAttribute("placeholder") || ""} ${el.getAttribute("name") || ""} ${el.id || ""}`.toLowerCase();
        if (!hay.includes(needle)) continue;
      }
      totalMatches++;
      if (matches.length >= limit) continue;
      const refId = `f${matches.length + 1}`;
      ariaRefs.set(refId, el);
      const r = el.getBoundingClientRect();
      const inp = el as HTMLInputElement;
      const desc = describeElement(el);
      matches.push({
        ref: refId,
        tag: desc.tagName,
        role,
        text: name,
        selector: desc.selector,
        visible,
        inViewport: r.bottom >= 0 && r.top <= innerHeight && r.right >= 0 && r.left <= innerWidth,
        rect: { x: Math.round(r.left), y: Math.round(r.top), width: Math.round(r.width), height: Math.round(r.height) },
        ...(el.tagName === "A" && (el as HTMLAnchorElement).href ? { href: redactUrl((el as HTMLAnchorElement).href) } : {}),
        ...(el.tagName === "INPUT" && !/password|hidden/i.test(inp.type) && inp.value ? { value: redactText(String(inp.value).slice(0, 80)) } : {})
      });
    }
    return { url: redactUrl(location.href), title: document.title, totalMatches, matches };
  }

  const centerOf = (el: Element) => {
    const r = el.getBoundingClientRect();
    let dx = 0, dy = 0;
    let win: Window | null = el.ownerDocument.defaultView;
    while (win && win !== window && win.frameElement) {
      const fr = win.frameElement.getBoundingClientRect();
      dx += fr.left; dy += fr.top;
      win = win.parent;
    }
    return { x: dx + r.left + r.width / 2, y: dy + r.top + r.height / 2, width: r.width, height: r.height };
  };

  const resolve = (a: Record<string, unknown>): Element | null => {
    if (typeof a.ref === "number") return refs.get(a.ref) ?? ariaRefs.get(`e${a.ref}`) ?? null;
    if (typeof a.ref === "string") return queryUnifiedSelector(a.ref);
    if (typeof a.selector === "string" && a.selector) return queryUnifiedSelector(a.selector);
    if (typeof a.x === "number" && typeof a.y === "number") return deepElementFromPoint(a.x, a.y);
    return null;
  };

  function peekTarget(a: Record<string, unknown>): TargetPeek {
    const el = resolve(a);
    if (!el) return { found: false };
    return { found: true, ...describeElement(el) };
  }

  function prepareTarget(a: Record<string, unknown>): PreparedTarget {
    const el = resolve(a);
    if (!el) return { found: false };
    el.scrollIntoView?.({ block: "center", inline: "center", behavior: "instant" as ScrollBehavior });
    const pt = centerOf(el);
    const desc = describeElement(el);
    const inp = el as HTMLInputElement;
    if (a.focus === true) {
      (el as HTMLElement).focus?.();
      if (a.selectAll === true) {
        if ((el as HTMLElement).isContentEditable) {
          const range = document.createRange();
          range.selectNodeContents(el);
          const sel = getSelection();
          sel?.removeAllRanges();
          sel?.addRange(range);
        } else if (typeof inp.select === "function") {
          inp.select();
        }
      } else if (a.collapseEnd === true) {
        if ((el as HTMLElement).isContentEditable) {
          const range = document.createRange();
          range.selectNodeContents(el);
          range.collapse(false);
          const sel = getSelection();
          sel?.removeAllRanges();
          sel?.addRange(range);
        } else {
          try { inp.setSelectionRange(inp.value.length, inp.value.length); } catch { /* ignore */ }
        }
      }
    }
    return {
      found: true,
      ...desc,
      x: pt.x,
      y: pt.y,
      width: pt.width,
      height: pt.height,
      disabled: Boolean(inp.disabled),
      readOnly: Boolean(inp.readOnly),
      isContentEditable: Boolean((el as HTMLElement).isContentEditable),
      valueLength: (el as HTMLElement).isContentEditable ? (el.textContent?.length ?? 0) : String(inp.value ?? "").length
    };
  }

  async function waitCondition(a: Record<string, unknown>) {
    const timeoutMs = Math.min(30_000, Math.max(100, Number(a.timeoutMs ?? a.ms) || 5000));
    const started = Date.now();
    const deadline = started + timeoutMs;

    const wantText = typeof a.text === "string" && a.text.length > 0 ? a.text : (typeof a.waitForText === "string" ? a.waitForText : "");
    const wantUrl = typeof a.url === "string" && a.url.length > 0 ? a.url : (typeof a.waitForUrl === "string" ? a.waitForUrl : "");
    const wantState = typeof a.state === "string" ? a.state.trim().toLowerCase() : "visible";
    const hasTarget = typeof a.selector === "string" || typeof a.ref === "number" || typeof a.ref === "string";

    if (!hasTarget && !wantText && !wantUrl) {
      await new Promise((r) => setTimeout(r, timeoutMs));
      return { ok: true, waitedMs: Date.now() - started };
    }

    while (Date.now() < deadline) {
      if (wantUrl) {
        const hit = a.exact === true ? location.href === wantUrl : location.href.includes(wantUrl);
        if (hit) return { ok: true, url: redactUrl(location.href), elapsedMs: Date.now() - started };
      } else if (wantText) {
        const scope = hasTarget ? resolve(a) : document.body;
        const txt = normalizeText((scope as HTMLElement | null)?.innerText || scope?.textContent || "");
        const hit = a.exact === true ? txt === wantText : txt.includes(wantText);
        const matched = wantState === "hidden" || wantState === "detached" ? !hit : hit;
        if (matched) return { ok: true, text: wantText, state: wantState, elapsedMs: Date.now() - started };
      } else if (hasTarget) {
        const hit = resolve(a);
        if (wantState === "detached") {
          if (!hit) return { ok: true, state: "detached", elapsedMs: Date.now() - started };
        } else if (wantState === "hidden") {
          if (!hit || !isElementVisible(hit)) return { ok: true, state: "hidden", elapsedMs: Date.now() - started };
        } else if (wantState === "attached") {
          if (hit) return { ok: true, found: true, state: "attached", elapsedMs: Date.now() - started, ...describeElement(hit) };
        } else if (hit && isElementVisible(hit)) {
          return { ok: true, found: true, state: "visible", elapsedMs: Date.now() - started, ...describeElement(hit) };
        }
      }
      await new Promise((r) => setTimeout(r, 100));
    }
    return { ok: false, error: `等待超时（${timeoutMs}ms）` };
  }

  async function performAction(action: string, a: Record<string, unknown>) {
    const act = action.toLowerCase();
    if (act === "state" || act === "snapshot") return { ok: true, state: collectState() };
    if (act === "aria_snapshot") return { ok: true, ...ariaSnapshot(a) };
    if (act === "scroll" || act === "wheel") {
      const dx = +(a.deltaX ?? a.dx ?? a.x ?? 0);
      const dy = +(a.deltaY ?? a.dy ?? a.y ?? (a.direction === "up" ? -480 : 480));
      scrollBy({ left: dx, top: dy, behavior: "smooth" });
      return { ok: true, scrollX, scrollY };
    }
    if (act === "wait") return waitCondition(a);
    if (act === "get_dom") {
      const root = (typeof a.selector === "string" && a.selector ? queryUnifiedSelector(a.selector) : null) || document.body || document.documentElement;
      if (!root) return { ok: false, error: "页面尚无 DOM 根节点" };
      const maxText = Math.max(200, Math.min(50_000, Number(a.maxText) || 8000));
      const maxHtml = Math.max(200, Math.min(80_000, Number(a.maxHtml) || 20000));
      return {
        ok: true,
        url: redactUrl(location.href),
        title: document.title,
        text: redactText((root as HTMLElement).innerText || root.textContent || "").slice(0, maxText),
        html: redactText(root.outerHTML).slice(0, maxHtml)
      };
    }

    const ELEMENT_ACTIONS = new Set([
      "click", "dblclick", "rightclick", "hover",
      "type", "fill", "input", "clear",
      "select", "select_option", "press_key", "key"
    ]);
    if (!ELEMENT_ACTIONS.has(act)) {
      return { ok: false, error: `不支持的操作：${action}（若刚更新 FuFuCode，请在浏览器扩展页重载 FuFuCode 扩展）` };
    }
    const isKey = act === "press_key" || act === "key";
    const el = resolve(a) || (isKey ? (document.activeElement && document.activeElement !== document.body ? document.activeElement : document.body) : null);
    if (!el) return { ok: false, error: "未找到目标页面元素，请刷新状态。" };
    el.scrollIntoView({ block: "center", inline: "center" });
    const pt = centerOf(el);

    if (act === "click" || act === "dblclick" || act === "rightclick") {
      (el as HTMLElement).focus?.();
      const button = act === "rightclick" ? 2 : 0;
      el.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, cancelable: true, clientX: pt.x, clientY: pt.y, button }));
      el.dispatchEvent(new MouseEvent("mouseup", { bubbles: true, cancelable: true, clientX: pt.x, clientY: pt.y, button }));
      if (act === "rightclick") {
        el.dispatchEvent(new MouseEvent("contextmenu", { bubbles: true, cancelable: true, clientX: pt.x, clientY: pt.y, button: 2 }));
      } else {
        (el as HTMLElement).click();
        if (act === "dblclick") el.dispatchEvent(new MouseEvent("dblclick", { bubbles: true, cancelable: true, clientX: pt.x, clientY: pt.y }));
      }
      return { ok: true, point: { x: pt.x, y: pt.y }, text: (el.textContent || "").trim().slice(0, 80) };
    }
    if (act === "hover") {
      el.dispatchEvent(new MouseEvent("mouseover", { bubbles: true, clientX: pt.x, clientY: pt.y }));
      el.dispatchEvent(new MouseEvent("mousemove", { bubbles: true, clientX: pt.x, clientY: pt.y }));
      return { ok: true, point: { x: pt.x, y: pt.y } };
    }
    if (act === "type" || act === "fill" || act === "input" || act === "clear") {
      const val = act === "clear" ? "" : String(a.text ?? a.value ?? "");
      const shouldClear = act === "clear" || a.clear === true || (act === "fill" && a.clear !== false);
      (el as HTMLElement).focus?.();
      if ((el as HTMLElement).isContentEditable) {
        const cur = el.textContent ?? "";
        el.textContent = shouldClear ? val : cur + val;
        el.dispatchEvent(new InputEvent("input", { bubbles: true, inputType: "insertText", data: val }));
        el.dispatchEvent(new Event("change", { bubbles: true }));
      } else {
        const inp = el as HTMLInputElement;
        const proto = el.tagName === "TEXTAREA" ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
        const nextVal = shouldClear ? val : (inp.value ?? "") + val;
        Object.getOwnPropertyDescriptor(proto, "value")?.set?.call(inp, nextVal);
        el.dispatchEvent(new Event("input", { bubbles: true }));
        el.dispatchEvent(new Event("change", { bubbles: true }));
      }
      if (a.submit) { const f = el.closest("form"); f?.requestSubmit ? f.requestSubmit() : f?.submit(); }
      return { ok: true, point: { x: pt.x, y: pt.y } };
    }
    if (act === "select" || act === "select_option") {
      const sel = el as HTMLSelectElement;
      const wanted = Array.isArray(a.values) ? a.values.map(String) : [String(a.value ?? a.label ?? "")];
      const opts = Array.from(sel.options ?? []);
      let matched = false;
      for (const opt of opts) {
        const hit = wanted.includes(opt.value) || wanted.includes(opt.text.trim());
        if (sel.multiple) opt.selected = hit;
        else if (hit && !matched) { opt.selected = true; matched = true; }
      }
      if (!matched && !sel.multiple && wanted[0]) sel.value = wanted[0];
      sel.dispatchEvent(new Event("input", { bubbles: true }));
      sel.dispatchEvent(new Event("change", { bubbles: true }));
      return { ok: true, point: { x: pt.x, y: pt.y }, value: sel.value };
    }
    if (isKey) {
      const key = String(a.key ?? "Enter");
      const init: KeyboardEventInit = {
        key, bubbles: true, cancelable: true,
        ctrlKey: Boolean(a.ctrl), shiftKey: Boolean(a.shift), altKey: Boolean(a.alt), metaKey: Boolean(a.meta)
      };
      const kd = new KeyboardEvent("keydown", init);
      const dispatchOk = el.dispatchEvent(kd);
      el.dispatchEvent(new KeyboardEvent("keyup", init));
      if (key === "Enter" && dispatchOk && el.tagName === "INPUT" && !a.ctrl && !a.alt && !a.meta) {
        const f = el.closest("form"); f?.requestSubmit ? f.requestSubmit() : f?.submit();
      }
      return { ok: true, key, point: { x: pt.x, y: pt.y } };
    }
    return { ok: false, error: `不支持的操作：${action}` };
  }

  window.__fufucodeDomAgent = { getState: collectState, peekTarget, prepareTarget, ariaSnapshot, findElements, waitCondition, performAction };
})();
