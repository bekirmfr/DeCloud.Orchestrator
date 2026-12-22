import { describe, it, expect } from "vitest";
import { withdrawableDeposit } from "../paymentClient";

describe("withdrawableDeposit", () => {
  it("keeps back usage that is not billed on chain yet", () => {
    expect(withdrawableDeposit(10, 9.123456789)).toBe(9.123456);
  });
  it("never exceeds what the contract holds", () => {
    expect(withdrawableDeposit(5, 7)).toBe(5);
    expect(withdrawableDeposit(0.29, 0.29)).toBe(0.29);
  });
  it("is zero when usage is above the deposit", () => {
    expect(withdrawableDeposit(1, -2)).toBe(0);
  });
});
