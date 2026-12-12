// Screenshot generator for the Android floating rest-timer overlay.
//
// Drives the installed app over adb: starts the first plan on Home, logs a
// set to start the rest countdown, presses Home so the overlay floats over
// the launcher, then captures the expanded and compact overlay in the
// resting and ready states. This is the one screen the web generator
// (screenshot-web.js) cannot reach, because the overlay is an Android
// SYSTEM_ALERT_WINDOW hosted by RestOverlayService.
//
// Usage:
//   node screenshot-overlay.js
//   ADB=/path/to/adb.exe ADB_SERIAL=R58N... node screenshot-overlay.js
//   THEMES=dark,light node screenshot-overlay.js
//   SHOTS_DIR=/tmp/shots node screenshot-overlay.js
//
// Notes:
// - With a phone on Windows USB seen from WSL2, point ADB at the Windows
//   adb.exe. Do not run the Linux adb server at the same time: WSL2
//   mirrored networking shares localhost, so two servers fight over
//   port 5037 and each is blind to the other's devices.
// - Set ADB_SERIAL when more than one device is attached (USB plus a
//   wireless-debugging transport counts as two).
// - The app must already be installed. Set APK=/path/to/app.apk to
//   install (or reinstall) it first.
const { execFileSync, spawnSync } = require('child_process');
const fs = require('fs');
const path = require('path');

const ADB = process.env.ADB || 'adb';
const DOCS_DIR = process.env.SHOTS_DIR ? path.resolve(process.env.SHOTS_DIR) : path.resolve(__dirname, '../../docs');
const THEMES = (process.env.THEMES || 'dark,light').split(',').map(s => s.trim()).filter(Boolean);
const APK = process.env.APK || '';

let serial = process.env.ADB_SERIAL || '';
let pkg = '';

function delay(ms) {
    return new Promise(resolve => setTimeout(resolve, ms));
}

function adbArgs(...args) {
    return serial ? ['-s', serial, ...args] : args;
}

