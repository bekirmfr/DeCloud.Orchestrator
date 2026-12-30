import { QueryClient, QueryObserver } from "@tanstack/react-query";
import { describe, expect, it } from "vitest";
import type { Api } from "../../../api/client";
import { agreedTo, besideDesign, connectDesign, describeAction, describeProblem, protocolsOf, runningVms, withoutPart, type PartCheck, type Solution, type SolutionCheck } from "../solutions";

const spec = { virtualCpuCores: 1, memoryBytes: 1, diskBytes: 1 };
const part = (over: Partial<PartCheck>): PartCheck => ({ name: "db", action: "none", templateFee: 0, problems: [], ...over });

describe("solutions", () => {
  it("puts a new VM next to a running one, with names the server takes", () => {
    const design = besideDesign({ id: "vm-1", name: "w".repeat(45) }, "d".repeat(40), { spec });
    expect(design.name.length).toBeLessThanOrEqual(60);
    expect(design.rules).toEqual([{ kind: "same-node", parts: ["w".repeat(45), "d".repeat(40)] }]);
    expect(design.parts[0]).toEqual({ name: "w".repeat(45), vmId: "vm-1" });
  });

  it("takes a VM out of its rules and connections too, and drops a rule for one", () => {
    const left = withoutPart({
      name: "x", parts: [{ name: "a" }, { name: "b" }, { name: "c" }],
      rules: [{ kind: "same-node", parts: ["a", "b"] }, { kind: "same-country", parts: ["a", "b", "c"] }],
      lines: [{ from: "a", to: "b", port: 1, protocol: "tcp" }, { from: "a", to: "c", port: 1, protocol: "tcp" }],
    }, "b");
    expect(left.lines.map((l) => l.to)).toEqual(["c"]);
    expect(left.parts.map((p) => p.name)).toEqual(["a", "c"]);
    expect(left.rules).toEqual([{ kind: "same-country", parts: ["a", "c"] }]);
  });

  it("connects two running VMs, on both protocols where the port speaks both", () => {
    const design = connectDesign({ id: "1", name: "web" }, { id: "2", name: "db" }, 53, protocolsOf("both"));
    expect(design.parts).toEqual([{ name: "web", vmId: "1" }, { name: "db", vmId: "2" }]);
    expect(design.lines).toEqual([
      { from: "web", to: "db", port: 53, protocol: "tcp" }, { from: "web", to: "db", port: 53, protocol: "udp" }]);
    expect(protocolsOf("https")).toEqual(["tcp"]);
  });

  it("agrees to what was shown, also if the new VM got its name afterwards", () => {
    const solution = { id: "s", revision: 3, name: "x", parts: [{ name: "web" }, { name: "db" }], rules: [], lines: [] } as Solution;
    const check = { parts: [part({ name: "web", nodeId: "n1" }), part({ name: "new-vm", nodeId: "n2" })], hourlyRate: 0.5 } as SolutionCheck;
    expect(agreedTo(solution, check)).toEqual({ revision: 3, nodes: { web: "n1", db: "n2" }, hourlyRate: 0.5, templateFees: 0 });
  });

  it("says when a running VM is off for it", () => {
    expect(describeAction(part({ action: "move", nodeName: "alpha" }))).toContain("off for some minutes");
    expect(describeAction(part({ action: "none", nodeName: "alpha" }))).toBe("stays on alpha");
    expect(describeAction(part({ action: "none", nodeName: null }))).toBe("would fit by itself");
  });

  it("explains a rule that no node keeps", () => {
    const rule = { target: "node.locality.country", operator: "eq", value: "DE" };
    expect(describeProblem("Constraint #0 failed: node.locality.country eq DE", [rule])).toContain("Germany");
    expect(describeProblem("Constraint #4 failed: something else", [rule])).toBe("something else");
    expect(describeProblem("Node not online")).toBe("Node not online");
  });

  it("keeps the running VMs as a page, which live status changes can update", async () => {
    const page = { items: [{ id: "vm-1" }], totalCount: 1 };
    const qc = new QueryClient();
    const seen = await new QueryObserver(qc, runningVms((async () => page) as unknown as Api)).refetch();
    expect(seen.data).toEqual(page.items);
    expect(qc.getQueryData(["vms", "running"])).toEqual(page);
  });
});
