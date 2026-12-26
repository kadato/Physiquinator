// Shared a11y crawl helpers for a11y-crawl.mjs and a11y-full.mjs.
import fs from 'node:fs';

export const PUSH_PLAN = 'dead0000-0000-4000-8000-000000000001';

export const ROUTES = [
  { name: 'login', path: '/', needsAuth: false },
  { name: 'home', path: '/' },
  { name: 'history', path: '/history' },
  { name: 'history-bodyweight', path: '/history/bodyweight' },
  { name: 'history-compare', path: '/history/compare' },
  { name: 'exercise-history-generic', path: '/history/exercise/Bench%20Press' },
  { name: 'exercise-progress', path: `/history/exercise-progress/${PUSH_PLAN}/Bench%20Press` },
  { name: 'plan-new', path: '/plan' },
  { name: 'plan-editor', path: `/plan/${PUSH_PLAN}` },
  { name: 'workout', path: `/workout/${PUSH_PLAN}?forceNew=true` },
  { name: 'ai', path: '/ai' },
  { name: 'assistant-alias', path: '/assistant' },
  { name: 'settings', path: '/settings' },
  { name: 'privacy', path: '/privacy' },
  { name: 'not-found', path: '/__a11y_missing_route_xyz', clientSide: true },
];

export function onboardingButton(page) {
  return page.locator('.mud-dialog').getByRole('button', { name: /^(get started|start)$/i });
}

