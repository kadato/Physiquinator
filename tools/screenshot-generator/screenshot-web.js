// Screenshot generator for the Physiquinator web host (Linux/macOS/Windows).
// Drives Physiquinator.Web over plain HTTP instead of the MAUI exe over WebView2 CDP.
//
// Usage:
//   node screenshot-web.js                 # writes to ../../docs
//   SHOTS_DIR=/tmp/shots node screenshot-web.js
//   SHOTS_THEMES=dark SHOTS_SCREENS=home,settings node screenshot-web.js
//   SHOTS_BASE_URL=http://localhost:5000 SHOTS_THEMES=dark SHOTS_SCREENS=home node screenshot-web.js
const { chromium } = require('playwright');
const { spawn } = require('child_process');
const path = require('path');
const fs = require('fs');
const http = require('http');

const EXTERNAL_BASE_URL = process.env.SHOTS_BASE_URL || '';
const PORT = Number(process.env.SHOT_WEB_PORT || 9255);
const BASE_URL = EXTERNAL_BASE_URL || `http://localhost:${PORT}`;
// Overridable because 9099 can be taken outside WSL by an earlier Windows run.
const AI_PORT = Number(process.env.MOCK_AI_PORT || 9099);
const CSPROJ_PATH = path.resolve(__dirname, '../../Physiquinator.Web/Physiquinator.Web.csproj');
const DOCS_DIR = process.env.SHOTS_DIR ? path.resolve(process.env.SHOTS_DIR) : path.resolve(__dirname, '../../docs');
const TEMP_DATA_DIR = path.resolve(__dirname, './temp-web-data');
const ALLOWED_THEMES = ['dark', 'light'];
const REQUESTED_THEMES = (process.env.SHOTS_THEMES || '')
    .split(',')
    .map(s => s.trim().toLowerCase())
    .filter(s => ALLOWED_THEMES.includes(s));
const THEMES = REQUESTED_THEMES.length > 0 ? REQUESTED_THEMES : ALLOWED_THEMES;
const REQUESTED_SCREENS = (process.env.SHOTS_SCREENS || '')
    .split(',')
    .map(s => s.trim().toLowerCase())
    .filter(Boolean);
const wantScreen = (name) => REQUESTED_SCREENS.length === 0 || REQUESTED_SCREENS.includes(name);

let webProcess;
let mockAiServer;

// Stable identifier from DemoDataIds.cs
const PUSH_PLAN_ID = 'dead0000-0000-4000-8000-000000000001';

async function delay(ms) {
    return new Promise(resolve => setTimeout(resolve, ms));
}

async function blazorNavigate(page, relativeUrl) {
    console.log(`Navigating client-side to: ${relativeUrl}`);
    await page.evaluate((url) => {
        const anchor = document.createElement('a');
        anchor.href = url;
        anchor.style.display = 'none';
        document.body.appendChild(anchor);
        anchor.click();
        anchor.remove();
    }, relativeUrl);
}

