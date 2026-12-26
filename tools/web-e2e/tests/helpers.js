// Shared helpers for the Playwright specs.
const fs = require('fs');
const path = require('path');

function findMudCss() {
  const candidate1 = path.resolve(__dirname, '../../../obj/Release/net11.0-android/assets/wwwroot/_content/MudBlazor/MudBlazor.min.css');
  if (fs.existsSync(candidate1)) return fs.readFileSync(candidate1, 'utf8');
  const candidate2 = path.resolve(__dirname, '../../../obj/Debug/net11.0-android/assets/wwwroot/_content/MudBlazor/MudBlazor.min.css');
  if (fs.existsSync(candidate2)) return fs.readFileSync(candidate2, 'utf8');
  const nugetBase = path.join(process.env.HOME || '', '.nuget/packages/mudblazor');
  if (fs.existsSync(nugetBase)) {
    const versions = fs.readdirSync(nugetBase);
    for (const v of versions.sort().reverse()) {
      const p = path.join(nugetBase, v, 'staticwebassets/MudBlazor.min.css');
      if (fs.existsSync(p)) return fs.readFileSync(p, 'utf8');
    }
  }
  return '';
}

const mudCss = findMudCss();
const tokensCss = fs.readFileSync(path.resolve(__dirname, '../../../Physiquinator.UI/wwwroot/css/tokens.css'), 'utf8');
const overridesCss = fs.readFileSync(path.resolve(__dirname, '../../../Physiquinator.UI/wwwroot/css/app-overrides.css'), 'utf8');

// Dismisses the seeded-data onboarding dialog when it is up. No-op otherwise.
async function dismissOnboarding(page) {
  try {
    const button = page.locator('.mud-dialog').getByRole('button', { name: /^(get started|start)$/i });
    await button.first().click({ timeout: 3000 });
  } catch {
    // No dialog. Nothing to dismiss.
  }
}

module.exports = { mudCss, tokensCss, overridesCss, dismissOnboarding };