export async function collectDomViolations(page, mode = 'crawl') {
  return await page.evaluate((mode) => {
    const full = mode === 'full';
    const out = [];
    const push = (rule, id, message, snippet) => out.push({ rule, id, message, snippet: (snippet || '').slice(0, 400) });
    const visible = (el) => {
      const r = el.getBoundingClientRect();
      if (r.width === 0 && r.height === 0) return false;
      const cs = getComputedStyle(el);
      if (cs.display === 'none' || cs.visibility === 'hidden') return false;
      if (full && cs.opacity === '0') return false;
      return true;
    };

    if (!document.documentElement.getAttribute('lang')) push('html-lang', 'html', full ? 'Missing lang' : 'Missing lang attribute on <html>', '<html>');
    if (!document.title || !document.title.trim()) push('page-title', 'head>title', full ? 'Missing title' : 'Missing or empty <title>', '<title></title>');

    const mains = [...document.querySelectorAll('main')].filter(visible);
    if (mains.length === 0) push('landmark-main', 'body', full ? 'No visible main' : 'No visible <main> landmark found', 'body');
    if (mains.length > 1) push('landmark-main', 'main', full ? `Multiple mains (${mains.length})` : `Multiple <main> landmarks (${mains.length})`, mains[0].outerHTML);

    const navs = [...document.querySelectorAll('nav')].filter(visible);
    if (navs.length > 1) {
      const unlabeled = navs.filter((n) => !n.getAttribute('aria-label') && !n.getAttribute('aria-labelledby'));
      if (unlabeled.length) push('landmark-nav-label', 'nav', full ? `${unlabeled.length} nav without name` : `${unlabeled.length} <nav> without accessible name`, unlabeled[0].outerHTML.slice(0, 400));
    }

    const skip = document.querySelector('a.skip-link');
    if (!skip) push('skip-link', 'body', full ? 'No skip link' : 'No skip link (a.skip-link) found', 'body');
    else if (skip.getAttribute('href') !== '#main-content') push('skip-link-target', 'a.skip-link', full ? `Skip targets ${skip.getAttribute('href')}` : `Skip link targets "${skip.getAttribute('href')}" not #main-content`, skip.outerHTML);

    const inDialog = (el) => !!el.closest('[role="dialog"], dialog, .mud-dialog');
    const headings = [...document.querySelectorAll('h1,h2,h3,h4,h5,h6')].filter(visible);
    const pageHeadings = full ? headings.filter((h) => !inDialog(h)) : headings;
    const pageH1s = full
      ? pageHeadings.filter((h) => h.tagName === 'H1')
      : headings.filter((h) => h.tagName === 'H1' && !h.closest('[role="dialog"], dialog, [aria-modal="true"]'));
    if (pageH1s.length === 0) push('heading-h1', 'body', full ? 'No page h1' : 'No visible page-level <h1> found', `found${full ? '' : ' headings'}: ${pageHeadings.map((h) => h.tagName).join(',') || 'none'}`);
    if (pageH1s.length > 1) push('heading-h1', 'h1', full ? `Multiple h1 (${pageH1s.length})` : `Multiple page <h1> elements (${pageH1s.length})`, pageH1s.map((h) => h.textContent.trim()).join(' | '));
    let prev = 0;
    for (const h of pageHeadings) {
      const lvl = parseInt(h.tagName[1], 10);
      if (prev !== 0 && lvl > prev + 1) {
        push('heading-order', h.tagName, full ? `Skipped ${prev} -> ${lvl}: "${h.textContent.trim().slice(0, 80)}"` : `Skipped heading level ${prev} -> ${lvl}: "${h.textContent.trim().slice(0, 80)}"`, h.outerHTML);
        break;
      }
      prev = lvl;
    }
    if (!full) {
      [...document.querySelectorAll('[role="heading"]')].forEach((el) => {
        if (!el.getAttribute('aria-level')) push('heading-aria-level', el.tagName, 'role=heading without aria-level', el.outerHTML);
      });
    }
    // Dialog headings should start at h1/h2 inside dialog context; just require at least one heading in dialog
    if (full) {
      [...document.querySelectorAll('.mud-dialog')].filter(visible).forEach((d) => {
        const dh = [...d.querySelectorAll('h1,h2,h3,h4,h5,h6')].filter(visible);
        if (dh.length === 0) push('dialog-heading', 'dialog', 'Dialog without heading', d.outerHTML.slice(0, 400));
      });
    }

    [...document.querySelectorAll('img')].forEach((img) => {
      if (!img.hasAttribute('alt')) push('img-alt', 'img', full ? 'Missing alt' : 'Missing alt attribute', img.outerHTML);
    });
    [...document.querySelectorAll('svg').values()].forEach((svg) => {
      if (!visible(svg)) return;
      // Content inside aria-hidden is presentational by design (chart with table alternative).
      if (svg.closest('[aria-hidden="true"]')) return;
      // SVG inside a labelled image container is presentational; the container carries the name.
      if (svg.closest('[role="img"][aria-label], [role="img"][aria-labelledby]')) return;
      const hasLabel = svg.getAttribute('aria-label') || svg.getAttribute('aria-labelledby') || svg.querySelector('title');
      const hasRoleImg = svg.getAttribute('role') === 'img';
      const inLabelledControl = svg.closest('button, a[href]') !== null;
      if (!hasLabel && !hasRoleImg && !inLabelledControl) push('svg-name', 'svg', full ? 'SVG without name' : 'Visible SVG without accessible name or aria-hidden', svg.outerHTML);
    });

    [...document.querySelectorAll('button')].forEach((btn) => {
      if (!visible(btn)) return;
      const text = (btn.innerText || btn.textContent || '').trim();
      const labelled = btn.getAttribute('aria-label') || btn.getAttribute('aria-labelledby') || btn.getAttribute('title') || text.length > 0;
      if (!labelled) push('button-name', 'button', full ? 'Button without name' : 'Visible button without accessible name', btn.outerHTML);
    });

    [...document.querySelectorAll('a[href]')].forEach((a) => {
      if (!visible(a)) return;
      const text = (a.innerText || a.textContent || '').trim();
      const labelled = a.getAttribute('aria-label') || a.getAttribute('aria-labelledby') || text.length > 0;
      if (!labelled) push('link-name', 'a', full ? 'Link without name' : 'Visible link without accessible name', a.outerHTML);
    });

    [...document.querySelectorAll('input, select, textarea')].forEach((el) => {
      if (el.type === 'hidden') return;
      if (!visible(el)) return;
      const id = el.id;
      const explicit = id && document.querySelector(`label[for="${CSS.escape(id)}"]`);
      const wrapped = el.closest('label');
      if (!explicit && !wrapped && !el.getAttribute('aria-label') && !el.getAttribute('aria-labelledby') && !el.getAttribute('title')) {
        push('form-label', el.tagName.toLowerCase(), `${full ? 'Control' : 'Form control'} without label (type=${el.getAttribute('type') || el.tagName})`, el.outerHTML);
      }
    });

    [...document.querySelectorAll('[aria-hidden="true"]')].forEach((el) => {
      if (el.querySelector('button, a[href], input, select, textarea, [tabindex]:not([tabindex="-1"])')) {
        push('aria-hidden-focus', el.tagName, full ? 'aria-hidden contains focusable' : 'aria-hidden ancestor contains focusable content', el.outerHTML.slice(0, 400));
      }
    });

    [...document.querySelectorAll('[tabindex]')].forEach((el) => {
      const v = parseInt(el.getAttribute('tabindex'), 10);
      if (v > 0) push('tabindex-positive', el.tagName, `Positive tabindex=${v}`, el.outerHTML);
    });

    const seen = new Map();
    [...document.querySelectorAll('[id]')].forEach((el) => seen.set(el.id, (seen.get(el.id) || 0) + 1));
    for (const [id, n] of seen) if (n > 1 && id) push('duplicate-id', `#${id}`, `Duplicate id "${id}" x${n}`, `#${id}`);

    [...document.querySelectorAll('button, a[href], input, select, [role="button"], [role="tab"]')].forEach((el) => {
      if (!visible(el)) return;
      const r = el.getBoundingClientRect();
      if (r.width < 20 || r.height < 20) {
        const label = ((el.innerText || el.getAttribute('aria-label') || el.tagName) || '').trim().slice(0, 60);
        push('target-size', el.tagName.toLowerCase(), `Small target ${Math.round(r.width)}x${Math.round(r.height)} "${label}"`, el.outerHTML.slice(0, 300));
      }
    });

    if (document.documentElement.scrollWidth > document.documentElement.clientWidth + 1) {
      push('layout-overflow', 'html', `${full ? 'Overflow' : 'Horizontal overflow'}: scrollWidth=${document.documentElement.scrollWidth} clientWidth=${document.documentElement.clientWidth}`, 'html');
    }

    if (!full) return out;

    // Dialog semantics: open Mud dialogs must be labelled and modal
    [...document.querySelectorAll('.mud-dialog')].filter(visible).forEach((d) => {
      // MudBlazor renders role on overlay; require accessible name on dialog title
      const title = d.querySelector('[class*="title"], h1, h2, h3, h4, h5, h6');
      const labelled = d.getAttribute('aria-label') || d.getAttribute('aria-labelledby') || (title && title.textContent.trim().length > 0);
      if (!labelled) push('dialog-name', 'dialog', 'Dialog without accessible name', d.outerHTML.slice(0, 400));
    });

    // Contrast: 4.5 normal, 3.0 large (>=24px or >=18.66px bold)
    const parseColor = (s) => {
      if (!s) return null;
      if (s === 'transparent') return null;
      let m = s.match(/rgba?\(([^)]+)\)/);
      if (!m) return null;
      const p = m[1].split(',').map((x) => parseFloat(x.trim()));
      if (p.length < 3 || p.slice(0, 3).some(isNaN)) return null;
      if (p.length >= 4 && p[3] < 0.99) return null;
      return p.slice(0, 3);
    };
    const lum = (c) => { const s = c / 255; return s <= 0.03928 ? s / 12.92 : Math.pow((s + 0.055) / 1.055, 2.4); };
    const ratio = (f, b) => {
      const L1 = 0.2126 * lum(f[0]) + 0.7152 * lum(f[1]) + 0.0722 * lum(f[2]);
      const L2 = 0.2126 * lum(b[0]) + 0.7152 * lum(b[1]) + 0.0722 * lum(b[2]);
      const [hi, lo] = L1 >= L2 ? [L1, L2] : [L2, L1];
      return (hi + 0.05) / (lo + 0.05);
    };
    const effectiveBg = (el) => {
      let cur = el;
      while (cur && cur !== document.documentElement) {
        const bg = getComputedStyle(cur).backgroundColor;
        const parsed = parseColor(bg);
        if (parsed) return parsed;
        cur = cur.parentElement;
      }
      const htmlBg = parseColor(getComputedStyle(document.documentElement).backgroundColor);
      if (htmlBg) return htmlBg;
      const bodyBg = parseColor(getComputedStyle(document.body).backgroundColor);
      if (bodyBg) return bodyBg;
      // Fall back by theme mode
      const modeAttr = document.documentElement.getAttribute('data-theme-mode');
      return modeAttr === 'light' ? [230, 226, 208] : [14, 15, 23];
    };
    const textEls = [...document.querySelectorAll('body p, body span, body div, body button, body a, body h1, body h2, body h3, body td, body th, body label, body li')].filter(visible).slice(0, 120);
    for (const el of textEls) {
      if (el.closest('[aria-hidden="true"]')) continue;
      // Only test leaf text to avoid double counting containers
      const isLeaf = [...el.childNodes].every((n) => n.nodeType === 3 || (n.nodeType === 1 && !visible(n)));
      const t = (el.innerText || el.textContent || '').trim();
      if (!t || t.length > 200) continue;
      if (!isLeaf && el.children.length > 0) continue;
      const cs = getComputedStyle(el);
      const fg = parseColor(cs.color);
      if (!fg) continue;
      const bg = effectiveBg(el);
      if (!bg) continue;
      const r = ratio(fg, bg);
      const fs = parseFloat(cs.fontSize || '16');
      const bold = (parseInt(cs.fontWeight || '400', 10) >= 700) || cs.fontWeight === 'bold';
      const large = fs >= 24 || (fs >= 18.66 && bold);
      const thresh = large ? 3.0 : 4.5;
      if (r < thresh - 0.02) {
        push('contrast', el.tagName.toLowerCase(), `Contrast ${r.toFixed(2)}:1 below ${thresh}:1 for "${t.slice(0, 60)}" (${cs.color} on rgb(${bg.map((v) => Math.round(v)).join(',')}))`, el.outerHTML.slice(0, 300));
        if (out.filter((v) => v.rule === 'contrast').length >= 10) break;
      }
    }

    return out;
  }, mode);
}

