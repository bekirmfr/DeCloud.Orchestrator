import { structuredPatch, type StructuredPatchHunk } from "diff";
import type { TemplateArtifact, VmTemplate } from "../deploy/deploySubmit";
import {
    ARTIFACT_TYPES, BANDWIDTH_TIERS, CHECK_STRATEGIES, GPU_MODES, PRICING_MODELS, QUALITY_TIERS,
    VARIABLE_KINDS, VISIBILITIES, WATCHER_SCOPES, enumNum,
} from "./templateForm";

// What a new version changes in the published one. A reviewer who reads only this must miss
// nothing, so it goes through every field the server sends. A field it has no name for is
// shown under its own; only the ones below are left out.

export interface TemplateChange { key: string; label: string; before: string; after: string }

const NOT_CONTENT = new Set([
    // Kept from the published version on approval, or set by the server.
    "id", "parentTemplateId", "authorId", "isCommunity", "isFeatured", "isVerified", "revision", "status",
    "createdAt", "updatedAt", "reviewedBy", "reviewedAt", "rejectionReason", "aiAssessment",
    "deploymentCount", "lastDeployedAt", "averageRating", "totalReviews", "ratingDistribution",
    // Belongs to the new version alone: the page shows it whole.
    "upgradeScript", "upgradesFromAnyVersion",
]);

// In the order a reviewer reads them: what runs first.
const LABELS: Record<string, string> = {
    roleCloudInit: "Cloud-init, as its author wrote it",
    cloudInitTemplate: "Cloud-init, everything that runs",
    artifacts: "File", variables: "Variable", exposedPorts: "Port",
    containerImage: "Container image", defaultEnvironmentVariables: "Environment variables",
    minimumSpec: "Minimum resources", recommendedSpec: "Recommended resources",
    requiresGpu: "Needs a GPU", defaultGpuMode: "GPU mode", gpuRequirement: "GPU requirement",
    defaultBandwidthTier: "Bandwidth", requiredCapabilities: "Required capabilities",
    pricingModel: "Pricing", templatePrice: "Price", estimatedCostPerHour: "Estimated cost per hour",
    authorRevenueWallet: "Wallet that gets paid", visibility: "Visibility",
    defaultAccessUrl: "Access address", defaultUsername: "Username", useGeneratedPassword: "Generated password",
    version: "Version", name: "Name", slug: "Address name", description: "Description", longDescription: "Long description",
    category: "Category", tags: "Tags", iconUrl: "Icon", screenshots: "Screenshots",
    authorName: "Author name", license: "License", sourceUrl: "Source",
};

const ENUMS: Record<string, [number, string][]> = {
    qualityTier: QUALITY_TIERS, gpuMode: GPU_MODES, defaultGpuMode: GPU_MODES,
    bandwidthTier: BANDWIDTH_TIERS, defaultBandwidthTier: BANDWIDTH_TIERS,
    kind: VARIABLE_KINDS, scope: WATCHER_SCOPES, type: ARTIFACT_TYPES, strategy: CHECK_STRATEGIES,
    visibility: VISIBILITIES, pricingModel: PRICING_MODELS,
};

const isEmpty = (v: unknown) =>
    v == null || v === "" || (typeof v === "object" && Object.keys(v).length === 0);

function single(key: string, value: unknown): string {
    if (typeof value === "string" || typeof value === "number") {
        const name = ENUMS[key]?.find(([n]) => n === enumNum(value, NaN))?.[1];
        if (name) return name;
    }
    if (typeof value === "number" && key.endsWith("Bytes")) {
        // Never rounded, or a small change would look like none.
        const [size, unit] = value % 1024 ** 3 === 0 ? [value / 1024 ** 3, "GB"]
            : value % 1024 ** 2 === 0 ? [value / 1024 ** 2, "MB"] : [value, "bytes"];
        return `${size} ${unit}`;
    }
    if (typeof value === "boolean") return value ? "yes" : "no";
    return String(value);
}

/** One field per line, so that lines can be compared. */
function outline(key: string, value: unknown): string {
    if (isEmpty(value)) return "";
    if (typeof value !== "object") return single(key, value);
    return Object.entries(value as object)
        .filter(([, v]) => !isEmpty(v))
        .map(([k, v]) => {
            const text = outline(k, v), name = Array.isArray(value) ? "-" : `${k}:`;
            return typeof v === "object" || text.includes("\n")
                ? `${name}\n${text.replace(/^/gm, "  ")}` : `${name} ${text}`;
        })
        .join("\n");
}

function fileText({ id: _, sourceUrl = "", ...rest }: TemplateArtifact): string {
    const inline = /^data:([^,]*);base64,/.exec(sourceUrl);
    if (!inline) return outline("", { ...rest, sourceUrl });
    const about = outline("", { ...rest, mediaType: inline[1] });
    try {
        const bytes = Uint8Array.from(atob(sourceUrl.slice(inline[0].length)), (c) => c.charCodeAt(0));
        const text = new TextDecoder("utf-8", { fatal: true }).decode(bytes);
        if (!text.includes("\0")) return `${about}\n\n${text}`;
    } catch { /* not text */ }
    // The server has checked the sha256 above against the content.
    return `${about}\n\n(not a text file)`;
}

/** Lists whose items have a name are compared item by item. */
const ITEMS: Record<string, (item: never) => [string, string]> = {
    artifacts: (a: TemplateArtifact) => [a.name, fileText(a)],
    variables: (v: { name: string }) => [v.name, outline("", v)],
    exposedPorts: (p: { port: number }) => [String(p.port), outline("", p)],
};

function texts(key: string, value: unknown): Map<string, string> {
    const found = new Map<string, string>();
    if (!ITEMS[key]) return found.set("", outline(key, value));
    for (const item of (value ?? []) as never[]) {
        const [name, text] = ITEMS[key](item);
        // Two with the same name, such as one port for tcp and udp, are shown together.
        found.set(name, found.has(name) ? `${found.get(name)}\n\n${text}` : text);
    }
    return found;
}

export function templateChanges(published: VmTemplate, next: VmTemplate): TemplateChange[] {
    const a = published as unknown as Record<string, unknown>, b = next as unknown as Record<string, unknown>;
    const known = Object.keys(LABELS);
    const keys = [...new Set([...known, ...Object.keys(a), ...Object.keys(b)])].filter((k) => !NOT_CONTENT.has(k));
    return keys.flatMap((key) => {
        const before = texts(key, a[key]), after = texts(key, b[key]);
        return [...new Set([...before.keys(), ...after.keys()])]
            .map((name) => ({
                key: name ? `${key}:${name}` : key, label: `${LABELS[key] ?? key}${name && ` ${name}`}`,
                before: before.get(name) ?? "", after: after.get(name) ?? "",
            }))
            .filter((c) => c.before !== c.after);
    });
}

/** The lines that differ, with three lines around them. Null: too many to compare in the browser. */
export function lineChanges({ before, after }: TemplateChange): { hunks: StructuredPatchHunk[]; added: number; removed: number } | null {
    // "No newline at end of file" is worth a line only where one side has it and the other not.
    const end = before.endsWith("\n") || after.endsWith("\n") ? "" : "\n";
    const patch = structuredPatch("", "", before && before + end, after && after + end, "", "", { context: 3, timeout: 2000 });
    if (!patch) return null;
    const count = (sign: string) => patch.hunks.reduce((n, h) => n + h.lines.filter((l) => l.startsWith(sign)).length, 0);
    return { hunks: patch.hunks, added: count("+"), removed: count("-") };
}
