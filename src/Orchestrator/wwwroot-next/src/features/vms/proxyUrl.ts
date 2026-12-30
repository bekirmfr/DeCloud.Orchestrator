import type { Api } from "../../api/client";
import type { Login } from "./ConnectForm";

/** What the node (SshProxyController) writes after "Connecting to …" when a terminal's login is refused. */
export const REFUSED = "\x1b[31mAuthentication failed";

/** Opens a terminal or file connection. The login goes ahead in a normal request: an address ends up in logs. */
export async function openProxy(api: Api, endpoint: "terminal-proxy" | "sftp-proxy", vmId: string, login: Login): Promise<WebSocket> {
  const { ticket } = await api<{ ticket: string }>(`/api/vms/${vmId}/login`, {
    method: "POST",
    body: JSON.stringify({ user: login.username, password: login.password }),
  });
  const proto = window.location.protocol === "https:" ? "wss:" : "ws:";
  return new WebSocket(`${proto}//${window.location.host}/api/${endpoint}/${vmId}?ticket=${ticket}`);
}
