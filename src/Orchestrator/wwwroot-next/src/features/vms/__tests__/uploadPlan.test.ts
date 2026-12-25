import { describe, expect, it } from "vitest";
import { FileSession } from "../fileSession";
import { pickedFromDrop, planUpload, type Picked } from "../uploadPlan";

/** A VM with these folders and the files in them. */
function vm(folders: Record<string, string[]>) {
  const asked: string[] = [];
  const session: FileSession = new FileSession((c) => {
    const path = c.path as string;
    asked.push(path);
    const files = folders[path]?.map((n) => ({ name: n, path: `/resolved/${n}` }));
    queueMicrotask(() => session.receive(files
      ? { type: "list", success: true, path, files }
      : { type: "error", success: false, errorCode: "PATH_NOT_FOUND", message: "Path does not exist" }));
  });
  return { session, asked };
}
const pick = (...paths: string[]): Picked => ({ files: paths.map((path) => ({ file: new File(["x"], path.split("/").pop()!), path })), folders: [] });

describe("planUpload", () => {
  it("marks what is there, or is being uploaded already", async () => {
    const { session } = vm({ "/root": ["a", "b"] });
    const plan = await planUpload(session, "/root", pick("a", "c", "d"), ["/root/d"]);
    expect(plan.files.map((f) => [f.path, f.exists])).toEqual([["/root/a", true], ["/root/c", false], ["/root/d", true]]);
    expect(plan.newFolders).toEqual([]);
  });

  it("finds missing folders, parents first, without asking for what is inside them", async () => {
    const { session, asked } = vm({ "/root": ["site"], "/root/site": ["index.html"] });
    const plan = await planUpload(session, "/root", pick("site/js/lib/x.js", "site/index.html", "site/js/y.js"), []);
    expect(plan.newFolders).toEqual(["/root/site/js", "/root/site/js/lib"]);
    expect(plan.files.map((f) => f.exists)).toEqual([false, true, false]);
    expect(asked).toEqual(["/root", "/root/site", "/root/site/js"]);
  });

  it("makes a missing folder once, also next to one with a similar name", async () => {
    const { session } = vm({ "/": [] });
    const plan = await planUpload(session, "/", { files: pick("a/b/f", "a-b/f", "a/c/f").files, folders: ["a/empty"] }, []);
    expect([...plan.newFolders].sort()).toEqual(["/a", "/a-b", "/a/b", "/a/c", "/a/empty"]);
    expect(plan.newFolders.indexOf("/a")).toBeLessThan(plan.newFolders.indexOf("/a/b"));
  });

  it("fails when the open folder is gone", async () => {
    const { session } = vm({});
    await expect(planUpload(session, "/root/x", pick("a"), [])).rejects.toThrow("does not exist");
  });
});

describe("pickedFromDrop", () => {
  it("reads folders to the end, though browsers hand them out in batches", async () => {
    const file = (name: string) => ({ isFile: true, name, file: (ok: (f: File) => void) => ok(new File([""], name)) });
    const folder = (name: string, batches: unknown[][]) => ({ isFile: false, name, createReader: () => { const left = [...batches, []]; return { readEntries: (ok: (e: unknown[]) => void) => ok(left.shift()!) }; } });
    const entries = [file("top"), folder("d", [[file("1")], [file("2"), folder("empty", [])]])];
    const picked = await pickedFromDrop({ items: entries.map((e) => ({ webkitGetAsEntry: () => e })) } as unknown as DataTransfer);
    expect(picked.files.map((f) => f.path)).toEqual(["top", "d/1", "d/2"]);
    expect(picked.folders).toEqual(["d", "d/empty"]);
  });
});
