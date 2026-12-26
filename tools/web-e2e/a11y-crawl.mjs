#!/usr/bin/env node
// Headless Chrome a11y + layout crawl for Physiquinator.
// Crawls every route, inspects live DOM + accessibility tree (via CDP), logs violations.
// Usage: BASE_URL=http://127.0.0.1:5299 node tools/web-e2e/a11y-crawl.mjs [--out path]
import fs from 'node:fs';
import { chromium } from '@playwright/test';
import { ROUTES, collectAxTreeViolations, collectDomViolations, onboardingButton, waitForApp, writeReport } from './a11y-helpers.mjs';

const BASE = process.env.BASE_URL ?? 'http://127.0.0.1:5299';
const argIdx = process.argv.indexOf('--out');
const OUT = argIdx >= 0 ? process.argv[argIdx + 1] : '/tmp/opencode/a11y-baseline.json';

async function auditRoute(browser, route, storagePath) {
  const context = await browser.newContext(storagePath ? { storageState: storagePath } : {});
  const page = await context.newPage();
  await page.setViewportSize({ width: 1280, height: 800 });
  const url = BASE + route.path;
  const result = { route: route.name, path: route.path, url, violations: [], warnings: [], loadOk: false };
  try {
    if (route.clientSide) {
      // Unknown paths return HTTP 404 with empty body on direct load.
      // Reach the Blazor Router NotFound UI via in-app navigation instead.
      await page.goto(BASE + '/', { waitUntil: 'domcontentloaded', timeout: 30000 });
      await waitForApp(page);
      result.status = 200;
      await page.evaluate((p) => {
        if (window.Blazor && window.Blazor.navigateTo) window.Blazor.navigateTo(p);
        else location.href = p;
      }, route.path);
      await page.waitForTimeout(4000);
      await waitForApp(page);
    } else {
      const resp = await page.goto(url, { waitUntil: 'domcontentloaded', timeout: 30000 });
      result.status = resp ? resp.status() : null;
      await waitForApp(page);
    }
    result.loadOk = true;
    try { result.title = await page.title(); } catch { result.title = ''; }
    const dom = await collectDomViolations(page);
    result.violations.push(...dom);
    const ax = await collectAxTreeViolations(page, context);
    // Avoid double-counting main landmark when DOM already reported it
    result.violations.push(...ax.filter((v) => v.rule !== 'landmark-main-ax' || !dom.some((d) => d.rule === 'landmark-main')));
  } catch (e) {
    result.loadOk = false;
    result.error = String(e).slice(0, 500);
  }
  await context.close();
  return result;
}

async function main() {
  const browser = await chromium.launch({ headless: true, args: ['--no-sandbox', '--disable-dev-shm-usage'] });
  console.log(`Crawling ${BASE} ...`);
  const authContext = await browser.newContext();
  const authPage = await authContext.newPage();
  let storagePath = null;
  try {
    await authPage.goto(BASE + '/', { waitUntil: 'domcontentloaded', timeout: 30000 });
    await waitForApp(authPage);
    const demoBtn = authPage.getByRole('button', { name: /explore demo/i });
    if ((await demoBtn.count()) > 0) {
      console.log('Using demo login...');
      await demoBtn.first().click();
      await authPage.getByText('Your plans').first().waitFor({ timeout: 60000 }).catch(() => {});
      await waitForApp(authPage);
      try {
        const gs = onboardingButton(authPage);
        if ((await gs.count()) > 0) await gs.first().click({ timeout: 3000 }).catch(() => {});
      } catch {}
      storagePath = '/tmp/opencode/a11y-storage.json';
      await authContext.storageState({ path: storagePath });
      console.log('Saved auth state to ' + storagePath);
    } else {
      // Maybe already authenticated (cookie persisted?) – save state anyway if app shell present
      const hasApp = await authPage.evaluate(() => !!document.querySelector('.app-shell'));
      console.log('No demo button. app-shell present: ' + hasApp);
      if (hasApp) {
        storagePath = '/tmp/opencode/a11y-storage.json';
        await authContext.storageState({ path: storagePath });
      }
    }
  } catch (e) {
    console.log('Auth setup failed: ' + String(e).slice(0, 500));
  }
  await authContext.close();

  if (storagePath && !fs.existsSync(storagePath)) storagePath = null;

  const results = [];
  for (const r of ROUTES) {
    const useStorage = r.needsAuth === false ? null : storagePath;
    const res = await auditRoute(browser, r, useStorage);
    results.push(res);
    console.log(`${res.route} (${res.path}): ${res.violations.length} violations [title="${res.title}"]`);
    for (const v of res.violations.slice(0, 15)) console.log(`  - [${v.rule}] ${v.message} :: ${v.snippet.slice(0, 160)}`);
  }
  await browser.close();

  writeReport({ baseUrl: BASE, results, outPath: OUT, heading: 'GROUPED BY RULE (shared root causes)' });
}

main().catch((e) => { console.error(e); process.exit(1); });
