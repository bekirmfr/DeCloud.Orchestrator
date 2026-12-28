import { describe, it, expect } from "vitest";
import { nodeStatus } from "../useNodes";

describe("a node's status", () => {
  it("is maintenance while its operator has it logged out", () => {
    expect(nodeStatus(1, false).label).toBe("Maintenance");
    expect(nodeStatus("Online", false).label).toBe("Maintenance");
    expect(nodeStatus(1, true).label).toBe("Online");
    expect(nodeStatus(1).label).toBe("Online");
  });
  it("stays offline when it can't be reached at all", () => {
    expect(nodeStatus(0, false).label).toBe("Offline");
  });
});
