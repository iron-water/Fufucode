import { DEFAULT_SENSITIVE_DOMAIN_PATTERNS, SENSITIVE_ACTION_KEYWORDS } from "./constants";

const SECRET_HEADERS = new Set([
  "authorization", "proxy-authorization", "cookie", "set-cookie", "x-api-key",
  "x-auth-token", "x-csrf-token", "x-xsrf-token", "x-session-token", "x-access-token"
]);

const SECRET_QUERY = new Set([
  "token", "access_token", "id_token", "refresh_token", "api_key", "apikey", "key",
  "secret", "password", "passwd", "code", "auth", "signature", "x-amz-signature", "x-amz-security-token"
]);

export function redactText(s: string): string {
  if (!s) return s;
  return s
    .replace(/\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*/gi, "$1 [REDACTED]")
    .replace(/\b(sk-[A-Za-z0-9_-]{12,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{16,}|AIza[0-9A-Za-z_-]{24,}|AKIA[0-9A-Z]{16})\b/g, "[REDACTED_TOKEN]")
    .replace(/("(?:password|passwd|secret|token|apiKey|api_key|accessToken|access_token|refreshToken|authorization|cookie)"\s*:\s*")([^"]*)(")/gi, "$1[REDACTED]$3")
    .replace(/(https?:\/\/)([^/\s:@]+):([^/\s@]+)@/gi, "$1[REDACTED]:[REDACTED]@");
}

export function redactUrl(rawUrl: string): string {
  if (!rawUrl) return rawUrl;
  try {
    const u = new URL(rawUrl);
    if (u.username || u.password) { u.username = u.username ? "[REDACTED]" : ""; u.password = u.password ? "[REDACTED]" : ""; }
    for (const k of Array.from(u.searchParams.keys())) {
      if (SECRET_QUERY.has(k.toLowerCase())) u.searchParams.set(k, "[REDACTED]");
    }
    return redactText(u.toString());
  } catch {
    return redactText(rawUrl);
  }
}

export function redactHeaders(headers?: Record<string, string> | { name: string; value: string }[]): Record<string, string> {
  const out: Record<string, string> = {};
  if (!headers) return out;
  const pairs = Array.isArray(headers) ? headers.map((h) => [h.name, h.value] as const) : Object.entries(headers);
  for (const [k, v] of pairs) {
    if (k) out[k] = SECRET_HEADERS.has(k.toLowerCase()) ? "[REDACTED]" : redactText(String(v ?? ""));
  }
  return out;
}

export function isSensitiveUrl(rawUrl?: string, custom: string[] = []): { sensitive: boolean; matchedPattern?: string } {
  if (!rawUrl) return { sensitive: false };
  try {
    const { hostname, pathname } = new URL(rawUrl);
    const host = hostname.toLowerCase().replace(/^www\./, "");
    const target = `${host}${pathname.toLowerCase()}`;
    for (const pat of [...DEFAULT_SENSITIVE_DOMAIN_PATTERNS, ...custom]) {
      const p = pat.trim().toLowerCase();
      if (!p) continue;
      const re = new RegExp(`^${p.replace(/[.+?^${}()|[\]\\]/g, "\\$&").replace(/\*/g, ".*")}$`, "i");
      if (p.includes("/") ? re.test(target) : re.test(host) || (!p.includes("*") && host.endsWith(`.${p}`))) {
        return { sensitive: true, matchedPattern: pat };
      }
    }
  } catch { /* ignore */ }
  return { sensitive: false };
}

export function requiresExtensionConfirmation(p: {
  action: string;
  argumentsObj?: Record<string, unknown>;
  url?: string;
  selector?: string;
  targetText?: string;
  targetType?: string;
  isSubmitLike?: boolean;
  customSensitiveDomains?: string[];
}): { required: boolean; reason: string; highRisk?: boolean } {
  const act = p.action.toLowerCase();
  const dom = isSensitiveUrl(p.url, p.customSensitiveDomains);
  if (dom.sensitive) return { required: true, highRisk: true, reason: `敏感域名保护命中 "${dom.matchedPattern}"` };
  if (act === "evaluate" || act === "eval") return { required: true, highRisk: true, reason: "远程执行页面 JavaScript (evaluate)" };
  if (act === "cdp") {
    const method = typeof p.argumentsObj?.method === "string" && p.argumentsObj.method ? p.argumentsObj.method : "unknown";
    return { required: true, highRisk: true, reason: `远程调用底层 CDP (${method})` };
  }
  if (act === "cookies") return { required: true, highRisk: true, reason: "读取或修改站点 Cookies" };
  if (act === "upload" || act === "file_upload") return { required: true, highRisk: true, reason: "上传本地文件" };
  if (act === "dialog" && p.argumentsObj?.accept !== false && String(p.argumentsObj?.decision || "").toLowerCase() !== "dismiss") {
    return { required: true, highRisk: true, reason: "确认网页弹窗 (dialog accept)" };
  }
  if (act === "submit" || Boolean(p.argumentsObj?.submit) || p.isSubmitLike || ((act === "click" || act === "dblclick") && (p.targetType || "").toLowerCase() === "submit")) {
    return { required: true, highRisk: true, reason: "触发表单提交 (submit)" };
  }
  if (act === "click" || act === "dblclick" || act === "rightclick" || act === "drag" || act === "press_key" || act === "key") {
    const hint = `${p.selector ?? ""} ${p.targetText ?? ""}`.toLowerCase();
    const kw = SENSITIVE_ACTION_KEYWORDS.find((w) => hint.includes(w));
    if (kw) return { required: true, highRisk: true, reason: `目标控件含高风险动作 "${kw}"` };
    if (p.targetText && /提交|确认|付款|支付|购买|下单|删除|注销|清空|转账|撤销/.test(p.targetText)) {
      return { required: true, highRisk: true, reason: `目标按钮含敏感动作 "${p.targetText.slice(0, 20)}"` };
    }
  }
  return { required: false, reason: "" };
}
