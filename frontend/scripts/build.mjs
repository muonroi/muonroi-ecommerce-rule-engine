#!/usr/bin/env node
/* Build the Studio frontend into the backend wwwroot (no bundler, no deps).
 *
 * Copies frontend/src/* (ES modules + html/css) verbatim and the published
 * @muonroi/ui-engine-{contract,client} dist files into wwwroot/vendor/.
 * Bare imports ('@muonroi/ui-engine-client') resolve in the browser through
 * the importmap in studio.html, so runtime needs no CDN and no node_modules.
 *
 * Usage: node scripts/build.mjs [--out <dir>]
 * Default out: ../backend/src/MuonroiRuleEngine.Api/wwwroot
 */
import { cpSync, existsSync, mkdirSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createHash } from 'node:crypto';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const frontendDir = resolve(here, '..');
const outArg = process.argv.indexOf('--out');
const outDir = outArg >= 0
  ? resolve(process.argv[outArg + 1])
  : resolve(frontendDir, '..', 'backend', 'src', 'MuonroiRuleEngine.Api', 'wwwroot');

if (!outDir.endsWith('wwwroot')) {
  console.error(`Refusing to build into ${outDir}: output dir must be a wwwroot folder.`);
  process.exit(1);
}

const vendorPackages = [
  ['@muonroi/ui-engine-contract', 'ui-engine-contract'],
  ['@muonroi/ui-engine-client', 'ui-engine-client'],
  ['@muonroi/ui-engine-components', 'ui-engine-components'],
  // SignalR browser client (ESM build) for realtime presence/run progress.
  ['@microsoft/signalr', 'signalr', 'dist/esm']
];
for (const [pkg, , sub] of vendorPackages) {
  const dist = join(frontendDir, 'node_modules', ...pkg.split('/'), sub || 'dist');
  if (!existsSync(join(dist, 'index.js'))) {
    console.error(`Missing ${pkg} dist at ${dist}. Run "npm install" in frontend/ first` +
      ' (see frontend/README.md for the pre-publish local override).');
    process.exit(1);
  }
}

rmSync(outDir, { recursive: true, force: true });
mkdirSync(outDir, { recursive: true });

// App sources: ES modules + html + css, copied as-is.
for (const file of readdirSync(join(frontendDir, 'src'))) {
  cpSync(join(frontendDir, 'src', file), join(outDir, file));
}

// SDK vendor files: dist/*.js only (types/maps are not needed at runtime).
let vendorFiles = 0;
for (const [pkg, folder, sub] of vendorPackages) {
  const dist = join(frontendDir, 'node_modules', ...pkg.split('/'), sub || 'dist');
  const target = join(outDir, 'vendor', folder);
  mkdirSync(target, { recursive: true });
  for (const file of readdirSync(dist)) {
    if (!file.endsWith('.js')) continue;
    cpSync(join(dist, file), join(target, file));
    vendorFiles++;
  }
}

// Cache-bust every asset reference with a build hash so browsers/CDN can
// never serve a mix of old and new modules after a deploy.
const hash = createHash('sha256');
for (const file of readdirSync(outDir)) {
  if (file.endsWith('.js') || file.endsWith('.html') || file.endsWith('.css'))
    hash.update(readFileSync(join(outDir, file)));
}
for (const folder of readdirSync(join(outDir, 'vendor')))
  for (const file of readdirSync(join(outDir, 'vendor', folder)))
    if (file.endsWith('.js')) hash.update(readFileSync(join(outDir, 'vendor', folder, file)));
const v = hash.digest('hex').slice(0, 10);
for (const file of readdirSync(outDir)) {
  const path = join(outDir, file);
  if (file.endsWith('.html')) {
    writeFileSync(path, readFileSync(path, 'utf8')
      .replace(/(src|href)="\/(main\.js|studio\.css)(\?v=[^"]*)?"/g, `$1="/$2?v=${v}"`)
      .replace(/\/vendor\/([a-z-]+)\/index\.js/g, `/vendor/$1/index.js?v=${v}`));
  } else if (file.endsWith('.js')) {
    writeFileSync(path, readFileSync(path, 'utf8')
      .replace(/(from\s+['"]\.\/[A-Za-z0-9._-]+\.js)(['"])/g, `$1?v=${v}$2`)
      .replace(/(import\s*\(\s*['"]\.\/[A-Za-z0-9._-]+\.js)(['"])/g, `$1?v=${v}$2`));
  }
}
for (const folder of readdirSync(join(outDir, 'vendor'))) {
  for (const file of readdirSync(join(outDir, 'vendor', folder))) {
    if (!file.endsWith('.js')) continue;
    const path = join(outDir, 'vendor', folder, file);
    writeFileSync(path, readFileSync(path, 'utf8')
      .replace(/(from\s+['"]\.\/[A-Za-z0-9._-]+\.js)(['"])/g, `$1?v=${v}$2`)
      // @microsoft/signalr ESM uses extensionless relative imports
      // (from "./Errors") which browsers cannot resolve; add .js + version.
      .replace(/(from\s+['"]\.\/[A-Za-z0-9._-]+?)(?<!\.js)(['"])/g, `$1.js?v=${v}$2`)
      .replace(/(import\s+['"]\.\/[A-Za-z0-9._-]+?)(?<!\.js)(['"])/g, `$1.js?v=${v}$2`));
  }
}
for (const dir of [outDir, ...readdirSync(join(outDir, 'vendor')).map(f => join(outDir, 'vendor', f))]) {
  for (const file of readdirSync(dir)) {
    if (!file.endsWith('.js')) continue;
    const text = readFileSync(join(dir, file), 'utf8');
    const bad = text.match(/(?:from\s+|import\s*\(?\s*)['"]\.\/[A-Za-z0-9._-]+(\.js)?['"]/g)
      ?.filter(m => !m.includes('.js?v='));
    if (bad) { console.error(`Unversioned relative import in ${file}: ${bad.join(', ')}`); process.exit(1); }
  }
}
console.log(`Frontend built -> ${outDir} (${vendorFiles} vendor files, build ${v})`);
