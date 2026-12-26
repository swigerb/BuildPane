import assert from "node:assert/strict";
import { readdir, readFile, stat } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { inflateSync } from "node:zlib";
import { runInNewContext } from "node:vm";

const root = fileURLToPath(new URL("../../site/", import.meta.url));
const repo = fileURLToPath(new URL("../../", import.meta.url));
const origin = "https://swigerb.github.io";
const base = `${origin}/BuildPane/`;
const github = "https://github.com/swigerb/BuildPane";

async function list(directory) {
  const files = [];
  for (const entry of await readdir(directory, { withFileTypes: true })) {
    const file = path.join(directory, entry.name);
    files.push(...(entry.isDirectory() ? await list(file) : [file]));
  }
  return files;
}
const files = await list(root);
const pages = await Promise.all(files.filter(file => file.endsWith(".html")).map(async file => ({
  name: path.relative(root, file).split(path.sep).join("/"),
  source: await readFile(file, "utf8"),
  url: new URL(path.relative(root, file).split(path.sep).join("/").replace(/index\.html$/, ""), base),
})));
const page = name => pages.find(item => item.name === name);

function pngPixels(buffer) {
  const width = buffer.readUInt32BE(16), height = buffer.readUInt32BE(20);
  assert.equal(buffer[24], 8);
  assert.equal(buffer[25], 6);
  const idat = [];
  for (let offset = 8; offset < buffer.length;) {
    const length = buffer.readUInt32BE(offset), type = buffer.toString("ascii", offset + 4, offset + 8);
    if (type === "IDAT") idat.push(buffer.subarray(offset + 8, offset + 8 + length));
    offset += length + 12;
  }
  const raw = inflateSync(Buffer.concat(idat)), pixels = Buffer.alloc(width * height * 4);
  const paeth = (a, b, c) => {
    const p = a + b - c, pa = Math.abs(p - a), pb = Math.abs(p - b), pc = Math.abs(p - c);
    return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
  };
  for (let y = 0; y < height; y++) {
    const filter = raw[y * (width * 4 + 1)];
    assert.ok(filter <= 4);
    for (let x = 0; x < width * 4; x++) {
      const index = y * width * 4 + x;
      const a = x >= 4 ? pixels[index - 4] : 0, b = y ? pixels[index - width * 4] : 0, c = y && x >= 4 ? pixels[index - width * 4 - 4] : 0;
      const prediction = [0, a, b, Math.floor((a + b) / 2), paeth(a, b, c)][filter];
      pixels[index] = (raw[y * (width * 4 + 1) + 1 + x] + prediction) & 255;
    }
  }
  return (x, y) => [...pixels.subarray((y * width + x) * 4, (y * width + x) * 4 + 4)];
}

test("the site contains only static website files and no repository content", () => {
  const extensions = new Set([".html", ".css", ".js", ".png", ".ico", ".svg", ".webmanifest", ".txt", ".xml"]);
  for (const file of files) {
    assert.ok(extensions.has(path.extname(file)) || path.basename(file) === ".nojekyll", file);
    assert.doesNotMatch(path.relative(root, file), /(?:^|[/\\])(?:\.git|\.squad|node_modules|src|artifacts)(?:[/\\]|$)/);
  }
  assert.ok(files.some(file => path.basename(file) === ".nojekyll"));
});

