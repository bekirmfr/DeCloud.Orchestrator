import { useState } from "react";
import { useAuth } from "../../auth/AuthProvider";
import { rate } from "../billing/useBalance";
import { Stages } from "./MigrationCard";
import { mostForNew, type Snapshots } from "./snapshots";
import { upgradeStages, useStartUpgrade, useUpgradeOffer, type UpgradeOffer, type VmUpgradeFailure } from "./upgrade";
import type { VmDetail } from "./useVms";
import "./migration.css";
import "./upgrade.css";

/** A newer version of the VM's template: what it would do, how far it is, and why it failed. For the VM's owner. */
export function UpgradeCard({ vm, snapshots }: { vm: VmDetail; snapshots?: Snapshots }) {
  const { api } = useAuth();
  const { data: offer } = useUpgradeOffer(api, vm, !!vm.templateId);

  if (vm.upgrade) {
    if (vm.upgrade.stage === "GoingBack") return (
      <section className="migration-card" aria-label="Upgrade">
        <h2>The upgrade to version {vm.upgrade.toVersion} didn't work</h2>
        {vm.upgradeFailure && <Failure failure={vm.upgradeFailure} />}
        <p>Your VM gets the disk from before the upgrade back.</p>
      </section>
    );
    return (
      <section className="migration-card" aria-label="Upgrade">
        <h2>Upgrading to version {vm.upgrade.toVersion}</h2>
        <Stages stages={upgradeStages(vm.upgrade)} />
      </section>
    );
  }
  if (!offer && !vm.upgradeFailure) return null;

  return (
    <section className="migration-card upgrade-card" aria-label="Upgrade">
      {vm.upgradeFailure && (
        <>
          <h2>The last upgrade, to version {vm.upgradeFailure.toVersion}, didn't work</h2>
          <Failure failure={vm.upgradeFailure} />
        </>
      )}
      {offer && <Offer key={newestOf(offer).number} vm={vm} offer={offer} snapshots={snapshots} />}
    </section>
  );
}

const newestOf = (offer: UpgradeOffer) => offer.versions[offer.versions.length - 1]!;

function Failure({ failure }: { failure: VmUpgradeFailure }) {
  return (
    <>
      <p role="alert" className="migration-error">{failure.reason} ({new Date(failure.at).toLocaleString()})</p>
      {failure.output && (
        <details>
          <summary>The last lines it wrote</summary>
          <pre>{failure.output}</pre>
        </details>
      )}
    </>
  );
}

function Offer({ vm, offer, snapshots }: { vm: VmDetail; offer: UpgradeOffer; snapshots?: Snapshots }) {
  const { api } = useAuth();
  const start = useStartUpgrade(api, vm.id);
  const [open, setOpen] = useState(false);
  const newest = newestOf(offer);
  const scripts = offer.versions.filter((v) => v.script?.trim());

  return (
    <>
      <h2>Version {newest.version} of {vm.templateName} is out</h2>
      <p>Your VM has version {offer.fromVersion}. {offer.refusal ?? (offer.needsRestart ? "You can upgrade it and keep its data." : "Nothing in your VM has to change for it.")}</p>
      {open && !offer.refusal && offer.needsRestart && (
        <>
          <ol>
            <li>A snapshot of the disk is taken. {snapshots && `It costs at most ${rate(mostForNew(snapshots, 1))} and is deleted by itself after 7 days.`}</li>
            {scripts.length > 0 && <li>The steps of the template's author run in your VM, with full rights in it.</li>}
            <li>Your VM restarts once.</li>
            <li>Its services are checked.</li>
          </ol>
          <p>If something fails, your VM gets the disk from the snapshot back. What was written to it after the snapshot is lost then.</p>
          {scripts.map((v) => (
            <details key={v.number}>
              <summary>What runs for version {v.version}</summary>
              <pre>{v.script}</pre>
            </details>
          ))}
        </>
      )}
      {!offer.refusal && (
        <div className="migration-buttons">
          {open || !offer.needsRestart ? (
            <button type="button" className="btn-primary" disabled={start.isPending} onClick={() => start.mutate(newest.number)}>
              {start.isPending ? "Starting…" : `Upgrade to ${newest.version}`}
            </button>
          ) : <button type="button" className="btn-primary" onClick={() => setOpen(true)}>See what it does</button>}
          {open && <button type="button" className="btn-ghost" onClick={() => setOpen(false)}>Not now</button>}
        </div>
      )}
      {start.error && <p role="alert" className="migration-error">{start.error.message}</p>}
    </>
  );
}
