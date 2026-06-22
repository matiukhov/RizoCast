import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import path from 'node:path';

// WebClient is served by Receiver.Host directly off the root (no /admin/
// prefix — the Receiver is the operator-facing browser surface per CLAUDE.md
// §"Browser-facing surface only on Receiver"). Production: vite emits
// hashed bundles into Receiver.Host's wwwroot/ alongside the runtime-created
// /dash/ and /recordings/ subdirs; emptyOutDir wipes only top-level entries
// Vite manages — /dash/ and /recordings/ are created by Program.cs:55-56
// BEFORE Vite ever runs, so they survive npm run build.
export default defineConfig({
  base: '/',
  plugins: [react()],
  // shared/ThemeProvider.tsx lives in clients/shared — outside this project root,
  // which is the only place node_modules exists. dedupe forces React to resolve
  // from THIS project's node_modules even when imported from the shared folder,
  // where an upward node_modules walk would otherwise find nothing. Mirrors
  // SourceAdminClient/vite.config.ts (both surfaces import the shared ThemeProvider).
  resolve: {
    dedupe: ['react', 'react-dom'],
  },
  build: {
    outDir: path.resolve(__dirname, '../../src/Receiver.Host/wwwroot'),
    emptyOutDir: true,
    rollupOptions: {
      // dashjs ships dist/modern/esm/dash.all.min.js as a minified UMD/ESM hybrid
      // (ESM `export` + CommonJS `exports` / top-level `this`). Rollup emits a
      // code-frame warning per occurrence, and because the file is one megabyte-
      // long minified line, every frame drags a huge slice of it into the console
      // (~950 KB of noise per build). The warnings are harmless — the produced
      // bundle works — so suppress only dashjs's COMMONJS_VARIABLE_IN_ESM /
      // THIS_IS_UNDEFINED; every other warning still surfaces via warn().
      onwarn(warning, warn) {
        if (
          (warning.code === 'COMMONJS_VARIABLE_IN_ESM' ||
            warning.code === 'THIS_IS_UNDEFINED') &&
          warning.id?.includes('dashjs')
        ) {
          return;
        }
        warn(warning);
      },
    },
  },
  server: {
    proxy: {
      // Receiver-side surfaces — API + runtime/status/ws are JSON over the
      // /api root; /dash and /recordings are static-file roots created by
      // Program.cs before WebApplication.Build (the W2.5 E0 MIME mapping
      // makes the manifest fetch return application/dash+xml).
      '/api': { target: 'http://127.0.0.1:5080', changeOrigin: false, ws: true },
      '/dash': 'http://127.0.0.1:5080',
      '/recordings': 'http://127.0.0.1:5080',
      '/healthz': 'http://127.0.0.1:5080',
      '/readyz': 'http://127.0.0.1:5080',
    },
  },
});
