#!/usr/bin/env node
/* Syntax-check every frontend source + build script, and enforce the
 * <1000-line module budget that keeps god files from coming back. */
import { execFileSync } from 'node:child_process';
import { readdirSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const frontendDir = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const files = [
  ...readdirSync(join(frontendDir, 'src')).filter(f => f.endsWith('.js')).map(f => join('src', f)),
  ...readdirSync(join(frontendDir, 'scripts')).filter(f => f.endsWith('.mjs')).map(f => join('scripts', f))
];
let failed = false;
for (const file of files.sort()) {
  const path = join(frontendDir, file);
  try {
    execFileSync(process.execPath, ['--check', path], { stdio: 'pipe' });
  } catch (e) {
    failed = true;
    console.error(`SYNTAX ${file}\n${e.stderr}`);
  }
  const lines = readFileSync(path, 'utf8').split('\n').length;
  if (lines >= 1000) {
    failed = true;
    console.error(`TOO LONG ${file}: ${lines} lines (budget < 1000)`);
  } else {
    console.log(`ok ${file} (${lines} lines)`);
  }
}
// Regression: every $('id') wired in main.js init must exist in studio.html
// (a missing id throws "Cannot read properties of null (addEventListener)"
// and kills the whole Studio init).
const html = readFileSync(join(frontendDir, 'src', 'studio.html'), 'utf8');
const main = readFileSync(join(frontendDir, 'src', 'main.js'), 'utf8');
for (const m of main.matchAll(/\$\('([A-Za-z0-9]+)'\)(?!\?)/g)) {
  if (!html.includes(`id="${m[1]}"`)) {
    failed = true;
    console.error(`MISSING ID #${m[1]} used in main.js but absent from studio.html`);
  }
}
process.exit(failed ? 1 : 0);
