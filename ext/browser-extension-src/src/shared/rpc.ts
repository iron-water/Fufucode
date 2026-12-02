/**
 * ES6 Proxy zero-boilerplate RPC over chrome.runtime.sendMessage.
 * Replaces hundreds of lines of switch/case message glue with direct typed method calls.
 */
// eslint-disable-next-line @typescript-eslint/no-explicit-any
export type RpcContract = Record<string, (...args: any[]) => any>;

export function createRpcProxy<T extends RpcContract>(): {
  [K in keyof T]: (...args: Parameters<T[K]>) => Promise<Awaited<ReturnType<T[K]>>>;
} {
  return new Proxy({} as never, {
    get: (_target, method: string) => (...args: unknown[]) =>
      chrome.runtime.sendMessage({ $rpc: method, args }).then((res) => {
        if (res && typeof res === "object" && "$err" in res) throw new Error(String(res.$err));
        return res?.$res;
      })
  });
}

export function attachRpcServer<T extends RpcContract>(
  handlers: T,
  fallback?: (msg: Record<string, unknown>, sender: chrome.runtime.MessageSender) => Promise<unknown> | undefined
): void {
  chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
    if (!msg || typeof msg !== "object" || msg.target === "offscreen") return false;
    if (typeof msg.$rpc === "string" && msg.$rpc in handlers) {
      Promise.resolve(handlers[msg.$rpc](...(Array.isArray(msg.args) ? msg.args : [])))
        .then(($res) => sendResponse({ $res }))
        .catch((e) => sendResponse({ $err: e instanceof Error ? e.message : String(e) }));
      return true;
    }
    const fb = fallback?.(msg, sender);
    if (fb) {
      fb.then(sendResponse).catch((e) =>
        sendResponse({ ok: false, error: e instanceof Error ? e.message : String(e) })
      );
      return true;
    }
    return false;
  });
}