for (const entry of pages) {
  test(`${entry.name}: landmarks, metadata, accessible images and unique IDs`, () => {
    assert.match(entry.source, /<!doctype html>/i);
    assert.match(entry.source, /<html lang="en"/);
    assert.match(entry.source, /<meta name="viewport"/);
    assert.equal((entry.source.match(/<h1(?:\s|>)/g) ?? []).length, 1);
    assert.equal((entry.source.match(/<main(?:\s|>)/g) ?? []).length, 1);
    assert.match(entry.source, /class="skip-link" href="#main"/);
    const ids = [...entry.source.matchAll(/\bid="([^"]+)"/g)].map(match => match[1]);
    assert.equal(new Set(ids).size, ids.length);
    for (const image of entry.source.matchAll(/<img\b[^>]*>/g)) {
      assert.match(image[0], /\balt="[^"]*"/);
      assert.match(image[0], /\bwidth="\d+"/);
      assert.match(image[0], /\bheight="\d+"/);
    }
    if (entry.name !== "404.html") {
      assert.match(entry.source, /<meta name="description" content="[^"]+"/);
      assert.ok(entry.source.includes(`<link rel="canonical" href="${entry.url.href}">`));
      assert.ok(entry.source.includes(`property="og:url" content="${entry.url.href}"`));
      assert.match(entry.source, /property="og:title" content="[^"]+"/);
      assert.match(entry.source, /property="og:description" content="[^"]+"/);
      assert.match(entry.source, /property="og:image" content="https:\/\/swigerb\.github\.io\/BuildPane\/assets\/buildpane-social\.png"/);
      assert.match(entry.source, /name="twitter:card" content="summary_large_image"/);
    } else {
      assert.match(entry.source, /name="robots" content="noindex"/);
    }
  });

  test(`${entry.name}: internal links, anchors and assets resolve under /BuildPane/`, async () => {
    for (const match of entry.source.matchAll(/\b(?:href|src|data-src|srcset)="([^"]+)"/g)) {
      const value = match[1];
      assert.doesNotMatch(value, /^\/(?!BuildPane\/)/, `Root-relative link: ${value}`);
      if (entry.name !== "404.html") assert.ok(!value.startsWith("/"), `Root-relative link: ${value}`);
      if (entry.name === "404.html" && value !== "#main") {
        assert.ok(value.startsWith(base) || value.startsWith("/BuildPane/"), `404 needs a project-prefixed URL: ${value}`);
      }
      const target = new URL(value, entry.url);
      if (target.origin !== origin) {
        assert.equal(target.protocol, "https:", value);
        assert.ok(target.href.startsWith(github), value);
        continue;
      }
      assert.ok(target.pathname.startsWith("/BuildPane/"), value);
      const relative = decodeURIComponent(target.pathname.slice("/BuildPane/".length));
      const resolved = path.join(root, relative, target.pathname.endsWith("/") ? "index.html" : "");
      assert.ok((await stat(resolved)).isFile(), `${entry.name}: ${value}`);
      if (target.hash) {
        const source = await readFile(resolved, "utf8");
        assert.ok(source.includes(`id="${decodeURIComponent(target.hash.slice(1))}"`), `${entry.name}: ${value}`);
      }
    }
  });

  test(`${entry.name}: no external scripts, fonts, trackers or unsupported installation commands`, () => {
    assert.doesNotMatch(entry.source, /<script\b[^>]*src="https?:/i);
    assert.doesNotMatch(entry.source, /<iframe\b|<link\b[^>]*href="https?:[^"]+\.(?:css|woff)/i);
    assert.doesNotMatch(entry.source, /on(?:click|load|error)=|google-analytics|googletagmanager|plausible/i);
    assert.doesNotMatch(entry.source, /\b(?:winget|brew)\s+(?:install|tap)\b/i);
    assert.doesNotMatch(entry.source, /PodWin|Microsoft Store|Squad|AI agents/i);
  });
}

test("manifest, sitemap and robots point to the GitHub Pages project base", async () => {
  const manifest = JSON.parse(await readFile(path.join(root, "site.webmanifest"), "utf8"));
  assert.equal(manifest.start_url, "/BuildPane/");
  assert.equal(manifest.scope, "/BuildPane/");
  assert.equal(manifest.display, "browser");
  for (const icon of manifest.icons) {
    const image = await readFile(path.join(root, icon.src));
    assert.equal(image.subarray(0, 8).toString("hex"), "89504e470d0a1a0a");
    assert.equal(icon.sizes, `${image.readUInt32BE(16)}x${image.readUInt32BE(20)}`);
  }
  const sitemap = await readFile(path.join(root, "sitemap.xml"), "utf8");
  const locations = [...sitemap.matchAll(/<loc>([^<]+)<\/loc>/g)].map(match => match[1]);
  assert.deepEqual(locations.sort(), [base, `${base}docs/`].sort());
  assert.match(await readFile(path.join(root, "robots.txt"), "utf8"), /Sitemap: https:\/\/swigerb\.github\.io\/BuildPane\/sitemap\.xml/);
});