function startMockAiServer(port) {
    mockAiServer = http.createServer((req, res) => {
        if (req.method === 'POST' && req.url === '/v1/chat/completions') {
            let body = '';
            req.on('data', chunk => { body += chunk; });
            req.on('end', () => {
                res.writeHead(200, {
                    'Content-Type': 'text/event-stream',
                    'Cache-Control': 'no-cache',
                    'Connection': 'keep-alive'
                });

                let userPrompt = '';
                try {
                    const payload = JSON.parse(body);
                    const userMsg = payload.messages.find(m => m.role === 'user');
                    if (userMsg) userPrompt = userMsg.content;
                } catch (e) {
                    console.error('Failed to parse request JSON:', e);
                }

                let responseText = 'Sure! Here is a recommended progressive overload plan...';
                if (userPrompt.includes('progressive overload') || userPrompt.includes('Overload')) {
                    responseText = "Based on your last session for **Bench Press** (100kg for 3 sets of 5 reps, RPE 8.5), I recommend increasing the weight to **102.5kg** for your next workout, aiming for 5 reps on the first set. For **Squats**, since you completed all reps at 120kg, let's increase to **125kg** or add 1 rep to each set.";
                } else if (userPrompt.includes('stats') || userPrompt.includes('Stats')) {
                    responseText = 'Here are your stats for the last 4 weeks:\n- **Volume**: +12% increase\n- **Frequency**: 3.2 workouts/week average\n- **Bench Press 1RM**: Estimated at 116kg (New PR!)';
                }

                const words = responseText.split(' ');
                let index = 0;

                function sendChunk() {
                    if (index < words.length) {
                        const chunkText = words[index] + (index === words.length - 1 ? '' : ' ');
                        const data = { choices: [{ delta: { content: chunkText } }] };
                        res.write(`data: ${JSON.stringify(data)}\n\n`);
                        index++;
                        setTimeout(sendChunk, 5);
                    } else {
                        res.write('data: [DONE]\n\n');
                        res.end();
                    }
                }

                sendChunk();
            });
        } else {
            res.writeHead(404);
            res.end();
        }
    });
    mockAiServer.listen(port, '127.0.0.1', () => {
        console.log(`Mock AI completion server listening on port ${port}`);
    });
}

function waitForHealth(url, timeoutMs) {
    const started = Date.now();
    return new Promise((resolve, reject) => {
        const attempt = () => {
            http.get(url, res => {
                res.resume();
                if (res.statusCode === 200) return resolve();
                retry();
            }).on('error', retry);
        };
        const retry = () => {
            if (Date.now() - started > timeoutMs) return reject(new Error('Web host did not become healthy in time.'));
            setTimeout(attempt, 150);
        };
        attempt();
    });
}

async function startWebHost() {
    if (EXTERNAL_BASE_URL) {
        console.log(`Reusing external web host at ${BASE_URL}...`);
        await waitForHealth(`${BASE_URL}/healthz`, 15000);
        return;
    }
    console.log('Starting Physiquinator.Web...');
    webProcess = spawn('dotnet', ['run', '--project', CSPROJ_PATH, '--no-build', '--no-restore', `--urls=http://localhost:${PORT}`], {
        env: {
            ...process.env,
            ASPNETCORE_ENVIRONMENT: 'Development',
            PHYSIQUINATOR_DB_DIR: TEMP_DATA_DIR
        },
        detached: false,
        stdio: ['ignore', 'pipe', 'pipe']
    });
    // Fail fast when the host dies on startup (usually a stale process still
    // holding PORT). Without this, waitForHealth can pass against the stale
    // host and every capture silently shows another run's dirty database.
    let exitedEarly = null;
    webProcess.on('exit', (code) => { exitedEarly = code; });
    webProcess.stdout.on('data', d => process.stdout.write(`[WEB] ${d}`));
    webProcess.stderr.on('data', d => process.stderr.write(`[WEB] ${d}`));
    await waitForHealth(`${BASE_URL}/healthz`, 90000);
    if (exitedEarly !== null) {
        throw new Error(`Web host exited with code ${exitedEarly}; is port ${PORT} already in use?`);
    }
    console.log('Web host is healthy.');
}

async function stopWebHost() {
    if (!webProcess) return;
    try {
        webProcess.kill();
    } catch {}
    webProcess = null;
    // Give the port a moment to free up.
    await delay(500);
}

// Dismisses the seeded-data onboarding dialog when it is up.
async function dismissOnboarding(page) {
    try {
        const btn = page.getByRole('button', { name: /get started/i });
        await btn.click({ timeout: 4000 });
        await delay(800);
        console.log('Dismissed onboarding dialog.');
    } catch {
        console.log('No onboarding dialog detected.');
    }
}

