import React, { useEffect, useState } from "react";
import { createRoot } from "react-dom/client";
import "../panel/panel.css";
import { SettingsModal } from "../panel/SettingsModal";
import type { RelayHostEndpoint } from "../shared/protocol";

function OptionsApp() {
  const [hosts, setHosts] = useState<RelayHostEndpoint[]>([]);
  const [nativeConnected, setNativeConnected] = useState(false);
  const [nativeError, setNativeError] = useState<string | null>(null);
  const [customSensitiveDomains, setCustomSensitiveDomains] = useState<string[]>([]);

  const load = async () => {
    const res = await chrome.runtime.sendMessage({ t: "panel:init" });
    if (res?.ok) {
      setHosts(res.hosts ?? []);
      setNativeConnected(Boolean(res.nativeConnected));
      setNativeError(res.nativeError ?? null);
      setCustomSensitiveDomains(res.customSensitiveDomains ?? []);
    }
  };

  useEffect(() => {
    void load();
  }, []);

  return (
    <SettingsModal
      open={true}
      hosts={hosts}
      nativeConnected={nativeConnected}
      nativeError={nativeError}
      customSensitiveDomains={customSensitiveDomains}
      onPairRemote={async (url, code, label) => {
        const res = await chrome.runtime.sendMessage({ t: "hosts:pairRemote", url, code, label });
        if (res?.ok) await load();
        return res;
      }}
      onRemoveRemote={async (id) => {
        await chrome.runtime.sendMessage({ t: "hosts:removeRemote", id });
        await load();
      }}
      onSaveSensitiveDomains={async (patterns) => {
        await chrome.runtime.sendMessage({ t: "settings:setSensitiveDomains", patterns });
        setCustomSensitiveDomains(patterns);
      }}
      onCopyInstallCmd={() => {
        void navigator.clipboard.writeText(`fufucode browser-relay install --id ${chrome.runtime.id}`);
      }}
      onClose={() => window.close()}
    />
  );
}

createRoot(document.getElementById("root")!).render(<OptionsApp />);