test("dashboard screenshots are byte-identical to the repository originals", async () => {
  for (const name of ["dashboard-running.svg", "dashboard-history.svg"]) {
    assert.deepEqual(await readFile(path.join(root, "assets", name)), await readFile(path.join(repo, "docs", "images", name)));
    const image = page("index.html").source.match(new RegExp(`<img[^>]*src="assets/${name}"[^>]*>`))?.[0];
    assert.ok(image);
    assert.match(image, /width="1112" height="712"/);
    assert.ok(page("index.html").source.includes(`href="assets/${name}"`));
  }
});

test("logo originals, optimized artwork and favicons are present with real image dimensions", async () => {
  for (const name of ["buildpane-logo.jpg", "buildpane-logo-tagline.jpg", "buildpane-logo-light.jpg", "buildpane-logo-tagline-light.jpg"]) {
    const image = await readFile(path.join(repo, "docs", "images", name));
    assert.equal(image.subarray(0, 3).toString("hex"), "ffd8ff");
    assert.equal(image.subarray(-2).toString("hex"), "ffd9");
  }
  for (const [name, size] of [["buildpane-icon-512.png", 512], ["android-chrome-192.png", 192], ["apple-touch-icon.png", 180], ["buildpane-tagline.png", 600], ["buildpane-tagline-light.png", 600], ["buildpane-icon-light-64.png", 64]]) {
    const image = await readFile(path.join(root, "assets", name));
    assert.equal(image.readUInt32BE(16), size);
    assert.equal(image.readUInt32BE(20), size);
  }
  const social = await readFile(path.join(root, "assets", "buildpane-social.png"));
  assert.equal(social.readUInt32BE(16), 1200);
  assert.equal(social.readUInt32BE(20), 630);
  assert.equal((await readFile(path.join(root, "assets", "favicon.ico"))).subarray(0, 4).toString("hex"), "00000100");
});

test("light icon is transparent around and between the artwork, with opaque blue pixels", async () => {
  const icon = await readFile(path.join(root, "assets", "buildpane-icon-light-64.png"));
  const pixel = pngPixels(icon);
  for (const [x, y] of [[0, 0], [63, 63], [20, 15], [32, 32]]) assert.equal(pixel(x, y)[3], 0);
  for (const [x, y] of [[10, 10], [32, 0], [28, 20]]) assert.equal(pixel(x, y)[3], 255);
  assert.ok(pixel(32, 0)[2] > pixel(32, 0)[0] + 100);
  const hero = await readFile(path.join(root, "assets", "buildpane-tagline-light.png"));
  assert.equal(hero[25], 2);
  assert.equal(hero.subarray(0, 8).toString("hex"), "89504e470d0a1a0a");
});

