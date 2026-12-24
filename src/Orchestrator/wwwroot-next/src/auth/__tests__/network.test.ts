import { describe, it, expect } from "vitest";
import { networkForChain } from "../network";

describe("networkForChain", () => {
  it.each([["80002"], [80002], ["137"], [137]])("knows chain %s", (id) => {
    expect(networkForChain(id)?.id).toBe(Number(id));
  });

  it.each([["1"], ["31337"], [""], [0], [null], [undefined], ["80002x"]])("never guesses for %s", (id) => {
    expect(networkForChain(id)).toBeNull();
  });
});
