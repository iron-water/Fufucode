import { STORAGE_KEYS } from "../shared/constants";
import type { RelayHostEndpoint, RemoteHostProfile } from "../shared/protocol";
import type { NativeRelayClient } from "./native-relay";

export const loadRemoteProfiles = async (): Promise<RemoteHostProfile[]> =>
  ((await chrome.storage.local.get(STORAGE_KEYS.remoteHosts))[STORAGE_KEYS.remoteHosts] as RemoteHostProfile[]) ?? [];

export const saveRemoteProfiles = (list: RemoteHostProfile[]) =>
  chrome.storage.local.set({ [STORAGE_KEYS.remoteHosts]: list });

export async function pairHostWithCode(p: { url: string; code: string; label?: string }) {
  const base = p.url.trim().replace(/\/+$/, "");
  const r = await fetch(`${base}/api/pair`, {
    method: "POST", headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ code: p.code.trim(), pin: p.code.trim(), label: p.label || "FuFuCode Chrome Extension" })
  });
  const text = await r.text();
  try {
    const d = JSON.parse(text);
    return r.ok && d.ok ? { ok: true, token: d.token as string, deviceId: d.deviceId as string } : { ok: false, error: d.error || `HTTP ${r.status}` };
  } catch { return { ok: false, error: `HTTP ${r.status}: ${text.slice(0, 100)}` }; }
}

export async function discoverAllHosts(nativeRelay: NativeRelayClient): Promise<RelayHostEndpoint[]> {
  const hosts: RelayHostEndpoint[] = [];
  if (nativeRelay.connect()) {
    try {
      const res = await nativeRelay.request<{ hosts?: Array<RelayHostEndpoint & { port: number; startedAtUtc?: string }> }>("listHosts", {}, 5000);
      for (const ep of res?.hosts ?? []) {
        hosts.push({
          ...ep, id: ep.hostId || `${ep.hostType}:${ep.pid}:${ep.port}`,
          label: `[${ep.hostType.toUpperCase()}] ${ep.projectName || ep.projectPath}`, url: `http://127.0.0.1:${ep.port}`
        });
      }
    } catch { /* fallback */ }
    hosts.push({ id: "native:local", hostType: "native", label: "Standalone FUMO (Native)", url: "native://sh.fufucode.browser", token: "", capabilities: ["sessions", "reverse-browser", "git-diff"], isDefaultNative: true });
  }

  const saved = await loadRemoteProfiles();
  for (const p of saved) hosts.push({ id: p.id, hostType: "remote", label: p.label || p.url, url: p.url.replace(/\/+$/, ""), token: p.token, capabilities: ["remote", "reverse-browser", "git-diff", "collect"] });

  try {
    const cfgResp = await fetch(chrome.runtime.getURL("config.json"));
    if (cfgResp.ok) {
      const cfg = (await cfgResp.json()) as { host?: string; pin?: string };
      const cleanUrl = cfg.host?.replace(/\/+$/, "");
      if (cleanUrl && cfg.pin && !hosts.some((h) => h.url === cleanUrl)) {
        const paired = await pairHostWithCode({ url: cleanUrl, code: cfg.pin, label: "Desktop Bridge" }).catch(() => null);
        if (paired?.ok && paired.token) {
          const prof: RemoteHostProfile = { id: `legacy:${cleanUrl}`, label: `Desktop (${cleanUrl})`, url: cleanUrl, token: paired.token, deviceId: paired.deviceId, createdAtUtc: new Date().toISOString() };
          await saveRemoteProfiles([prof, ...saved]);
          hosts.push({ id: prof.id, hostType: "app", label: prof.label, url: cleanUrl, token: paired.token, capabilities: ["remote", "reverse-browser", "collect"] });
        }
      }
    }
  } catch { /* no config.json */ }

  return hosts;
}

export async function callHostHttp<T = unknown>(ep: RelayHostEndpoint, method: string, path: string, body?: unknown): Promise<T> {
  const headers: Record<string, string> = {};
  if (ep.token) headers.Authorization = `Bearer ${ep.token}`;
  if (body !== undefined) headers["Content-Type"] = "application/json";
  const r = await fetch(`${ep.url}${path}`, { method, headers, body: body !== undefined ? JSON.stringify(body) : undefined });
  const raw = await r.text();
  const data = raw ? (() => { try { return JSON.parse(raw); } catch { throw new Error(`HTTP ${r.status}: ${raw.slice(0, 120)}`); } })() : {};
  if (!r.ok) throw new Error(data.error || `HTTP ${r.status}`);
  return data as T;
}

export const toWebSocketUrl = (httpUrl: string, path: string) => {
  const u = new URL(httpUrl); u.protocol = u.protocol === "https:" ? "wss:" : "ws:"; u.pathname = path; return u.toString();
};
