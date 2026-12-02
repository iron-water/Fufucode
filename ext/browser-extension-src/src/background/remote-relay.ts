import { STORAGE_KEYS } from "../shared/constants";
import type { RelayHostEndpoint, RemoteHostProfile } from "../shared/protocol";
import type { NativeRelayClient } from "./native-relay";

export interface BootstrapConfigJson {
  host?: string;
  pin?: string;
}

export async function readBootstrapConfig(): Promise<BootstrapConfigJson | null> {
  try {
    const resp = await fetch(chrome.runtime.getURL("config.json"));
    if (!resp.ok) return null;
    return (await resp.json()) as BootstrapConfigJson;
  } catch {
    return null;
  }
}

export async function loadRemoteProfiles(): Promise<RemoteHostProfile[]> {
  const data = await chrome.storage.local.get(STORAGE_KEYS.remoteHosts);
  return Array.isArray(data[STORAGE_KEYS.remoteHosts])
    ? (data[STORAGE_KEYS.remoteHosts] as RemoteHostProfile[])
    : [];
}

export async function saveRemoteProfiles(list: RemoteHostProfile[]): Promise<void> {
  await chrome.storage.local.set({ [STORAGE_KEYS.remoteHosts]: list });
}

export async function pairHostWithCode(params: {
  url: string;
  code: string;
  label?: string;
}): Promise<{ ok: boolean; token?: string; deviceId?: string; error?: string }> {
  const base = params.url.trim().replace(/\/+$/, "");
  const resp = await fetch(`${base}/api/pair`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      code: params.code.trim(),
      pin: params.code.trim(),
      label: params.label || "Fufucode Chrome Extension"
    })
  });
  const text = await resp.text();
  try {
    const parsed = JSON.parse(text);
    if (!resp.ok || !parsed.ok) {
      return { ok: false, error: parsed.error || `HTTP ${resp.status}` };
    }
    return { ok: true, token: parsed.token, deviceId: parsed.deviceId };
  } catch {
    return { ok: false, error: `HTTP ${resp.status}: ${text.slice(0, 120)}` };
  }
}

export async function discoverAllHosts(nativeRelay: NativeRelayClient): Promise<RelayHostEndpoint[]> {
  const hosts: RelayHostEndpoint[] = [];

  // 1) Active local App / FUI / CLI hosts via zero-PIN Chrome Native Messaging
  if (nativeRelay.connect()) {
    try {
      const res = await nativeRelay.request<{
        hosts?: {
          pid: number;
          hostId: string;
          hostType: "app" | "fui" | "cli";
          projectPath: string;
          projectName: string;
          sessionId?: string | null;
          sessionTitle?: string | null;
          port: number;
          token: string;
          capabilities: string[];
          startedAtUtc: string;
        }[];
      }>("listHosts", {}, 5000);

      for (const ep of res?.hosts ?? []) {
        hosts.push({
          id: ep.hostId || `${ep.hostType}:${ep.pid}:${ep.port}`,
          hostType: ep.hostType,
          pid: ep.pid,
          hostId: ep.hostId,
          label: `[${ep.hostType.toUpperCase()}] ${ep.projectName || ep.projectPath}`,
          projectPath: ep.projectPath,
          projectName: ep.projectName,
          sessionId: ep.sessionId,
          sessionTitle: ep.sessionTitle,
          url: `http://127.0.0.1:${ep.port}`,
          token: ep.token,
          capabilities: ep.capabilities ?? [],
          startedAtUtc: ep.startedAtUtc
        });
      }
    } catch {
      // Fall through cleanly
    }

    hosts.push({
      id: "native:local",
      hostType: "native",
      label: "Standalone FUMO (Native Messaging)",
      url: "native://sh.fufucode.browser",
      token: "",
      capabilities: ["sessions", "reverse-browser", "git-diff"],
      isDefaultNative: true
    });
  }

  // 2) Saved remote / LAN / legacy bootstrap hosts
  const saved = await loadRemoteProfiles();
  for (const p of saved) {
    hosts.push({
      id: p.id,
      hostType: "remote",
      label: p.label || p.url,
      url: p.url.replace(/\/+$/, ""),
      token: p.token,
      capabilities: ["remote", "reverse-browser", "git-diff", "collect"]
    });
  }

  // 3) Legacy config.json auto-bootstrap (zero-touch fallback when Native Messaging not installed)
  const cfg = await readBootstrapConfig();
  if (cfg?.host) {
    const cleanUrl = cfg.host.replace(/\/+$/, "");
    const alreadyPresent = hosts.some((h) => h.url === cleanUrl);
    if (!alreadyPresent && cfg.pin) {
      try {
        const paired = await pairHostWithCode({
          url: cleanUrl,
          code: cfg.pin,
          label: "Fufucode Desktop Bridge (config.json)"
        });
        if (paired.ok && paired.token) {
          const profile: RemoteHostProfile = {
            id: `legacy:${cleanUrl}`,
            label: `Desktop (${cleanUrl})`,
            url: cleanUrl,
            token: paired.token,
            deviceId: paired.deviceId,
            createdAtUtc: new Date().toISOString()
          };
          const updated = [profile, ...saved.filter((x) => x.url !== cleanUrl)];
          await saveRemoteProfiles(updated);
          hosts.push({
            id: profile.id,
            hostType: "app",
            label: profile.label,
            url: cleanUrl,
            token: paired.token,
            capabilities: ["remote", "reverse-browser", "collect"]
          });
        }
      } catch {
        // Bridge might not be running yet
      }
    }
  }

  return hosts;
}

export async function callHostHttp<T = unknown>(
  endpoint: RelayHostEndpoint,
  method: "GET" | "POST" | "PATCH" | "DELETE",
  path: string,
  body?: unknown
): Promise<T> {
  const headers: Record<string, string> = {};
  if (endpoint.token) headers["Authorization"] = `Bearer ${endpoint.token}`;
  if (body !== undefined) headers["Content-Type"] = "application/json";

  const resp = await fetch(`${endpoint.url}${path}`, {
    method,
    headers,
    body: body !== undefined ? JSON.stringify(body) : undefined
  });
  const raw = await resp.text();
  let data: Record<string, unknown> = {};
  if (raw) {
    try {
      data = JSON.parse(raw) as Record<string, unknown>;
    } catch {
      throw new Error(`HTTP ${resp.status}: ${raw.slice(0, 160)}`);
    }
  }
  if (!resp.ok) {
    throw new Error((data.error as string) || `HTTP ${resp.status}`);
  }
  return data as T;
}

export function toWebSocketUrl(httpBaseUrl: string, wsPath: string): string {
  const url = new URL(httpBaseUrl);
  url.protocol = url.protocol === "https:" ? "wss:" : "ws:";
  url.pathname = wsPath;
  return url.toString();
}