async function loginWithDemo(page) {
    console.log('Opening the app and logging in through the demo account...');
    await page.goto(BASE_URL, { waitUntil: 'domcontentloaded' });

    // A cookie from an earlier pass may still be valid; only the fresh case
    // shows the login panel.
    const loginVisible = await page.getByRole('button', { name: /explore demo/i })
        .waitFor({ state: 'visible', timeout: 8000 })
        .then(() => true)
        .catch(() => false);

    if (loginVisible) {
        await page.getByRole('button', { name: /explore demo/i }).click();
    } else {
        console.log('Existing session cookie still valid, skipping login.');
    }

    await page.waitForSelector('.app-shell', { timeout: 90000 });
    try {
        await page.waitForSelector('.app-startup-overlay', { state: 'detached', timeout: 30000 });
    } catch {
        console.log('Startup overlay was not shown or did not disappear in time.');
    }
    await dismissOnboarding(page);
    await page.setViewportSize({ width: 390, height: 844 });
    await delay(1000);
}

// Clicks away any visible MudBlazor snackbars via their close buttons, then
// waits until none remain. The provider element itself stays in the DOM, so
// waiting for `.mud-snackbar` detached never resolves; close them instead.
async function dismissSnackbars(page, waitForAppearMs = 0) {
    if (waitForAppearMs > 0) {
        await page.waitForSelector('.mud-snackbar-content, .mud-alert', { state: 'visible', timeout: waitForAppearMs }).catch(() => {});
    }
    for (let i = 0; i < 5; i++) {
        const closeBtn = page.locator('.mud-snackbar button').first();
        const visible = await closeBtn.isVisible().catch(() => false);
        if (!visible) break;
        await closeBtn.click().catch(() => {});
        await delay(100);
    }
    const stillVisible = await page.evaluate(
        () => Boolean(document.querySelector('.mud-snackbar .mud-snackbar-content, .mud-snackbar .mud-alert'))
    ).catch(() => false);
    if (stillVisible) {
        await page.waitForFunction(
            () => !document.querySelector('.mud-snackbar .mud-snackbar-content, .mud-snackbar .mud-alert'),
            { timeout: 3000 }
        ).catch(() => {});
    }
}

// Configures the AI provider once so quick actions work against the mock server.
async function configureAiSettings(page) {
    console.log('Configuring AI settings against the mock server...');
    await blazorNavigate(page, '/settings');
    await page.locator('.settings-tab:has-text("AI")').click();
    await page.getByLabel('API Base URL').waitFor({ state: 'visible', timeout: 10000 });

    // Ensure the assistant is enabled - toggle if the switch is off
    try {
        const enableSwitch = page.locator('.mud-switch:has-text("Enable AI Assistant") input');
        const isChecked = await enableSwitch.isChecked({ timeout: 2000 }).catch(() => null);
        if (isChecked === false) {
            await page.locator('.mud-switch:has-text("Enable AI Assistant")').click();
            await delay(300);
        }
    } catch {}

    // Provider preset resets BaseUrl when changed, so select Custom before
    // filling the mock server URL and API key.
    try {
        await page.getByLabel('Provider preset').click({ timeout: 5000 });
        await page.locator('.mud-list-item:has-text("Custom, OpenAI compatible")').click({ timeout: 5000 });
        await delay(500);
    } catch {
        console.log('Provider preset select not found, keeping default.');
    }
    // A preset miss leaves the MudSelect popover open over the form, which
    // then intercepts every later click. Close it either way.
    await page.keyboard.press('Escape');
    await delay(400);

    await page.getByLabel('API Base URL').fill(`http://127.0.0.1:${AI_PORT}/v1`);
    await page.getByLabel('API Key', { exact: false }).fill('dummy-key-for-screenshots');

    // The model field in Settings.razor accepts a search filter or a custom model ID.
    const modelFilter = page.getByLabel('Search models or enter custom ID');
    if (await modelFilter.isVisible().catch(() => false)) {
        await modelFilter.fill('gpt-4o-mini');
        await delay(300);
        const customBtn = page.locator('.ai-model-custom-btn');
        if (await customBtn.isVisible().catch(() => false)) {
            // The model dropdown popover can still cover this button; a
            // direct DOM click applies the custom ID regardless.
            await customBtn.evaluate(el => el.click());
            await delay(300);
        }
    }
    await page.getByRole('button', { name: 'Save settings' }).click();
    await dismissSnackbars(page, 1500);
    await delay(150);
    console.log('AI settings saved.');
}

