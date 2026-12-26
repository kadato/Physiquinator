#!/usr/bin/env node
// Full a11y crawl: every route x light/dark, every dialog, workout flow states.
// Usage: node tools/web-e2e/a11y-full.mjs [--out path]
import { chromium } from '@playwright/test';
import {
  PUSH_PLAN,
  ROUTES,
  collectAxTreeViolations as collectAxTreeViolationsShared,
  collectDomViolations as collectDomViolationsShared,
  onboardingButton,
  waitForApp as waitForAppShared,
  writeReport,
} from './a11y-helpers.mjs';

const BASE = process.env.BASE_URL ?? 'http://127.0.0.1:5299';
const argIdx = process.argv.indexOf('--out');
const OUT = argIdx >= 0 ? process.argv[argIdx + 1] : '/tmp/opencode/a11y-full.json';

const THEMES = ['light', 'dark'];

const collectDomViolations = (page) => collectDomViolationsShared(page, 'full');
const collectAxTreeViolations = (page, context) => collectAxTreeViolationsShared(page, context, 'full');
const waitForApp = (page, options = {}) => waitForAppShared(page, { mode: 'full', ...options });

async function forceTheme(page, theme) {
  // Preference is per-profile; set all known keys then apply via app JS and reload if needed.
  await page.evaluate((t) => {
    try {
      const keys = [];
      for (let i = 0; i < localStorage.length; i++) { const k = localStorage.key(i); if (k && k.includes('physiquinator-theme-preference')) keys.push(k); }
      keys.forEach((k) => localStorage.setItem(k, t));
      localStorage.setItem('physiquinator-theme-preference', t);
    } catch {}
    try { if (window.physiquinatorTheme) window.physiquinatorTheme.setPreference(t); } catch {}
    try {
      document.documentElement.setAttribute('data-theme', t);
      document.documentElement.setAttribute('data-theme-mode', t === 'light' ? 'light' : 'dark');
    } catch {}
  }, theme);
  await page.waitForTimeout(800);
  const mode = await page.evaluate(() => ({ theme: document.documentElement.getAttribute('data-theme'), mode: document.documentElement.getAttribute('data-theme-mode') }));
  return mode;
}

async function auditPageState(page, context, name, path) {
  const result = { route: name, path, violations: [], warnings: [] };
  try { result.title = await page.title(); } catch { result.title = ''; }
  result.theme = await page.evaluate(() => ({ theme: document.documentElement.getAttribute('data-theme'), mode: document.documentElement.getAttribute('data-theme-mode') }));
  const dom = await collectDomViolations(page);
  result.violations.push(...dom);
  const ax = await collectAxTreeViolations(page, context);
  result.violations.push(...ax.filter((v) => v.rule !== 'landmark-main-ax' || !dom.some((d) => d.rule === 'landmark-main')));
  // Dialog focus check: if dialog open, active element should be inside dialog or overlay
  try {
    const dlg = await page.evaluate(() => {
      const d = [...document.querySelectorAll('.mud-dialog')].find((el) => el.getBoundingClientRect().width > 0);
      if (!d) return null;
      const active = document.activeElement;
      const inside = d.contains(active) || (active && active.closest && !!active.closest('.mud-overlay'));
      return { inside, activeTag: active ? active.tagName : 'none', activeText: (active?.outerHTML || '').slice(0, 200) };
    });
    if (dlg && !dlg.inside) result.warnings.push(`dialog focus outside: ${dlg.activeTag}`);
  } catch {}
  return result;
}

async function auditAndDismissOnboarding(page) {
  const violations = [];
  try {
    const gs = onboardingButton(page);
    if ((await gs.count()) > 0) {
      console.log('Auditing onboarding dialog...');
      violations.push(...(await collectDomViolations(page)));
      console.log(`onboarding: ${violations.length} violations`);
      violations.slice(0, 10).forEach((v) => console.log(`  - [${v.rule}] ${v.message}`));
      await gs.first().click({ timeout: 3000 }).catch(() => {});
      await page.waitForTimeout(800);
    }
  } catch (e) { console.log('onboarding check failed: ' + String(e).slice(0, 200)); }
  return violations;
}

