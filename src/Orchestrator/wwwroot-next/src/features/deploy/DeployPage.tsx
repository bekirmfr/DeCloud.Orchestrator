import { useState, useMemo, useEffect } from "react";
import { useParams, useSearchParams, useNavigate, Link } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import {
    useTemplate, useImages, useBalance, useDeploy, creditNeeded, specFloorErrors, templateFee,
    allowedQualityTiers, allowedBandwidthTiers, QUALITY_TIERS, BANDWIDTH_TIERS,
    REPLICATION_FACTORS, REPLICATION_VALUES,
    CUSTOMIZE_HINTS, NEW_NODE_PRICES, resolveImageId, useConstraintVocabulary, usePlatformVariables,
    usePriceEstimate, useDebounced,
} from "./useDeploy";
import { gpuChoices, DEFAULT_VRAM_GB, GPU_CHOICES, NO_GPU, SHARED_GPU, WHOLE_GPU } from "./gpuChoice";
import { ConstraintBuilder, MatchingNodes } from "./ConstraintBuilder";
import { publicIpAdvice } from "./constraintPresets";
import { shouldRevealPassword, takesSshKeys, type DeployResult, type TemplateSpec, type Constraint } from "./deploySubmit";
import { useDeployTerms } from "./useDeployTerms";
import { DeployTarget } from "./DeployTarget";
import { DeployCost } from "./DeployCost";
import { DepositModal } from "../billing/DepositModal";
import { rate } from "../billing/useBalance";
import { PasswordReveal } from "./PasswordReveal";
import { SshLogin } from "./SshLogin";
import type { AppError } from "../../api/errors";
import { useOnlineNodes } from "../nodes/useNodes";
import { cores, VmSpec } from "../vms/VmSpec";
import { SolutionPlan } from "../solutions/SolutionPlan";
import { besideDesign, useDeployTogether, useRunningVms, useSolutionCheck } from "../solutions/solutions";

// Phase 3 · deploy sub-step 2 — the ONE-CLICK deploy page.
// Route: /app/marketplace/:slug/deploy. The hot path is a single button:
// "Deploy with recommended settings" sends ONLY { vmName } — the server merges
// template.RecommendedSpec (BuildVmRequestFromTemplateAsync). Customize is a
// later sub-step. Fund gate + runway are UX pre-checks; the server enforces.


function Card({ title, children }: { title?: string; children: React.ReactNode }) {
    return (
        <div style={{ border: "1px solid var(--border-subtle)", borderRadius: "var(--radius-card)", padding: "var(--space-5)", background: "var(--surface-1)" }}>
            {title && <h2 style={{ fontFamily: "var(--font-display)", fontSize: "var(--text-md)", fontWeight: 600, marginBottom: "var(--space-3)" }}>{title}</h2>}
            {children}
        </div>
    );
}

/** Label/value line used by the cost breakdown. Local to this page — the VM
 *  cockpit has its own; sharing one would couple two unrelated layouts. */
function Row({ k, v }: { k: string; v: React.ReactNode }) {
    return (
        <div style={{ display: "flex", justifyContent: "space-between", gap: 16, padding: "4px 0" }}>
            <span style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>{k}</span>
            <span style={{ fontFamily: "var(--font-mono)", fontSize: 12.5 }}>{v}</span>
        </div>
    );
}

// Per-selector help text ("description cards" parity — copy lives in
// CUSTOMIZE_HINTS). Sits inside the .field flex column, so it stacks under the
// control with the field's own gap.
function Hint({ children }: { children: React.ReactNode }) {
    return (
        <span style={{ color: "var(--text-secondary)", fontSize: "var(--text-xs)", lineHeight: 1.4 }}>
            {children}
        </span>
    );
}

