import { defineConfig } from "vitest/config";
import preact from "@preact/preset-vite";

export default defineConfig({
  plugins: [preact()],
  build: {
    outDir: "../src/ChatTerror.Server/wwwroot",
    emptyOutDir: true,
    rolldownOptions: {
      input: { index: "index.html", stats: "stats/index.html" },
    },
  },
  test: {
    environment: "node",
    include: ["src/**/*.test.{ts,tsx}"],
    passWithNoTests: true,
  },
});
