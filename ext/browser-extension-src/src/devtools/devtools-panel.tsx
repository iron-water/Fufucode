import React, { useCallback, useEffect, useState } from "react";
import { createRoot } from "react-dom/client";
import { redactHeaders, redactText, redactUrl } from "../shared/redaction";
import type { DiagnosticNetworkFailure } from "../shared/protocol";
import "../panel/panel.css";

interface InspectedNodeSummary {
  selector: string;
  tag: string;
  text: string;
  framework?: { kind: string; componentName?: string; chain: string[]; sourceFile?: string; lineNumber?: number };
  devErrors: string[];
}

function DevToolsApp() {
  const tabId = chrome.devtools.inspectedWindow.tabId;
  const [failures, setFailures] = useState<DiagnosticNetworkFailure[]>([]);
  const [nodeInfo, setNodeInfo] = useState<InspectedNodeSummary | null>(null);
  const [statusMsg, setStatusMsg] = useState<string>("");
  const [capturingTab, setCapturingTab] = useState<boolean>(false);

  const scanHar = useCallback(() => {
    chrome.devtools.network.getHAR((har) => {
      const entries = (har?.entries ?? []) as {
        startedDateTime?: string;
        request?: { method?: string; url?: string; headers?: { name: string; value: string }[] };
        response?: { status?: number; statusText?: string; content?: { mimeType?: string; text?: string } };
      }[];
      const bad: DiagnosticNetworkFailure[] = [];
      for (const e of entries) {
        const st = e.response?.status ?? 0;
        if (st >= 400 || st === 0) {
          bad.push({
            method: e.request?.method ?? "GET",
            url: redactUrl(e.request?.url ?? ""),
            status: st,
            statusText: e.response?.statusText ?? (st === 0 ? "NetworkError" : ""),
            mimeType: e.response?.content?.mimeType,
            requestHeaders: redactHeaders(e.request?.headers),
            responseBodySnippet: e.response?.content?.text
              ? redactText(e.response.content.text.slice(0, 1200))
              : undefined,
            timestamp: e.startedDateTime ?? new Date().toISOString()
          });
        }
      }
      setFailures(bad.slice(-40).reverse());
    });
  }, []);

  const inspectSelected = useCallback(() => {
    const expr = `(() => {
      const el = $0;
      const devErrors = [];
      document.querySelectorAll('vite-error-overlay, nextjs-portal').forEach(node => {
        if (node.shadowRoot && node.shadowRoot.textContent) devErrors.push(node.shadowRoot.textContent.trim().slice(0, 1800));
      });
      const wp = document.getElementById('webpack-dev-server-client-overlay');
      if (wp && wp.textContent) devErrors.push(wp.textContent.trim().slice(0, 1800));
      if (!el) return { selector: '', tag: '', text: '', devErrors };
      let fw = { kind: 'unknown', componentName: '', chain: [], sourceFile: undefined, lineNumber: undefined };
      const keys = Object.keys(el);
      const fiberKey = keys.find(k => k.startsWith('__reactFiber$') || k.startsWith('__reactInternalInstance$'));
      if (fiberKey && el[fiberKey]) {
        fw.kind = 'react';
        let f = el[fiberKey];
        for (let i = 0; i < 20 && f; i++, f = f.return) {
          const t = f.type;
          const name = typeof t === 'function' ? (t.displayName || t.name) : (typeof t === 'object' && t ? (t.displayName || t.render?.name) : null);
          if (name && !fw.chain.includes(name)) fw.chain.push(name);
          if (!fw.sourceFile && f._debugSource) {
            fw.sourceFile = f._debugSource.fileName;
            fw.lineNumber = f._debugSource.lineNumber;
          }
        }
        fw.componentName = fw.chain[0] || '';
      } else if (el.__vueParentComponent) {
        fw.kind = 'vue';
        let inst = el.__vueParentComponent;
        for (let i = 0; i < 16 && inst; i++, inst = inst.parent) {
          const n = inst.type?.name || inst.type?.__name;
          if (n && !fw.chain.includes(n)) fw.chain.push(n);
          if (!fw.sourceFile && inst.type?.__file) fw.sourceFile = inst.type.__file;
        }
        fw.componentName = fw.chain[0] || '';
      }
      const id = el.id ? '#' + el.id : '';
      return {
        selector: el.tagName.toLowerCase() + id,
        tag: el.tagName.toLowerCase(),
        text: (el.innerText || el.textContent || '').trim().slice(0, 160),
        framework: fw,
        devErrors
      };
    })()`;
    chrome.devtools.inspectedWindow.eval(expr, (res, err) => {
      if (!err && res) setNodeInfo(res as InspectedNodeSummary);
    });
  }, []);

  useEffect(() => {
    scanHar();
    inspectSelected();
    const onFinish = (req: chrome.devtools.network.Request) => {
      const st = req.response?.status ?? 0;
      if (st >= 400 || st === 0) scanHar();
    };
    chrome.devtools.network.onRequestFinished.addListener(onFinish);
    return () => {
      chrome.devtools.network.onRequestFinished.removeListener(onFinish);
    };
  }, [scanHar, inspectSelected]);

  const sendDiagnostics = async () => {
    setStatusMsg("正在发送至 Fufucode…");
    const lines: string[] = [];
    if (nodeInfo?.devErrors?.length) {
      lines.push("## 开发服务器报错遮罩", ...nodeInfo.devErrors.map((e) => redactText(e)));
    }
    if (failures.length) {
      lines.push("## 失败网络请求（已自动脱敏）");
      for (const f of failures.slice(0, 15)) {
        lines.push(`- **${f.status} ${f.method}** \`${f.url}\``);
        if (f.responseBodySnippet) lines.push(`  \`\`\`\n  ${f.responseBodySnippet.slice(0, 500)}\n  \`\`\``);
      }
    }
    if (nodeInfo?.selector) {
      lines.push(
        "## F12 当前选中元素 ($0)",
        `- 选择器: \`${nodeInfo.selector}\``,
        nodeInfo.framework?.componentName
          ? `- ${nodeInfo.framework.kind.toUpperCase()} 组件: \`${nodeInfo.framework.componentName}\` (${nodeInfo.framework.chain.slice(0, 6).join(" <- ")})`
          : "",
        nodeInfo.framework?.sourceFile
          ? `- 源码位置: \`${nodeInfo.framework.sourceFile}:${nodeInfo.framework.lineNumber ?? 1}\``
          : ""
      );
    }
    const resp = await chrome.runtime.sendMessage({
      t: "panel:collect",
      tabId,
      kind: "F12 诊断抓取",
      title: `DevTools 诊断 (${failures.length} 个异常请求)`,
      content: lines.filter(Boolean).join("\n")
    });
    setStatusMsg(resp?.ok ? resp.message || "已送入 Fufucode 会话草稿" : resp?.error || "发送失败");
  };

  const toggleDebuggerCapture = async () => {
    const resp = await chrome.runtime.sendMessage({
      t: "debugger:toggleErrorCapture",
      tabId
    });
    setCapturingTab(Boolean(resp?.attached));
    setStatusMsg(resp?.attached ? "已显式授权附加 Debugger Console 捕获" : "已分离 Debugger 捕获");
  };

  return (
    <div style={{ padding: 14, display: "flex", flexDirection: "column", gap: 12, height: "100vh", overflow: "auto" }}>
      <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between", gap: 8 }}>
        <div style={{ fontWeight: 600, fontSize: 13 }}>Fufucode F12 诊断（零黄条 HAR + 组件透视）</div>
        <div style={{ display: "flex", gap: 8 }}>
          <button className="btn-ghost" onClick={() => { scanHar(); inspectSelected(); }}>刷新</button>
          <button className="btn-ghost" onClick={toggleDebuggerCapture}>
            {capturingTab ? "停止 Console 捕获" : "附加 Console 捕获"}
          </button>
          <button className="btn-primary" onClick={sendDiagnostics}>送入 Fufucode</button>
        </div>
      </div>

      {statusMsg && <div className="banner-info">{statusMsg}</div>}

      {nodeInfo && (nodeInfo.selector || nodeInfo.devErrors.length > 0) && (
        <div className="card-box">
          <div style={{ fontWeight: 600, marginBottom: 6 }}>当前选中元素 ($0) & 框架线索</div>
          {nodeInfo.selector && (
            <div style={{ fontSize: 12, opacity: 0.9 }}>
              <div><code>{nodeInfo.selector}</code></div>
              {nodeInfo.framework?.componentName && (
                <div>
                  {nodeInfo.framework.kind.toUpperCase()} 组件：<strong>{nodeInfo.framework.componentName}</strong>
                  {" "}({nodeInfo.framework.chain.slice(0, 5).join(" ← ")})
                </div>
              )}
              {nodeInfo.framework?.sourceFile && (
                <div>源码：<code>{nodeInfo.framework.sourceFile}:{nodeInfo.framework.lineNumber ?? 1}</code></div>
              )}
            </div>
          )}
          {nodeInfo.devErrors.map((err, i) => (
            <pre key={i} className="code-block" style={{ marginTop: 8 }}>{redactText(err)}</pre>
          ))}
        </div>
      )}

      <div className="card-box">
        <div style={{ fontWeight: 600, marginBottom: 6 }}>异常网络请求 4xx / 5xx ({failures.length})</div>
        {failures.length === 0 ? (
          <div style={{ fontSize: 12, opacity: 0.7 }}>当前 HAR 尚无失败请求。</div>
        ) : (
          <div style={{ display: "flex", flexDirection: "column", gap: 8 }}>
            {failures.map((f, idx) => (
              <div key={idx} style={{ borderBottom: "1px solid var(--border)", paddingBottom: 6, fontSize: 12 }}>
                <div>
                  <span style={{ color: "#ef4444", fontWeight: 600 }}>[{f.status}]</span>{" "}
                  <strong>{f.method}</strong> <code>{f.url}</code>
                </div>
                {f.responseBodySnippet && (
                  <pre className="code-block" style={{ marginTop: 4, maxHeight: 110, overflow: "auto" }}>
                    {f.responseBodySnippet}
                  </pre>
                )}
              </div>
            ))}
          </div>
        )}
      </div>
    </div>
  );
}

createRoot(document.getElementById("root")!).render(<DevToolsApp />);
