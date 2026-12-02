import React from "react";
import { Maximize2, RefreshCw, Settings, Terminal } from "lucide-react";
import type { RelayHostEndpoint } from "../shared/protocol";

interface HostSwitcherProps {
  hosts: RelayHostEndpoint[];
  selectedHostId: string | null;
  nativeConnected: boolean;
  reverseConnected: boolean;
  isFullTab: boolean;
  activeSessionId: string | null;
  onSelectHost: (id: string) => void;
  onRefresh: () => void;
  onOpenFullTab: () => void;
  onOpenSettings: () => void;
  onCopyCliHandoff: () => void;
}

export function HostSwitcher(props: HostSwitcherProps) {
  const {
    hosts,
    selectedHostId,
    nativeConnected,
    reverseConnected,
    isFullTab,
    activeSessionId,
    onSelectHost,
    onRefresh,
    onOpenFullTab,
    onOpenSettings,
    onCopyCliHandoff
  } = props;

  const selected = hosts.find((h) => h.id === selectedHostId);
  const online = selected?.hostType === "native" ? nativeConnected : reverseConnected || Boolean(selected);

  return (
    <div className="topbar">
      <span className={online ? "dot-live" : "dot-off"} title={online ? "宿主在线" : "等待连接"} />
      <select
        className="select"
        style={{ flex: 1, minWidth: 0, textOverflow: "ellipsis" }}
        value={selectedHostId ?? ""}
        onChange={(e) => onSelectHost(e.target.value)}
        title="切换本机 App / FUI / CLI / 独立 FUMO / 远程宿主"
      >
        {hosts.length === 0 ? (
          <option value="">未检测到运行中的宿主</option>
        ) : (
          hosts.map((h) => (
            <option key={h.id} value={h.id}>
              {h.label}
              {h.sessionTitle ? ` · ${h.sessionTitle}` : ""}
            </option>
          ))
        )}
      </select>

      <button className="btn-ghost" onClick={onRefresh} title="刷新活跃宿主列表">
        <RefreshCw size={13} />
      </button>

      {activeSessionId && (
        <button className="btn-ghost" onClick={onCopyCliHandoff} title="复制在终端继续当前会话的命令">
          <Terminal size={13} />
        </button>
      )}

      {!isFullTab && (
        <button className="btn-ghost" onClick={onOpenFullTab} title="在新标签页打开三栏全屏控制台 (Ctrl+Shift+Y)">
          <Maximize2 size={13} />
        </button>
      )}

      <button className="btn-ghost" onClick={onOpenSettings} title="远程配对与插件设置">
        <Settings size={13} />
      </button>
    </div>
  );
}
