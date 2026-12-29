// @vitest-environment jsdom
import { act, useState } from "react";
import { createRoot, type Root } from "react-dom/client";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import { MoreNodesWithTerms, NodeTermsForm } from "../TermsViews";
import { NewTermsOfNode } from "../../vms/VmTerms";
import { acceptAll, isAccepted, NOTHING_ACCEPTED, termsToAccept, type NodeTerms } from "../nodeTerms";

const mining: NodeTerms = { forbidden: ["crypto-mining"], conditionsUrl: null };
const both: NodeTerms = { forbidden: ["crypto-mining", "bulk-email"], conditionsUrl: "https://host.example/terms" };

let root: Root;
let host: HTMLElement;
beforeEach(() => {
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
  host = document.body.appendChild(document.createElement("div"));
  root = createRoot(host);
});
afterEach(() => { act(() => root.unmount()); host.remove(); });

const click = (el: Element) => act(async () => { (el as HTMLElement).click(); });
const boxes = () => [...host.querySelectorAll<HTMLInputElement>("input[type=checkbox]")];

describe("terms of nodes", () => {
  it("are accepted only when every use and the link are", () => {
    expect(isAccepted(null, null)).toBe(true);
    expect(isAccepted(mining, null)).toBe(false);
    expect(isAccepted(both, { forbidden: ["crypto-mining", "bulk-email"], conditionsUrls: [] })).toBe(false);
    expect(isAccepted(both, { ...acceptAll(both), conditionsUrls: ["https://host.example/other"] })).toBe(false);
    expect(isAccepted(both, acceptAll(both))).toBe(true);
    expect(isAccepted(mining, acceptAll(both))).toBe(true);
  });

  it("are listed once, with how many nodes ask for them", () => {
    const { uses, links } = termsToAccept([mining, both]);
    expect(uses.map((u) => [u.use, u.count])).toEqual([["crypto-mining", 2], ["bulk-email", 1]]);
    expect(links).toEqual([{ url: "https://host.example/terms", count: 1 }]);
  });

  it("say nothing when no node has any, and count the nodes that accepting adds", async () => {
    function Page({ nodes }: { nodes: NodeTerms[] }) {
      const [accepted, setAccepted] = useState(NOTHING_ACCEPTED);
      return <MoreNodesWithTerms fit={4} nodes={nodes} accepted={accepted} onChange={setAccepted} />;
    }
    await act(async () => root.render(<Page nodes={[]} />));
    expect(host.textContent).toBe("");

    await act(async () => root.render(<Page nodes={[mining, both]} />));
    expect(host.querySelector("summary")!.textContent).toBe("4 nodes fit. 2 more have extra terms.");
    expect(host.querySelector("details")!.open).toBe(false);
    await click(boxes()[0]!);
    expect(host.textContent).toContain("Now 5 nodes fit.");
    await click(boxes()[1]!);
    expect(host.textContent).toContain("Now 5 nodes fit.");
    await click(boxes()[2]!);
    expect(host.textContent).toContain("Now 6 nodes fit.");
  });

  it("start with everything allowed, and send what the owner switched off", async () => {
    const api = vi.fn(async () => ({ id: "n1", name: "n", walletAddress: "0x", terms: mining }));
    await act(async () => root.render(
      <QueryClientProvider client={new QueryClient()}>
        <NodeTermsForm api={api as never} node={{ id: "n1", name: "n", walletAddress: "0x" }} />
      </QueryClientProvider>));
    expect(boxes().map((b) => b.checked)).toEqual(Array(8).fill(true));
    await click(boxes()[0]!);
    expect(host.textContent).toContain("Mining cryptocurrencyForbidden");
    await click(host.querySelector("button")!);
    expect(api).toHaveBeenCalledWith("/api/nodes/n1/terms",
      { method: "PUT", body: JSON.stringify({ forbidden: ["crypto-mining"], conditionsUrl: null }) });
    expect(host.textContent).toContain("Saved");
  });

  it("tell the owner of a VM until when they can accept new ones, and what happens then", async () => {
    const show = (moveAt: number) => act(async () => root.render(
      <QueryClientProvider client={new QueryClient()}><MemoryRouter>
        <NewTermsOfNode api={vi.fn() as never} vmId="v1" terms={mining} moveAt={new Date(moveAt).toISOString()} canMove />
      </MemoryRouter></QueryClientProvider>));
    await show(Date.now() + 3_600_000);
    expect(host.textContent).toContain("After that we move it for you");
    await show(Date.now() - 1000);
    expect(host.textContent).toContain("The time to accept them is over");
    expect(host.textContent).toContain("I accept");
  });
});
