import { useAuth } from "../../auth/AuthProvider";
import { formatSize } from "./fileFormat";
import type { VmDetail } from "./useVms";
import {
  canExport, convertCommand, isUnsupported, resumeCommand, useDeleteExport, useExportLink, useStartExport, useVmExport, type VmExport,
} from "./vmExport";
import "./export.css";

/** The VM's disk as one file, for its owner. */
export function ExportCard({ vm }: { vm: VmDetail }) {
  const { api, wallet } = useAuth();
  const isOwner = wallet.kind === "connected" && wallet.address.toLowerCase() === vm.ownerId?.toLowerCase();
  const { data, error } = useVmExport(api, vm.id, isOwner && canExport(vm));
  const start = useStartExport(api, vm.id);

  if (!isOwner || !canExport(vm) || isUnsupported(error)) return null;

  function onExport() {
    const held = data?.state === "Ready" ? " The image that is there now is replaced." : "";
    if (!window.confirm(`Export an image of "${vm.name}"?\n\nThe file holds everything on the disk, passwords and keys included. Keep it safe.${held}`)) return;
    start.mutate();
  }

  return (
    <section className="export-card" aria-label="Export image">
      <h2>Export image</h2>
      {data?.state === "Preparing" ? (
        <p role="status">Preparing the image… You can leave this page.</p>
      ) : (
        <>
          {data?.state === "Ready"
            ? <ReadyImage vm={vm} image={data} />
            : <p>The whole disk of this VM as one file, to keep or to start on another computer. A running VM keeps running.</p>}
          {data?.state === "Failed" && <p role="alert" className="export-error">{data.error}</p>}
          {error && <p role="alert" className="export-error">{error.message}</p>}
          <button type="button" className="btn-ghost" disabled={!data || start.isPending} onClick={onExport}>
            {data?.state === "Ready" ? "Export again" : "Export image"}
          </button>
        </>
      )}
      {start.error && <p role="alert" className="export-error">{start.error.message}</p>}
    </section>
  );
}

/** As a download, so that a refusal doesn't replace this page. */
function download(url: string) {
  const link = document.createElement("a");
  link.href = url;
  link.download = "";
  link.click();
}

function ReadyImage({ vm, image }: { vm: VmDetail; image: VmExport }) {
  const { api } = useAuth();
  const link = useExportLink(api, vm.id);
  const remove = useDeleteExport(api, vm.id);
  const error = link.error ?? remove.error;

  function onDelete() {
    if (!window.confirm(`Delete this image of "${vm.name}"?\n\nIts download links stop working, and a download that broke off can't go on. The VM itself stays as it is.`)) return;
    remove.mutate();
  }

  return (
    <>
      <dl>
        <dt>Made</dt><dd>{image.createdAt && new Date(image.createdAt).toLocaleString()}</dd>
        <dt>Size</dt><dd>{formatSize(image.sizeBytes)}</dd>
        <dt>Kept until</dt><dd>{image.expiresAt && new Date(image.expiresAt).toLocaleString()}</dd>
        <dt>SHA-256</dt><dd>{image.sha256}</dd>
      </dl>
      <div className="export-buttons">
        <button type="button" className="btn-primary" disabled={link.isPending}
          onClick={() => link.mutate(undefined, { onSuccess: download })}>
          Download
        </button>
        <button type="button" className="btn-ghost" disabled={remove.isPending} onClick={onDelete}>Delete image</button>
      </div>
      {error && <p role="alert" className="export-error">{error.message}</p>}
      {link.data && (
        <>
          <p>If the download breaks off, resume it in the browser, or go on in a terminal. This link works for 24 hours, for anyone who has it:</p>
          <pre>{resumeCommand(vm.name, link.data)}</pre>
        </>
      )}
      <details>
        <summary>Start it on another computer</summary>
        <p>The file is a qcow2 image. QEMU, KVM and Proxmox open it as it is, with BIOS boot and a virtio disk.</p>
        {image.macAddress && (
          <p>Give the new machine's network card the address <code>{image.macAddress}</code>, or it may start without a network.</p>
        )}
        <p>For VirtualBox or VMware, convert it first:</p>
        <pre>{convertCommand(vm.name, "vdi")}{"\n"}{convertCommand(vm.name, "vmdk")}</pre>
      </details>
    </>
  );
}
