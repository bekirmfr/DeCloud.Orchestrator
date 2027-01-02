// @vitest-environment jsdom
import { act } from "react";
import { createRoot } from "react-dom/client";
import { MemoryRouter, useLocation } from "react-router-dom";
import { expect, it } from "vitest";
import { DeployLink } from "../DeployChooser";

function Where() {
  const { pathname, search } = useLocation();
  return <output>{pathname + search}</output>;
}

it("asks in a window over the page, and takes the chosen node along", async () => {
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
  const host = document.body.appendChild(document.createElement("div"));
  const root = createRoot(host);
  await act(async () => root.render(
    <MemoryRouter initialEntries={["/nodes/n1"]}><Where /><DeployLink node="n1">Deploy here</DeployLink></MemoryRouter>));
  const at = () => host.querySelector("output")!.textContent;
  const choices = () => [...document.querySelectorAll<HTMLAnchorElement>("[role=dialog] a")];

  await act(async () => host.querySelector("a")!.click());
  expect(at()).toBe("/nodes/n1");
  expect(choices()).toHaveLength(3);

  await act(async () => choices()[1]!.click());
  expect(at()).toBe("/marketplace?node=n1");
  expect(choices()).toHaveLength(0);
  act(() => root.unmount());
  host.remove();
});
