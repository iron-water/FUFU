export interface RawSourceMapV3 {
  version?: number;
  file?: string;
  sourceRoot?: string;
  sources?: string[];
  names?: string[];
  mappings?: string;
}

export interface MappedLocation {
  source: string;
  line: number; // 1-based
  column: number; // 1-based
  name?: string;
}

interface Segment {
  genCol: number;
  srcIdx: number;
  srcLine: number;
  srcCol: number;
  nameIdx?: number;
}

const B64_CHARS = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
const B64_LOOKUP = new Int8Array(128).fill(-1);
for (let i = 0; i < B64_CHARS.length; i++) B64_LOOKUP[B64_CHARS.charCodeAt(i)] = i;

function decodeVlqValue(str: string, pos: { i: number }): number | null {
  let result = 0;
  let shift = 0;
  while (pos.i < str.length) {
    const code = str.charCodeAt(pos.i++);
    const digit = code < 128 ? B64_LOOKUP[code] : -1;
    if (digit < 0) return null;
    const continuation = digit & 32;
    result += (digit & 31) << shift;
    shift += 5;
    if (!continuation) {
      const neg = (result & 1) === 1;
      const val = result >> 1;
      return neg ? -val : val;
    }
  }
  return null;
}

export interface ParsedSourceMap {
  sources: string[];
  names: string[];
  lines: Segment[][];
}

export function parseSourceMapV3(raw: RawSourceMapV3): ParsedSourceMap {
  const sourceRoot = typeof raw.sourceRoot === "string" ? raw.sourceRoot : "";
  const sources = Array.isArray(raw.sources)
    ? raw.sources.map((s) => (sourceRoot && s && !/^(https?:|webpack:|\/)/i.test(s) ? `${sourceRoot.replace(/\/$/, "")}/${s}` : String(s || "")))
    : [];
  const names = Array.isArray(raw.names) ? raw.names.map(String) : [];
  const mappings = typeof raw.mappings === "string" ? raw.mappings : "";

  const lines: Segment[][] = [];
  let srcIdx = 0;
  let srcLine = 0;
  let srcCol = 0;
  let nameIdx = 0;

  for (const rawLine of mappings.split(";")) {
    const segs: Segment[] = [];
    let genCol = 0;
    if (rawLine.length > 0) {
      const pos = { i: 0 };
      while (pos.i < rawLine.length) {
        if (rawLine.charCodeAt(pos.i) === 44 /* ',' */) {
          pos.i++;
          continue;
        }
        const dGenCol = decodeVlqValue(rawLine, pos);
        if (dGenCol === null) break;
        genCol += dGenCol;
        if (pos.i >= rawLine.length || rawLine.charCodeAt(pos.i) === 44) continue;

        const dSrcIdx = decodeVlqValue(rawLine, pos);
        const dSrcLine = decodeVlqValue(rawLine, pos);
        const dSrcCol = decodeVlqValue(rawLine, pos);
        if (dSrcIdx === null || dSrcLine === null || dSrcCol === null) break;
        srcIdx += dSrcIdx;
        srcLine += dSrcLine;
        srcCol += dSrcCol;

        let segName: number | undefined;
        if (pos.i < rawLine.length && rawLine.charCodeAt(pos.i) !== 44) {
          const dName = decodeVlqValue(rawLine, pos);
          if (dName !== null) {
            nameIdx += dName;
            segName = nameIdx;
          }
        }
        segs.push({ genCol, srcIdx, srcLine, srcCol, nameIdx: segName });
      }
    }
    lines.push(segs);
  }
  return { sources, names, lines };
}

/**
 * Resolve a 1-based (line, column) in generated JS to 1-based original source coordinates.
 */
export function lookupOriginalPosition(map: ParsedSourceMap, genLine1: number, genCol1: number): MappedLocation | null {
  const lineIdx = genLine1 - 1;
  if (lineIdx < 0 || lineIdx >= map.lines.length) return null;
  const segs = map.lines[lineIdx];
  if (!segs || segs.length === 0) return null;
  const targetCol0 = Math.max(0, genCol1 - 1);

  let lo = 0;
  let hi = segs.length - 1;
  let best = -1;
  while (lo <= hi) {
    const mid = (lo + hi) >> 1;
    if (segs[mid].genCol <= targetCol0) {
      best = mid;
      lo = mid + 1;
    } else {
      hi = mid - 1;
    }
  }
  const hit = best >= 0 ? segs[best] : segs[0];
  const source = map.sources[hit.srcIdx];
  if (!source) return null;
  return {
    source,
    line: hit.srcLine + 1,
    column: hit.srcCol + 1,
    ...(hit.nameIdx !== undefined && map.names[hit.nameIdx] ? { name: map.names[hit.nameIdx] } : {})
  };
}

export function extractSourceMappingUrl(scriptText: string): string | null {
  // Scan from the end of script where sourceMappingURL pragmas live.
  const tail = scriptText.length > 4096 ? scriptText.slice(-4096) : scriptText;
  const matches = [...tail.matchAll(/\/\/[#@]\s*sourceMappingURL=([^\s'"]+)/g)];
  if (!matches.length) return null;
  return matches[matches.length - 1][1].trim();
}

export function decodeInlineSourceMap(dataUrl: string): RawSourceMapV3 | null {
  const m = /^data:application\/json(?:;charset=[^;,]+)?(;base64)?,(.*)$/i.exec(dataUrl.trim());
  if (!m) return null;
  try {
    const jsonText = m[1] ? atob(m[2]) : decodeURIComponent(m[2]);
    const parsed = JSON.parse(jsonText) as RawSourceMapV3;
    return parsed && typeof parsed === "object" ? parsed : null;
  } catch {
    return null;
  }
}
