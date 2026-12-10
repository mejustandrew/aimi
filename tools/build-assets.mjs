import { copyFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';

const root = new URL('../../', import.meta.url);
const web = new URL('../artifacts/web/', import.meta.url);
const require = createRequire(new URL('package.json', root));
const { build } = require('vite');

await build({
  root: fileURLToPath(root),
  build: { outDir: fileURLToPath(web), emptyOutDir: true },
});

await build({
  root: fileURLToPath(root),
  configFile: false,
  publicDir: false,
  build: {
    lib: {
      entry: fileURLToPath(new URL('../Engine/cli-page.js', import.meta.url)),
      formats: ['es'],
      fileName: () => '__cli.js',
    },
    outDir: fileURLToPath(web),
    emptyOutDir: false,
    target: 'esnext',
  },
});

// Vite's normal site build is also the desktop app's offline asset bundle.
await copyFile(new URL('../Engine/cli-page.html', import.meta.url), new URL('__cli.html', web));
