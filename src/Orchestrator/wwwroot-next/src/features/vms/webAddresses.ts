import { normalizeDomainStatus, type DomainStatus } from "../domains/domainStatus";

// VirtualMachine.IngressConfig (Models/Ingress.cs), as GET /api/vms/{id} sends it.
export interface VmIngressConfig {
  defaultSubdomain?: string | null;
  defaultSubdomainEnabled?: boolean;
  customDomains?: { domain: string; status: DomainStatus | number }[] | null;
}

export interface WebAddress {
  host: string;
  pending?: boolean; // its owner still has to point the name here, or the check failed
}

/** The names under which a VM's website is reached: its own domains first. */
export function webAddresses(ingress: VmIngressConfig | null | undefined): WebAddress[] {
  const own = (ingress?.customDomains ?? []).map(({ domain, status }) => {
    const s = normalizeDomainStatus(status);
    return s === "Active" || s === "Paused" ? { host: domain } : { host: domain, pending: true };
  });
  const given = ingress?.defaultSubdomainEnabled && ingress.defaultSubdomain;
  return given ? [...own, { host: given }] : own;
}
