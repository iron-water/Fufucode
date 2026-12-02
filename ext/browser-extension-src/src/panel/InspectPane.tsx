import React from "react";
import { Copy, Send } from "lucide-react";
import type { InspectProResult } from "../shared/protocol";

interface InspectPaneProps {
  inspect: InspectProResult | null;
  onInjectToDraft: (res: InspectProResult) => void;
  onCopy: (text: string) => void;
}

export function InspectPane({ inspect, onInjectToDraft, onCopy }: InspectPaneProps) {
  if (!inspect) {
    return (
      <div style={{ padding: 14, color: "var(--muted)", fontSize: 12 }}>
        点击工具栏“拾取”或按 <code>Ctrl+Shift+X</code> 在页面上悬停并点选任意元素，查看盒模型、Computed Styles、ARIA 与 React/Vue 组件源码线索。
      </div>
    );
  }

  return (
    <div className="scroll-y" style={{ display: "flex", flexDirection: "column", gap: 8 }}>
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
        <strong style={{ fontSize: 12.5 }}>Inspect Pro · &lt;{inspect.tagName}&gt;</strong>
        <button className="btn-primary" onClick={() => onInjectToDraft(inspect)}>
          <Send size={11} />
          <span>送入草稿</span>
        </button>
      </div>

      {inspect.screenshotDataUrl && (
        <img
          src={inspect.screenshotDataUrl}
          alt="element crop"
          style={{ maxWidth: "100%", borderRadius: 6, border: "1px solid var(--border)" }}
        />
      )}

      <div className="card-box" style={{ fontSize: 12 }}>
        <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
          <span style={{ fontWeight: 600 }}>CSS 选择器</span>
          <button className="btn-ghost" onClick={() => onCopy(inspect.selector)}>
            <Copy size={11} />
          </button>
        </div>
        <pre className="code-block">{inspect.selector}</pre>

        <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
          <span style={{ fontWeight: 600 }}>Playwright 定位器</span>
          <button className="btn-ghost" onClick={() => onCopy(inspect.playwrightSelector)}>
            <Copy size={11} />
          </button>
        </div>
        <pre className="code-block">{inspect.playwrightSelector}</pre>
      </div>

      {inspect.framework.kind !== "unknown" && (
        <div className="card-box" style={{ fontSize: 12 }}>
          <div style={{ fontWeight: 600 }}>
            {inspect.framework.kind.toUpperCase()} 组件线索
          </div>
          {inspect.framework.componentName && (
            <div style={{ marginTop: 4 }}>
              组件名：<strong>{inspect.framework.componentName}</strong>
            </div>
          )}
          {inspect.framework.sourceFile && (
            <div style={{ marginTop: 2 }}>
              源码：<code>{inspect.framework.sourceFile}:{inspect.framework.lineNumber ?? 1}</code>
            </div>
          )}
          {inspect.framework.componentChain.length > 0 && (
            <div style={{ marginTop: 4, color: "var(--muted)" }}>
              组件链：{inspect.framework.componentChain.slice(0, 6).join(" ← ")}
            </div>
          )}
        </div>
      )}

      <div className="card-box" style={{ fontSize: 12 }}>
        <div style={{ fontWeight: 600, marginBottom: 4 }}>盒模型与布局</div>
        <div>尺寸：{inspect.rect.width} × {inspect.rect.height} (DPR {inspect.rect.dpr})</div>
        <div>Padding: {inspect.boxModel.padding.join(" / ")} · Margin: {inspect.boxModel.margin.join(" / ")}</div>
        <div>字体：{inspect.computedStyle.fontSize} · {inspect.computedStyle.color}</div>
        {inspect.flexGrid && (
          <div>
            布局：<code>{inspect.flexGrid.display}</code> · dir={inspect.flexGrid.flexDirection} · gap={inspect.flexGrid.gap}
          </div>
        )}
        <div style={{ marginTop: 4 }}>
          ARIA: role=<code>{inspect.aria.role || "-"}</code> · name="{inspect.aria.name}"
        </div>
      </div>
    </div>
  );
}
