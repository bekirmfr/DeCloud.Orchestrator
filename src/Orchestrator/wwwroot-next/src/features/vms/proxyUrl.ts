import type { Login } from "./ConnectForm";

/** Address of a node connection through the Orchestrator (WebSocketProxyMiddleware). */
export function proxyUrl(endpoint: "terminal-proxy" | "sftp-proxy", vmId: string, login: Login, token: string): string {
  const proto = window.location.protocol === "https:" ? "wss:" : "ws:";
  const query = new URLSearchParams({ user: login.username, password: login.password, token });
  return `${proto}//${window.location.host}/api/${endpoint}/${vmId}?${query}`;
}
