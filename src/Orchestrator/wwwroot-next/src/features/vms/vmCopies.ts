import type { VmDetail } from "./useVms";
import { normalizeStatus } from "./vmStatus";

// What the owner sees about the copies of a VM's disk on other nodes. The server
// counts them every few minutes; this only puts the numbers into words.

export interface CopySummary {
  whole: number;               // copies that are complete now
  /** When all blocks of a version were last found on enough other nodes. Null = no full copy. */
  fullCopyAt: string | null;
  /** The newest version, while it is still being copied. */
  copying: { copied: number; total: number; percent: number; speed: string; timeLeft: string; holderSilent: boolean } | null;
}

/** Null: this VM keeps no copies. */
export function copySummary(
  vm: Pick<VmDetail, "status" | "spec" | "copyProgress" | "lastLazysyncAt" | "currentManifestBlockCount" | "replicaShares">
): CopySummary | null {
  if (!vm.spec.replicationFactor) return null;

  const status = normalizeStatus(vm.status);
  const p = status === "Running" || status === "Stopped" ? vm.copyProgress : null;
  return {
    whole: Object.keys(vm.replicaShares ?? {}).length,
    fullCopyAt: vm.currentManifestBlockCount ? vm.lastLazysyncAt ?? null : null,
    copying: p
      ? {
          copied: p.copied,
          total: p.total,
          percent: p.total > 0 ? (p.copied / p.total) * 100 : 0,
          speed: copySpeed(p.blocksPerMinute),
          timeLeft: timeLeft(p.total - p.copied, p.blocksPerMinute),
          holderSilent: !!p.holderSilent,
        }
      : null,
  };
}

export const copySpeed = (perMinute?: number | null): string =>
  perMinute == null ? "measuring…" : `${Math.round(perMinute)} blocks/min`;

/** The average only creeps towards 0 when copying stops; below this the speed shows as 0. */
export const isStalled = (perMinute: number): boolean => perMinute < 0.5;

export function timeLeft(blocks: number, perMinute?: number | null): string {
  if (perMinute == null) return "measuring…";
  if (isStalled(perMinute)) return "unknown, almost nothing copied lately";
  const minutes = Math.max(1, Math.ceil(blocks / perMinute));
  if (minutes < 60) return `about ${minutes} min`;
  const hours = Math.round(minutes / 6) / 10;
  return hours < 48 ? `about ${hours} h` : `about ${Math.round(hours / 24)} days`;
}
