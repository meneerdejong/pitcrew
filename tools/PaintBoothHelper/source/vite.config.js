import { defineConfig } from 'vite';

// PaintBooth, the livery painter PitCrew embeds (tools/PaintBoothHelper/web) — its source as published with PitCrew.
//   npm ci && npx vite build      -> dist/, to copy over ../web (keep ../web/demo: the demo car)
// The maintainer's development setup has a local /api that reads models from his own game install; that part reads game
// archives and is not part of what PitCrew ships, so it is not here. The build uses ../web-public as its public folder:
// copy ../web/demo there first (the Alpine A110 GT4 Evo demo car from AMS2, shown for display only).
export default defineConfig({
  base: './',
  publicDir: '../web-public',
  build: { outDir: 'dist', emptyOutDir: true },
});
