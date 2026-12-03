# DeCloud Revenue Plan — the path to $500K

**Written:** 2026-12-03
**Basis:** code and config at master `d896094`. Figures marked *(config)* are read from
`appsettings.json`; market prices are stated as ranges from memory and must be re-checked
before they are used in public copy or a pricing decision.

---

## 1. Where revenue stands today

Revenue is zero and cannot be otherwise yet. Three gates sit in front of the first real dollar:

| Gate | State in the repo | Why it blocks revenue |
|---|---|---|
| Mainnet escrow | `Payment.ChainId = 80002` (Polygon Amoy testnet) *(config)* | All deposits are test USDC |
| Terms of Service | Text headed "NOT YET IN EFFECT", counsel-gated | No legal basis to charge or to enforce |
| Jurisdiction and reporting channel | Unanswered in `COMPLIANCE_INTEGRATION_PLAN.md` §2 | Blocks the ToS and the public launch |

Everything below assumes these are cleared. They are the critical path, ahead of any feature.

## 2. The arithmetic that decides the strategy

Platform default rates *(config)*: vCPU $0.004/h, memory $0.002/GB/h, disk $0.00005/GB/h,
GPU VRAM $0.003/GB/h, Standard bandwidth $0.005/h. Platform fee: **5%** *(config;* the code
default in `Payment.cs` is 15%*)*.

| Always-on VM | Bills per month | Platform earns at 5% |
|---|---|---|
| 4 vCPU / 8 GB / 80 GB | ~$29.50 | ~$1.48 |
| 8 vCPU / 32 GB / 100 GB + 24 GB VRAM | ~$128 | ~$6.40 |

$500K of platform revenue therefore needs **$10M of customer spend** at today's settings: about
6,500 GPU VMs or 28,000 CPU VMs running all year. That is not a traffic problem; no realistic
amount of traffic closes it. Two settings move the target far more than marketing can:

| Setting | 24 GB GPU VMs needed for $500K/yr |
|---|---|
| Today: 5% fee, VRAM $0.003/GB/h | ~6,500 |
| 15% fee, same prices | ~2,170 |
| 20% fee, VRAM near market (~$0.01/GB/h) | ~830 |

A 24 GB consumer GPU rents for very roughly $0.15–0.40/h on existing GPU marketplaces; DeCloud's
default prices one at about $0.07/h for the VRAM line. **The platform is priced below market and
takes a quarter to a third of the usual marketplace fee.** Cheap is a fine launch hook, but it
should be a deliberate, time-boxed promotion, not the default.

## 3. Revenue lines, ranked by how much they can carry

1. **Managed inference API (per-token).** An OpenAI-compatible endpoint that DeCloud operates on
   network GPUs, sold per million tokens. The platform sets the retail price and buys GPU-hours
   wholesale, so the margin is the spread (plausibly 30–60%), not 5%. The `vllm-inference-server`
   template and the GPU proxy are the building blocks; the distributed design in
   `LLM_INFERENCE_DESIGN.md` is the long-term version and is not required for a first release
   (pooled single-node vLLM endpoints behind one gateway and one API key are enough). This is the
   line most likely to reach six figures, and API aggregators are a ready distribution channel.
   **Blocked by SEC-1** only if tenants share a GPU process; a platform-operated endpoint is a
   single tenant per GPU and is compatible with the current invariant.
2. **GPU compute marketplace** at a 15–20% fee and market-level VRAM pricing.
3. **First-party capacity.** Nodes the platform runs itself keep 100% of the bill. A handful of
   leased GPU servers also solves cold-start supply and gives the inference API a quality floor.
4. **Paid templates** (15% of author price, already built) and, later, featured placement.
5. **CPU VMs.** Useful for traffic, trust and template variety; too cheap to carry the target.
6. **B2B**: the Relay SDK idea and private deployments. Real, but sales-led and slow; not for
   the first year.

## 4. What attracts traffic

