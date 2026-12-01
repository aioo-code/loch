import { createHash } from 'node:crypto';
import { cp, readFile, writeFile } from 'node:fs/promises';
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
const files = ['app.js', 'app.css', 'index.html', 'app.webmanifest', 'loch-logo.png', 'loch-icon-192.png',
  'loch-icon-512.png', 'audio-worklet.js', 'sw.js'];
const fingerprint = createHash('sha256');
for (const file of files) fingerprint.update(await readFile(new URL('dist/' + file, root)));
const worker = new URL('dist/sw.js', root);
await writeFile(worker, (await readFile(worker, 'utf8')).replace('__BUILD_HASH__', fingerprint.digest('hex')));
