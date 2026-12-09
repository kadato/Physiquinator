// Minifies the published app stylesheets in place. Called by the
// MinifyAppStylesheets target in Directory.Build.targets, so the source files
// stay readable and only the published copies shrink.
import { transform } from 'lightningcss';
import { existsSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { brotliCompressSync, constants, gzipSync } from 'node:zlib';

const dir = process.argv[2];
if (!dir) {
    console.error('usage: node tools/minify-css.mjs <published-css-dir>');
    process.exit(1);
}

let entries;
try {
    entries = readdirSync(dir);
} catch {
    process.exit(0);
}

const targets = entries.filter(name =>
    name === 'app-overrides.css'
    || name === 'tokens.css'
    || name === 'workout.css'
    || name.endsWith('.bundle.scp.css'));

for (const name of targets) {
    const path = join(dir, name);
    let code;
    try {
        code = readFileSync(path);
    } catch {
        continue;
    }

    const result = transform({
        filename: path,
        code,
        minify: true,
        targets: { android: 7 << 16 }
    });
    writeFileSync(path, result.code);
    console.log(`minified ${name}: ${code.length} -> ${result.code.length} bytes`);

    // The SDK compressed the unminified file before this target ran. Replace
    // those siblings when the host publishes them, so a compressed response
    // carries the minified bytes.
    if (existsSync(path + '.gz'))
        writeFileSync(path + '.gz', gzipSync(result.code, { level: 9 }));
    if (existsSync(path + '.br'))
        writeFileSync(path + '.br', brotliCompressSync(result.code, {
            params: { [constants.BROTLI_PARAM_QUALITY]: 5 }
        }));
}
