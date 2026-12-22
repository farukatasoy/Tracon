import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import tailwindcss from '@tailwindcss/vite';
import { thirdPartyModules } from './scripts/third-party-notices.mjs';

/**
 * Tracon can be mapped under any prefix (`/tracon`, `/panel`, ...). The
 * prefix is only known at run time, so every asset URL must be relative and
 * resolved through the `<base href>` tag that the .NET host injects.
 *
 * In development the app is served from the Vite root and talks to a locally
 * running host through the proxy below.
 */
export default defineConfig({
  base: './',
  // `tailwindcss` reaches the CSS without a module in the graph (preflight and
  // theme are inlined by the plugin), so it is named for the notice.
  plugins: [react(), tailwindcss(), thirdPartyModules('console', { css: ['tailwindcss'] })],
  build: {
    outDir: '../wwwroot',
    emptyOutDir: true,
    target: 'es2022',
    sourcemap: false,
    // Source maps would more than double the embedded payload and are not
    // useful without the original sources, which are not shipped.
    reportCompressedSize: false,
    // The console is one chunk and preloads nothing, so the polyfill for
    // `modulepreload` would be dead code inside the size budget.
    modulePreload: { polyfill: false },
  },
  server: {
    port: 5173,
    proxy: {
      '/tracon': {
        target: 'http://localhost:5080',
        changeOrigin: false,
      },
    },
  },
});
