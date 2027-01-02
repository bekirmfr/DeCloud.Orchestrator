import type { NodeLocalityInfo } from "./useNodes";
import { countryName } from "../deploy/constraintNames";

/** After a country that the node's internet address is in too. A country without it is only the owner's word. */
export function CountryCheck() {
    const what = "Country checked by internet address";
    return <span role="img" aria-label={what} title={what} style={{ color: "var(--success)", marginLeft: 3 }}>✓</span>;
}

/** "eu-central · DE ✓ · eu-central-1", or null if nothing is known. */
export function Place({ at, zone = false }: { at?: NodeLocalityInfo; zone?: boolean }) {
    const before = at?.region ? [at.region] : [];
    const after = zone && at?.zone ? [at.zone] : [];
    if (!at?.country) return before.length + after.length ? <>{[...before, ...after].join(" · ")}</> : null;
    return (
        <>
            {before.map((b) => `${b} · `)}
            <span style={{ whiteSpace: "nowrap" }}>{at.country}{at.countryConfirmed && <CountryCheck />}</span>
            {after.map((a) => ` · ${a}`)}
        </>
    );
}

/** "Germany ✓, eu-central", for a node's own page. */
export function PlaceInWords({ at }: { at?: NodeLocalityInfo }) {
    const country = countryName(at?.country);
    return <span>{country ?? "Country unknown"}{at?.countryConfirmed && <CountryCheck />}{at?.region && `, ${at.region}`}</span>;
}

/** Why a node's country is not confirmed; null if it is. */
export function whyNotConfirmed(at?: NodeLocalityInfo): string | null {
    if (at?.countryConfirmed) return null;
    const declared = countryName(at?.country);
    if (!declared) return "The owner gave no country.";
    const found = countryName(at?.ipDerivedCountry);
    return found
        ? `The owner says ${declared}, but the node's internet address is in ${found}.`
        : `The owner says ${declared}, but the country of the node's internet address isn't known.`;
}

export function LocationNotConfirmed({ at }: { at?: NodeLocalityInfo }) {
    const why = whyNotConfirmed(at);
    return why && (
        <p style={{ margin: "var(--space-1) 0 0", color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>
            <span style={{ color: "var(--warning)" }}>Location not confirmed.</span>{" "}
            {why} VMs with a location rule are not placed here.
        </p>
    );
}

/** The licence of the list of addresses asks for this link wherever a result is shown. */
export function AddressListCredit() {
    return (
        <p style={{ margin: 0, color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>
            ✓ means: country checked by internet address. <a href="https://db-ip.com" target="_blank" rel="noreferrer">IP Geolocation by DB-IP</a>
        </p>
    );
}
