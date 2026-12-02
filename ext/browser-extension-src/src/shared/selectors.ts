import type { DevSiteContext } from "./protocol";

export const cssEscapeIdent = (v: string) =>
  !v ? "" : typeof CSS !== "undefined" && CSS.escape ? CSS.escape(v) : v.replace(/([^a-zA-Z0-9_-])/g, "\\$1");

const q = (v: string) => v.replace(/\\/g, "\\\\").replace(/"/g, '\\"');

export interface ElementDescriptor {
  tagName: string;
  id?: string;
  testId?: string | null;
  ariaLabel?: string | null;
  nameAttr?: string | null;
  placeholder?: string | null;
  classes?: string[];
  role?: string | null;
  accessibleName?: string;
  nthOfType?: number;
}

export function buildPlaywrightLocatorFromDescriptor(d: ElementDescriptor, fallbackCss: string): string {
  const tag = d.tagName.toLowerCase();
  if (d.testId) return `getByTestId("${q(d.testId)}")`;
  if (d.role && d.accessibleName) return `getByRole("${q(d.role)}", { name: "${q(d.accessibleName.slice(0, 64))}" })`;
  if (d.ariaLabel) return `getByLabel("${q(d.ariaLabel.slice(0, 64))}")`;
  if (d.placeholder && (tag === "input" || tag === "textarea")) return `getByPlaceholder("${q(d.placeholder.slice(0, 64))}")`;
  if (d.id && !/^\d|[.:[\]/\s]/.test(d.id)) return `locator("#${cssEscapeIdent(d.id)}")`;
  return `locator("${q(fallbackCss)}")`;
}

export function buildStableCssSegment(d: ElementDescriptor): string {
  const tag = d.tagName.toLowerCase();
  if (d.id && !/^\d|^(radix|headlessui|mui|ant|el-id)-?\d/.test(d.id)) return `#${cssEscapeIdent(d.id)}`;
  if (d.testId) return `[data-testid="${q(d.testId)}"]`;
  if (d.ariaLabel) return `${tag}[aria-label="${q(d.ariaLabel.slice(0, 60))}"]`;
  if (d.nameAttr && /^(input|select|textarea|button)$/.test(tag)) return `${tag}[name="${q(d.nameAttr)}"]`;
  const cls = (d.classes ?? []).filter((c) => c && c.length < 40 && !/^(css|sc|jsx|tw|_|svelte|chakra)-?[a-f0-9]{4,}$/i.test(c)).slice(0, 2);
  return `${tag}${cls.map((c) => `.${cssEscapeIdent(c)}`).join("")}${d.nthOfType && d.nthOfType > 1 ? `:nth-of-type(${d.nthOfType})` : ""}`;
}

export function detectDevSiteContext(rawUrl?: string): DevSiteContext | null {
  if (!rawUrl) return null;
  try {
    const u = new URL(rawUrl);
    const host = u.hostname.toLowerCase();
    const s = u.pathname.split("/").filter(Boolean);
    if ((host === "github.com" || host.endsWith(".github.com")) && s.length >= 4) {
      const [owner, repo, sec, id1, sec2] = s;
      if (sec === "pull") return { provider: "github", kind: "pr", owner, repo, number: id1, label: `PR #${id1} · ${owner}/${repo}`, url: rawUrl };
      if (sec === "issues") return { provider: "github", kind: "issue", owner, repo, number: id1, label: `Issue #${id1} · ${owner}/${repo}`, url: rawUrl };
      if (sec === "actions" && id1 === "runs" && sec2) return { provider: "github", kind: "actions", owner, repo, runId: sec2, label: `Actions #${sec2} · ${owner}/${repo}`, url: rawUrl };
      if (sec === "commit") return { provider: "github", kind: "commit", owner, repo, number: id1.slice(0, 8), label: `Commit ${id1.slice(0, 7)} · ${owner}/${repo}`, url: rawUrl };
    }
    const dash = s.indexOf("-");
    if (dash >= 2 && s[dash + 2]) {
      const owner = s.slice(0, dash - 1).join("/"), repo = s[dash - 1], sub = s[dash + 1], id = s[dash + 2];
      if (sub === "merge_requests") return { provider: "gitlab", kind: "mr", owner, repo, number: id, label: `MR !${id} · ${owner}/${repo}`, url: rawUrl };
      if (sub === "issues") return { provider: "gitlab", kind: "issue", owner, repo, number: id, label: `Issue #${id} · ${owner}/${repo}`, url: rawUrl };
      if (sub === "pipelines" || sub === "jobs") return { provider: "gitlab", kind: "pipeline", owner, repo, runId: id, label: `GitLab ${sub === "jobs" ? "Job" : "Pipeline"} #${id}`, url: rawUrl };
    }
  } catch { /* ignore */ }
  return null;
}
