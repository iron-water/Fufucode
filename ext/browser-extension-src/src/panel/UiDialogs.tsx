import React, { useState } from "react";
import { ShieldAlert } from "lucide-react";
import type { ExtensionUiRequestDto, PendingConfirmationRequest } from "../shared/protocol";

interface UiDialogsProps {
  pendingUi: ExtensionUiRequestDto[];
  pendingReverseConfirmations: PendingConfirmationRequest[];
  onRespondUi: (requestId: string, decision?: string, value?: string, cancelled?: boolean) => void;
  onRespondReverseConfirm: (confirmId: string, approved: boolean) => void;
}

export function UiDialogs(props: UiDialogsProps) {
  const { pendingUi, pendingReverseConfirmations, onRespondUi, onRespondReverseConfirm } = props;
  const [textValues, setTextValues] = useState<Record<string, string>>({});

  if (pendingUi.length === 0 && pendingReverseConfirmations.length === 0) return null;

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 8, padding: "8px 10px 0" }}>
      {pendingReverseConfirmations.map((c) => (
        <div
          key={c.confirmId}
          className="card-box"
          style={{ borderColor: "rgba(245, 158, 11, 0.7)", background: "rgba(245, 158, 11, 0.1)" }}
        >
          <div style={{ display: "flex", alignItems: "center", gap: 6, fontWeight: 600, color: "#fbbf24" }}>
            <ShieldAlert size={14} />
            <span>扩展侧高风险操控确认 · {c.domain}</span>
          </div>
          <div style={{ fontSize: 12, marginTop: 4 }}>{c.reason}</div>
          <pre className="code-block" style={{ margin: "6px 0" }}>{c.summary}</pre>
          <div style={{ display: "flex", gap: 6, justifyContent: "flex-end" }}>
            <button className="btn-danger" onClick={() => onRespondReverseConfirm(c.confirmId, false)}>
              拒绝
            </button>
            <button className="btn-primary" onClick={() => onRespondReverseConfirm(c.confirmId, true)}>
              允许执行一次
            </button>
          </div>
        </div>
      ))}

      {pendingUi.map((req) => (
        <div key={req.id} className="card-box" style={{ borderColor: "rgba(75, 188, 224, 0.6)" }}>
          <div style={{ fontWeight: 600, fontSize: 12.5 }}>{req.title || "请求确认"}</div>
          {req.message && <div style={{ fontSize: 12, marginTop: 4, whiteSpace: "pre-wrap" }}>{req.message}</div>}
          {req.command && <pre className="code-block">{req.command}</pre>}
          {req.directory && <div style={{ fontSize: 11.5, color: "var(--muted)" }}>目录：{req.directory}</div>}

          {req.method === "confirm" && (
            <div style={{ display: "flex", gap: 6, flexWrap: "wrap", justifyContent: "flex-end", marginTop: 8 }}>
              <button className="btn-danger" onClick={() => onRespondUi(req.id, "deny", undefined, true)}>
                拒绝
              </button>
              {req.allowSession && (
                <button className="btn-ghost" onClick={() => onRespondUi(req.id, "approve-session")}>
                  本会话允许此目录
                </button>
              )}
              <button className="btn-primary" onClick={() => onRespondUi(req.id, "approve")}>
                允许
              </button>
            </div>
          )}

          {req.method === "select" && (
            <div style={{ display: "flex", flexWrap: "wrap", gap: 6, marginTop: 8 }}>
              {(req.options ?? []).map((opt) => (
                <button key={opt} className="btn-ghost" onClick={() => onRespondUi(req.id, undefined, opt)}>
                  {opt}
                </button>
              ))}
              <button className="btn-danger" onClick={() => onRespondUi(req.id, undefined, undefined, true)}>
                取消
              </button>
            </div>
          )}

          {req.method === "input" && (
            <div style={{ display: "flex", gap: 6, marginTop: 8 }}>
              <input
                className="input"
                style={{ flex: 1 }}
                placeholder={req.placeholder || "输入内容…"}
                value={textValues[req.id] ?? req.prefill ?? ""}
                onChange={(e) => setTextValues((p) => ({ ...p, [req.id]: e.target.value }))}
              />
              <button className="btn-danger" onClick={() => onRespondUi(req.id, undefined, undefined, true)}>
                取消
              </button>
              <button
                className="btn-primary"
                onClick={() => onRespondUi(req.id, undefined, textValues[req.id] ?? req.prefill ?? "")}
              >
                确认
              </button>
            </div>
          )}

          {req.method === "editor" && (
            <div style={{ display: "flex", flexDirection: "column", gap: 6, marginTop: 8 }}>
              <textarea
                className="textarea"
                rows={4}
                placeholder={req.placeholder || ""}
                value={textValues[req.id] ?? req.prefill ?? ""}
                onChange={(e) => setTextValues((p) => ({ ...p, [req.id]: e.target.value }))}
              />
              <div style={{ display: "flex", gap: 6, justifyContent: "flex-end" }}>
                <button className="btn-danger" onClick={() => onRespondUi(req.id, undefined, undefined, true)}>
                  取消
                </button>
                <button
                  className="btn-primary"
                  onClick={() => onRespondUi(req.id, undefined, textValues[req.id] ?? req.prefill ?? "")}
                >
                  提交
                </button>
              </div>
            </div>
          )}
        </div>
      ))}
    </div>
  );
}
