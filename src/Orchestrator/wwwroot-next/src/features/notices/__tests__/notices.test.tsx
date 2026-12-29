import { describe, it, expect } from "vitest";
import { renderToStaticMarkup } from "react-dom/server";
import { MemoryRouter } from "react-router-dom";
import { NoticeList } from "../NoticeBell";
import { unreadLabel, type Notice } from "../useNotices";

const list = (items: Notice[] | undefined, fresh = 0, failed = false) =>
  renderToStaticMarkup(<MemoryRouter><NoticeList items={items} fresh={fresh} failed={failed} onFollow={() => {}} /></MemoryRouter>);

describe("notices", () => {
  it("link to their page and mark the new ones", () => {
    const html = list([
      { id: "2", level: 2, text: "Your credit ran out", link: "/wallet", createdAt: "2026-12-29T09:00:00Z" },
      { id: "1", level: 0, text: "Your VM <b> now runs on node x", link: "/vms/1", createdAt: "2026-12-28T09:00:00Z" },
    ], 1);
    expect(html).toContain('class="notice error new"');
    expect(html).toContain('class="notice info"');
    expect(html).toContain('href="/wallet"');
    expect(html).toContain("&lt;b&gt;");
  });
  it("say whether there are none, or whether they could not be loaded", () => {
    expect(list([])).toContain("Nothing yet");
    expect(list(undefined, 0, true)).toContain("load your notices");
    expect(list(undefined)).toContain("Loading");
  });
  it("count to nine", () => {
    expect(unreadLabel(9)).toBe("9");
    expect(unreadLabel(10)).toBe("9+");
  });
});