test("home and docs hide inactive artwork, preserve no-script fallbacks and prioritize the hero", async () => {
  for (const [name, prefix] of [["index.html", ""], ["docs/index.html", "../"]]) {
    const source = page(name).source;
    const pairs = [...source.matchAll(/<img\b[^>]*class="artwork-dark"[^>]*><img\b[^>]*class="artwork-light"[^>]*>/g)];
    assert.equal(pairs.length, name === "index.html" ? 2 : 1);
    assert.doesNotMatch(pairs[0][0], /loading="lazy"/);
    if (name === "index.html") assert.doesNotMatch(pairs[1][0], /loading="lazy"/);
    const artwork = [...source.matchAll(/<img\b[^>]*class="artwork-(dark|light)"[^>]*>/g)];
    assert.equal(artwork.length, name === "index.html" ? 6 : 2);
    for (const [image] of artwork) {
      assert.match(image, /\bdata-src="[^"]+"/);
      assert.doesNotMatch(image, /(?:^|\s)src=/);
      assert.match(image, /\bstyle="display:none"/);
      assert.match(image, new RegExp(`data-src="[^"]*buildpane-(?:icon(?:-light)?-64|tagline(?:-light)?)\\.png"`));
      if (image.includes("buildpane-tagline")) {
        assert.match(image, /fetchpriority="high"/);
        assert.doesNotMatch(image, /loading="lazy"/);
      }
    }
    assert.match(pairs[0][0], new RegExp(`data-src="${prefix}assets/buildpane-icon-64\\.png"`));
    assert.match(pairs[0][0], new RegExp(`data-src="${prefix}assets/buildpane-icon-light-64\\.png"`));
    const expectedArtwork = name === "index.html" ? ["icon-64", "tagline", "icon-64"] : ["icon-64"];
    const fallbacks = [...source.matchAll(/<noscript><picture>([\s\S]*?)<\/picture><\/noscript>/g)];
    assert.equal(fallbacks.length, expectedArtwork.length);
    for (const [index, [, fallback]] of fallbacks.entries()) {
      const file = expectedArtwork[index];
      const dark = file === "icon-64" ? "buildpane-icon-64.png" : "buildpane-tagline.png";
      const light = file === "icon-64" ? "buildpane-icon-light-64.png" : "buildpane-tagline-light.png";
      assert.equal((fallback.match(/<source\b[^>]*>/g) ?? []).length, 1);
      assert.match(fallback, new RegExp(`<source media="\\(prefers-color-scheme: dark\\)" srcset="${prefix}assets/${dark.replace(".", "\\.")}">`));
      assert.match(fallback, new RegExp(`<img src="${prefix}assets/${light.replace(".", "\\.")}"`));
      if (file === "tagline") {
        assert.match(fallback, /<img[^>]*fetchpriority="high"/);
        assert.doesNotMatch(fallback, /loading="lazy"/);
      }
    }
    if (name === "index.html") {
      const hero = source.match(/<div class="logo-tile">([\s\S]*?)<\/div>/)[1];
      assert.match(hero, /class="artwork-dark"[^>]*data-src="assets\/buildpane-tagline\.png"/);
      assert.match(hero, /class="artwork-light"[^>]*data-src="assets\/buildpane-tagline-light\.png"/);
      const alts = [...hero.matchAll(/alt="([^"]+)"/g)].map(match => match[1]);
      assert.equal(alts.length, 3);
      assert.ok(alts.every(alt => alt === alts[0]));
      assert.match(alts[0], /BuildPane: a B made of terminal windows/);
      const install = source.match(/<section class="container closing-section"[^>]*>([\s\S]*?)<p class="eyebrow">/)[1];
      assert.match(install, /class="artwork-dark"[^>]*data-src="assets\/buildpane-icon-64\.png"/);
      assert.match(install, /class="artwork-light"[^>]*data-src="assets\/buildpane-icon-light-64\.png"/);
      assert.equal((install.match(/loading="lazy"/g) ?? []).length, 3);
    }
    assert.match(source, /<noscript><picture><source media="\(prefers-color-scheme: dark\)" srcset="[^"]+buildpane-icon-64\.png"><img src="[^"]+buildpane-icon-light-64\.png"/);
    assert.match(source, /<noscript><style>html:not\(\[data-theme\]\) img\.artwork-dark,html:not\(\[data-theme\]\) img\.artwork-light\{display:none!important\}/);
  }
  const css = await readFile(path.join(root, "assets", "site.css"), "utf8");
  assert.match(css, /html\[data-theme="dark"\] \.artwork-dark\s*\{\s*display: block !important/);
  assert.match(css, /html\[data-theme="light"\] \.artwork-light\s*\{\s*display: block !important/);
  for (const theme of ["dark", "light"]) {
    const media = [...css.matchAll(/@media\s*\(prefers-color-scheme:\s*(dark|light)\)\s*\{([^{}]*(?:\{[^{}]*\}[^{}]*)*)\}/g)];
    const rules = media.filter(match => match[1] === theme).flatMap(match => [...match[2].matchAll(/html:not\(\[data-theme\]\)\s+\.artwork-(dark|light)\s*\{\s*display:\s*block\s*!important\s*;?\s*\}/g)].map(rule => rule[1]));
    assert.deepEqual(rules, [theme]);
  }
  assert.match(css, /html\[data-theme="light"\] \.logo-tile\s*\{\s*background: var\(--surface\)/);
  assert.match(css, /\.closing-section > img\.artwork-light\s*\{\s*background: transparent/);
});

test("home and docs expose supported installation and important documentation", () => {
  for (const entry of [page("index.html"), page("docs/index.html")]) {
    assert.match(entry.source, /dotnet tool install -g BuildPane/);
    assert.match(entry.source, /https:\/\/github\.com\/swigerb\/BuildPane\/releases\/latest/);
    assert.match(entry.source, /SHA256SUMS/);
    assert.match(entry.source, /unsigned/);
    assert.match(entry.source, /private repositor(?:y|ies)/i);
  }
  for (const id of ["requirements", "install", "quickstart", "commands", "keys", "startup", "cleanup", "history", "security", "privacy", "resources"]) {
    assert.ok(page("docs/index.html").source.includes(`id="${id}"`), id);
  }
  assert.match(page("index.html").source, /data-copy="install-command"/);
  assert.match(page("index.html").source, /data-copy="watch-command"/);
  assert.match(page("docs/index.html").source, /data-copy="install-command"/);
});

test("workflow validates PRs and pushes, deploys only site from main and pins actions", async () => {
  const workflow = await readFile(path.join(repo, ".github", "workflows", "static.yml"), "utf8");
  assert.match(workflow, /pull_request:\s+paths: \['site\/\*\*', 'tests\/website\/\*\*', 'docs\/images\/\*\*', '\.github\/workflows\/static\.yml'\]/);
  assert.match(workflow, /push:\s+branches: \[main\]\s+paths: \['site\/\*\*', 'tests\/website\/\*\*', 'docs\/images\/\*\*', '\.github\/workflows\/static\.yml'\]/);
  assert.match(workflow, /workflow_dispatch:/);
  assert.match(workflow, /node --test tests\/website\/site\.test\.mjs/);
  assert.match(workflow, /upload-pages-artifact@[a-f0-9]{40} # v\d[\s\S]*?^[ \t]*path: site$/m);
  assert.doesNotMatch(workflow, /path:\s*['"]?\.(?:['"]|\s*$)/m);
  assert.doesNotMatch(workflow, /^[ \t]*permissions:[ \t]*write-all[ \t]*$/m);
  assert.match(workflow, /needs: validate/);
  assert.match(workflow, /if: github\.ref == 'refs\/heads\/main' && github\.event_name != 'pull_request'/);
  assert.match(workflow, /validate:[\s\S]*?permissions:\s+contents: read/);
  assert.doesNotMatch(workflow.match(/validate:[\s\S]*?deploy:/)?.[0] ?? "", /pages: write|id-token: write/);
  assert.match(workflow, /deploy:[\s\S]*?permissions:\s+contents: read\s+pages: write\s+id-token: write/);
  assert.match(workflow, /steps\.deployment\.outcome == 'failure'/);
  assert.match(workflow, /artifact_id: artifact\.id/);
  for (const action of workflow.matchAll(/uses: ([^\s]+)/g)) {
    assert.match(action[1], /^actions\/[\w-]+@[a-f0-9]{40}$/, action[1]);
  }
});

test("artwork loads only for the active theme on startup, toggle, OS change and saved choice", async () => {
  const theme = await readFile(path.join(root, "assets", "theme.js"), "utf8");
  const script = await readFile(path.join(root, "assets", "site.js"), "utf8");
  const stored = new Map();
  const storage = { getItem: key => stored.get(key) ?? null, setItem: (key, value) => stored.set(key, value) };
  function context({ dark = false, saved = false } = {}) {
    if (saved) stored.set("buildpane-theme", "light");
    const document = { documentElement: { dataset: {} }, querySelector: () => button, querySelectorAll: selector => {
      const match = selector.match(/^img\.artwork-(dark|light)\[data-src\]$/);
      return match ? images.filter(image => image.theme === match[1]) : [];
    } };
    const button = { hidden: true, setAttribute: (key, value) => button[key] = value, addEventListener: (_event, listener) => button.click = listener };
    const images = ["dark", "light"].flatMap(theme => ["icon", "hero"].map(kind => ({
      theme, kind, dataset: { src: `${theme}-${kind}` }, writes: 0,
      hasAttribute(name) { return name === "src" && this.writes > 0; },
      set src(value) { assert.equal(this.writes, 0, "active artwork must not download twice"); this.writes++; this.value = value; },
    })));
    const listeners = [];
    const window = { location: { search: "" }, localStorage: storage, matchMedia: () => ({
      matches: dark, addEventListener: (_event, listener) => listeners.push(listener),
    }) };
    runInNewContext(theme, { window, document, URLSearchParams });
    const active = () => images.filter(image => image.writes > 0).map(image => image.value).sort();
    assert.deepEqual(active(), []);
    runInNewContext(script, { window, document, navigator: {} });
    return { button, document, active, change: matches => listeners.forEach(listener => listener({ matches })) };
  }
  let page = context({ dark: true });
  assert.deepEqual(page.active(), ["dark-hero", "dark-icon"]);
  page.change(false);
  assert.deepEqual(page.active(), ["dark-hero", "dark-icon", "light-hero", "light-icon"]);
  assert.equal(page.document.documentElement.dataset.theme, "light");
  stored.clear();
  page = context({ dark: true });
  assert.deepEqual(page.active(), ["dark-hero", "dark-icon"]);
  page.button.click();
  assert.deepEqual(page.active(), ["dark-hero", "dark-icon", "light-hero", "light-icon"]);
  assert.equal(stored.get("buildpane-theme"), "light");
  page.change(true);
  assert.equal(page.document.documentElement.dataset.theme, "light");
  page = context({ dark: true });
  assert.equal(page.document.documentElement.dataset.theme, "light");
  assert.deepEqual(page.active(), ["light-hero", "light-icon"]);
  page.change(false);
  assert.deepEqual(page.active(), ["light-hero", "light-icon"]);
  stored.clear();
  page = context({ dark: false });
  assert.deepEqual(page.active(), ["light-hero", "light-icon"]);
  page.change(true);
  assert.deepEqual(page.active(), ["dark-hero", "dark-icon", "light-hero", "light-icon"]);
});

test("README adds only a top logo and a website link", async () => {
  const readme = await readFile(path.join(repo, "README.md"), "utf8");
  assert.match(readme, /^# BuildPane\s+!\[BuildPane logo\]\(https:\/\/raw\.githubusercontent\.com\/swigerb\/BuildPane\/main\/site\/assets\/apple-touch-icon\.png\)/);
  assert.doesNotMatch(readme, /<img\b/i);
  assert.match(readme, /\[Project website\]\(https:\/\/swigerb\.github\.io\/BuildPane\/\)/);
});

test("installation has no pinned version and the home page links to GitHub", () => {
  for (const entry of [page("index.html"), page("docs/index.html")]) {
    for (const command of entry.source.matchAll(/<code\b[^>]*>([^<]*dotnet tool install[^<]*)<\/code>/g)) {
      assert.doesNotMatch(command[1], /--version\b|--version=|(?:^|\s)-v(?:\s|=)/i);
      assert.doesNotMatch(command[1], /\b\d+\.\d+\.\d+(?:[-+][\w.-]+)?\b/);
    }
    assert.doesNotMatch(entry.source, /dotnet tool install[^\n<]*\s--version\b/i);
  }
  assert.match(page("index.html").source, /<a href="https:\/\/github\.com\/swigerb\/BuildPane">Open source/);
  assert.match(page("index.html").source, /<h2 id="install-title">Get BuildPane\.<\/h2>/);
  assert.match(page("index.html").source, /macOS may block it until you clear the quarantine flag/);
});

test("404 has its project-prefixed stylesheet and site CSS imports no external resources", async () => {
  assert.match(page("404.html").source, /<link rel="stylesheet" href="\/BuildPane\/assets\/site\.css">/);
  const css = await readFile(path.join(root, "assets", "site.css"), "utf8");
  assert.doesNotMatch(css, /@import\s+(?:url\(\s*)?["']?(?:https?:)?\/\//i);
  assert.match(css, /\.docs-table-wrap\s*\+\s*p\s*\{\s*margin-top:\s*(?:1[6-9]|[2-9]\d|\d{3,})px/);
});

test("theme is set before paint, persists across pages and falls back safely to the OS", async () => {
  const theme = await readFile(path.join(root, "assets", "theme.js"), "utf8");
  const script = await readFile(path.join(root, "assets", "site.js"), "utf8");
  const stored = new Map();
  const storage = {
    getItem: key => stored.get(key) ?? null,
    setItem: (key, value) => stored.set(key, value),
  };
  function pageContext({ dark = false, search = "", localStorage = storage } = {}) {
    const document = { documentElement: { dataset: {} }, querySelector: () => null, querySelectorAll: () => [] };
    const listeners = [];
    const window = { location: { search }, localStorage, matchMedia: () => ({
      matches: dark, addEventListener: (_event, listener) => listeners.push(listener),
    }) };
    runInNewContext(theme, { window, document, URLSearchParams });
    return { window, document, change: matches => listeners.forEach(listener => listener({ matches })) };
  }
  let context = pageContext({ dark: true });
  assert.equal(context.document.documentElement.dataset.theme, "dark");
  context.change(false);
  assert.equal(context.document.documentElement.dataset.theme, "light");
  context.window.buildPaneTheme.set("dark");
  assert.equal(stored.get("buildpane-theme"), "dark");
  context.change(true);
  context.change(false);
  assert.equal(context.document.documentElement.dataset.theme, "dark");
  context = pageContext({ search: "", dark: false });
  assert.equal(context.document.documentElement.dataset.theme, "dark");
  assert.equal(context.document.documentElement.dataset.themeOverride, "true");
  context = pageContext({ search: "?theme=light", dark: true });
  assert.equal(context.document.documentElement.dataset.theme, "light");
  assert.equal(stored.get("buildpane-theme"), "dark");
  context = pageContext({ search: "?theme=system", dark: false });
  assert.equal(context.document.documentElement.dataset.theme, "light");
  context.change(true);
  assert.equal(context.document.documentElement.dataset.theme, "dark");
  const denied = { get getItem() { throw Error("denied"); }, setItem() { throw Error("denied"); } };
  context = pageContext({ localStorage: denied, dark: true });
  assert.equal(context.document.documentElement.dataset.theme, "dark");
  context.window.buildPaneTheme.set("light");
  context.change(true);
  assert.equal(context.document.documentElement.dataset.theme, "light");
  const document = { documentElement: { dataset: { theme: "dark" } }, querySelector: () => button, querySelectorAll: () => [] };
  const button = { hidden: true, setAttribute: (key, value) => button[key] = value, addEventListener: (_event, listener) => button.click = listener };
  const window = { matchMedia: () => ({}), buildPaneTheme: { set: theme => document.documentElement.dataset.theme = theme } };
  runInNewContext(script, { window, document, navigator: {} });
  assert.equal(button.hidden, false);
  assert.equal(button["aria-label"], "Switch to light theme");
  button.click();
  assert.equal(button["aria-label"], "Switch to dark theme");
  for (const name of ["index.html", "docs/index.html", "404.html"]) {
    assert.match(page(name).source, /<script src="(?:\/BuildPane\/|\.\.\/)?assets\/theme\.js"><\/script>/);
    assert.ok(page(name).source.indexOf("theme.js") < page(name).source.indexOf("site.css"));
  }
});