export async function collectAxTreeViolations(page, context, mode = 'crawl') {
  const full = mode === 'full';
  // Use CDP Accessibility domain as the accessibility-tree source.
  try {
    const cdp = await context.newCDPSession(page);
    await cdp.send('Accessibility.enable');
    const { nodes } = await cdp.send('Accessibility.getFullAXTree');
    const out = [];
    for (const n of nodes) {
      if (n.ignored) continue;
      const role = n.role?.value;
      const name = n.name?.value;
      if (['button', 'link', 'textbox', 'combobox', 'checkbox', 'radio', 'searchbox'].includes(role)) {
        if (!name || !String(name).trim()) {
          out.push({
            rule: 'a11y-tree-name',
            id: role,
            message: full ? `AX ${role} without name` : `Accessibility tree ${role} without name`,
            snippet: full ? `ax ${n.nodeId} ${role}` : `ax nodeId=${n.nodeId} role=${role}`,
          });
        }
      }
      if (role === 'heading' && (!name || !String(name).trim())) {
        out.push({
          rule: 'a11y-tree-heading-name',
          id: 'heading',
          message: full ? 'Empty heading in AX' : 'Empty heading in accessibility tree',
          snippet: full ? `ax ${n.nodeId}` : `ax nodeId=${n.nodeId}`,
        });
      }
    }
    // Check exactly one main landmark in AX tree
    const mains = nodes.filter((n) => !n.ignored && n.role?.value === 'main');
    if (mains.length === 0) {
      out.push({
        rule: 'landmark-main-ax',
        id: 'main',
        message: full ? 'No main in AX' : 'No main landmark in accessibility tree',
        snippet: full ? 'ax' : 'ax tree',
      });
    }
    return out;
  } catch (e) {
    return [{
      rule: 'a11y-tree-error',
      id: 'cdp',
      message: (full ? 'AX failed: ' : 'Could not read accessibility tree: ') + String(e).slice(0, 200),
      snippet: '',
    }];
  }
}

