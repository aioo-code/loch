import { createHash } from 'node:crypto';
import { copyFile, cp, mkdir, readFile, writeFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { build } from 'esbuild';

const root = new URL('./', import.meta.url);
await build({
  absWorkingDir: fileURLToPath(root),
  entryPoints: { app: 'src/main.tsx' },
  outdir: 'dist',
  bundle: true,
  jsx: 'automatic',
  format: 'esm',
  minify: true,
  define: { 'process.env.NODE_ENV': '"production"' }
});
await cp(new URL('public/', root), new URL('dist/', root), { recursive: true });
// The previous worker caches the root asset URLs. A fresh document can load
// the update controls from these paths even while that worker still controls it.
await mkdir(new URL('dist/pwa/', root), { recursive: true });
for (const file of ['app.js', 'app.css'])
  await copyFile(new URL('dist/' + file, root), new URL('dist/pwa/' + file, root));
const files = ['app.js', 'app.css', 'index.html', 'app.webmanifest', 'loch-logo.png', 'loch-icon-192.png',
  'loch-icon-512.png', 'audio-worklet.js', 'sw.js'];
const fingerprint = createHash('sha256');
for (const file of files) fingerprint.update(await readFile(new URL('dist/' + file, root)));
const worker = new URL('dist/sw.js', root);
await writeFile(worker, (await readFile(worker, 'utf8')).replace('__BUILD_HASH__', fingerprint.digest('hex')));
