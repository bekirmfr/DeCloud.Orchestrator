import { Link } from "react-router-dom";
import type { Api } from "../../api/client";
import { useProfile } from "../profile/useProfile";

const OPTIONS = [
  [false, "SSH key and password", "Your keys and the VM’s password both work from anywhere."],
  [true, "SSH key only", "Over SSH only your keys work. Terminal and files on this site still use the password."],
] as const;

/** How the owner logs in to a new VM over SSH. A choice only for an account that has a key. */
export function SshLogin({ api, keyOnly, onChange }: { api: Api; keyOnly: boolean; onChange: (keyOnly: boolean) => void }) {
  const profile = useProfile(api).data;
  const small = { color: "var(--text-secondary)", fontSize: "var(--text-xs)", lineHeight: 1.4 };
  if (!profile) return null;
  if (!profile.sshKeys?.length) {
    return <p style={small}>You log in with the VM’s password. To log in with an SSH key, <Link to="/profile">add one</Link> first.</p>;
  }
  return (
    <fieldset style={{ border: 0, padding: 0, margin: 0, display: "flex", flexDirection: "column", gap: 10 }}>
      <legend style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)", padding: 0, marginBottom: 8 }}>SSH login</legend>
      {OPTIONS.map(([value, title, hint]) => (
        <label key={title} style={{ display: "flex", gap: 10, alignItems: "flex-start" }}>
          <input type="radio" name="ssh-login" checked={keyOnly === value} onChange={() => onChange(value)} style={{ marginTop: 4 }} />
          <span style={{ display: "flex", flexDirection: "column" }}><span>{title}</span><span style={small}>{hint}</span></span>
        </label>
      ))}
    </fieldset>
  );
}
