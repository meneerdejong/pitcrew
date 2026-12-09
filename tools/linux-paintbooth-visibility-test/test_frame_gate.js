// Feed --frame-scripts from VisibilityTest into this process. No browser is started.
const scripts = JSON.parse(require('fs').readFileSync(0, 'utf8'));
const vm = require('vm');
let next = 1;
const native = new Map();
global.location = { origin: 'http://127.0.0.1:4591' };
global.window = {
  requestAnimationFrame(callback) { const id = next++; native.set(id, callback); return id; },
  cancelAnimationFrame(id) { native.delete(id); },
};
function check(condition, message) { if (!condition) throw new Error(message); console.log('PASS ' + message); }
check(vm.runInThisContext(scripts.visible2) === true, 'real gate installs on the expected origin');
window.requestAnimationFrame(() => {});
check(native.size === 1, 'visible gate schedules frames');
check(vm.runInThisContext(scripts.hidden3) === true && native.size === 0, 'newer hidden revision cancels frames');
vm.runInThisContext(scripts.visible2);
window.requestAnimationFrame(() => {});
check(native.size === 0, 'late older visible revision cannot undo hidden state');
vm.runInThisContext(scripts.visible4);
check(native.size === 2, 'newest visible revision resumes queued frames');
vm.runInThisContext(scripts.hidden1);
check(native.size === 2, 'late older hidden revision cannot stop the newest visible state');
global.location.origin = 'http://127.0.0.1:4592';
check(vm.runInThisContext(scripts.hidden3) === false, 'gate refuses a different origin');
