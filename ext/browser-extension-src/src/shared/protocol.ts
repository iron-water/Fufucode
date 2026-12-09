export type HostKind = "app" | "fui" | "cli" | "native" | "remote";

export interface RelayHostEndpoint {
  id: string;
  hostType: HostKind;
  pid?: number;
  hostId?: string;
  label: string;
  projectPath?: string;
  projectName?: string;
  sessionId?: string | null;
  sessionTitle?: string | null;
  url: string;
  token: string;
  capabilities: string[];
  startedAtUtc?: string;
  isDefaultNative?: boolean;
}

export interface RemoteHostProfile {
  id: string;
  label: string;
  url: string;
  token: string;
  deviceId?: string;
  createdAtUtc: string;
  lastError?: string;
}

export type TabAttachMode = "follow" | "pin" | "add" | "none";

export interface TabBrief {
  tabId: number;
  title: string;
  url: string;
  favIconUrl?: string;
  active?: boolean;
  windowId?: number;
  pinned?: boolean;
  discarded?: boolean;
  groupId?: number;
  status?: string;
  openerTabId?: number;
  inChatKey?: string | null;
}

export interface ExtensionUiRequestDto {
  id: string;
  method: "confirm" | "select" | "input" | "editor";
  title?: string;
  message?: string;
  toolName?: string;
  arguments?: string;
  directory?: string;
  shell?: string;
  command?: string;
  allowSession?: boolean;
  securityRequired?: boolean;
  options?: string[];
  placeholder?: string;
  prefill?: string;
  receivedAtUtc?: string;
  timeoutSec?: number;
}

export interface TranscriptBlockDto {
  kind: string;
  text?: string;
  toolName?: string;
  toolCallId?: string;
  arguments?: string;
  output?: string;
  isError?: boolean;
  mimeType?: string;
  data?: string;
}

export interface TranscriptEntryDto {
  id: string;
  parentId?: string | null;
  role: string;
  timestampUtc: string;
  blocks: TranscriptBlockDto[];
}

export interface SessionSnapshotDto {
  session: {
    id: string;
    projectId: string;
    projectPath: string;
    projectName: string;
    name?: string | null;
    backend: string;
    activity: string;
    model?: string | null;
    thinking: string;
    executionMode: string;
  };
  pendingUi: ExtensionUiRequestDto[];
  queuedTexts: string[];
  entries: TranscriptEntryDto[];
  hasMoreEntries: boolean;
}

export interface WorkspaceProjectDto {
  id: string;
  path: string;
  name: string;
  sectionId?: string | null;
  sectionName?: string | null;
  archived?: boolean;
  sessions: {
    id: string;
    projectId: string;
    name: string;
    backend: string;
    backendName: string;
    lastOpenedUtc: string;
    archived: boolean;
    pinned: boolean;
    established: boolean;
    activity: string;
    isActiveHostSession?: boolean;
    pendingApprovals: number;
    parentSessionId?: string | null;
    forkEntryId?: string | null;
  }[];
}

export interface WorkspaceTreeDto {
  activeSessionId?: string | null;
  activeProjectPath?: string | null;
  sections: { id: string; name: string }[];
  projects: WorkspaceProjectDto[];
}

export interface InspectProResult {
  selector: string;
  playwrightSelector: string;
  xpath: string;
  tagName: string;
  id: string;
  classes: string[];
  text: string;
  rect: { x: number; y: number; width: number; height: number; dpr: number };
  computedStyle: Record<string, string>;
  boxModel: {
    margin: [number, number, number, number];
    border: [number, number, number, number];
    padding: [number, number, number, number];
    content: { width: number; height: number };
  };
  flexGrid?: {
    display: string;
    flexDirection?: string;
    justifyContent?: string;
    alignItems?: string;
    gap?: string;
    gridTemplateColumns?: string;
    gridTemplateRows?: string;
  };
  aria: {
    role: string | null;
    name: string;
    disabled: boolean;
    expanded?: string | null;
    checked?: string | null;
  };
  framework: {
    kind: "react" | "vue" | "unknown";
    componentName?: string;
    componentChain: string[];
    sourceFile?: string;
    lineNumber?: number;
  };
  outerHtmlSnippet: string;
  screenshotDataUrl?: string;
  screenshotMimeType?: string;
}

export interface DiagnosticConsoleError {
  level: string;
  text: string;
  url?: string;
  line?: number;
  stack?: string;
  timestamp: string;
}

export interface DiagnosticNetworkFailure {
  method: string;
  url: string;
  status: number;
  statusText?: string;
  mimeType?: string;
  requestHeaders?: Record<string, string>;
  responseBodySnippet?: string;
  timestamp: string;
}

export interface ScheduleConfig {
  id: string;
  enabled: boolean;
  mode: "once" | "daily" | "weekly" | "monthly" | "yearly";
  time: string; // HH:mm
  dayOfWeek?: number; // 0..6
  dayOfMonth?: number; // 1..31
  month?: number; // 1..12
  runAtMs?: number;
  nextRunMs?: number;
  lastRunMs?: number;
  lastError?: string;
}

export interface RecordedStep {
  kind: "click" | "input" | "change" | "submit" | "key" | "navigate";
  timestamp: number;
  url: string;
  selector?: string;
  role?: string | null;
  name?: string;
  value?: string;
  key?: string;
  tagName?: string;
}

export interface ShortcutWorkflow {
  id: string;
  slash: string;
  title: string;
  domain: string;
  urlPattern?: string;
  prompt: string;
  /** 可选，保存时绑定的宿主/项目/会话目标，供 Chrome Alarms 唤醒恢复。 */
  hostId?: string;
  projectPath?: string;
  sessionId?: string;
  steps?: RecordedStep[];
  narration?: string;
  schedule?: ScheduleConfig;
  createdAtMs: number;
  updatedAtMs: number;
}

export interface PendingConfirmationRequest {
  confirmId: string;
  tabId: number;
  url: string;
  domain: string;
  action: string;
  reason: string;
  summary: string;
  createdAtMs: number;
}

export interface GitChangeFileDto {
  path: string;
  oldPath?: string | null;
  kind: string;
  indexStatus?: string;
  worktreeStatus?: string;
  exists: boolean;
  isBinary: boolean;
  addedLines: number;
  removedLines: number;
}

export interface GitDiffHunkDto {
  header: string;
  oldStart: number;
  oldLines: number;
  newStart: number;
  newLines: number;
  lines: { kind: string; text: string }[];
}

export interface DevSiteContext {
  provider: "github" | "gitlab";
  kind: "pr" | "mr" | "issue" | "actions" | "pipeline" | "commit" | "repo";
  owner: string;
  repo: string;
  number?: string;
  runId?: string;
  jobId?: string;
  label: string;
  url: string;
}