Ranked by expected yield per unit of effort for a two-sided, crypto-native, self-hosting product.

| # | Channel | Mechanism | Status |
|---|---|---|---|
| 1 | Search-intent pages | One static page per app: "Deploy Ollama", "self-hosted Heroku alternative", "rent a Linux VM with crypto, no KYC" | **Shipped** (`wwwroot/marketing/`) |
| 2 | "Deploy on DeCloud" button | A link that opens the repo-deploy form prefilled; every open-source README that adds it is a backlink and a funnel | **Link shipped** (`?repo=&ref=&port=`); badge + docs still to do |
| 3 | Community launches | r/selfhosted, r/LocalLLaMA, Hacker News "Show HN", awesome-selfhosted, Coolify and Ollama communities | Needs mainnet or an honest "free testnet beta" framing |
| 4 | Supply-side acquisition | `/host/` earnings page aimed at GPU owners and existing hosts on other marketplaces | **Page shipped**; needs a one-line installer to link to |
| 5 | Community template pages | Every published community template gets its own indexable page, so content grows with the community | Needs a small backend endpoint (not built: no .NET toolchain in this session) |
| 6 | Referral credits | Both sides get credit on first deposit | Exists as unmerged commit `5aaa48d`; port after mainnet |
| 7 | Ecosystem listings | DePIN directories, Polygon ecosystem page, grant programmes | Outreach, no code |
| 8 | Comparison content | Honest price/feature tables against named alternatives | Needs verified competitor prices |

**Measure it.** There is no analytics anywhere in the product. Before any launch, add a
self-hosted, cookieless tool (Plausible or Umami fit the privacy positioning) and define one
funnel: page view → wallet connected → first deposit → first VM → VM alive after 7 days.

**The testnet is an asset for now.** "Free public beta, test USDC from a faucet" is a legitimate
hook for the self-hosting crowd and produces the reliability data and reviews the mainnet launch
needs. The public pages already show a testnet banner, driven by `ChainId`, that disappears on
mainnet without a code change.

## 5. Sequence

**Phase 0 — make revenue possible (blocking).**
Counsel and jurisdiction; ToS in force; mainnet escrow deployed and verified; decide the fee
(§2); review the two proxy templates against the compliance rubric (their public pages are
switched off until then: `"publish": false` in `marketing/templates.json`); find the cause of
the slow MongoDB Atlas link, because a slow dashboard loses every visitor the pages bring.

**Phase 1 — free beta and audience (can start now, on testnet).**
Deploy the public pages; submit `sitemap.xml` to search consoles; add analytics; publish the
"Deploy on DeCloud" badge; recruit 20–30 GPU hosts through `/host/`; run the community launches
as a beta; collect node and template reviews.

**Phase 2 — first revenue (mainnet).**
Launch promotion with a stated end date; referral credits; first-party GPU nodes; inference API
private beta with a few design partners.

**Phase 3 — scale the line that works.**
Inference API general availability and aggregator listings; community template pages; paid
template promotion; raise prices toward market as utilisation allows.

## 6. Honest odds

At the current fee and prices $500K is out of reach on any timescale worth planning for. With a
15–20% fee, market-level GPU pricing and an inference API, $500K of annual revenue corresponds to
roughly 800–2,000 busy GPUs or the token-volume equivalent. That is a credible 18–24 month
outcome after mainnet for a product that works well, and it is not guaranteed. The first
milestone worth committing to is smaller and tells you whether the rest is real: **$5K of
platform revenue in a single month, from at least 50 paying wallets.**

## 7. Decisions needed from the owner

1. Platform fee: stay at 5%, or move to 15–20% (optionally lower for customers a host brings)?
2. Default GPU VRAM price: keep below market as a dated promotion, or move toward market?
3. Is a platform-operated inference API in scope for the next quarter?
4. Will the platform run first-party GPU nodes?
5. Launch as a free testnet beta now, or stay quiet until mainnet?
