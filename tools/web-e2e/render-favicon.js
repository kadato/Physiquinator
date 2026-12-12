// Renders the Tokyo Night app icon SVGs to all PNG and ICO assets needed by UI, Wasm, and Web hosts.
const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');

const ROOT = path.resolve(__dirname, '../..');
const UI_OUT = path.join(ROOT, 'Physiquinator.UI/wwwroot');
const WASM_OUT = path.join(ROOT, 'Physiquinator.Wasm/wwwroot');
const WEB_OUT = path.join(ROOT, 'Physiquinator.Web/wwwroot');

const FAVICON_SVG = fs.readFileSync(path.join(UI_OUT, 'favicon.svg'), 'utf8');
const BG_SVG = fs.readFileSync(path.join(ROOT, 'Resources/AppIcon/appicon.svg'), 'utf8');
const FG_SVG = fs.readFileSync(path.join(ROOT, 'Resources/AppIcon/appiconfg.svg'), 'utf8');

// Build a single-file ICO container embedding PNG frames (16, 32, 48).
function buildIco(pngFrames) {
  const count = pngFrames.length;
  const headerSize = 6 + count * 16;
  const totalSize = headerSize + pngFrames.reduce((sum, f) => sum + f.data.length, 0);
  const buf = Buffer.alloc(totalSize);

  buf.writeUInt16LE(0, 0);      // reserved
  buf.writeUInt16LE(1, 2);      // type: icon
  buf.writeUInt16LE(count, 4);  // image count

  let offset = headerSize;
  for (let i = 0; i < count; i++) {
    const { size, data } = pngFrames[i];
    const entry = 6 + i * 16;
    buf.writeUInt8(size >= 256 ? 0 : size, entry + 0);
    buf.writeUInt8(size >= 256 ? 0 : size, entry + 1);
    buf.writeUInt8(0, entry + 2);
    buf.writeUInt8(0, entry + 3);
    buf.writeUInt16LE(1, entry + 4);
    buf.writeUInt16LE(32, entry + 6);
    buf.writeUInt32LE(data.length, entry + 8);
    buf.writeUInt32LE(offset, entry + 12);
    data.copy(buf, offset);
    offset += data.length;
  }
  return buf;
}

async function renderSvgToBuffer(page, svgMarkup, size) {
  await page.setViewportSize({ width: size, height: size });
  await page.setContent(`<!doctype html><html><body style="margin:0;padding:0;overflow:hidden;background:transparent;">${svgMarkup}</body></html>`);
  await page.evaluate((s) => {
    const svgs = document.querySelectorAll('svg');
    for (const el of svgs) {
      el.setAttribute('width', String(s));
      el.setAttribute('height', String(s));
      el.style.display = 'block';
    }
  }, size);
  return await page.screenshot({ type: 'png', clip: { x: 0, y: 0, width: size, height: size } });
}

(async () => {
  const browser = await chromium.launch();
  const page = await browser.newPage({ deviceScaleFactor: 1 });

  // Standard (non-maskable) icons from favicon.svg
  const png64 = await renderSvgToBuffer(page, FAVICON_SVG, 64);
  const png180 = await renderSvgToBuffer(page, FAVICON_SVG, 180);
  const png192 = await renderSvgToBuffer(page, FAVICON_SVG, 192);
  const png512 = await renderSvgToBuffer(page, FAVICON_SVG, 512);

  // ICO frames (16, 32, 48)
  const icoFrames = [];
  for (const s of [16, 32, 48]) {
    icoFrames.push({ size: s, data: await renderSvgToBuffer(page, FAVICON_SVG, s) });
  }
  const icoBuf = buildIco(icoFrames);

  // Maskable 512x512 icon: composites appicon.svg + appiconfg.svg (adaptive safe-zone sizing)
  const maskableMarkup = `<div style="position:relative;width:512px;height:512px;">
    <div style="position:absolute;inset:0;">${BG_SVG}</div>
    <div style="position:absolute;inset:0;">${FG_SVG}</div>
  </div>`;
  const maskable512 = await renderSvgToBuffer(page, maskableMarkup, 512);

  // Write outputs to all hosts
  fs.writeFileSync(path.join(UI_OUT, 'favicon.png'), png64);
  fs.writeFileSync(path.join(UI_OUT, 'apple-touch-icon.png'), png180);
  fs.writeFileSync(path.join(UI_OUT, 'icon-192.png'), png192);
  fs.writeFileSync(path.join(UI_OUT, 'icon-512.png'), png512);
  fs.writeFileSync(path.join(UI_OUT, 'icon-maskable-512.png'), maskable512);

  fs.writeFileSync(path.join(WASM_OUT, 'favicon.ico'), icoBuf);
  fs.writeFileSync(path.join(WASM_OUT, 'apple-touch-icon.png'), png180);
  fs.writeFileSync(path.join(WASM_OUT, 'icon-192.png'), png192);
  fs.writeFileSync(path.join(WASM_OUT, 'icon-512.png'), png512);
  fs.writeFileSync(path.join(WASM_OUT, 'icon-maskable-512.png'), maskable512);

  fs.writeFileSync(path.join(WEB_OUT, 'favicon.ico'), icoBuf);
  fs.writeFileSync(path.join(WEB_OUT, 'apple-touch-icon.png'), png180);

  console.log('Generated all favicon, Apple touch, PWA, and maskable icon assets.');
  await browser.close();
})();
