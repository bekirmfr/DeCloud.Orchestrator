import type { FileSession } from "./fileSession";

// Which files go where, which folders have to be made, and what would be
// replaced. Asked before anything is changed in the VM.

export interface PickedFile { file: File; /** Relative to the chosen folder, such as "site/css/a.css". */ path: string }
/** What was chosen or dropped. `folders` only has to name empty ones. */
export interface Picked { files: PickedFile[]; folders: string[] }

export interface UploadPlan {
  files: { file: File; path: string; exists: boolean }[];
  /** Full paths of missing folders, parents first. */
  newFolders: string[];
}

export const joinPath = (folder: string, name: string) => `${folder}/${name}`.replace(/\/+/g, "/");
const parentOf = (path: string) => path.slice(0, Math.max(0, path.lastIndexOf("/")));

export async function planUpload(session: FileSession, target: string, picked: Picked, uploading: string[]): Promise<UploadPlan> {
  const folders = new Set<string>([""]);
  const withParents = (folder: string) => { for (let f = folder; f && !folders.has(f); f = parentOf(f)) folders.add(f); };
  picked.folders.forEach(withParents);
  picked.files.forEach((f) => withParents(parentOf(f.path)));

  const taken = new Set(uploading);
  const newFolders: string[] = [];
  const missing = new Set<string>();
  // A parent sorts before what is in it.
  for (const folder of [...folders].sort()) {
    const full = folder ? joinPath(target, folder) : target;
    if (folder && missing.has(parentOf(folder))) { missing.add(folder); newFolders.push(full); continue; }
    try {
      const { files } = await session.request({ type: "list", path: full });
      // By name: the node gives the resolved path when the folder is a link.
      for (const f of (files ?? []) as { name: string }[]) taken.add(joinPath(full, f.name));
    } catch (e) {
      if ((e as { code?: string }).code !== "PATH_NOT_FOUND") throw e;
      if (!folder) throw e; // the open folder itself is gone
      missing.add(folder);
      newFolders.push(full);
    }
  }

  return {
    files: picked.files.map(({ file, path }) => { const full = joinPath(target, path); return { file, path: full, exists: taken.has(full) }; }),
    newFolders,
  };
}

/** From a file or folder input. Browsers leave out empty folders there. */
export function pickedFromInput(files: FileList): Picked {
  return { files: Array.from(files, (file) => ({ file, path: file.webkitRelativePath || file.name })), folders: [] };
}

/** From a drop. Call it inside the event: the browser empties `items` right after. */
export function pickedFromDrop(data: DataTransfer): Promise<Picked> {
  const entries = Array.from(data.items, (i) => i.webkitGetAsEntry()).filter((e): e is FileSystemEntry => e !== null);
  return readEntries(entries);
}

async function readEntries(entries: FileSystemEntry[]): Promise<Picked> {
  const picked: Picked = { files: [], folders: [] };
  const visit = async (entry: FileSystemEntry, path: string): Promise<void> => {
    if (entry.isFile) {
      const file = await new Promise<File>((resolve, reject) => (entry as FileSystemFileEntry).file(resolve, reject));
      picked.files.push({ file, path });
      return;
    }
    picked.folders.push(path);
    const reader = (entry as FileSystemDirectoryEntry).createReader();
    // Browsers hand out at most 100 at a time; an empty batch is the end.
    for (;;) {
      const batch = await new Promise<FileSystemEntry[]>((resolve, reject) => reader.readEntries(resolve, reject));
      if (batch.length === 0) return;
      for (const e of batch) await visit(e, `${path}/${e.name}`);
    }
  };
  for (const e of entries) await visit(e, e.name);
  return picked;
}
