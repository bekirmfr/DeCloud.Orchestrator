// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { DomainsModal } from "../DomainsModal";

const { api } = vi.hoisted(() => ({ api: vi.fn() }));
vi.mock("../../../auth/AuthProvider", () => ({ useAuth: () => ({ api }) }));

const DOMAIN = { id: "d1", domain: "app.example.com", targetPort: 80, status: "PendingDns", createdAt: "" };
let root: Root;
let host: HTMLElement;
let removed: number;

const button = (text: string) => [...document.querySelectorAll("button")].find((b) => b.textContent === text)!;
const click = (text: string) => act(async () => { button(text).click(); await new Promise((r) => setTimeout(r, 20)); });
const alertText = () => document.querySelector("[role=alert]")?.textContent;

beforeEach(async () => {
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
  removed = 0;
  api.mockImplementation(async (path: string, init?: RequestInit) => {
    if (init?.method === "DELETE") { removed++; return true; }
    if (path.endsWith("/verify")) throw new Error("DNS not found");
    return init ? DOMAIN : [DOMAIN];
  });
  host = document.body.appendChild(document.createElement("div"));
  root = createRoot(host);
  await act(async () => {
    root.render(
      <QueryClientProvider client={new QueryClient()}>
        <MemoryRouter initialEntries={["/vms/v1/domains"]}>
          <Routes><Route path="/vms/:id/domains" element={<DomainsModal />} /></Routes>
        </MemoryRouter>
      </QueryClientProvider>,
    );
  });
  await act(async () => { await new Promise((r) => setTimeout(r, 20)); });
});
afterEach(() => { act(() => root.unmount()); host.remove(); vi.restoreAllMocks(); });

it("removes a domain only after a yes", async () => {
  const confirm = vi.spyOn(window, "confirm").mockReturnValue(false);
  await click("Remove");
  expect(confirm.mock.calls[0]![0]).toContain("app.example.com");
  expect(removed).toBe(0);

  confirm.mockReturnValue(true);
  await click("Remove");
  expect(removed).toBe(1);
});

it("takes an old error away when the next action starts", async () => {
  vi.spyOn(window, "confirm").mockReturnValue(true);
  await click("Verify");
  expect(alertText()).toContain("DNS not found");
  await click("Remove");
  expect(removed).toBe(1);
  expect(alertText()).toBeUndefined();
});
