import { defineConfig } from "cf/config";

export default defineConfig({
  worker: {
    name: "physiquinator",
    compatibilityDate: "2026-09-29",
    assets: {
      // Blazor WASM is an SPA: serve index.html for unknown paths so the
      // client router renders its own NotFound UI.
      notFoundHandling: "single-page-application"
    }
  }
});
