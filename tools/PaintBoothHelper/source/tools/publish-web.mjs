// Builds the web version of PaintBooth and copies it into the PitCrew website repo, folder Website/paintbooth/, and into the
// standalone PaintBooth Helper (App/tools/PaintBoothHelper/web, embedded in its exe, which serves the painter itself).
//   node tools/publish-web.mjs [path-to-Website]        (default: ../../Pitcrew/Website next to this project)
// The website's own tool then uploads it:  cd Website && python tools/deploy_web.py [--apply]
import { execSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const app = path.join(here, '..');
const website = path.resolve(process.argv[2] || process.env.PITCREW_WEBSITE || path.join(app, '..', '..', 'Pitcrew', 'Website'));
if (!fs.existsSync(path.join(website, 'paintbooth.html'))) throw new Error('Not the PitCrew Website folder: ' + website);

// (the demo car in public-web/demo is a real car built once from the maintainer's own game files; make-demo-car.mjs is no longer used)
execSync('npx vite build --emptyOutDir', { cwd: app, stdio: 'inherit' });

const dist = path.join(app, 'dist');
const target = path.join(website, 'paintbooth');
// never publish game data: the build must contain only the original demo car
const bad = [];
(function walk(d) {
  for (const n of fs.readdirSync(d)) {
    const p = path.join(d, n);
    if (fs.statSync(p).isDirectory()) walk(p);
    else if (/\.(glb|gltf|dds|kn5|meb|bff)$/i.test(n) && !/paintbooth_demo_car\.glb$/.test(n)) bad.push(p);
  }
})(dist);
if (bad.length) throw new Error('Refusing to publish, unexpected model / texture files in dist: ' + bad.join(', '));

fs.rmSync(target, { recursive: true, force: true });
fs.cpSync(dist, target, { recursive: true });
console.log('Copied', dist, '->', target);
const helperWeb = path.join(website, '..', 'App', 'tools', 'PaintBoothHelper', 'web');
if (fs.existsSync(path.dirname(helperWeb))) {
  fs.rmSync(helperWeb, { recursive: true, force: true });
  fs.cpSync(dist, helperWeb, { recursive: true });
  console.log('Copied', dist, '->', helperWeb);
}