async function selectTheme(page, themeName) {
    console.log(`Setting theme preference to: ${themeName}...`);

    await blazorNavigate(page, '/settings');
    // Revisiting /settings while already there keeps the active tab, so pin
    // the General tab where the Appearance panel lives.
    await page.locator('.settings-tab:has-text("General")').click();
    const targetLabel = themeName === 'light' ? 'Tokyo Night Light' : 'Tokyo Night';
    await page.waitForSelector('.theme-grid', { timeout: 10000 }).catch(async () => {
        await page.locator('.settings-panel:has-text("Appearance") .mud-expand-panel-header').click();
        await page.waitForSelector('.theme-grid', { timeout: 10000 });
    });
    await delay(500);

    // The Appearance panel offers both a MudSelect dropdown and a theme-grid
    // of buttons. Click the grid button directly: it is stable and avoids
    // dropdown text that changes with theme renames.
    await page.locator(`button.theme-option[aria-label="${targetLabel}"]`).click();
    await dismissSnackbars(page, 1500);
    await delay(200);
}

async function capture(page, name) {
    const filepath = path.join(DOCS_DIR, name);
    console.log(`Capturing screenshot: ${name}`);

    await dismissSnackbars(page);
    // Settle layout, park at the top of the scroll container, and move the
    // pointer off any hoverable card so hover states don't leak into shots.
    // Scroll twice: late-rendering lists can shift content under us, and
    // Blazor's scroll restoration can re-apply an offset after navigation.
    for (let i = 0; i < 2; i++) {
        await page.evaluate(() => {
            const scroller = document.querySelector('.app-main-scroll');
            if (scroller) scroller.scrollTo(0, 0);
            window.scrollTo(0, 0);
        });
        await delay(100);
    }
    await page.mouse.move(0, 0);
    await delay(100);
    // Hide scrollbar briefly for a cleaner screenshot
    await page.evaluate(() => {
        document.documentElement.style.overflow = 'hidden';
        if (document.body) document.body.style.overflow = 'hidden';
    });

    await page.screenshot({ path: filepath, animations: 'disabled' });

    await page.evaluate(() => {
        document.documentElement.style.overflow = '';
        if (document.body) document.body.style.overflow = '';
    });
}

// Starts each theme pass from an identical state: the web host holds chat
// history and AI settings in memory, so restarting it clears both. The demo
// account database lives on disk, so wipe it too; the host reseeds on next
// launch. Any active workout therefore starts from the same seeded plans.
async function beginPass(page) {
    await stopWebHost();
    try {
        fs.rmSync(TEMP_DATA_DIR, { recursive: true, force: true });
    } catch {}
    fs.mkdirSync(TEMP_DATA_DIR, { recursive: true });
    // The web host mirrors its SQLite files into the browser's IndexedDB and
    // restores them on page load, so a server-side wipe alone resurrects the
    // previous pass. Clear browser storage before logging in fresh.
    try {
        await page.context().clearCookies();
    } catch {}
    await page.evaluate(async () => {
        try {
            const dbs = await indexedDB.databases();
            await Promise.all(dbs.map(d => d.name ? new Promise(res => {
                const req = indexedDB.deleteDatabase(d.name);
                req.onsuccess = req.onerror = req.onblocked = () => res();
            }) : Promise.resolve()));
        } catch {}
        try { localStorage.clear(); sessionStorage.clear(); } catch {}
    }).catch(() => {});
    await startWebHost();
    await loginWithDemo(page);

    // Drop any workout left running by the previous pass.
    try {
        await page.locator('.home-hero__discard').click({ timeout: 3000 });
        await page.getByRole('button', { name: 'Discard', exact: true }).click({ timeout: 5000 });
        await delay(800);
        console.log('Discarded the previous pass workout.');
    } catch {
        console.log('No active workout hero to discard.');
    }
}

