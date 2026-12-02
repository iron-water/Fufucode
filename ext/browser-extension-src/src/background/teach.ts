import { STORAGE_KEYS } from "../shared/constants";
import type { RecordedStep, ShortcutWorkflow } from "../shared/protocol";
import { ensureScriptInjected } from "./overlay-host";

let recording = false;
let recordingTabId: number | null = null;
let recordedSteps: RecordedStep[] = [];
let onTeachUpdate: (() => void) | null = null;

export function setTeachListener(cb: () => void): void {
  onTeachUpdate = cb;
}

export function getTeachState() {
  return {
    recording,
    recordingTabId,
    steps: [...recordedSteps]
  };
}

export async function startTeachRecording(tabId: number): Promise<void> {
  recordedSteps = [];
  recordingTabId = tabId;
  recording = true;
  await ensureScriptInjected(tabId, ["content/recorder.js"]);
  await chrome.tabs.sendMessage(tabId, { t: "recorder:start" });
  onTeachUpdate?.();
}

export async function stopTeachRecording(): Promise<RecordedStep[]> {
  recording = false;
  if (recordingTabId !== null) {
    await chrome.tabs.sendMessage(recordingTabId, { t: "recorder:stop" }).catch(() => {});
  }
  recordingTabId = null;
  onTeachUpdate?.();
  return [...recordedSteps];
}

export function clearTeachRecording(): void {
  recordedSteps = [];
  onTeachUpdate?.();
}

export function appendRecordedStep(step: RecordedStep): void {
  if (!recording) return;
  recordedSteps.push(step);
  if (recordedSteps.length > 200) recordedSteps.shift();
  onTeachUpdate?.();
}

export function synthesizeShortcutPrompt(steps: RecordedStep[], narration: string): string {
  const lines: string[] = [];
  if (narration.trim()) {
    lines.push("任务说明（用户语音/文字旁白）：", narration.trim(), "");
  }
  lines.push("请严格按以下录制操作步骤在浏览器中复现并完成验证：");
  steps.forEach((s, idx) => {
    const label = s.name ? `"${s.name}"` : "";
    const target = s.selector ? `\`${s.selector}\`` : "";
    if (s.kind === "click") lines.push(`${idx + 1}. 点击 ${s.role || s.tagName || "元素"} ${label} (${target})`);
    else if (s.kind === "input") lines.push(`${idx + 1}. 在 ${label || target} 输入 \`${s.value ?? ""}\``);
    else if (s.kind === "change") lines.push(`${idx + 1}. 将 ${label || target} 更改为 \`${s.value ?? ""}\``);
    else if (s.kind === "submit") lines.push(`${idx + 1}. 提交表单 (${target || s.url})`);
    else if (s.kind === "key") lines.push(`${idx + 1}. 按键 \`${s.key}\` (${target})`);
    else lines.push(`${idx + 1}. 打开 ${s.url}`);
  });
  return lines.join("\n");
}

export async function listShortcuts(): Promise<ShortcutWorkflow[]> {
  const data = await chrome.storage.local.get(STORAGE_KEYS.shortcuts);
  return Array.isArray(data[STORAGE_KEYS.shortcuts])
    ? (data[STORAGE_KEYS.shortcuts] as ShortcutWorkflow[])
    : [];
}

export async function saveShortcut(workflow: ShortcutWorkflow): Promise<ShortcutWorkflow[]> {
  const list = await listShortcuts();
  const next = [workflow, ...list.filter((w) => w.id !== workflow.id)];
  await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: next });
  return next;
}

export async function deleteShortcut(id: string): Promise<ShortcutWorkflow[]> {
  const list = await listShortcuts();
  const next = list.filter((w) => w.id !== id);
  await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: next });
  return next;
}
