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
import { cpSync, existsSync, mkdirSync, readdirSync, rmSync } from 'node:fs';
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
  ['@muonroi/ui-engine-components', 'ui-engine-components']
];
for (const [pkg] of vendorPackages) {
  const dist = join(frontendDir, 'node_modules', ...pkg.split('/'), 'dist');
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
for (const [pkg, folder] of vendorPackages) {
  const dist = join(frontendDir, 'node_modules', ...pkg.split('/'), 'dist');
  const target = join(outDir, 'vendor', folder);
  mkdirSync(target, { recursive: true });
  for (const file of readdirSync(dist)) {
    if (!file.endsWith('.js')) continue;
    cpSync(join(dist, file), join(target, file));
    vendorFiles++;
  }
}

console.log(`Frontend built -> ${outDir} (${vendorFiles} vendor files from ${vendorPackages.length} packages)`);