export function DeployPage() {
    const { slug = "" } = useParams();
    const [searchParams] = useSearchParams();
    const pinnedNodeId = searchParams.get("node") || undefined;
    const { api, session } = useAuth();
    const userId = session.kind === "authenticated" || session.kind === "uncertain" ? session.user.id : undefined;
    const navigate = useNavigate();

    const { data: template, isLoading, error } = useTemplate(api, slug);
    const { data: platformVars } = usePlatformVariables(api);

    // User-facing variables to collect at deploy: declared Static variables whose
    // resolverKey/name has NO platform resolver (dynamics + resolver-backed statics
    // are filled by the platform). Values ride to the renderer via EnvironmentVariables
    // → the custom:cloud-init-vars label → UserSuppliedStatics.
    const userVars = useMemo(() => {
        const platformStatics = new Set((platformVars?.static ?? []).map((s) => s.toLowerCase()));
        return (template?.variables ?? []).filter((v) => {
            const isStatic = v.kind === 0 || String(v.kind).toLowerCase() === "static";
            if (!isStatic) return false;
            const key = (v.resolverKey || v.name).toLowerCase();
            return !platformStatics.has(key);
        });
    }, [template?.variables, platformVars?.static]);
    const [varValues, setVarValues] = useState<Record<string, string>>({});
    useEffect(() => {
        if (userVars.length === 0) return;
        setVarValues((prev) => {
            const next = { ...prev };
            for (const v of userVars) if (!(v.name in next)) next[v.name] = v.defaultValue ?? "";
            return next;
        });
    }, [userVars]);
    const missingRequired = userVars.filter((v) => v.required && !(varValues[v.name] ?? "").trim());
    const { data: balance } = useBalance(api);
    const deploy = useDeploy(api);
    const images = useImages(api);
    const vocab = useConstraintVocabulary(api);
    const onlineNodes = useOnlineNodes(api);

    const [vmName, setVmName] = useState("");
    const [customize, setCustomize] = useState(false);
    // Spec inputs live in human units (cores / GB); converted on submit.
    const [sshKeyOnly, setSshKeyOnly] = useState(false);
    const [cpu, setCpu] = useState<number | null>(null);
    const [memGb, setMemGb] = useState<number | null>(null);
    const [diskGb, setDiskGb] = useState<number | null>(null);
    const [replication, setReplication] = useState<number | null>(null);
    const [tier, setTier] = useState<number | null>(null);
    const [bwTier, setBwTier] = useState<number | null>(null);
    const [gpuMode, setGpuMode] = useState<number | null>(null);
    const [gpuVramGb, setGpuVramGb] = useState<number | null>(null);
    const [osImage, setOsImage] = useState<string>("");   // "" = platform default (server fills)
    const [userConstraints, setUserConstraints] = useState<Constraint[]>([]);
    const [revealed, setRevealed] = useState<{ vmId: string; password: string } | null>(null);
    const [depositOpen, setDepositOpen] = useState(false);
    const [besideId, setBesideId] = useState("");         // the running VM whose node this one shares
    const runningVms = useRunningVms(api).data;
    const deployTogether = useDeployTogether(api);

    // ── EVERYTHING ABOVE THE EARLY RETURNS MUST BE UNCONDITIONAL ────────────
    // Rules of Hooks: the hook count has to be identical on every render. The
    // early returns below run only while the template loads, so any hook placed
    // after them is skipped on the loading render and called on the loaded one —
    // React then throws #310 ("rendered more hooks than during the previous
    // render"). It presents as intermittent because a cached template skips the
    // loading render entirely. Hence `template` is optional here and narrowed
    // only after the guards.
    const rec = template?.recommendedSpec;
    const gbOf = (b?: number) => (b ? Math.round(b / 1024 ** 3) : 0);

    // Seeded from RecommendedSpec until the user edits a field.
    const effCpu = cpu ?? rec?.virtualCpuCores ?? 1;
    const effMemGb = memGb ?? gbOf(rec?.memoryBytes) ?? 1;
    const effDiskGb = diskGb ?? gbOf(rec?.diskBytes) ?? 10;
    // Valid set {0,1,3,5}; seed from the template's recommendation, else ephemeral.
    const effReplication = replication ?? rec?.replicationFactor ?? 0;

    const qualityOptions = allowedQualityTiers(template?.minimumSpec?.qualityTier);
    const bandwidthOptions = allowedBandwidthTiers(template?.minimumSpec?.bandwidthTier);
    const effTier = tier ?? rec?.qualityTier ?? qualityOptions[qualityOptions.length - 1] ?? 1;
    const effBwTier = bwTier ?? rec?.bandwidthTier ?? template?.defaultBandwidthTier ?? bandwidthOptions[0] ?? 0;
    // Pinned template image wins over the user's pick; "" → omit (server default).
    const effImageId = resolveImageId(rec?.imageId, osImage);
    const gpuModes = gpuChoices(template, (onlineNodes ?? []).filter((n) => !pinnedNodeId || n.nodeId === pinnedNodeId), effImageId);
    // A choice that isn't there any more (Alpine was picked after it) doesn't count.
    const wantedGpuMode = gpuMode ?? (rec?.gpuMode || template?.defaultGpuMode || NO_GPU);
    const effGpuMode = gpuModes.includes(wantedGpuMode) ? wantedGpuMode : gpuModes[0];
    const effGpuVramGb = gpuVramGb ?? (gbOf(rec?.gpuVramBytes) || DEFAULT_VRAM_GB);
    // The server refuses a shared card without an amount, so a template without one is
    // deployed with the amount shown here.
    const namesNoVram = effGpuMode === SHARED_GPU && !rec?.gpuVramBytes;
    // Template-imposed constraints (read-only) travel with RecommendedSpec; the
    // user's own are appended. Both must be forwarded in customSpec (customising
    // otherwise drops the template's, same rule as bandwidth/GPU/image).
    const lockedConstraints = rec?.constraints ?? [];
    const allConstraints = [...lockedConstraints, ...userConstraints];
    const publicIp = pinnedNodeId ? null : publicIpAdvice(effBwTier, allConstraints);

    const customSpec: TemplateSpec = {
        virtualCpuCores: effCpu,
        memoryBytes: effMemGb * 1024 ** 3,
        diskBytes: effDiskGb * 1024 ** 3,
        replicationFactor: effReplication,
        // Carry the rest of RecommendedSpec forward, then re-apply the template
        // defaults the server would have applied itself had we sent no customSpec.
        ...(effImageId ? { imageId: effImageId } : {}),
        qualityTier: effTier,
        bandwidthTier: effBwTier,
        gpuMode: effGpuMode,
        ...(effGpuMode !== NO_GPU ? { gpuVramBytes: effGpuVramGb * 1024 ** 3, requiresGpu: true } : {}),
        ...(allConstraints.length ? { constraints: allConstraints } : {}),
    };

    // Price the spec that would actually be deployed — the recommended one when
    // not customising. Debounced so typing in a number field doesn't fire per
    // keystroke; the JSON doubles as the query key and the request body. Null
    // until the template arrives, which the query treats as disabled.
    const specJson = template ? JSON.stringify(customSpec) : null;
    const debouncedSpecJson = useDebounced(specJson, 400);
    const { data: price } = usePriceEstimate(api, debouncedSpecJson);

    const terms = useDeployTerms(api, pinnedNodeId, template && customSpec);

    // Collect user-facing variable values (user override or declared default).
    const environmentVariables: Record<string, string> = {};
    for (const v of userVars) {
        const val = (varValues[v.name] ?? v.defaultValue ?? "").trim();
        if (val) environmentVariables[v.name] = val;
    }

    // Together with a running VM it becomes a small solution, and the server says before where both fit.
    const beside = pinnedNodeId ? undefined : runningVms?.find((v) => v.id === besideId);
    const design = beside && template ? besideDesign(beside, vmName.trim() || "new-vm", {
        templateId: template.id, environmentVariables, spec: { ...customSpec, acceptedTerms: terms.accepted },
        publicPorts: (template.exposedPorts ?? []).filter((p) => p.isPublic).map((p) => p.port), // as when it is deployed alone
    }) : null;
    const together = useSolutionCheck(api, design);
    const plan = beside ? together.data : undefined;

    /** Drop every spec edit so the eff* values fall back to RecommendedSpec. */
    function resetSpec() {
        setCpu(null); setMemGb(null); setDiskGb(null);
        setReplication(null);
        setTier(null); setBwTier(null); setGpuMode(null); setGpuVramGb(null);
        setOsImage("");
        setUserConstraints([]);
    }

    /**
     * Leaving Customize must RESET, not just hide. One-click sends no customSpec,
     * so the server deploys RecommendedSpec — but the price estimate is built from
     * the eff* values. Keeping stale edits behind a collapsed panel would show a
     * cost the deploy wouldn't actually incur.
     */
    function toggleCustomize() {
        if (customize) resetSpec();
        setCustomize(!customize);
    }

    // ── Hooks done. Guards and plain derivations from here. ─────────────────
    if (isLoading) return <p style={{ color: "var(--text-secondary)" }}>Loading template…</p>;
    if (error) return <p role="alert" style={{ color: "var(--danger)" }}>{(error as AppError)?.message ?? "Couldn't load this template."}</p>;
    if (!template) return null;

    const floorErrors = customize ? specFloorErrors(customSpec, template.minimumSpec) : [];
    if (effGpuMode === SHARED_GPU && !(effGpuVramGb >= 1)) floorErrors.push("A shared graphics card needs at least 1 GB of graphics card memory.");

    const fee = templateFee(template, userId);
    const needed = creditNeeded(balance, price, fee);
    const blocked = !!balance && needed != null && balance.balance < needed;

    async function onDeploy() {
        const name = vmName.trim();
        if (!name) return;
        if (missingRequired.length > 0) return;
        if (design) {
            if (!plan) return;
            try {
                const made = (await deployTogether.mutateAsync({ design, check: plan })).find((r) => r.action === "create");
                if (made?.vmId && shouldRevealPassword(made.password ?? undefined)) setRevealed({ vmId: made.vmId, password: made.password! });
                else navigate(made?.vmId ? `/vms/${made.vmId}` : "/solutions");
            } catch {
                // Shown below, from deployTogether.error.
            }
            return;
        }
        const hasEnv = Object.keys(environmentVariables).length > 0;
        try {
            // One-click: NO customSpec — the server applies template.RecommendedSpec.
            const result: DeployResult = await deploy.mutateAsync({
                templateId: template!.id,
                // One-click sends NO customSpec so the server applies RecommendedSpec
                // *and* its own template defaults. Customise sends a full spec — which
                // is why customSpec above re-applies bandwidth/GPU explicitly.
                payload: { vmName: name, customSpec: customize || namesNoVram ? customSpec : null, environmentVariables: hasEnv ? environmentVariables : undefined, nodeId: pinnedNodeId, acceptedTerms: terms.accepted, sshKeyOnly },
            });
            // Reveal only the human-readable generated password (legacy sniff).
            if (shouldRevealPassword(result.password)) {
                setRevealed({ vmId: result.vmId, password: result.password });
            } else {
                navigate(`/vms/${result.vmId}`);
            }
        } catch {
            // Error surfaced below via deploy.error — nothing to do here.
        }
    }

    return (
        <section style={{ display: "flex", flexDirection: "column", gap: "var(--space-5)", maxWidth: 720 }}>
            <div>
                <Link to="/vms" style={{ color: "var(--text-accent)", fontSize: "var(--text-sm)" }}>← VMs</Link>
            </div>

            <header>
                <h1 style={{ fontFamily: "var(--font-display)", fontWeight: 600 }}>Deploy {template.name}</h1>
                {template.description && (
                    <p style={{ color: "var(--text-secondary)", marginTop: 4 }}>{template.description}</p>
                )}
                {pinnedNodeId && <DeployTarget api={api} nodeId={pinnedNodeId} bandwidthTier={effBwTier} />}
            </header>

            <Card title="What you’ll get">
                {/* The EFFECTIVE spec — what will actually be deployed — so editing a
                Customize field updates this summary and the price together. */}
                <p style={{ fontFamily: "var(--font-mono)", fontSize: 13 }}>
                    <VmSpec cpu={effCpu} memoryGb={effMemGb} diskGb={effDiskGb} />
                </p>
                <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)", marginTop: 4 }}>
                    {QUALITY_TIERS[effTier]?.split(" — ")[0] ?? "Standard"} ·{" "}
                    {BANDWIDTH_TIERS[effBwTier]?.split(" — ")[0] ?? "Unmetered"} bandwidth
                    {effGpuMode === SHARED_GPU && ` · shared graphics card, ${effGpuVramGb} GB`}
                    {effGpuMode === WHOLE_GPU && " · whole graphics card"}
                </p>
                {/* Too little credit is said here and not instead of the form: a smaller VM may fit. */}
                <DeployCost price={price} fee={fee} balance={balance} needed={needed} onBuy={() => setDepositOpen(true)} />
            </Card>

            <Card>
                <label className="field">
                    <span>Name your VM</span>
                    <input
                        value={vmName}
                        onChange={(e) => setVmName(e.target.value)}
                        placeholder="my-vm"
                        maxLength={40}
                    />
                </label>
                <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-xs)", marginTop: 6 }}>
                    A unique suffix is appended automatically.
                </p>
                {takesSshKeys(template) && (
                    <div style={{ marginTop: 16 }}>
                        <SshLogin api={api} keyOnly={sshKeyOnly} onChange={setSshKeyOnly} />
                    </div>
                )}

                {userVars.length > 0 && (
                    <div style={{ marginTop: 16, display: "flex", flexDirection: "column", gap: 12 }}>
                        <strong style={{ fontSize: "var(--text-sm)" }}>Configuration</strong>
                        {userVars.map((v) => (
                            <label key={v.name} className="field">
                                <span>{v.name}{v.required ? " *" : ""}</span>
                                <input
                                    value={varValues[v.name] ?? ""}
                                    onChange={(e) => setVarValues((prev) => ({ ...prev, [v.name]: e.target.value }))}
                                    placeholder={v.defaultValue || ""}
                                />
                                {v.description && (
                                    <span style={{ color: "var(--text-secondary)", fontSize: "var(--text-xs)", lineHeight: 1.4 }}>{v.description}</span>
                                )}
                            </label>
                        ))}
                        {missingRequired.length > 0 && (
                            <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-xs)" }}>
                                Fill the required fields (*) before deploying.
                            </p>
                        )}
                    </div>
                )}

                {!pinnedNodeId && !!runningVms?.length && (
                    <div style={{ marginTop: 16 }}>
                        <label className="field">
                            <span>On the same node as</span>
                            <select value={besideId} onChange={(e) => setBesideId(e.target.value)}>
                                <option value="">No particular VM</option>
                                {runningVms.map((v) => <option key={v.id} value={v.id}>{v.name}</option>)}
                            </select>
                            <Hint>Keeps the two together, also if their node is lost. You find them under Solutions afterwards.</Hint>
                        </label>
                        {beside && together.error && <p role="alert" style={{ color: "var(--danger)", fontSize: "var(--text-sm)" }}>{together.error.message}</p>}
                        {beside && !plan && !together.error && <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>Looking for a node for both…</p>}
                        {plan && <SolutionPlan check={plan} constraintsOf={(name) => (name === beside?.name ? undefined : allConstraints)} />}
                    </div>
                )}

                {(design ? deployTogether.error : deploy.error) && (
                    <p role="alert" style={{ color: "var(--danger)", fontSize: "var(--text-sm)", marginTop: 12 }}>
                        {(design ? deployTogether.error : deploy.error)?.message ?? "Deployment failed."}
                    </p>
                )}

                <div style={{ marginTop: "var(--space-4)" }}>
                    <button
                        className="btn-ghost"
                        onClick={toggleCustomize}
                        aria-expanded={customize}
                        style={{ fontSize: "var(--text-sm)" }}
                    >
                        {customize ? "Use recommended settings" : "Customize resources"}
                    </button>
                </div>

                {customize && (
                    <div style={{ marginTop: "var(--space-4)", display: "grid", gridTemplateColumns: "repeat(auto-fit, minmax(min(100%, 280px), 1fr))", gap: "var(--space-3)", alignItems: "start" }}>
                        <label className="field">
                            <span>CPU cores</span>
                            <input type="number" min={1} max={32} value={effCpu}
                                onChange={(e) => setCpu(Number(e.target.value))} />
                            <Hint>{CUSTOMIZE_HINTS.cpu}</Hint>
                        </label>
                        <label className="field">
                            <span>Memory (GB)</span>
                            <input type="number" min={1} max={128} value={effMemGb}
                                onChange={(e) => setMemGb(Number(e.target.value))} />
                            <Hint>{CUSTOMIZE_HINTS.memory}</Hint>
                        </label>
                        <label className="field">
                            <span>Disk (GB)</span>
                            <input type="number" min={10} max={2000} value={effDiskGb}
                                onChange={(e) => setDiskGb(Number(e.target.value))} />
                            <Hint>{CUSTOMIZE_HINTS.disk}</Hint>
                        </label>

                        {gpuModes.length > 1 && (
                            <label className="field">
                                <span>Graphics card</span>
                                <select value={effGpuMode} onChange={(e) => setGpuMode(Number(e.target.value))}>
                                    {gpuModes.map((m) => <option key={m} value={m}>{GPU_CHOICES[m]}</option>)}
                                </select>
                                <Hint>{CUSTOMIZE_HINTS.gpu}</Hint>
                            </label>
                        )}
                        {effGpuMode !== NO_GPU && (
                            <label className="field">
                                {/* A whole card is billed by the memory of the one it gets, so there it only sets the estimate. */}
                                <span>Graphics card memory (GB){effGpuMode === WHOLE_GPU && ", for the estimate only"}</span>
                                <input type="number" min={1} max={80} value={effGpuVramGb}
                                    onChange={(e) => setGpuVramGb(Number(e.target.value))} />
                                {effGpuMode === SHARED_GPU && <Hint>{CUSTOMIZE_HINTS.gpuMemory}</Hint>}
                            </label>
                        )}

                        <label className="field">
                            <span>Durability</span>
                            <select value={effReplication} onChange={(e) => setReplication(Number(e.target.value))}>
                                {REPLICATION_VALUES.map((r) => (
                                    <option key={r} value={r}>{REPLICATION_FACTORS[r]}</option>
                                ))}
                            </select>
                            <Hint>{CUSTOMIZE_HINTS.replication}</Hint>
                        </label>

                        <label className="field">
                            <span style={{ display: "inline-flex", alignItems: "center", gap: 6 }}>
                                Operating system
                                {rec?.imageId && (
                                    <span title="Set by the template — this can't be changed" style={{ display: "inline-flex", alignItems: "center", gap: 3, fontSize: "var(--text-xs)", fontWeight: "var(--fw-medium)", color: "var(--text-tertiary)" }}>
                                        🔒 Locked
                                    </span>
                                )}
                            </span>
                            {rec?.imageId ? (
                                <>
                                    {/* Template pins the OS (its cloud-init is OS-specific, and
                                      * resolveImageId makes the pinned image win) — a disabled
                                      * select keeps it visually consistent with the other fields
                                      * while conveying it can't be changed. */}
                                    <select disabled value={rec.imageId}>
                                        <option value={rec.imageId}>{images.data?.find((im) => im.id === rec?.imageId)?.name ?? rec?.imageId ?? ""}</option>
                                    </select>
                                    <Hint>Set by this template — its setup is specific to this OS.</Hint>
                                </>
                            ) : (
                                <>
                                    <select value={osImage} onChange={(e) => setOsImage(e.target.value)}>
                                        <option value="">Recommended default</option>
                                        {(images.data ?? []).map((im) => (
                                            <option key={im.id} value={im.id}>
                                                {im.name || `${im.osName ?? ""} ${im.version ?? ""}`.trim() || im.id}
                                            </option>
                                        ))}
                                    </select>
                                    <Hint>{CUSTOMIZE_HINTS.os}</Hint>
                                </>
                            )}
                        </label>

                        <label className="field">
                            <span>Performance tier</span>
                            <select value={effTier} onChange={(e) => setTier(Number(e.target.value))}>
                                {qualityOptions.map((t) => (
                                    <option key={t} value={t}>{QUALITY_TIERS[t]}</option>
                                ))}
                            </select>
                            <Hint>{CUSTOMIZE_HINTS.tier}</Hint>
                        </label>

                        <label className="field">
                            <span>Bandwidth</span>
                            <select value={effBwTier} onChange={(e) => setBwTier(Number(e.target.value))}>
                                {bandwidthOptions.map((t) => (
                                    <option key={t} value={t}>{BANDWIDTH_TIERS[t]}</option>
                                ))}
                            </select>
                            <Hint>{CUSTOMIZE_HINTS.bandwidth}</Hint>
                            {publicIp && (
                                <Hint>
                                    For a busy website or a proxy, choose a node with a public address. Others share a relay&apos;s line.{" "}
                                    <button type="button" className="btn-ghost" style={{ fontSize: "inherit" }}
                                        onClick={() => setUserConstraints([...userConstraints, publicIp])}>
                                        Only nodes with a public address
                                    </button>
                                </Hint>
                            )}
                        </label>

                        <div style={{ gridColumn: "1 / -1" }}>
                            <ConstraintBuilder
                                vocab={vocab.data}
                                nodes={onlineNodes}
                                locked={lockedConstraints}
                                value={userConstraints}
                                onChange={setUserConstraints}
                            >
                                {/* A chosen node is checked on its own at deploy, so a count of
                                  * all nodes would say nothing about it. */}
                                {!pinnedNodeId && <MatchingNodes api={api} constraints={allConstraints} qualityTier={effTier}
                                    gpu={effGpuMode === NO_GPU ? undefined : { gpuMode: effGpuMode, ...(effGpuMode === SHARED_GPU ? { gpuVramBytes: customSpec.gpuVramBytes } : {}) }} />}
                            </ConstraintBuilder>
                        </div>

                        {template.minimumSpec && (
                            <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-xs)", gridColumn: "1 / -1" }}>
                                Minimum for this template: {cores(template.minimumSpec.virtualCpuCores ?? 1)} ·{" "}
                                {gbOf(template.minimumSpec.memoryBytes)} GB RAM · {gbOf(template.minimumSpec.diskBytes)} GB disk
                            </p>
                        )}

                        {price && (
                            <div style={{ borderTop: "1px solid var(--border-subtle)", paddingTop: "var(--space-3)", gridColumn: "1 / -1" }}>
                                <Row k="CPU" v={rate(price.cpuCost)} />
                                <Row k="Memory" v={rate(price.memoryCost)} />
                                <Row k="Storage" v={rate(price.storageCost)} />
                                <Row k="Bandwidth" v={rate(price.bandwidthCost)} />
                                {price.gpuCost > 0 && <Row k="Graphics card" v={rate(price.gpuCost)} />}
                                {price.replicationCost > 0 && <Row k="Replication" v={rate(price.replicationCost)} />}
                                <Row k="Total" v={rate(price.hourlyTotal)} />
                            </div>
                        )}

                        {floorErrors.map((err) => (
                            <p key={err} role="alert" style={{ color: "var(--danger)", fontSize: "var(--text-sm)", gridColumn: "1 / -1" }}>{err}</p>
                        ))}
                    </div>
                )}

                {effReplication > 0 && (
                    <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-xs)", lineHeight: 1.4, marginTop: "var(--space-4)" }}>{NEW_NODE_PRICES}</p>
                )}

                {terms.view && <div style={{ marginTop: "var(--space-4)" }}>{terms.view}</div>}

                <div style={{ display: "flex", gap: 8, marginTop: "var(--space-4)" }}>
                    <button
                        className="btn-primary"
                        onClick={onDeploy}
                        disabled={blocked || terms.missing || !vmName.trim() || deploy.isPending || floorErrors.length > 0 || missingRequired.length > 0 ||
                            deployTogether.isPending || (!!beside && (!plan?.fits || !!plan.creditRefusal || together.isPlaceholderData))}
                    >
                        {deploy.isPending || deployTogether.isPending
                            ? "Deploying…"
                            : customize
                                ? "Deploy with these settings"
                                : "Deploy with recommended settings"}
                    </button>
                </div>
                {/* TODO (later): template Variables (user-facing env vars). Needs the
                platform-vs-user variable discriminator grounded first. */}
            </Card>

            {depositOpen && <DepositModal onClose={() => setDepositOpen(false)} />}

            {revealed && (
                <PasswordReveal
                    vmId={revealed.vmId}
                    vmName={vmName.trim()}
                    password={revealed.password}
                    onDone={() => navigate(`/vms/${revealed.vmId}`)}
                />
            )}
        </section>
    );
}