async function main() {
  const browser = await chromium.launch({ headless: true, args: ['--no-sandbox', '--disable-dev-shm-usage'] });
  console.log(`Full crawl ${BASE} themes=${THEMES.join(',')}`);
  // Auth once (light), reuse cookies for both themes
  const authContext = await browser.newContext({ colorScheme: 'light' });
  const authPage = await authContext.newPage();
  let storagePath = null;
  await authPage.goto(BASE + '/', { waitUntil: 'domcontentloaded', timeout: 30000 });
  await waitForApp(authPage, { dismissOnboarding: false });
  let onboardingViolations = [];
  const demoBtn = authPage.getByRole('button', { name: /explore demo/i });
  if ((await demoBtn.count()) > 0) {
    await demoBtn.first().click();
    await authPage.getByText('Your plans').first().waitFor({ timeout: 60000 }).catch(() => {});
    await waitForApp(authPage, { dismissOnboarding: false });
    onboardingViolations = await auditAndDismissOnboarding(authPage);
    storagePath = '/tmp/opencode/a11y-storage.json';
    await authContext.storageState({ path: storagePath });
  } else {
    onboardingViolations = await auditAndDismissOnboarding(authPage);
    const hasApp = await authPage.evaluate(() => !!document.querySelector('.app-shell'));
    if (hasApp) { storagePath = '/tmp/opencode/a11y-storage.json'; await authContext.storageState({ path: storagePath }); }
  }
  await authContext.close();

  const results = [];
  if (onboardingViolations.length) results.push({ route: 'dialog-onboarding', path: '/', theme: 'light', violations: onboardingViolations, warnings: [], title: 'Onboarding' });

  for (const theme of THEMES) {
    const colorScheme = theme === 'light' ? 'light' : 'dark';
    // Routes
    for (const r of ROUTES) {
      const context = await browser.newContext(storagePath ? { storageState: storagePath, colorScheme } : { colorScheme });
      const page = await context.newPage();
      await page.setViewportSize({ width: 1280, height: 800 });
      try {
        if (r.clientSide) {
          await page.goto(BASE + '/', { waitUntil: 'domcontentloaded', timeout: 30000 });
          await waitForApp(page);
          await forceTheme(page, theme);
          await page.evaluate((p) => { if (window.Blazor && window.Blazor.navigateTo) window.Blazor.navigateTo(p); else location.href = p; }, r.path);
          await page.waitForTimeout(3500);
          await waitForApp(page);
          await forceTheme(page, theme);
        } else if (r.needsAuth === false) {
          await page.goto(BASE + r.path, { waitUntil: 'domcontentloaded', timeout: 30000 });
          await waitForApp(page);
          await forceTheme(page, theme);
          await page.reload({ waitUntil: 'domcontentloaded' }).catch(() => {});
          await waitForApp(page);
          await forceTheme(page, theme);
        } else {
          await page.goto(BASE + r.path, { waitUntil: 'domcontentloaded', timeout: 30000 });
          await waitForApp(page);
          await forceTheme(page, theme);
        }
        const res = await auditPageState(page, context, `${r.name}[${theme}]`, r.path);
        res.themeName = theme;
        results.push(res);
        console.log(`${res.route}: ${res.violations.length} violations theme=${JSON.stringify(res.theme)} title="${res.title}"`);
        res.violations.slice(0, 8).forEach((v) => console.log(`  - [${v.rule}] ${v.message}`));
      } catch (e) {
        results.push({ route: `${r.name}[${theme}]`, path: r.path, violations: [], warnings: [String(e).slice(0, 300)], title: '', themeName: theme });
      }
      await context.close();
    }

    // Dialogs per theme (authenticated)
    const dlgCtx = await browser.newContext(storagePath ? { storageState: storagePath, colorScheme } : { colorScheme });
    const dlgPage = await dlgCtx.newPage();
    await dlgPage.setViewportSize({ width: 1280, height: 800 });
    await dlgPage.goto(BASE + '/', { waitUntil: 'domcontentloaded', timeout: 30000 });
    await waitForApp(dlgPage);
    await forceTheme(dlgPage, theme);

    async function auditDialog(name, openFn) {
      try {
        await openFn();
        await dlgPage.waitForTimeout(1200);
        const hasDialog = await dlgPage.evaluate(() => !!document.querySelector('.mud-dialog'));
        if (!hasDialog) return { route: `${name}[${theme}]`, path: 'dialog-not-open', violations: [], warnings: ['dialog did not open'], title: '', themeName: theme };
        const res = await auditPageState(dlgPage, dlgCtx, `${name}[${theme}]`, 'dialog');
        res.themeName = theme;
        console.log(`${res.route}: ${res.violations.length} violations`);
        res.violations.slice(0, 8).forEach((v) => console.log(`  - [${v.rule}] ${v.message}`));
        await dlgPage.keyboard.press('Escape').catch(() => {});
        await dlgPage.waitForTimeout(800);
        return res;
      } catch (e) {
        return { route: `${name}[${theme}]`, path: 'dialog-error', violations: [], warnings: [String(e).slice(0, 300)], title: '', themeName: theme };
      }
    }

    // PlanExerciseSheet via /plan New plan Add exercise
    try {
      await dlgPage.goto(BASE + '/plan', { waitUntil: 'domcontentloaded', timeout: 30000 });
      await waitForApp(dlgPage);
      await forceTheme(dlgPage, theme);
      results.push(await auditDialog('dialog-plan-exercise-sheet', async () => {
        const btn = dlgPage.getByRole('button', { name: 'Add exercise' });
        if ((await btn.count()) > 0) await btn.first().click();
        else throw new Error('Add exercise not found');
        await dlgPage.waitForSelector('.mud-dialog', { timeout: 10000 });
      }));
    } catch (e) { results.push({ route: `dialog-plan-exercise-sheet[${theme}]`, path: '/plan', violations: [], warnings: [String(e).slice(0, 200)], title: '', themeName: theme }); }

    // ConfirmDialog via Settings remove all data (cancel after)
    try {
      await dlgPage.goto(BASE + '/settings', { waitUntil: 'domcontentloaded', timeout: 30000 });
      await waitForApp(dlgPage);
      await forceTheme(dlgPage, theme);
      results.push(await auditDialog('dialog-confirm-remove-data', async () => {
        // Expand Remove all data panel if needed and click its button
        const btn = dlgPage.getByRole('button', { name: /remove all data|delete all|erase/i });
        if ((await btn.count()) > 0) await btn.first().click();
        else {
          // Fallback: click any danger button
          const danger = dlgPage.locator('button:has-text("Remove"), button:has-text("Delete")');
          if ((await danger.count()) > 0) await danger.first().click();
          else throw new Error('remove button not found');
        }
        await dlgPage.waitForSelector('.mud-dialog', { timeout: 10000 });
      }));
    } catch (e) { results.push({ route: `dialog-confirm-remove-data[${theme}]`, path: '/settings', violations: [], warnings: [String(e).slice(0, 200)], title: '', themeName: theme }); }

    await dlgCtx.close();

    // Workout flow per theme (fresh workout each time)
    const wCtx = await browser.newContext(storagePath ? { storageState: storagePath, colorScheme } : { colorScheme });
    const wPage = await wCtx.newPage();
    await wPage.setViewportSize({ width: 1280, height: 800 });
    try {
      await wPage.goto(BASE + `/workout/${PUSH_PLAN}?forceNew=true`, { waitUntil: 'domcontentloaded', timeout: 30000 });
      await waitForApp(wPage);
      await forceTheme(wPage, theme);
      // focus state
      let res = await auditPageState(wPage, wCtx, `workout-focus[${theme}]`, 'workout');
      res.themeName = theme; results.push(res);
      console.log(`${res.route}: ${res.violations.length} violations`);
      res.violations.slice(0, 8).forEach((v) => console.log(`  - [${v.rule}] ${v.message}`));

      // menu open
      try {
        const menuBtn = wPage.locator('.workout-focus__menu-btn').first();
        if ((await menuBtn.count()) > 0) {
          await menuBtn.click();
          await wPage.waitForTimeout(1000);
          res = await auditPageState(wPage, wCtx, `workout-menu-open[${theme}]`, 'workout');
          res.themeName = theme; results.push(res);
          console.log(`${res.route}: ${res.violations.length}`);
          res.violations.slice(0, 8).forEach((v) => console.log(`  - [${v.rule}] ${v.message}`));
          await wPage.keyboard.press('Escape').catch(() => {});
          await wPage.waitForTimeout(600);
        }
      } catch (e) { results.push({ route: `workout-menu-open[${theme}]`, path: 'workout', violations: [], warnings: [String(e).slice(0, 200)], title: '', themeName: theme }); }

      // log set -> rest takeover
      try {
        const logBtn = wPage.locator('.workout-focus__log').first();
        if ((await logBtn.count()) > 0) {
          await logBtn.click();
          await wPage.waitForSelector('.workout-rest-takeover', { timeout: 15000 });
          await wPage.waitForTimeout(1000);
          res = await auditPageState(wPage, wCtx, `workout-rest[${theme}]`, 'workout');
          res.themeName = theme; results.push(res);
          console.log(`${res.route}: ${res.violations.length}`);
          res.violations.slice(0, 8).forEach((v) => console.log(`  - [${v.rule}] ${v.message}`));

          // skip rest -> back to focus (times-up path shares components; rest panel already audited)
          const skipBtn = wPage.getByRole('button', { name: 'Skip rest' });
          if ((await skipBtn.count()) > 0) { await skipBtn.first().click(); await wPage.waitForTimeout(1200); }
        }
      } catch (e) { results.push({ route: `workout-rest[${theme}]`, path: 'workout', violations: [], warnings: [String(e).slice(0, 300)], title: '', themeName: theme }); }

      // logged history expanded
      try {
        const summary = wPage.locator('.workout-focus__history-summary').first();
        if ((await summary.count()) > 0) {
          await summary.click();
          await wPage.waitForTimeout(800);
          res = await auditPageState(wPage, wCtx, `workout-history-expanded[${theme}]`, 'workout');
          res.themeName = theme; results.push(res);
          console.log(`${res.route}: ${res.violations.length}`);
        }
      } catch {}

      // end workout -> confirm -> summary dialog
      try {
        const endBtn = wPage.locator('.workout-actions__btn--end').first();
        if ((await endBtn.count()) > 0) {
          await endBtn.click();
          await wPage.waitForSelector('.mud-dialog', { timeout: 10000 });
          res = await auditPageState(wPage, wCtx, `workout-end-confirm[${theme}]`, 'workout');
          res.themeName = theme; results.push(res);
          console.log(`${res.route}: ${res.violations.length}`);
          res.violations.slice(0, 8).forEach((v) => console.log(`  - [${v.rule}] ${v.message}`));
          // Confirm end
          const confirm = wPage.getByRole('button', { name: /^End$/ });
          if ((await confirm.count()) > 0) await confirm.first().click();
          else { const b = wPage.locator('.mud-dialog .mud-button-filled-primary').first(); if ((await b.count()) > 0) await b.click(); }
          await wPage.waitForTimeout(2000);
          const hasSummary = await wPage.evaluate(() => !!document.querySelector('.mud-dialog'));
          if (hasSummary) {
            res = await auditPageState(wPage, wCtx, `workout-summary-dialog[${theme}]`, 'workout');
            res.themeName = theme; results.push(res);
            console.log(`${res.route}: ${res.violations.length}`);
            res.violations.slice(0, 8).forEach((v) => console.log(`  - [${v.rule}] ${v.message}`));
          }
        }
      } catch (e) { results.push({ route: `workout-end-confirm[${theme}]`, path: 'workout', violations: [], warnings: [String(e).slice(0, 300)], title: '', themeName: theme }); }
    } catch (e) {
      results.push({ route: `workout-focus[${theme}]`, path: 'workout', violations: [], warnings: [String(e).slice(0, 300)], title: '', themeName: theme });
    }
    await wCtx.close();

    // HistoryDetail dialogs per theme (need a session id)
    try {
      const hCtx = await browser.newContext(storagePath ? { storageState: storagePath, colorScheme } : { colorScheme });
      const hPage = await hCtx.newPage();
      await hPage.setViewportSize({ width: 1280, height: 800 });
      await hPage.goto(BASE + '/history', { waitUntil: 'domcontentloaded', timeout: 30000 });
      await waitForApp(hPage);
      await forceTheme(hPage, theme);
      // Find first session link
      const href = await hPage.evaluate(() => {
        const a = [...document.querySelectorAll('a[href*="/history/"]')].map((x) => x.getAttribute('href')).find((h) => h && /\/history\/[0-9a-f-]{10,}/i.test(h));
        return a || null;
      });
      if (href) {
        await hPage.goto(BASE + href, { waitUntil: 'domcontentloaded', timeout: 30000 });
        await waitForApp(hPage);
        await forceTheme(hPage, theme);
        let res = await auditPageState(hPage, hCtx, `history-detail[${theme}]`, href);
        res.themeName = theme; results.push(res);
        console.log(`${res.route}: ${res.violations.length}`);
        // AddSetDialog
        try {
          const addBtn = hPage.getByRole('button', { name: 'Add set' });
          if ((await addBtn.count()) > 0) {
            await addBtn.first().click();
            await hPage.waitForSelector('.mud-dialog', { timeout: 10000 });
            await hPage.waitForTimeout(800);
            res = await auditPageState(hPage, hCtx, `dialog-add-set[${theme}]`, href);
            res.themeName = theme; results.push(res);
            console.log(`${res.route}: ${res.violations.length}`);
            res.violations.slice(0, 8).forEach((v) => console.log(`  - [${v.rule}] ${v.message}`));
            await hPage.keyboard.press('Escape').catch(() => {});
            await hPage.waitForTimeout(600);
          }
        } catch (e) { results.push({ route: `dialog-add-set[${theme}]`, path: href, violations: [], warnings: [String(e).slice(0, 200)], title: '', themeName: theme }); }
        // ShareCardOptionsDialog
        try {
          const shareBtn = hPage.getByRole('button', { name: 'Share session' });
          if ((await shareBtn.count()) > 0) {
            await shareBtn.first().click();
            await hPage.waitForSelector('.mud-dialog', { timeout: 10000 });
            await hPage.waitForTimeout(800);
            res = await auditPageState(hPage, hCtx, `dialog-share[${theme}]`, href);
            res.themeName = theme; results.push(res);
            console.log(`${res.route}: ${res.violations.length}`);
            await hPage.keyboard.press('Escape').catch(() => {});
            await hPage.waitForTimeout(600);
          }
        } catch {}
      } else {
        results.push({ route: `history-detail[${theme}]`, path: '/history', violations: [], warnings: ['no session link found'], title: '', themeName: theme });
      }
      await hCtx.close();
    } catch (e) { results.push({ route: `history-detail[${theme}]`, path: '/history', violations: [], warnings: [String(e).slice(0, 200)], title: '', themeName: theme }); }

    // PersonalRecordsDialog via ExerciseProgress PRs button
    try {
      const pCtx = await browser.newContext(storagePath ? { storageState: storagePath, colorScheme } : { colorScheme });
      const pPage = await pCtx.newPage();
      await pPage.setViewportSize({ width: 1280, height: 800 });
      await pPage.goto(BASE + `/history/exercise-progress/${PUSH_PLAN}/Bench%20Press`, { waitUntil: 'domcontentloaded', timeout: 30000 });
      await waitForApp(pPage);
      await forceTheme(pPage, theme);
      const prBtn = pPage.getByRole('button', { name: 'PRs' });
      if ((await prBtn.count()) > 0) {
        await prBtn.first().click();
        await pPage.waitForSelector('.mud-dialog', { timeout: 10000 });
        await pPage.waitForTimeout(800);
        const res = await auditPageState(pPage, pCtx, `dialog-personal-records[${theme}]`, 'exercise-progress');
        res.themeName = theme; results.push(res);
        console.log(`${res.route}: ${res.violations.length}`);
        res.violations.slice(0, 8).forEach((v) => console.log(`  - [${v.rule}] ${v.message}`));
        await pPage.keyboard.press('Escape').catch(() => {});
      } else {
        results.push({ route: `dialog-personal-records[${theme}]`, path: 'exercise-progress', violations: [], warnings: ['PRs button not found (no data?)'], title: '', themeName: theme });
      }
      await pCtx.close();
    } catch (e) { results.push({ route: `dialog-personal-records[${theme}]`, path: 'exercise-progress', violations: [], warnings: [String(e).slice(0, 200)], title: '', themeName: theme }); }
  }

  await browser.close();

  writeReport({ baseUrl: BASE, results, outPath: OUT, heading: 'GROUPED BY RULE' });
}

main().catch((e) => { console.error(e); process.exit(1); });