// Clears AI chat history through its confirmation dialog when messages exist.
async function clearAiHistory(page) {
    try {
        await blazorNavigate(page, '/ai');
        await page.waitForSelector('.ai-chat-messages', { timeout: 10000 });
        await page.locator('.ai-clear-btn').click({ timeout: 4000 });
        await page.getByRole('button', { name: 'Clear history', exact: true }).click({ timeout: 5000 });
        await delay(600);
        console.log('Cleared AI chat history.');
    } catch {
        console.log('No AI chat history to clear.');
    }
}

if (!fs.existsSync(DOCS_DIR)) {
    fs.mkdirSync(DOCS_DIR, { recursive: true });
}

// Fresh database directory per run so captures always show the seeded demo state.
if (fs.existsSync(TEMP_DATA_DIR)) {
    console.log('Cleaning up previous temp web data...');
    try {
        fs.rmSync(TEMP_DATA_DIR, { recursive: true, force: true });
    } catch (e) {
        console.warn('Could not fully clean temp data dir: ', e.message);
    }
}
fs.mkdirSync(TEMP_DATA_DIR, { recursive: true });

async function run() {
    startMockAiServer(AI_PORT);

    try {
        console.log('--- STARTING SCREENSHOT CAPTURE ---');
        await startWebHost();

        const browser = await chromium.launch({ headless: true });
        const context = await browser.newContext({
            viewport: { width: 390, height: 844 },
            deviceScaleFactor: 1,
            locale: 'en-US'
        });
        const page = await context.newPage();
        page.on('pageerror', err => console.error('[PAGE EXCEPTION]', err.stack || err.message));

        await loginWithDemo(page);
        if (wantScreen('ai-chat')) {
            await configureAiSettings(page);
        }

        const needsCleanHostReset = !EXTERNAL_BASE_URL && (wantScreen('rest-timer') || wantScreen('ai-chat'));
        for (const [index, theme] of THEMES.entries()) {
            if (index > 0 && needsCleanHostReset) {
                // Fresh in-memory state per pass: chat history, AI settings,
                // and theme preference all reset with the host.
                console.log('--- RESTARTING WEB HOST FOR A CLEAN PASS ---');
                await beginPass(page);
                if (wantScreen('ai-chat')) {
                    await configureAiSettings(page);
                }
            }
            console.log(`--- CAPTURING ${theme.toUpperCase()} THEME SCREENSHOTS ---`);

            await selectTheme(page, theme);

            // Settings screen
            if (wantScreen('settings')) {
                await capture(page, `settings-${theme}.png`);
            }

            // Home screen
            if (wantScreen('home')) {
                await blazorNavigate(page, '/');
                await page.waitForSelector('.home-page', { timeout: 10000 });
                await delay(500);
                await capture(page, `home-${theme}.png`);
            }

            // Create Plan screen
            if (wantScreen('create-plan')) {
                await blazorNavigate(page, '/plan');
                await page.waitForSelector('.plan-page', { timeout: 10000 });
                await page.fill('.plan-details-card input[type="text"]', 'My Custom Workout');
                await page.fill('input[placeholder="Add exercise…"]', 'Squats');
                await page.click('.plan-add-exercise__btn');
                await page.waitForSelector('.plan-exercise-sheet', { timeout: 10000 });
                await delay(500);
                await page.click('.plan-exercise-sheet .dialog-confirm-btn');
                await page.waitForSelector('.plan-exercise-row', { timeout: 10000 });
                await delay(500);
                await page.mouse.move(0, 0);
                await delay(200);
                await capture(page, `create-plan-${theme}.png`);
            }

            // Edit Plan screen (navigate home first so the editor re-initializes)
            if (wantScreen('edit-plan')) {
                await blazorNavigate(page, '/');
                await delay(300);
                await blazorNavigate(page, `/plan/${PUSH_PLAN_ID}`);
                await page.waitForSelector('.plan-page', { timeout: 10000 });
                await delay(500);
                await page.mouse.move(0, 0);
                await delay(200);
                await capture(page, `edit-plan-${theme}.png`);
            }

            // History screen and Session Details
            if (wantScreen('history') || wantScreen('session-details')) {
                await blazorNavigate(page, '/history');
                await page.waitForSelector('.history-activity-details', { timeout: 10000 });
                await page.evaluate(() => {
                    const details = document.querySelector('.history-activity-details');
                    if (details) details.open = true;
                    const el = document.querySelector('.history-heatmap-panel div');
                    if (el) el.scrollLeft = el.scrollWidth;
                });
                await page.waitForSelector('.history-heatmap-panel', { timeout: 10000 });
                await delay(500);
                if (wantScreen('history')) {
                    await capture(page, `history-${theme}.png`);
                }

                if (wantScreen('session-details')) {
                    // Session Details (second history card is a completed session)
                    const cards = page.locator('.history-session-card');
                    await cards.nth(1).click();
                    await page.waitForSelector('.session-details-page, .mud-paper', { timeout: 10000 });
                    await delay(500);
                    await capture(page, `session-details-${theme}.png`);
                }
            }

            // Exercise Progression screen
            if (wantScreen('exercise-progression')) {
                await blazorNavigate(page, `/history/exercise-progress/${PUSH_PLAN_ID}/Bench Press`);
                await page.waitForSelector('.exercise-progress-chart, .premium-table', { timeout: 15000 });
                await delay(1000);
                await capture(page, `exercise-progression-${theme}.png`);
            }

            // Active Workout rest timer - brutal deck layout
            if (wantScreen('rest-timer')) {
                await blazorNavigate(page, `/workout/${PUSH_PLAN_ID}`);
                await page.waitForSelector('.workout-brutal', { timeout: 15000 });
                await page.waitForSelector('.workout-focus__log', { timeout: 10000 });
                await delay(500);

                // Log a set to start the rest timer
                await page.click('.workout-focus__log');
                await page.waitForSelector('.rest-timer-panel', { timeout: 10000 });
                await delay(500);
                await capture(page, `rest-timer-${theme}.png`);

                // Skip the rest timer before moving on
                try {
                    await page.click('button[aria-label="Skip rest"]');
                    await delay(500);
                } catch {
                    console.log('Rest timer already gone.');
                }
            }

            // AI assistant chat while in use
            if (wantScreen('ai-chat')) {
                await blazorNavigate(page, '/ai');
                await page.waitForSelector('.ai-chat-messages', { timeout: 10000 });
                await delay(500);
                // Clear leftover conversation so the quick-action chips render again
                await clearAiHistory(page);
                await page.click('.ai-quick-btn:has-text("Progressive Overload")');
                try {
                    // Wait for the streamed response to finish, not just start.
                    await page.waitForSelector('.ai-msg__content:has-text("each set")', { timeout: 20000 });
                } catch {
                    await page.waitForSelector('.ai-msg__content', { timeout: 10000 });
                }
                await delay(1000);
                // Park the message list at the latest response so the capture
                // shows the answer and the composer, not stale top-of-chat.
                await page.evaluate(() => {
                    const list = document.querySelector('.ai-chat-messages');
                    if (list) list.scrollTo(0, list.scrollHeight);
                    const scroller = document.querySelector('.app-main-scroll');
                    if (scroller) scroller.scrollTo(0, scroller.scrollHeight);
                });
                await delay(400);
                await capture(page, `ai-chat-${theme}.png`);
            }
        }

        await browser.close();

        console.log('All screenshots captured successfully!');
    } catch (err) {
        console.error('An error occurred during screenshot generation:', err);
        process.exitCode = 1;
    } finally {
        if (webProcess) {
            try {
                webProcess.kill();
            } catch (e) {}
        }
        if (mockAiServer) {
            console.log('Stopping mock AI completion server...');
            mockAiServer.close();
        }

        try {
            fs.rmSync(TEMP_DATA_DIR, { recursive: true, force: true });
        } catch (e) {}
    }
}

run();
