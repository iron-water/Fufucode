import type { DevSiteContext } from "./protocol";

export function cssEscapeIdent(value: string): string {
  if (!value) return "";
  if (typeof CSS !== "undefined" && typeof CSS.escape === "function") {
    return CSS.escape(value);
  }
  return value.replace(/([^a-zA-Z0-9_-])/g, "\\$1");
}

export function cssQuoteAttr(value: string): string {
  return value.replace(/\\/g, "\\\\").replace(/"/g, '\\"');
}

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
  isUniqueTag?: boolean;
}

export function buildPlaywrightLocatorFromDescriptor(
  desc: ElementDescriptor,
  fallbackCss: string
): string {
  const tag = desc.tagName.toLowerCase();
  if (desc.testId) {
    return `getByTestId("${cssQuoteAttr(desc.testId)}")`;
  }
  if (desc.role && desc.accessibleName) {
    return `getByRole("${cssQuoteAttr(desc.role)}", { name: "${cssQuoteAttr(desc.accessibleName.slice(0, 64))}" })`;
  }
  if (desc.ariaLabel) {
    return `getByLabel("${cssQuoteAttr(desc.ariaLabel.slice(0, 64))}")`;
  }
  if (desc.placeholder && (tag === "input" || tag === "textarea")) {
    return `getByPlaceholder("${cssQuoteAttr(desc.placeholder.slice(0, 64))}")`;
  }
  if (desc.id && !/^\d/.test(desc.id) && !/[.:[\]/\s]/.test(desc.id)) {
    return `locator("#${cssEscapeIdent(desc.id)}")`;
  }
  return `locator("${cssQuoteAttr(fallbackCss)}")`;
}

export function buildStableCssSegment(desc: ElementDescriptor): string {
  const tag = desc.tagName.toLowerCase();
  if (desc.id && !/^\d/.test(desc.id) && !/^(radix|headlessui|mui|ant|el-id)-?\d/.test(desc.id)) {
    return `#${cssEscapeIdent(desc.id)}`;
  }
  if (desc.testId) {
    return `[data-testid="${cssQuoteAttr(desc.testId)}"]`;
  }
  if (desc.ariaLabel) {
    return `${tag}[aria-label="${cssQuoteAttr(desc.ariaLabel.slice(0, 60))}"]`;
  }
  if (desc.nameAttr && (tag === "input" || tag === "select" || tag === "textarea" || tag === "button")) {
    return `${tag}[name="${cssQuoteAttr(desc.nameAttr)}"]`;
  }
  const cleanClasses = (desc.classes ?? [])
    .filter((c) => c && c.length < 40 && !/^(css|sc|jsx|tw|_|svelte|chakra)-?[a-f0-9]{4,}$/i.test(c))
    .slice(0, 2);
  let sel = tag;
  if (cleanClasses.length > 0) {
    sel += cleanClasses.map((c) => `.${cssEscapeIdent(c)}`).join("");
  }
  if (desc.nthOfType && desc.nthOfType > 1) {
    sel += `:nth-of-type(${desc.nthOfType})`;
  }
  return sel;
}

export function detectDevSiteContext(rawUrl: string | undefined): DevSiteContext | null {
  if (!rawUrl) return null;
  let parsed: URL;
  try {
    parsed = new URL(rawUrl);
  } catch {
    return null;
  }

  const host = parsed.hostname.toLowerCase();
  const segments = parsed.pathname.split("/").filter(Boolean);

  // GitHub
  if (host === "github.com" || host.endsWith(".github.com")) {
    if (segments.length < 2) return null;
    const [owner, repo, section, id1, section2, id2] = segments;
    if (section === "pull" && id1) {
      return {
        provider: "github",
        kind: "pr",
        owner,
        repo,
        number: id1,
        label: `PR #${id1} · ${owner}/${repo}`,
        url: rawUrl
      };
    }
    if (section === "issues" && id1) {
      return {
        provider: "github",
        kind: "issue",
        owner,
        repo,
        number: id1,
        label: `Issue #${id1} · ${owner}/${repo}`,
        url: rawUrl
      };
    }
    if (section === "actions" && id1 === "runs" && section2) {
      return {
        provider: "github",
        kind: "actions",
        owner,
        repo,
        runId: section2,
        jobId: segments[5] === "job" ? segments[6] : id2 === "job" ? segments[6] : undefined,
        label: `Actions Run #${section2} · ${owner}/${repo}`,
        url: rawUrl
      };
    }
    if (section === "commit" && id1) {
      return {
        provider: "github",
        kind: "commit",
        owner,
        repo,
        number: id1.slice(0, 8),
        label: `Commit ${id1.slice(0, 7)} · ${owner}/${repo}`,
        url: rawUrl
      };
    }
    return null;
  }

  // GitLab (gitlab.com or self-hosted with /-/merge_requests|issues|pipelines|jobs)
  const dashIdx = segments.indexOf("-");
  if (dashIdx >= 2) {
    const owner = segments.slice(0, dashIdx - 1).join("/");
    const repo = segments[dashIdx - 1];
    const sub = segments[dashIdx + 1];
    const item = segments[dashIdx + 2];
    if (sub === "merge_requests" && item) {
      return {
        provider: "gitlab",
        kind: "mr",
        owner,
        repo,
        number: item,
        label: `MR !${item} · ${owner}/${repo}`,
        url: rawUrl
      };
    }
    if (sub === "issues" && item) {
      return {
        provider: "gitlab",
        kind: "issue",
        owner,
        repo,
        number: item,
        label: `Issue #${item} · ${owner}/${repo}`,
        url: rawUrl
      };
    }
    if ((sub === "pipelines" || sub === "jobs") && item) {
      return {
        provider: "gitlab",
        kind: "pipeline",
        owner,
        repo,
        runId: item,
        label: `GitLab ${sub === "jobs" ? "Job" : "Pipeline"} #${item}`,
        url: rawUrl
      };
    }
  }
  return null;
}
