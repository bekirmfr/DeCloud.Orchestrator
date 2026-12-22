import { describe, it, expect, vi } from "vitest";
import type { Api } from "../../../api/client";
import { findProofVm } from "../useMarketplace";

const page = (ids: [string, string][], totalCount: number) => ({ items: ids.map(([id, templateId]) => ({ id, templateId })), totalCount });

describe("findProofVm", () => {
  it("looks past the first page", async () => {
    const api = vi.fn().mockResolvedValueOnce(page([["a", "other"]], 150)).mockResolvedValueOnce(page([["b", "t1"]], 150));
    expect(await findProofVm(api as unknown as Api, "t1")).toBe("b");
    expect(api).toHaveBeenCalledTimes(2);
  });
  it("returns null when no VM matches", async () => {
    const api = vi.fn().mockResolvedValue(page([["a", "other"]], 1));
    expect(await findProofVm(api as unknown as Api, "t1")).toBeNull();
    expect(api).toHaveBeenCalledTimes(1);
  });
});
