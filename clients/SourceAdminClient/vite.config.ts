import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import path from 'node:path';

// SourceAdminClient is served by Source.Host under `/admin/`.
// Production: vite emits hashed bundles into Source.Host's wwwroot/admin so the
//   existing UseStaticFiles middleware can serve them as static content.
// Dev (vite + npm run dev): the dev server listens on 5173 and proxies API/WS
//   traffic to the running Source.Host at 127.0.0.1:5444 — this avoids
//   cross-origin annoyances during UI iteration and keeps the production code
//   path identical (all fetch URLs are relative).
export default defineConfig({
  base: '/admin/',
  plugins: [react()],
  // shared/ThemeProvider.tsx lives in clients/shared — outside this project root,
  // which is the only place node_modules exists. dedupe forces React to resolve
  // from THIS project's node_modules even when imported from the shared folder,
  // where an upward node_modules walk would otherwise find nothing.
  resolve: {
    dedupe: ['react', 'react-dom'],
  },
  build: {
    outDir: path.resolve(__dirname, '../../src/Source.Host/wwwroot/admin'),
    emptyOutDir: true,
  },
  server: {
    proxy: {
      '/api': {
        target: 'http://127.0.0.1:5444',
        changeOrigin: false,
        ws: true,
      },
      '/healthz': 'http://127.0.0.1:5444',
      '/readyz': 'http://127.0.0.1:5444',
    },
  },
});
