// Public marketing pages — static, crawlable HTML generated at build time.
//
// Why this exists: `/` is a wallet-login card and `/app` is a client-rendered
// SPA, so a search engine (or a person who clicked a link) finds no content.
// This emits plain HTML into the legacy build output so ASP.NET's existing
// static-file middleware serves it — no backend change, no runtime server.
//
//   /about/                what DeCloud is
//   /deploy/               index of one-click apps
//   /deploy/<slug>/        one page per template  (the search-intent pages)
//   /pricing/              rates, examples, live estimator
//   /host/                 node-operator acquisition
//   /sitemap.xml  /robots.txt  /site/*
//
// Prices are DERIVED from ../../appsettings.json (platform default rates), so
// a rate change moves these pages on the next build. They are estimates and
// are labelled as such; the exact quote is always the server's
// (POST /api/system/pricing/calculate), which the pricing page calls live.
//
// Zero dependencies. Runs from vite.config.js (closeBundle) and standalone:
//   node marketing/build.mjs [outDir]        (default: ./marketing-preview)

import { readFileSync, writeFileSync, mkdirSync, copyFileSync, existsSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const HERE = dirname(fileURLToPath(import.meta.url));
const readJson = (p) => JSON.parse(readFileSync(p, "utf8").replace(/^\uFEFF/, ""));

// ── config ──────────────────────────────────────────────────────────────────
function loadConfig() {
  const site = readJson(join(HERE, "site.json"));
  if (process.env.DECLOUD_SITE_ORIGIN) site.origin = process.env.DECLOUD_SITE_ORIGIN;
  site.origin = site.origin.replace(/\/+$/, "");

  // appsettings.json is the tracked baseline; appsettings.Production.json
  // (untracked, present on the server) overrides it section by section.
  const root = resolve(HERE, "..", "..");
  const base = readJson(join(root, "appsettings.json"));
  const prodPath = join(root, "appsettings.Production.json");
  const prod = existsSync(prodPath) ? readJson(prodPath) : {};
  const pricing = { ...base.Pricing, ...(prod.Pricing ?? {}) };
  const payment = { ...base.Payment, ...(prod.Payment ?? {}) };

  const need = [
    "DefaultCpuPerHour", "DefaultMemoryPerGbPerHour", "DefaultStoragePerGbPerHour",
    "DefaultGpuVramPerGbPerHour", "BandwidthStandardPerHour",
  ];
  for (const k of need) {
    if (typeof pricing[k] !== "number") throw new Error(`marketing: Pricing.${k} missing from appsettings`);
  }
  return {
    site,
    pricing,
    feePercent: Number(payment.PlatformFeePercent ?? 0),
    testnet: site.testnetChainIds.includes(String(payment.ChainId ?? "")),
  };
}

// Mirrors HourlyRateCalculator at platform default rates, Standard quality
// tier (1.0x), Standard bandwidth, no replication. Estimate only.
function hourly(spec, p) {
  return (
    spec.cpu * p.DefaultCpuPerHour +
    spec.ramGb * p.DefaultMemoryPerGbPerHour +
    spec.diskGb * p.DefaultStoragePerGbPerHour +
    (spec.vramGb ?? 0) * p.DefaultGpuVramPerGbPerHour +
    p.BandwidthStandardPerHour
  );
}
const usd = (n) => (n < 0.1 ? n.toFixed(3) : n.toFixed(2));
const monthly = (h) => (h * 24 * 30).toFixed(h * 720 < 10 ? 2 : 0);

// ── html helpers ────────────────────────────────────────────────────────────
const esc = (s) =>
  String(s).replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");

const specLine = (s) =>
  `${s.cpu} vCPU · ${s.ramGb} GB RAM · ${s.diskGb} GB disk` + (s.vramGb ? ` · ${s.vramGb} GB VRAM` : "");

function layout(cfg, { path, title, description, body, jsonLd = [], script = "" }) {
  const { site, testnet } = cfg;
  const url = site.origin + path;
  const ld = jsonLd
    .map((o) => `<script type="application/ld+json">${JSON.stringify(o).replace(/</g, "\\u003c")}</script>`)
    .join("\n");
  const nav = [
    ["/deploy/", "Apps"],
    ["/pricing/", "Pricing"],
    ["/host/", "Earn as a host"],
    ["/about/", "About"],
  ]
    .map(([h, t]) => `<a href="${h}"${path.startsWith(h) ? ' aria-current="page"' : ""}>${t}</a>`)
    .join("");
  return `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>${esc(title)}</title>
<meta name="description" content="${esc(description)}">
<link rel="canonical" href="${esc(url)}">
<meta name="color-scheme" content="light dark">
<meta property="og:type" content="website">
<meta property="og:site_name" content="${esc(site.name)}">
<meta property="og:title" content="${esc(title)}">
<meta property="og:description" content="${esc(description)}">
<meta property="og:url" content="${esc(url)}">
<meta property="og:image" content="${esc(site.origin)}/site/og.png">
<meta name="twitter:card" content="summary_large_image">
<link rel="stylesheet" href="/site/site.css">
${ld}
</head>
<body>
${testnet ? `<div class="stage">Public testnet. Payments use test USDC and have no real-world value yet.</div>` : ""}
<header class="top"><div class="wrap">
  <a class="brand" href="/about/"><span class="dot"></span>${esc(site.name)}</a>
  <nav>${nav}</nav>
  <a class="btn btn-primary" href="${site.appUrl}">Open app</a>
</div></header>
<main>
${body}
</main>
<footer><div class="wrap">
  <div><strong>${esc(site.name)}</strong><br><span class="muted">Full virtual machines on a decentralized network.</span></div>
  <div class="cols">
    <a href="/deploy/">One-click apps</a><a href="/pricing/">Pricing</a><a href="/host/">Earn as a host</a>
    <a href="/about/">About</a><a href="/tos.html">Terms</a><a href="/report.html">Report abuse</a>
  </div>
</div></footer>
${script}
</body>
</html>
`;
}

const cta = (href, label, ghost = false) =>
  `<a class="btn ${ghost ? "btn-ghost" : "btn-primary"} btn-lg" href="${href}">${esc(label)}</a>`;

const facts = (cfg) => `
<section class="wrap grid3">
  <div class="card"><h3>Full VMs, not containers</h3><p>Every workload is a KVM virtual machine with root access, SSH, a browser terminal and a file browser.</p></div>
  <div class="card"><h3>Wallet login, no KYC</h3><p>Sign in by signing a message with an Ethereum wallet. No email, no card, no identity checks.</p></div>
  <div class="card"><h3>Hourly USDC billing</h3><p>Deposit USDC on Polygon, pay by the hour, and withdraw what you do not use.${cfg.testnet ? " Currently on testnet." : ""}</p></div>
</section>`;

// ── pages ───────────────────────────────────────────────────────────────────
function templateCard(t, cfg) {
  const h = hourly(t.min, cfg.pricing);
  return `<a class="card tcard" href="/deploy/${t.slug}/">
  <span class="eyebrow">${esc(t.category)}${t.gpu ? " · GPU" : ""}</span>
  <h3>${esc(t.short)}</h3>
  <p>${esc(t.summary)}</p>
  <span class="price">from ~$${usd(h)}/hr</span>
</a>`;
}

function pageAbout(cfg, templates) {
  const { site } = cfg;
  const featured = templates.slice(0, 6).map((t) => templateCard(t, cfg)).join("\n");
  const body = `
<section class="hero wrap">
  <span class="eyebrow">Decentralized cloud</span>
  <h1>Deploy a VM or a GPU app in minutes. Pay by the hour in USDC.</h1>
  <p class="lead">DeCloud runs full virtual machines on hardware contributed by independent operators. Connect a wallet, pick an app, and it is live on its own HTTPS address. No account, no card, no KYC.</p>
  <div class="row">${cta(site.appUrl, "Open the app")}${cta("/deploy/", "Browse one-click apps", true)}</div>
</section>
${facts(cfg)}
<section class="wrap">
  <h2>Start from a template</h2>
  <div class="grid3">${featured}</div>
  <p><a href="/deploy/">See all apps →</a></p>
</section>
<section class="wrap grid2">
  <div>
    <h2>Built to stay up</h2>
    <ul class="ticks">
      <li>VM disks are continuously replicated across the network.</li>
      <li>If a host goes offline, the VM is rebuilt on another node from its replicated disk.</li>
      <li>Every VM gets an HTTPS subdomain with automatic certificates; raw TCP and UDP ports are available on request.</li>
      <li>Nodes behind home routers and carrier NAT participate through built-in relays, which keeps the network geographically broad.</li>
    </ul>
  </div>
  <div>
    <h2>Have spare hardware?</h2>
    <p>Run the node agent on a Linux machine, a GPU workstation or a PC with WSL2 and earn USDC for the VMs you host. Operators keep ${100 - cfg.feePercent}% of what their VMs bill.</p>
    <p>${cta("/host/", "Become a host", true)}</p>
  </div>
</section>`;
  return layout(cfg, {
    path: "/about/",
    title: `${site.name} — decentralized cloud VMs and GPUs, paid hourly in USDC`,
    description: site.tagline,
    body,
    jsonLd: [{ "@context": "https://schema.org", "@type": "Organization", name: site.name, url: site.origin + "/about/" }],
  });
}

function pageDeployIndex(cfg, templates) {
  const cats = [...new Set(templates.map((t) => t.category))];
  const sections = cats
    .map(
      (c) => `<h2>${esc(c)}</h2><div class="grid3">${templates
        .filter((t) => t.category === c)
        .map((t) => templateCard(t, cfg))
        .join("\n")}</div>`,
    )
    .join("\n");
  const body = `
<section class="hero wrap">
  <span class="eyebrow">One-click apps</span>
  <h1>Self-host AI, dev tools and databases without the setup</h1>
  <p class="lead">Each template boots a full VM with the app installed and reachable over HTTPS. You get root access and pay only for the hours it runs.</p>
</section>
<section class="wrap">${sections}
  <p class="muted note">Prices are estimates for each template's minimum size at platform default rates. Hosts set their own rates; the app shows the exact price before you deploy.</p>
</section>`;
  return layout(cfg, {
    path: "/deploy/",
    title: `One-click self-hosted apps on ${cfg.site.name}: Ollama, Stable Diffusion, Coolify and more`,
    description:
      "Deploy Ollama, Stable Diffusion, FLUX, vLLM, JupyterLab, Coolify, VS Code Server, PostgreSQL or a Minecraft server on a full VM. Hourly USDC billing, no KYC.",
    body,
  });
}

function pageTemplate(cfg, t) {
  const { site, pricing } = cfg;
  const hMin = hourly(t.min, pricing);
  const hRec = hourly(t.rec, pricing);
  const appHref =
    t.slug === "platform-general" ? `${site.appUrl}/deploy` : `${site.appUrl}/marketplace/${t.slug}`;
  const faq = [
    ...t.faq,
    ["How do I pay?", "Connect an Ethereum wallet, deposit USDC on Polygon, and the VM is billed by the hour from that balance. Unused balance can be withdrawn."],
    ["Do I need an account?", "No. Signing a message with your wallet is the login. There is no email, password or identity check."],
    ["Is this a container or a VM?", "A full KVM virtual machine with root access. You can SSH in or use the terminal and file browser in the app."],
  ];
  const body = `
<section class="hero wrap">
  <span class="eyebrow"><a href="/deploy/">Apps</a> / ${esc(t.category)}${t.gpu ? " · GPU" : ""}</span>
  <h1>${esc(t.headline)}</h1>
  <p class="lead">${esc(t.summary)}</p>
  <div class="row">${cta(appHref, `Deploy ${t.short}`)}<span class="price big">from ~$${usd(hMin)}/hr</span></div>
</section>
<section class="wrap grid2">
  <div class="card">
    <h2>What you get</h2>
    <ul class="ticks">${t.get.map((g) => `<li>${esc(g)}</li>`).join("")}</ul>
  </div>
  <div class="card">
    <h2>Sizes and estimated price</h2>
    <table>
      <tr><th></th><th>Spec</th><th>Per hour</th><th>Per month</th></tr>
      <tr><td>Minimum</td><td>${specLine(t.min)}</td><td class="mono">~$${usd(hMin)}</td><td class="mono">~$${monthly(hMin)}</td></tr>
      <tr><td>Recommended</td><td>${specLine(t.rec)}</td><td class="mono">~$${usd(hRec)}</td><td class="mono">~$${monthly(hRec)}</td></tr>
    </table>
    <p class="muted note">Estimates at platform default rates, Standard tier. Hosts set their own rates and the app shows the exact price before you deploy. Billing stops when you delete the VM.</p>
  </div>
</section>
<section class="wrap">
  <h2>How it works</h2>
  <ol class="steps">
    <li><strong>Connect a wallet.</strong> That is the whole sign-up.</li>
    <li><strong>Deposit USDC</strong> and press Deploy. The scheduler picks a node that meets the spec.</li>
    <li><strong>Open your app</strong> on its HTTPS address once the readiness checks pass.</li>
  </ol>
</section>
<section class="wrap">
  <h2>Questions</h2>
  ${faq.map(([q, a]) => `<details><summary>${esc(q)}</summary><p>${esc(a)}</p></details>`).join("\n")}
</section>
<section class="wrap center">${cta(appHref, `Deploy ${t.short}`)} ${cta("/deploy/", "See other apps", true)}</section>`;
  return layout(cfg, {
    path: `/deploy/${t.slug}/`,
    title: `${t.searchTitle} | ${site.name}`,
    description: `${t.summary} From about $${usd(hMin)}/hour, paid in USDC. No KYC.`,
    body,
    jsonLd: [
      {
        "@context": "https://schema.org",
        "@type": "FAQPage",
        mainEntity: faq.map(([q, a]) => ({
          "@type": "Question",
          name: q,
          acceptedAnswer: { "@type": "Answer", text: a },
        })),
      },
    ],
  });
}

function pagePricing(cfg) {
  const { pricing: p, site } = cfg;
  const rows = site.exampleVms
    .map((e) => {
      const h = hourly(e, p);
      return `<tr><td>${esc(e.label)}</td><td>${specLine(e)}</td><td class="mono">~$${usd(h)}</td><td class="mono">~$${monthly(h)}</td></tr>`;
    })
    .join("");
  const body = `
<section class="hero wrap">
  <span class="eyebrow">Pricing</span>
  <h1>Pay for the hours you use. Nothing else.</h1>
  <p class="lead">Each resource has an hourly rate. Hosts may set their own rates above the platform floor, and the app shows the exact price before you deploy.</p>
</section>
<section class="wrap grid2">
  <div class="card">
    <h2>Platform default rates</h2>
    <table>
      <tr><th>Resource</th><th>Per hour</th></tr>
      <tr><td>vCPU</td><td class="mono">$${p.DefaultCpuPerHour}</td></tr>
      <tr><td>Memory, per GB</td><td class="mono">$${p.DefaultMemoryPerGbPerHour}</td></tr>
      <tr><td>Disk, per GB</td><td class="mono">$${p.DefaultStoragePerGbPerHour}</td></tr>
      <tr><td>GPU VRAM, per GB</td><td class="mono">$${p.DefaultGpuVramPerGbPerHour}</td></tr>
      <tr><td>Bandwidth, Standard tier (flat)</td><td class="mono">$${p.BandwidthStandardPerHour}</td></tr>
    </table>
    <p class="muted note">Quality tier (Guaranteed, Standard, Balanced, Burstable) scales the CPU, memory and disk lines. Disk replication is priced separately.</p>
  </div>
  <div class="card">
    <h2>Estimate a VM</h2>
    <form id="calc" class="calc">
      <label>vCPU <input name="cpu" type="number" min="1" max="64" value="4"></label>
      <label>Memory (GB) <input name="ram" type="number" min="1" max="256" value="8"></label>
      <label>Disk (GB) <input name="disk" type="number" min="3" max="2000" value="80"></label>
      <label>GPU VRAM (GB) <input name="vram" type="number" min="0" max="80" value="0"></label>
    </form>
    <p class="price big" id="calc-out" aria-live="polite">—</p>
    <p class="muted note" id="calc-src">Enable JavaScript for a live quote from the pricing API.</p>
  </div>
</section>
<section class="wrap">
  <h2>Examples</h2>
  <table>
    <tr><th>Use</th><th>Spec</th><th>Per hour</th><th>Per month (always on)</th></tr>
    ${rows}
  </table>
  <p class="muted note">Estimates at platform default rates, Standard tier and Standard bandwidth.</p>
  <p class="center">${cta(site.appUrl, "Open the app")}</p>
</section>`;
  // Live quote from the server's own billing formula; falls back to the
  // build-time default rates if the API is unreachable.
  const script = `<script>
(function(){
  var f=document.getElementById('calc'),out=document.getElementById('calc-out'),src=document.getElementById('calc-src');
  var R=${JSON.stringify({ c: p.DefaultCpuPerHour, m: p.DefaultMemoryPerGbPerHour, d: p.DefaultStoragePerGbPerHour, g: p.DefaultGpuVramPerGbPerHour, b: p.BandwidthStandardPerHour })};
  var GB=1073741824,seq=0,timer;
  function show(h,live){out.textContent='$'+h.toFixed(h<0.1?4:3)+'/hr  ·  $'+(h*720).toFixed(2)+'/mo';
    src.textContent=live?'Live quote from the pricing API at platform default rates.':'Estimate from platform default rates.';}
  function run(){
    var v={cpu:+f.cpu.value||1,ram:+f.ram.value||1,disk:+f.disk.value||3,vram:+f.vram.value||0},my=++seq;
    show(v.cpu*R.c+v.ram*R.m+v.disk*R.d+v.vram*R.g+R.b,false);
    var body={virtualCpuCores:v.cpu,memoryBytes:v.ram*GB,diskBytes:v.disk*GB};
    if(v.vram>0)body.gpuVramBytes=v.vram*GB;
    fetch('/api/system/pricing/calculate',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(body)})
      .then(function(r){return r.ok?r.json():null})
      .then(function(j){var h=j&&j.data&&j.data.hourlyTotal;if(my===seq&&typeof h==='number'&&h>0)show(h,true)})
      .catch(function(){});
  }
  f.addEventListener('input',function(){clearTimeout(timer);timer=setTimeout(run,250)});
  f.addEventListener('submit',function(e){e.preventDefault()});
  run();
})();
</script>`;
  return layout(cfg, {
    path: "/pricing/",
    title: `${site.name} pricing — hourly VM and GPU rates in USDC`,
    description: `Transparent hourly rates: vCPU $${p.DefaultCpuPerHour}, memory $${p.DefaultMemoryPerGbPerHour}/GB, GPU VRAM $${p.DefaultGpuVramPerGbPerHour}/GB. Estimate any VM and pay in USDC.`,
    body,
    script,
  });
}

function pageHost(cfg) {
  const { site, pricing: p, feePercent } = cfg;
  const keep = 1 - feePercent / 100;
  const ex = site.exampleVms
    .map((e) => {
      const m = hourly(e, p) * 720 * keep;
      return `<tr><td>${specLine(e)}</td><td class="mono">~$${m.toFixed(2)}</td></tr>`;
    })
    .join("");
  const body = `
<section class="hero wrap">
  <span class="eyebrow">For hardware owners</span>
  <h1>Earn USDC from the hardware you already own</h1>
  <p class="lead">Install the node agent, and the network schedules paying VMs onto your spare CPU, memory, disk and GPU. You keep ${100 - feePercent}% of what they bill and set your own prices.</p>
  <div class="row">${cta(site.nodeAgentRepo, "Get the node agent")}${cta("/pricing/", "See the rates", true)}</div>
</section>
<section class="wrap grid3">
  <div class="card"><h3>Works behind home internet</h3><p>No public IP? Nodes behind carrier-grade NAT are connected through relay nodes automatically.</p></div>
  <div class="card"><h3>Consumer GPUs welcome</h3><p>GPUs are shared with VMs through a CUDA proxy, so hosts without IOMMU passthrough, including Windows PCs running WSL2, can serve AI workloads.</p></div>
  <div class="card"><h3>Paid on-chain</h3><p>Usage is settled to an escrow contract on Polygon. Withdraw your earnings to your wallet whenever you like.</p></div>
</section>
<section class="wrap grid2">
  <div>
    <h2>What a hosted VM earns</h2>
    <table>
      <tr><th>VM running on your node, all month</th><th>You receive</th></tr>
      ${ex}
    </table>
    <p class="muted note">At platform default rates and a ${feePercent}% platform fee. Actual earnings depend on demand for your node, your own prices and your uptime; idle capacity earns nothing.</p>
  </div>
  <div>
    <h2>What you need</h2>
    <ul class="ticks">
      <li>A 64-bit Linux machine with KVM (Ubuntu 22.04+ recommended), or Windows with WSL2. ARM boards are supported.</li>
      <li>An Ethereum wallet address to receive earnings.</li>
      <li>A stable connection. Uptime is tracked and shown to customers choosing a node.</li>
    </ul>
    <h2>How it works</h2>
    <ol class="steps">
      <li><strong>Install</strong> the node agent and register with your wallet.</li>
      <li><strong>Benchmark.</strong> The agent measures your hardware and lists it in the node marketplace.</li>
      <li><strong>Host.</strong> VMs are scheduled to you; earnings accrue hourly.</li>
    </ol>
  </div>
</section>`;
  return layout(cfg, {
    path: "/host/",
    title: `Earn USDC renting out your GPU or server | ${site.name}`,
    description: `Host VMs on your spare hardware and keep ${100 - feePercent}% of the revenue. Works behind home internet and on consumer GPUs, including Windows with WSL2.`,
    body,
  });
}

// ── build ───────────────────────────────────────────────────────────────────
export function buildMarketing(outDir) {
  const cfg = loadConfig();
  const templates = readJson(join(HERE, "templates.json")).filter((t) => t.publish !== false);

  const pages = [
    ["about", pageAbout(cfg, templates)],
    ["deploy", pageDeployIndex(cfg, templates)],
    ["pricing", pagePricing(cfg)],
    ["host", pageHost(cfg)],
    ...templates.map((t) => [`deploy/${t.slug}`, pageTemplate(cfg, t)]),
  ];
  for (const [dir, html] of pages) {
    mkdirSync(join(outDir, dir), { recursive: true });
    writeFileSync(join(outDir, dir, "index.html"), html);
  }

  mkdirSync(join(outDir, "site"), { recursive: true });
  for (const f of ["site.css", "og.png"]) {
    if (existsSync(join(HERE, f))) copyFileSync(join(HERE, f), join(outDir, "site", f));
  }

  const today = new Date().toISOString().slice(0, 10);
  const urls = ["/", ...pages.map(([d]) => `/${d}/`)];
  writeFileSync(
    join(outDir, "sitemap.xml"),
    `<?xml version="1.0" encoding="UTF-8"?>\n<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">\n` +
      urls.map((u) => `  <url><loc>${cfg.site.origin}${u}</loc><lastmod>${today}</lastmod></url>`).join("\n") +
      `\n</urlset>\n`,
  );
  // The app and API hold nothing a crawler should index.
  writeFileSync(
    join(outDir, "robots.txt"),
    `User-agent: *\nAllow: /\nDisallow: /app/\nDisallow: /api/\n\nSitemap: ${cfg.site.origin}/sitemap.xml\n`,
  );
  return { pages: pages.length, outDir };
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const out = resolve(process.argv[2] ?? join(HERE, "..", "marketing-preview"));
  const r = buildMarketing(out);
  console.log(`marketing: wrote ${r.pages} pages + sitemap.xml + robots.txt to ${r.outDir}`);
}
