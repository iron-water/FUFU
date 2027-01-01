import { createRequire } from "node:module";
import { fileURLToPath } from "node:url";
import path from "node:path";

// Standalone Web frontend builder.
// Callers (such as browser-extension-src/build.mjs) inject their esbuild instance and optional nodePaths
// so apps/FuFuCode/src/Web has zero hardcoded upward reference to extensions/fufucode/browser-extension-src.
const root = path.dirname(fileURLToPath(import.meta.url));

function resolveDefaultEsbuild() {
  try {
    return createRequire(path.join(root, "package.json"))("esbuild");
  } catch (err) {
    throw new Error(
      "esbuild is not installed in apps/FuFuCode/src/Web; pass { esbuild } from a host bundler or install dev dependencies.",
      { cause: err }
    );
  }
}

export function buildWeb({
  entry = path.join(root, "src/App.tsx"),
  outfile = path.join(root, "dist/web.js"),
  esbuild: injectedEsbuild,
  nodePaths = [],
  options = {}
} = {}) {
  const bundler = injectedEsbuild ?? resolveDefaultEsbuild();
  const buildOptions = {
    absWorkingDir: root,
    target: "chrome120",
    logLevel: "info",
    ...options,
    bundle: true,
    format: "esm",
    entryPoints: [entry],
    outfile
  };
  if (nodePaths.length > 0) buildOptions.nodePaths = nodePaths;
  return bundler.build(buildOptions);
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) await buildWeb();
