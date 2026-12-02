import { render } from "preact";
import { useEffect, useState } from "preact/hooks";
import "./panel.css";
import { App } from "./App";
import { DevToolsView, SettingsModal } from "./Panels";
import { createRpcProxy } from "../shared/rpc";
import type { BackgroundRpc } from "../background/main";
import type { RelayHostEndpoint } from "../shared/protocol";

const rpc = createRpcProxy<BackgroundRpc>();

function StandaloneOptions() {
  const [state, setState] = useState<{ hosts: RelayHostEndpoint[]; ok: boolean; err: string | null; dom: string[] }>({ hosts: [], ok: false, err: null, dom: [] });
  const load = () => rpc.initPanel().then((r) => setState({ hosts: r.hosts, ok: r.nativeConnected, err: r.nativeError, dom: r.customSensitiveDomains }));
  useEffect(() => { void load(); }, []);
  return <SettingsModal open hosts={state.hosts} nativeConnected={state.ok} nativeError={state.err} sensitiveDomains={state.dom} onReload={load} onClose={() => window.close()} />;
}

const mode = document.body.dataset.mode;
render(mode === "devtools" ? <DevToolsView /> : mode === "options" ? <StandaloneOptions /> : <App />, document.getElementById("root")!);
