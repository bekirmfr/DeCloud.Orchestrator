import { describe, expect, it } from "vitest";
import { relayLine, type RelayInfo } from "../relayTraffic";

const now = Date.parse("2027-01-01T12:00:00Z");
const line = { downloadBitsPerSecond: 628e6, uploadBitsPerSecond: 534e6, slowerBitsPerSecond: 534e6, measuredAt: "2026-12-30T00:00:00Z" };
const relay: RelayInfo = {
  currentLoad: 2, maxCapacity: 50,
  traffic: {
    bitsPerSecond: 38e6, measuredAt: "2027-01-01T11:59:20Z", busiestNodeId: "a", busiestBitsPerSecond: 30e6,
    hours: [{ hour: "2027-01-01T10:00:00Z", bitsPerSecond: 210e6 }, { hour: "2027-01-01T11:00:00Z", bitsPerSecond: 38e6 }],
  },
};
const say = (r: RelayInfo, l: typeof line | null = line) => relayLine(r, l, (id) => (id === "a" ? "MSI" : id), now);

describe("a relay's traffic", () => {
  it("is shown next to its seats and its line", () => {
    expect(say(relay)).toBe("Relay: 2 of 50 seats, 38 Mbps now on a line of 534 Mbps, 210 Mbps at most in 24 hours, busiest node MSI (30 Mbps)");
  });

  it("names no node when nothing went through, and no line that was never measured", () => {
    expect(say({ ...relay, traffic: { ...relay.traffic!, bitsPerSecond: 0, busiestNodeId: null, hours: [] } }, null))
      .toBe("Relay: 2 of 50 seats, 0 Mbps now, 0 Mbps at most in 24 hours");
  });

  it("is left out when it is old or missing", () => {
    const old = { ...relay, traffic: { ...relay.traffic!, measuredAt: "2027-01-01T11:50:00Z" } };
    for (const r of [old, { ...relay, traffic: null }]) expect(say(r)).toBe("Relay: 2 of 50 seats, traffic not measured lately");
  });
});
