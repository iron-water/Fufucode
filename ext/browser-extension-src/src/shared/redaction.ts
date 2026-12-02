import { DEFAULT_SENSITIVE_DOMAIN_PATTERNS, SENSITIVE_ACTION_KEYWORDS } from "./constants";

const SENSITIVE_HEADER_NAMES = new Set([
  "authorization",
  "proxy-authorization",
  "cookie",
  "set-cookie",
  "x-api-key",
  "x-auth-token",
  "x-csrf-token",
  "x-xsrf-token",
  "x-session-token",
  "x-access-token"
]);

const SENSITIVE_QUERY_KEYS = new Set([
  "token",
  "access_token",
  "id_token",
  "refresh_token",
  "api_key",
  "apikey",
  "key",
  "secret",
  "password",
  "passwd",
  "code",
  "auth",
  "signature",
  "x-amz-signature",
  "x-amz-security-token"
]);

export function redactText(input: string): string {
  if (!input) return input;
  let out = input;

  // Authorization Bearer / Basic schemes
  out = out.replace(/\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*/gi, "$1 [REDACTED]");

  // Common API tokens & cloud credentials
  out = out.replace(/\b(sk-[A-Za-z0-9_-]{12,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{16,}|AIza[0-9A-Za-z_-]{24,}|AKIA[0-9A-Z]{16})\b/g, "[REDACTED_TOKEN]");

  // Inline key=value secret patterns in logs or JSON snippets
  out = out.replace(
    /("(?:password|passwd|secret|token|apiKey|api_key|accessToken|access_token|refreshToken|authorization|cookie)"\s*:\s*")([^"]*)(")/gi,
    "$1[REDACTED]$3"
  );

  // URL userinfo (https://user:pass@host)
  out = out.replace(/(https?:\/\/)([^/\s:@]+):([^/\s@]+)@/gi, "$1[REDACTED]:[REDACTED]@");

  return out;
}

export function redactUrl(rawUrl: string): string {
  if (!rawUrl) return rawUrl;
  try {
    const parsed = new URL(rawUrl);
    if (parsed.username || parsed.password) {
      parsed.username = parsed.username ? "[REDACTED]" : "";
      parsed.password = parsed.password ? "[REDACTED]" : "";
    }
    for (const key of Array.from(parsed.searchParams.keys())) {
      if (SENSITIVE_QUERY_KEYS.has(key.toLowerCase())) {
        parsed.searchParams.set(key, "[REDACTED]");
      }
    }
    return redactText(parsed.toString());
  } catch {
    return redactText(rawUrl);
  }
}

export function redactHeaders(
  headers: Record<string, string> | { name: string; value: string }[] | undefined
): Record<string, string> {
  const result: Record<string, string> = {};
  if (!headers) return result;
  if (Array.isArray(headers)) {
    for (const h of headers) {
      if (!h?.name) continue;
      const lower = h.name.toLowerCase();
      result[h.name] = SENSITIVE_HEADER_NAMES.has(lower) ? "[REDACTED]" : redactText(String(h.value ?? ""));
    }
    return result;
  }
  for (const [k, v] of Object.entries(headers)) {
    const lower = k.toLowerCase();
    result[k] = SENSITIVE_HEADER_NAMES.has(lower) ? "[REDACTED]" : redactText(String(v ?? ""));
  }
  return result;
}

export function wildcardDomainMatches(hostname: string, pathname: string, pattern: string): boolean {
  const cleanHost = hostname.toLowerCase().replace(/^www\./, "");
  const fullTarget = `${cleanHost}${pathname.toLowerCase()}`;
  const raw = pattern.trim().toLowerCase();
  if (!raw) return false;

  const escaped = raw.replace(/[.+?^${}()|[\]\\]/g, "\\$&").replace(/\*/g, ".*");
  const re = new RegExp(`^${escaped}$`, "i");
  if (raw.includes("/")) return re.test(fullTarget);
  if (re.test(cleanHost)) return true;
  if (!raw.includes("*")) {
    return cleanHost === raw || cleanHost.endsWith(`.${raw}`);
  }
  return false;
}

export function isSensitiveUrl(
  rawUrl: string | undefined,
  customPatterns: string[] = []
): { sensitive: boolean; matchedPattern?: string } {
  if (!rawUrl) return { sensitive: false };
  try {
    const parsed = new URL(rawUrl);
    const patterns = [...DEFAULT_SENSITIVE_DOMAIN_PATTERNS, ...customPatterns];
    for (const pat of patterns) {
      if (wildcardDomainMatches(parsed.hostname, parsed.pathname, pat)) {
        return { sensitive: true, matchedPattern: pat };
      }
    }
    return { sensitive: false };
  } catch {
    return { sensitive: false };
  }
}

export function requiresExtensionConfirmation(params: {
  action: string;
  argumentsObj?: Record<string, unknown>;
  url?: string;
  selector?: string;
  targetText?: string;
  customSensitiveDomains?: string[];
}): { required: boolean; reason: string } {
  const action = params.action.toLowerCase();
  const domainCheck = isSensitiveUrl(params.url, params.customSensitiveDomains);
  if (domainCheck.sensitive) {
    return {
      required: true,
      reason: `敏感域名保护命中规则 "${domainCheck.matchedPattern}"`
    };
  }

  if (action === "evaluate" || action === "eval") {
    return { required: true, reason: "远程执行任意页面 JavaScript (evaluate)" };
  }

  if (action === "submit" || Boolean(params.argumentsObj?.submit)) {
    return { required: true, reason: "触发表单提交操作 (submit)" };
  }

  if (action === "upload" || action === "file_upload") {
    return { required: true, reason: "向网页上传本地文件" };
  }

  if (action === "click" || action === "press_key" || action === "key") {
    const textHint = `${params.selector ?? ""} ${params.targetText ?? ""}`.toLowerCase();
    for (const kw of SENSITIVE_ACTION_KEYWORDS) {
      if (textHint.includes(kw)) {
        return { required: true, reason: `目标控件包含敏感动作词 "${kw}"` };
      }
    }
    if (params.targetText && /提交|确认|付款|支付|购买|下单|删除|注销|清空|转账|撤销/.test(params.targetText)) {
      return { required: true, reason: `目标按钮包含高风险中文动作 "${params.targetText.slice(0, 24)}"` };
    }
  }

  return { required: false, reason: "" };
}
