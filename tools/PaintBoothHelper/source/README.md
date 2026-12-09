# PaintBooth: source of the livery painter

PitCrew embeds the PaintBooth web painter (`../web`, served by the app and the PaintBooth Helper on 127.0.0.1). This folder
is its source, so the shipped bundle can be rebuilt from it (9 December 2026, when PitCrew became GPL-3.0).

    npm ci
    npx vite build
    # copy dist/assets/* and dist/index.html over ../web (keep ../web/demo)

`vite.config.js` uses `../web-public` as the public folder: before building, copy `../web/demo` to `../web-public/demo`.
The demo car is the Alpine A110 GT4 Evo from Automobilista 2, included so everyone can see and paint a real car. It is for
show only: exporting or installing a livery needs the player's own game files, through the helper. It is game data, not
part of PitCrew's GPL-3.0 code. (`../tools/make-demo-car.mjs` can generate a plain stand-in car; it is not used.)
The same source built the bundle in `../web` byte for byte (`index-CtKEjfqI.js`).

Not here, on purpose: the maintainer's local development server that reads car models from his own game install (it reads
encrypted game archives with keys PitCrew does not ship), and the other models from his game install.

Bundled libraries (in the built JavaScript): three.js (MIT), three-mesh-bvh (MIT), ag-psd (MIT); see
`../../../THIRD-PARTY-NOTICES.md`.
