import { createRequire } from "node:module";
import { fileURLToPath } from "node:url";
import path from "node:path";

// Both builds use the extension's locked toolchain and the same Preact instance.
// 源码扩展目录在仓库根的 extensions/（旧布局 ext/），本文件位于 apps/FuFuCode/src/Web。
const root = path.dirname(fileURLToPath(import.meta.url));
const tools = path.resolve(root, "../../../../extensions/fufucode/browser-extension-src");
const esbuild = createRequire(path.join(tools, "package.json"))("esbuild");

export function buildWeb({ entry = path.join(root, "src/App.tsx"), outfile = path.join(root, "dist/web.js"), options = {} } = {}) {
  return esbuild.build({
    absWorkingDir: root, target: "chrome120", logLevel: "info", ...options,
    bundle: true, format: "esm", entryPoints: [entry], outfile,
    nodePaths: [path.join(tools, "node_modules")]
  });
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) await buildWeb();
