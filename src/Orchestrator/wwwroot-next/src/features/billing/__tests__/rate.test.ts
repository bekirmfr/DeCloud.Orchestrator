import { describe, expect, it } from "vitest";
import { rate } from "../useBalance";

const plain = (text: string) => text.replace(/\u00a0/g, " ");

describe("rate", () => {
  it("shows a month and an hour", () => expect(plain(rate(0.00825))).toBe("≈ 5.94 credits/month (≈ 0.0083/h)"));

  it("changes with every GB of disk, also in the cheapest tier", () => {
    const perGb = 0.00005 * 0.4; // Pricing:DefaultStoragePerGbPerHour, Burstable
    const shown = [5, 6, 7, 8, 9, 10].map((gb) => rate(0.008 + gb * perGb));
    expect(new Set(shown).size).toBe(6);
  });

  it("shows a range, and one number where both ends look the same", () => {
    expect(plain(rate(0.0083, 0.0085))).toBe("≈ 5.98 to 6.12 credits/month (≈ 0.0083 to 0.0085/h)");
    expect(plain(rate(0.0083, 0.00832))).toBe("≈ 5.98 to 5.99 credits/month (≈ 0.0083/h)");
  });
});
