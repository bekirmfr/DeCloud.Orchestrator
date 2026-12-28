import { describe, it, expect } from "vitest";
import { renderToStaticMarkup } from "react-dom/server";
import { Place, whyNotConfirmed } from "../Place";

describe("where a node is", () => {
  it("marks a country only if it is confirmed", () => {
    const text = (at: Parameters<typeof Place>[0]["at"]) => renderToStaticMarkup(<Place at={at} zone />).replace(/<[^>]+>/g, "");
    expect(text({ region: "eu-central", country: "DE", zone: "eu-central-1", countryConfirmed: true })).toBe("eu-central · DE✓ · eu-central-1");
    expect(text({ region: "eu-central", country: "DE", countryConfirmed: false })).toBe("eu-central · DE");
    expect(text(undefined)).toBe("");
  });
  it("says why it is not confirmed", () => {
    expect(whyNotConfirmed({ country: "DE", ipDerivedCountry: "DE", countryConfirmed: true })).toBeNull();
    expect(whyNotConfirmed({ country: "ZZ", ipDerivedCountry: "DE" })).toBe("The owner gave no country.");
    expect(whyNotConfirmed({ country: "DE", ipDerivedCountry: "US" })).toBe("The owner says Germany, but the node's internet address is in United States.");
    expect(whyNotConfirmed({ country: "DE" })).toContain("isn't known");
  });
});
