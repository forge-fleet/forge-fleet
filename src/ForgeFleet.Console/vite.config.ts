import react from '@vitejs/plugin-react';
import { defineConfig } from 'vitest/config';

// The Control Plane's address. A per-host `npm run dev` uses the default; the local stack passes
// VITE_CONTROL_PLANE_URL so one place (scripts/dev/stack.sh) names every port. The listener stays on loopback
// (127.0.0.1), which is what keeps the Vite dev server off the network.
const controlPlaneUrl = process.env.VITE_CONTROL_PLANE_URL ?? 'http://127.0.0.1:5031';

export default defineConfig({
  plugins: [react()],
  server: {
    host: '127.0.0.1',
    proxy: {
      '/v1': controlPlaneUrl,
    },
  },
  test: {
    environment: 'jsdom',
    setupFiles: './src/test/setup.ts',
    css: false,
  },
});
