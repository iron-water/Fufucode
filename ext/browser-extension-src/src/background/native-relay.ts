import { NATIVE_HOST_NAME } from "../shared/constants";

export interface NativeRelayEvent {
  t: "relayEvent";
  sessionId: string;
  seq: number;
  eventType: string;
  payload: unknown;
  timestampUtc: string;
}

export interface NativeReverseCommand {
  t: "reverseCommand";
  id: string;
  action: string;
  arguments: Record<string, unknown>;
}

const MAX_CHUNK_CHARS = 220 * 1024;

export class NativeRelayClient {
  private port: chrome.runtime.Port | null = null;
  private pending = new Map<string, { resolve: (val: unknown) => void; reject: (err: Error) => void; timer: ReturnType<typeof setTimeout> }>();
  private inboundChunks = new Map<string, { parts: Map<number, string>; totalChars: number }>();
  private available = false;
  private lastError: string | null = null;
  private reconnectTimer: ReturnType<typeof setTimeout> | null = null;

  public onEvent: ((ev: NativeRelayEvent) => void) | null = null;
  public onReverseCommand: ((cmd: NativeReverseCommand) => void) | null = null;
  public onStateChanged: ((connected: boolean, error: string | null) => void) | null = null;

  public get isConnected(): boolean {
    return this.port !== null && this.available;
  }

  public get error(): string | null {
    return this.lastError;
  }

  public connect(): boolean {
    if (this.port) return true;
    try {
      const p = chrome.runtime.connectNative(NATIVE_HOST_NAME);
      this.port = p;
      this.available = true;
      this.lastError = null;

      p.onMessage.addListener((raw) => this.handleRawMessage(raw));
      p.onDisconnect.addListener(() => {
        const msg = chrome.runtime.lastError?.message || "Native Messaging 宿主已断开连接";
        this.port = null;
        this.available = false;
        this.lastError = msg;
        for (const [, waiter] of this.pending) {
          clearTimeout(waiter.timer);
          waiter.reject(new Error(msg));
        }
        this.pending.clear();
        this.onStateChanged?.(false, msg);
      });

      this.onStateChanged?.(true, null);
      return true;
    } catch (err) {
      this.available = false;
      this.lastError = err instanceof Error ? err.message : String(err);
      this.onStateChanged?.(false, this.lastError);
      return false;
    }
  }

  public scheduleReconnect(delayMs = 3000): void {
    if (this.reconnectTimer) return;
    this.reconnectTimer = setTimeout(() => {
      this.reconnectTimer = null;
      this.connect();
    }, delayMs);
  }

  public async request<T = unknown>(
    action: string,
    params: Record<string, unknown> = {},
    timeoutMs = 25_000
  ): Promise<T> {
    if (!this.port && !this.connect()) {
      throw new Error(this.lastError || "未检测到本机 Fufucode Native Messaging 注册。");
    }
    const id = `nm_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 8)}`;
    return await new Promise<T>((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(new Error(`Native Messaging 请求 "${action}" 超时。`));
      }, timeoutMs);
      this.pending.set(id, {
        resolve: (val) => resolve(val as T),
        reject,
        timer
      });
      try {
        this.postChunkSafe({ id, action, params });
      } catch (err) {
        clearTimeout(timer);
        this.pending.delete(id);
        reject(err instanceof Error ? err : new Error(String(err)));
      }
    });
  }

  public sendReverseResult(requestId: string, result: unknown): void {
    if (!this.port) return;
    try {
      this.postChunkSafe({
        id: `rr_${Date.now().toString(36)}`,
        action: "reverseResult",
        params: { requestId, result }
      });
    } catch {
      // Ignore post error when disconnected
    }
  }

  private postChunkSafe(obj: unknown): void {
    if (!this.port) throw new Error("Native Messaging 未连接。");
    const json = JSON.stringify(obj);
    if (json.length <= MAX_CHUNK_CHARS) {
      this.port.postMessage(obj);
      return;
    }
    const chunkId = `out_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`;
    let idx = 0;
    for (let offset = 0; offset < json.length; offset += MAX_CHUNK_CHARS) {
      const slice = json.slice(offset, offset + MAX_CHUNK_CHARS);
      const last = offset + MAX_CHUNK_CHARS >= json.length;
      this.port.postMessage({ t: "chunk", id: chunkId, index: idx++, data: slice, last });
    }
  }

  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  private handleRawMessage(raw: any): void {
    if (!raw || typeof raw !== "object") return;
    if (raw.t === "chunk") {
      const id = String(raw.id || "");
      const data = String(raw.data || "");
      const idx = Number(raw.index || 0);
      const last = Boolean(raw.last);
      let buf = this.inboundChunks.get(id);
      if (!buf) {
        buf = { parts: new Map(), totalChars: 0 };
        this.inboundChunks.set(id, buf);
      }
      buf.parts.set(idx, data);
      buf.totalChars += data.length;
      if (buf.totalChars > 16 * 1024 * 1024) {
        this.inboundChunks.delete(id);
        return;
      }
      if (!last) return;
      const merged = Array.from(buf.parts.entries())
        .sort((a, b) => a[0] - b[0])
        .map((e) => e[1])
        .join("");
      this.inboundChunks.delete(id);
      try {
        this.dispatchEnvelope(JSON.parse(merged));
      } catch {
        // Ignore malformed reassembly
      }
      return;
    }
    this.dispatchEnvelope(raw);
  }

  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  private dispatchEnvelope(msg: any): void {
    if (!msg || typeof msg !== "object") return;
    if (msg.t === "relayEvent") {
      this.onEvent?.(msg as NativeRelayEvent);
      return;
    }
    if (msg.t === "reverseCommand") {
      this.onReverseCommand?.(msg as NativeReverseCommand);
      return;
    }
    if (typeof msg.id === "string") {
      const waiter = this.pending.get(msg.id);
      if (waiter) {
        clearTimeout(waiter.timer);
        this.pending.delete(msg.id);
        if (msg.ok === false) {
          waiter.reject(new Error(msg.error || "Native Host 执行失败。"));
        } else {
          waiter.resolve(msg.data ?? msg);
        }
      }
    }
  }
}
