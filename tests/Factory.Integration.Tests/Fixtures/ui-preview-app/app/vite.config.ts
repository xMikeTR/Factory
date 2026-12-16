/** The dev server for `npm run dev` (vitest reads vitest.config.ts, not this). It serves the mockup page designc frames for "Real components". */
import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import { resolve } from "node:path";

export default defineConfig({
  plugins: [react()],
  resolve: {
    alias: {
      "@your-org/ui/layouts": resolve(import.meta.dirname, "src/mock-ui.tsx"),
      "@your-org/ui": resolve(import.meta.dirname, "src/mock-ui.tsx"),
    },
  },
  // designc frames the mockup page from a sandbox without allow-same-origin, so the page's origin is opaque and its module and asset
  // requests carry `Origin: null`. Vite's default cors allows localhost origins only; allow any (a dev server, localhost, no secrets).
  server: { cors: { origin: true }, host: "127.0.0.1", port: 5173, strictPort: true },
});