function adb(...args) {
    return execFileSync(ADB, adbArgs(...args), { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
}

function adbOk(...args) {
    try {
        return adb(...args);
    } catch {
        return '';
    }
}

function adbStream(...args) {
    const result = spawnSync(ADB, adbArgs(...args), { maxBuffer: 64 * 1024 * 1024 });
    if (result.status !== 0) {
        throw new Error(`adb ${args.join(' ')} failed: ${result.stderr?.toString() || result.error?.message || 'unknown error'}`);
    }
    return result.stdout;
}

function resolveSerial() {
    if (serial) return;
    const lines = adb('devices').split('\n').slice(1)
        .map(l => l.trim()).filter(Boolean)
        .map(l => l.split(/\s+/));
    const ready = lines.filter(([, state]) => state === 'device');
    if (ready.length === 1) {
        serial = ready[0][0];
    } else if (ready.length === 0) {
        throw new Error('No device in state "device". Check for an unauthorized device and that only one adb server is running.');
    } else {
        throw new Error(`Multiple devices attached (${ready.map(([s]) => s).join(', ')}). Set ADB_SERIAL to the phone's serial.`);
    }
    console.log(`Using device: ${serial}`);
}

function resolvePackage() {
    const packages = adb('shell', 'pm', 'list', 'packages').split('\n').map(l => l.replace('package:', '').trim());
    if (packages.includes('dev.karoly.physiquinator.debug')) {
        pkg = 'dev.karoly.physiquinator.debug';
    } else if (packages.includes('dev.karoly.physiquinator')) {
        pkg = 'dev.karoly.physiquinator';
    } else {
        throw new Error('Physiquinator is not installed. Install a debug build first, e.g.:\n  dotnet build -f net11.0-android\n  adb install -r bin/Debug/net11.0-android/dev.karoly.physiquinator.debug-Signed.apk');
    }
    console.log(`Using package: ${pkg}`);
}

function installApkIfRequested() {
    if (!APK) return;
    let apkPath = path.resolve(APK);
    // A Windows adb.exe cannot read Linux paths under WSL2 interop.
    if (ADB.endsWith('.exe')) {
        try {
            apkPath = execFileSync('wslpath', ['-w', apkPath], { encoding: 'utf8' }).trim();
        } catch {}
    }
    console.log(`Installing ${apkPath}...`);
    adb('install', '-r', apkPath);
}

function grantPermissions() {
    // SYSTEM_ALERT_WINDOW is an appop, not a runtime permission. Granting it
    // here also keeps the Workout page "Grant permission" banner away, so the
    // run never lands in the system settings screen.
    adbOk('shell', 'appops', 'set', '--uid', pkg, 'SYSTEM_ALERT_WINDOW', 'allow');
    adbOk('shell', 'appops', 'set', pkg, 'SYSTEM_ALERT_WINDOW', 'allow');
    adbOk('shell', 'pm', 'grant', pkg, 'android.permission.POST_NOTIFICATIONS');
    adbOk('shell', 'appops', 'set', '--uid', pkg, 'SCHEDULE_EXACT_ALARM', 'allow');
}

let screenW = 1080;
let screenH = 2400;

function initScreenSize() {
    const out = adb('shell', 'wm', 'size');
    const m = out.match(/(\d+)x(\d+)\s*$/m) || out.match(/(\d+)x(\d+)/);
    if (m) {
        screenW = Number(m[1]);
        screenH = Number(m[2]);
    }
    console.log(`Screen size: ${screenW}x${screenH}`);
}

// Overlay windows do not appear in uiautomator dumps on Samsung devices, so
// overlay controls are tapped by coordinate. Fractions are calibrated on a
// Galaxy A71 (1080x2400 @ 420dpi) against RestOverlayService's layout: the
// expanded plate is centered at the top, the compact plate snaps right.
const TAP = {
    expandedOpen: [0.669, 0.065],
    expandedCollapse: [0.769, 0.065],
    expandedSkip: [0.770, 0.344],
    compactExpand: [0.830, 0.063],
};

async function tapFraction([fx, fy], label) {
    const x = Math.round(fx * screenW);
    const y = Math.round(fy * screenH);
    console.log(`Tapping overlay ${label} @${x},${y}`);
    adb('shell', 'input', 'tap', String(x), String(y));
    await delay(2000);
}

function launchApp() {
    const resolved = adb('shell', 'cmd', 'package', 'resolve-activity', '--brief',
        '-a', 'android.intent.action.MAIN', '-c', 'android.intent.category.LAUNCHER', pkg);
    const activity = resolved.split('\n').map(l => l.trim()).filter(l => l.includes('/')).pop();
    if (!activity) throw new Error(`Could not resolve launcher activity for ${pkg}:\n${resolved}`);
    console.log(`Launching ${activity}...`);
    adb('shell', 'am', 'start', '-W', '-n', activity);
}

// --- uiautomator helpers ---------------------------------------------------

function dumpNodes() {
    adbOk('shell', 'uiautomator', 'dump', '/sdcard/physiquinator-shot.xml');
    const xml = adbStream('exec-out', 'cat', '/sdcard/physiquinator-shot.xml').toString('utf8');
    const nodes = [];
    for (const match of xml.matchAll(/<node\b([^>]*)>/g)) {
        const attrs = match[1];
        const attr = (name) => {
            const m = attrs.match(new RegExp(`${name}="([^"]*)"`));
            return m ? m[1] : '';
        };
        const bounds = attr('bounds').match(/\[(\d+),(\d+)\]\[(\d+),(\d+)\]/);
        if (!bounds) continue;
        const [, x1, y1, x2, y2] = bounds.map(Number);
        nodes.push({
            text: attr('text'),
            desc: attr('content-desc'),
            cx: Math.round((x1 + x2) / 2),
            cy: Math.round((y1 + y2) / 2),
        });
    }
    return nodes;
}

async function waitForNode(predicate, label, timeoutMs = 30000) {
    const started = Date.now();
    let lastNodes = [];
    while (Date.now() - started < timeoutMs) {
        lastNodes = dumpNodes();
        const hit = lastNodes.find(predicate);
        if (hit) return hit;
        await delay(1500);
    }
    const summary = lastNodes.slice(0, 40)
        .map(n => `  text="${n.text}" desc="${n.desc}" @${n.cx},${n.cy}`)
        .join('\n');
    throw new Error(`Timed out waiting for ${label}. Last hierarchy (first 40 nodes):\n${summary}`);
}

async function tryTap(predicate, label, timeoutMs) {
    try {
        const node = await waitForNode(predicate, label, timeoutMs);
        console.log(`Tapping ${label} -> "${node.text || node.desc}" @${node.cx},${node.cy}`);
        adb('shell', 'input', 'tap', String(node.cx), String(node.cy));
        await delay(1500);
        return true;
    } catch {
        console.log(`Not found (skipping): ${label}`);
        return false;
    }
}

const byText = (re) => (n) => re.test(n.text);
const byDesc = (re) => (n) => re.test(n.desc);
const byTextOrDesc = (re) => (n) => re.test(n.text) || re.test(n.desc);

function screencap(name) {
    const filepath = path.join(DOCS_DIR, name);
    fs.writeFileSync(filepath, adbStream('exec-out', 'screencap', '-p'));
    console.log(`Capturing screenshot: ${name} (${fs.statSync(filepath).size} bytes)`);
}

async function dismissOnboarding() {
    // Native onboarding confirms with a bare "START" button.
    await tryTap(byText(/^START$/i), 'onboarding "START"', 15000);
}

async function discardActiveWorkoutIfAny() {
    const tapped = await tryTap(byTextOrDesc(/discard/i), 'home discard hero', 5000);
    if (tapped) {
        await tryTap(byText(/^DISCARD WORKOUT$/i), 'confirm "DISCARD WORKOUT"', 8000);
    }
}

async function startWorkout() {
    const start = await waitForNode(byDesc(/^Start /), 'plan Start button', 60000);
    console.log(`Tapping Start -> "${start.desc}" @${start.cx},${start.cy}`);
    adb('shell', 'input', 'tap', String(start.cx), String(start.cy));
    await waitForNode(byTextOrDesc(/^(Log|Log set.*)$/), 'workout Log button', 30000);
    await delay(1000);
}

async function logSetAndBackground() {
    const log = dumpNodes().find(byTextOrDesc(/^Log set|^LOG$|^Log$/));
    if (!log) throw new Error('Workout Log button not found to start the rest timer.');
    console.log(`Tapping Log -> "${log.text || log.desc}" @${log.cx},${log.cy}`);
    adb('shell', 'input', 'tap', String(log.cx), String(log.cy));
    await delay(2500);
    console.log('Pressing Home so the overlay floats over the launcher...');
    adb('shell', 'input', 'keyevent', 'KEYCODE_HOME');
    await delay(2000);
}

async function captureResting(theme) {
    await delay(800);
    screencap(`overlay-expanded-${theme}.png`);

    await tapFraction(TAP.expandedCollapse, 'collapse');
    screencap(`overlay-compact-${theme}.png`);

    await tapFraction(TAP.compactExpand, 'expand');
}

async function captureReady(theme) {
    // Skip ends the countdown; if it already expired, this tap lands below
    // the LOG button in the ready plate and does nothing, which is fine.
    await tapFraction(TAP.expandedSkip, 'skip rest');
    screencap(`overlay-ready-${theme}.png`);

    await tapFraction(TAP.expandedCollapse, 'collapse');
    screencap(`overlay-compact-ready-${theme}.png`);

    // Restore expanded mode so the preference ends where it started.
    await tapFraction(TAP.compactExpand, 'expand (restore)');
}

// Gets to Home from wherever the app resumes. The Workout page hides the
// nav pill, so leaving a resumed workout goes through BACK + LEAVE WORKOUT
// (only when no Start button is showing, so BACK never exits from Home).
async function goHome() {
    await tryTap(byTextOrDesc(/^Home$/i), 'nav "Home"', 8000);
    await delay(1200);
    if (!dumpNodes().some(byDesc(/^Start /))) {
        adb('shell', 'input', 'keyevent', 'KEYCODE_BACK');
        await delay(1500);
        await tryTap(byText(/^LEAVE WORKOUT$/i), '"LEAVE WORKOUT"', 8000);
        await delay(1500);
    }
    await discardActiveWorkoutIfAny();
}

async function setTheme(theme) {
    const target = theme === 'light' ? 'Tokyo Night Light' : 'Tokyo Night';
    // Grid buttons expose concatenated text ("AaTokyo NightTOKYO NIGHT":
    // preview glyph + name + family tag), so match that shape per theme.
    const buttonText = new RegExp(`^Aa${target}TOKYO NIGHT$`);
    console.log(`Switching theme to ${target} in Settings...`);
    await tryTap(byTextOrDesc(/Settings/i), 'nav "Settings"', 20000);
    await delay(1500);
    // Appearance starts collapsed behind its panel header.
    await tryTap(byText(/^APPEARANCE$/), 'Appearance panel', 10000);
    await delay(1500);
    // The theme grid can sit below the fold; scroll the panel until it shows.
    for (let attempt = 0; attempt < 8; attempt++) {
        const hit = dumpNodes().find(n => buttonText.test(n.text) || n.desc === target);
        if (hit) {
            console.log(`Tapping theme "${target}" @${hit.cx},${hit.cy}`);
            adb('shell', 'input', 'tap', String(hit.cx), String(hit.cy));
            break;
        }
        if (attempt === 7) throw new Error(`Theme "${target}" not found in Settings`);
        adb('shell', 'input', 'swipe', String(screenW / 2), String(screenH * 0.75), String(screenW / 2), String(screenH * 0.4), '300');
        await delay(1200);
    }
    await delay(1500);
    await tryTap(byTextOrDesc(/^Home$/i), 'nav "Home"', 15000);
    await delay(1500);
}

async function runThemePass(theme) {
    console.log(`--- OVERLAY PASS: ${theme.toUpperCase()} ---`);
    await goHome();
    await setTheme(theme);
    await startWorkout();
    await logSetAndBackground();
    await captureResting(theme);
    await captureReady(theme);

    // Leave the phone clean: reopen the app, discard the workout.
    await tapFraction(TAP.expandedOpen, 'open app');
    launchApp();
    await delay(3000);
    await goHome();
}

async function run() {
    if (!fs.existsSync(DOCS_DIR)) {
        fs.mkdirSync(DOCS_DIR, { recursive: true });
    }
    resolveSerial();
    installApkIfRequested();
    resolvePackage();
    grantPermissions();
    initScreenSize();

    console.log('--- STARTING OVERLAY CAPTURE ---');
    launchApp();
    // First launch seeds demo data behind the splash; the Start button only
    // appears once Home has loaded, so dismissOnboarding waits inside it.
    await dismissOnboarding();
    // A resumed workout lands on the Workout page, not Home.
    await goHome();
    await waitForNode(byDesc(/^Start /), 'plan Start button (Home loaded)', 90000);

    for (const theme of THEMES) {
        await runThemePass(theme);
    }
    console.log('All overlay screenshots captured successfully!');
}

run().catch(err => {
    console.error('An error occurred during overlay screenshot generation:', err);
    process.exitCode = 1;
});


