import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

export default defineConfig({
  plugins: [react()],
  server: {
    port: 5173,
    strictPort: true,
    // Dev only: forwards any /api/... request (same path, method and body) to the API, so the browser sees one origin and needs no CORS.
    proxy: {
      "/api": "http://localhost:5080",
    },
  },
});
