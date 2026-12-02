import React, { useState } from "react";
import { Trash2, X } from "lucide-react";
import { DEFAULT_SENSITIVE_DOMAIN_PATTERNS } from "../shared/constants";
import type { RelayHostEndpoint } from "../shared/protocol";

interface SettingsModalProps {
  open: boolean;
  hosts: RelayHostEndpoint[];
  nativeConnected: boolean;
  nativeError: string | null;
  customSensitiveDomains: string[];
  onPairRemote: (url: string, code: string, label: string) => Promise<{ ok: boolean; error?: string }>;
  onRemoveRemote: (id: string) => Promise<void>;
  onSaveSensitiveDomains: (patterns: string[]) => Promise<void>;
  onCopyInstallCmd: () => void;
  onClose: () => void;
}

export function SettingsModal(props: SettingsModalProps) {
  const {
    open,
    hosts,
    nativeConnected,
    nativeError,
    customSensitiveDomains,
    onPairRemote,
    onRemoveRemote,
    onSaveSensitiveDomains,
    onCopyInstallCmd,
    onClose
  } = props;

  const [url, setUrl] = useState("http://127.0.0.1:54321");
  const [code, setCode] = useState("");
  const [label, setLabel] = useState("远程 Fufucode 主机");
  const [pairMsg, setPairMsg] = useState<string | null>(null);
  const [domainsText, setDomainsText] = useState(customSensitiveDomains.join("\n"));

  if (!open) return null;

  const remoteHosts = hosts.filter((h) => h.hostType === "remote");

  return (
    <div className="modal-mask">
      <div className="modal-card">
        <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
          <strong style={{ fontSize: 14 }}>连接配对、安全域名与 Native Host</strong>
          <button className="btn-ghost" onClick={onClose}>
            <X size={14} />
          </button>
        </div>

        {/* Native Messaging Status */}
        <div className="card-box" style={{ fontSize: 12 }}>
          <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
            <span style={{ fontWeight: 600 }}>
              本机 Native Messaging：{nativeConnected ? "已连接 (免 PIN)" : "未连接"}
            </span>
            <button className="btn-ghost" onClick={onCopyInstallCmd}>
              复制安装命令
            </button>
          </div>
          {!nativeConnected && nativeError && (
            <div style={{ color: "var(--muted)", marginTop: 4 }}>{nativeError}</div>
          )}
        </div>

        {/* Remote 6-digit Pairing */}
        <div className="card-box" style={{ display: "flex", flexDirection: "column", gap: 7 }}>
          <div style={{ fontWeight: 600, fontSize: 12.5 }}>添加局域网 / Tailscale / 本机端口配对 (支持 6 位配对码或 4 位 PIN)</div>
          <input className="input" placeholder="主机地址 http://... 或 https://..." value={url} onChange={(e) => setUrl(e.target.value)} />
          <div style={{ display: "grid", gridTemplateColumns: "1fr 120px", gap: 6 }}>
            <input className="input" placeholder="主机备注名称" value={label} onChange={(e) => setLabel(e.target.value)} />
            <input className="input" placeholder="6位码或4位PIN" value={code} onChange={(e) => setCode(e.target.value)} />
          </div>
          {pairMsg && <div className="banner-info">{pairMsg}</div>}
          <div style={{ display: "flex", justifyContent: "flex-end" }}>
            <button
              className="btn-primary"
              disabled={!url.trim() || !code.trim()}
              onClick={async () => {
                setPairMsg("正在配对…");
                const r = await onPairRemote(url, code, label);
                setPairMsg(r.ok ? "配对成功，设备令牌已持久化" : `配对失败：${r.error}`);
                if (r.ok) setCode("");
              }}
            >
              配对连接
            </button>
          </div>
        </div>

        {remoteHosts.length > 0 && (
          <div className="card-box" style={{ display: "flex", flexDirection: "column", gap: 6 }}>
            <div style={{ fontWeight: 600, fontSize: 12.5 }}>已配对远程主机</div>
            {remoteHosts.map((h) => (
              <div key={h.id} style={{ display: "flex", justifyContent: "space-between", alignItems: "center", fontSize: 12 }}>
                <span>{h.label} · <code>{h.url}</code></span>
                <button className="btn-danger" onClick={() => void onRemoveRemote(h.id)}>
                  <Trash2 size={11} />
                </button>
              </div>
            ))}
          </div>
        )}

        {/* Sensitive Domains Guard */}
        <div className="card-box" style={{ display: "flex", flexDirection: "column", gap: 6 }}>
          <div style={{ fontWeight: 600, fontSize: 12.5 }}>自定义高风险保护域名 (命中时强制弹窗确认)</div>
          <div style={{ fontSize: 11.5, color: "var(--muted)" }}>
            内置已覆盖：{DEFAULT_SENSITIVE_DOMAIN_PATTERNS.slice(0, 6).join(", ")} 等
          </div>
          <textarea
            className="textarea"
            rows={3}
            placeholder="每行一个域名通配符，例如：&#10;prod.mycompany.com&#10;*.internal.bank"
            value={domainsText}
            onChange={(e) => setDomainsText(e.target.value)}
          />
          <div style={{ display: "flex", justifyContent: "flex-end" }}>
            <button
              className="btn-primary"
              onClick={async () => {
                const list = domainsText
                  .split(/\r?\n/)
                  .map((s) => s.trim())
                  .filter(Boolean);
                await onSaveSensitiveDomains(list);
                setPairMsg("敏感域名保护规则已保存");
              }}
            >
              保存安全规则
            </button>
          </div>
        </div>
      </div>
    </div>
  );
}