export async function waitForApp(page, options = {}) {
  const { mode = 'crawl', dismissOnboarding = true } = options;
  const full = mode === 'full';
  // Blazor Server hydrates over websocket; wait for either app shell or login card.
  try {
    await page.waitForSelector('main, .auth-card, .app-shell, #main-content', { timeout: 20000 });
  } catch {}
  await page.waitForTimeout(full ? 3500 : 4000);
  // Dismiss seeded onboarding if present
  if (dismissOnboarding) {
    try {
      const gs = onboardingButton(page);
      if ((await gs.count()) > 0) await gs.first().click({ timeout: 2000 }).catch(() => {});
    } catch {}
  }
  await page.waitForTimeout(full ? 600 : 800);
}

export function writeReport({ baseUrl, results, outPath, heading }) {
  const byRule = new Map();
  let total = 0;
  for (const r of results) for (const v of r.violations) {
    total++;
    if (!byRule.has(v.rule)) byRule.set(v.rule, []);
    byRule.get(v.rule).push({ route: r.route, message: v.message, snippet: v.snippet });
  }
  const score = Math.max(0, 100 - total * 2);
  const report = { baseUrl, generatedAt: new Date().toISOString(), score, totalViolations: total, byRule: Object.fromEntries(byRule), routes: results };
  const outDir = outPath.split('/').slice(0, -1).join('/') || '.';
  fs.mkdirSync(outDir, { recursive: true });
  fs.writeFileSync(outPath, JSON.stringify(report, null, 2));
  console.log(`\nTOTAL violations=${total} score=${score} -> ${outPath}`);
  console.log(`\n=== ${heading} ===`);
  for (const [rule, items] of [...byRule.entries()].sort((a, b) => b[1].length - a[1].length)) {
    const routes = [...new Set(items.map((i) => i.route))];
    console.log(`${rule}: ${items.length} hits across [${routes.join(', ')}]`);
  }
}
