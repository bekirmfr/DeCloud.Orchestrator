import { expect, it } from "vitest";
import { QueryClient } from "@tanstack/react-query";
import { forgetAccountData } from "../forgetAccountData";

it("drops everything loaded for the wallet, and keeps the public network info", () => {
  const qc = new QueryClient();
  qc.setQueryData(["vms", 1], { items: ["mine"] });
  qc.setQueryData(["balance"], 5);
  qc.setQueryData(["deposit-info"], { chainId: "80002" });

  forgetAccountData(qc);

  expect(qc.getQueryData(["vms", 1])).toBeUndefined();
  expect(qc.getQueryData(["balance"])).toBeUndefined();
  expect(qc.getQueryData(["deposit-info"])).toEqual({ chainId: "80002" });
});
