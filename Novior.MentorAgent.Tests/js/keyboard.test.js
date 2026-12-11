// Tests for MentorAgent.followKeyboard (BUG-283): on a phone the keyboard shrinks only the visual viewport, and the
// narrow-screen panel follows it through two CSS variables on <html>, --bm-vv-height and --bm-vv-top.
//
// Run directly with `node keyboard.test.js`, or through `dotnet test` (JavaScriptSuitesTests). A process of its own:
// it stubs window.visualViewport, which the other suites leave out.

const path = require('path');

// ── Browser stubs ─────────────────────────────────────────────────────────────────

// The visual viewport of a phone 800 px tall, whose events a test fires by hand.
const listeners = [];
const viewport = {
    height: 800, offsetTop: 0,
    addEventListener: (type, fn) => listeners.push({ type, fn }),
};
const fire = type => listeners.filter(l => l.type === type).forEach(l => l.fn());

const vars = {};
global.document = { documentElement: { style: { setProperty: (name, value) => { vars[name] = value; } } } };
global.window = { visualViewport: viewport };

require(path.join(__dirname, '..', '..', 'Novior.MentorAgent.Abstractions', 'wwwroot', 'js', 'MentorAgent.js'));
const M = global.window.MentorAgent;
global.MentorAgent = M;

// ── Tiny assertion harness ────────────────────────────────────────────────────────
let fail = 0;
const eq = (name, got, want) => {
    if (JSON.stringify(got) === JSON.stringify(want)) { console.log(`ok   ${name}`); return; }
    fail++;
    console.log(`FAIL ${name}\n  got : ${JSON.stringify(got)}\n  want: ${JSON.stringify(want)}`);
};

// ── The panel opens: the variables are the screen's ──────────────────────────────
M.followKeyboard();
eq('open: the height is the visual viewport\'s', vars['--bm-vv-height'], '800px');
eq('open: the top is the visual viewport\'s', vars['--bm-vv-top'], '0px');

// ── The keyboard opens: Chrome and Safari shrink the visual viewport and scroll it ─
viewport.height = 420;
fire('resize');
eq('keyboard: the height follows the visual viewport', vars['--bm-vv-height'], '420px');
viewport.offsetTop = 180;
fire('scroll');
eq('keyboard: the top follows the scrolled visual viewport, so the header stays on screen', vars['--bm-vv-top'], '180px');

// ── The keyboard closes ──────────────────────────────────────────────────────────
viewport.height = 800; viewport.offsetTop = 0;
fire('resize');
eq('closed: the whole screen again', [vars['--bm-vv-height'], vars['--bm-vv-top']], ['800px', '0px']);

// ── Once: the panel opens many times, and the script can be loaded twice ─────────
M.followKeyboard();
M.followKeyboard();
eq('once: one listener for resize and one for scroll', listeners.map(l => l.type).sort(), ['resize', 'scroll']);

// ── A browser without visualViewport: nothing set, nothing thrown ─────────────────
for (const k of Object.keys(vars)) delete vars[k];
delete viewport.__mentorFollow;
global.window.visualViewport = undefined;
let threw = null;
try { M.followKeyboard(); } catch (e) { threw = String(e); }
eq('no visualViewport: no error', threw, null);
eq('no visualViewport: no variable, so the panel is the whole screen as before', Object.keys(vars), []);

console.log(fail === 0 ? '\nALL PASS' : `\n${fail} FAILED`);
process.exit(fail === 0 ? 0 : 1);
