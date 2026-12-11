import { STORAGE_KEYS } from "../shared/constants";
import { computeNextRunMs } from "../shared/schedules";
import { redactUrl } from "../shared/redaction";
import type { RecordedStep, ShortcutWorkflow } from "../shared/protocol";
import { ensureScriptInjected, isRestrictedTabUrl, notifyUser } from "./tab-groups";

const ALARM_PREFIX = "fufucode:sched:";
const TEACH_STATE_KEY = "fufucode.teachState.v1";
let recording = false, recTabId: number | null = null, steps: RecordedStep[] = [];
let onTeachUpdate: (() => void) | null = null;
let teachHydrate: Promise<void> | null = null;

export function ensureTeachHydrated(): Promise<void> {
  if (teachHydrate) return teachHydrate;
  teachHydrate = (async () => {
    try {
      const s = (await chrome.storage.session.get(TEACH_STATE_KEY))[TEACH_STATE_KEY] as {
        recording?: boolean; recordingTabId?: number | null; steps?: RecordedStep[];
      } | undefined;
      if (s) {
        recording = Boolean(s.recording);
        recTabId = typeof s.recordingTabId === "number" ? s.recordingTabId : null;
        steps = Array.isArray(s.steps) ? s.steps : [];
      }
    } catch { /* ignore */ }
  })();
  return teachHydrate;
}

function persistTeachState() {
  void chrome.storage.session.set({
    [TEACH_STATE_KEY]: { recording, recordingTabId: recTabId, steps }
  }).catch(() => {});
}

export const setTeachListener = (cb: () => void) => { onTeachUpdate = cb; };
export const getTeachState = () => ({ recording, recordingTabId: recTabId, steps: [...steps] });

export async function startTeachRecording(tabId: number) {
  await ensureTeachHydrated();
  steps = []; recTabId = tabId; recording = true;
  persistTeachState();
  await ensureScriptInjected(tabId, ["content/recorder.js"]);
  await chrome.tabs.sendMessage(tabId, { t: "recorder:start" });
  onTeachUpdate?.();
}

export async function stopTeachRecording() {
  await ensureTeachHydrated();
  recording = false;
  if (recTabId !== null) await chrome.tabs.sendMessage(recTabId, { t: "recorder:stop" }).catch(() => {});
  recTabId = null;
  persistTeachState();
  onTeachUpdate?.();
  return [...steps];
}

export const clearTeachRecording = async () => {
  await ensureTeachHydrated();
  steps = [];
  persistTeachState();
  onTeachUpdate?.();
};

export const appendRecordedStep = async (s: RecordedStep) => {
  await ensureTeachHydrated();
  if (!recording) return;
  steps.push(s);
  if (steps.length > 200) steps.shift();
  persistTeachState();
  onTeachUpdate?.();
};

chrome.tabs.onUpdated.addListener((tabId, changeInfo, tab) => {
  void (async () => {
    await ensureTeachHydrated();
    if (!recording || recTabId !== tabId || changeInfo.status !== "complete" || !tab.url || isRestrictedTabUrl(tab.url)) return;
    const clean = redactUrl(tab.url);
    const prev = steps[steps.length - 1];
    if (!prev || prev.kind !== "navigate" || prev.url !== clean) {
      steps.push({ kind: "navigate", timestamp: Date.now(), url: clean });
      if (steps.length > 200) steps.shift();
      persistTeachState();
      onTeachUpdate?.();
    }
    await ensureScriptInjected(tabId, ["content/recorder.js"]).catch(() => {});
    await chrome.tabs.sendMessage(tabId, { t: "recorder:start" }).catch(() => {});
  })();
});

chrome.tabs.onRemoved.addListener((tabId) => {
  void (async () => {
    await ensureTeachHydrated();
    if (recording && recTabId === tabId) {
      recording = false; recTabId = null;
      persistTeachState();
      onTeachUpdate?.();
    }
  })();
});

export const synthesizeShortcutPrompt = (arr: RecordedStep[], narration: string) =>
  [
    ...(narration.trim() ? ["任务说明：", narration.trim(), ""] : []),
    "请按录制步骤在浏览器中复现并验证：",
    ...arr.map((s, i) => `${i + 1}. ${s.kind} ${s.name ? `"${s.name}" ` : ""}${s.selector ? `(\`${s.selector}\`)` : s.url}${s.value ? ` = \`${s.value}\`` : ""}`)
  ].join("\n");

export const listShortcuts = async (): Promise<ShortcutWorkflow[]> =>
  ((await chrome.storage.local.get(STORAGE_KEYS.shortcuts))[STORAGE_KEYS.shortcuts] as ShortcutWorkflow[]) ?? [];

export async function saveShortcut(wf: ShortcutWorkflow) {
  const next = [wf, ...(await listShortcuts()).filter((w) => w.id !== wf.id)];
  await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: next });
  await syncAllShortcutAlarms();
  return next;
}

export async function deleteShortcut(id: string) {
  const next = (await listShortcuts()).filter((w) => w.id !== id);
  await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: next });
  await syncAllShortcutAlarms();
  return next;
}

export async function syncAllShortcutAlarms() {
  const list = await listShortcuts(), keep = new Set<string>();
  for (const sc of list) {
    if (!sc.schedule?.enabled) continue;
    const next = computeNextRunMs(sc.schedule);
    if (!next) continue;
    const name = `${ALARM_PREFIX}${sc.id}`;
    keep.add(name); sc.schedule.nextRunMs = next;
    await chrome.alarms.create(name, { when: next });
  }
  await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: list });
  for (const al of await chrome.alarms.getAll()) {
    if (al.name.startsWith(ALARM_PREFIX) && !keep.has(al.name)) await chrome.alarms.clear(al.name);
  }
}

export function initScheduleListener(onRun: (wf: ShortcutWorkflow) => Promise<void>) {
  chrome.alarms.onAlarm.addListener(async (alarm) => {
    if (!alarm.name.startsWith(ALARM_PREFIX)) return;
    const sc = (await listShortcuts()).find((w) => `${ALARM_PREFIX}${w.id}` === alarm.name);
    if (!sc?.schedule?.enabled) return;
    let ok = false;
    try {
      await notifyUser("FuFuCode 定时任务触发", `/${sc.slash} · ${sc.title}`, 1);
      await onRun(sc);
      sc.schedule.lastRunMs = Date.now();
      sc.schedule.lastError = undefined;
      ok = true;
    } catch (e) {
      sc.schedule.lastError = e instanceof Error ? e.message : String(e);
      await notifyUser("定时任务失败", sc.schedule.lastError, 2);
    }
    if (ok && sc.schedule.mode === "once") sc.schedule.enabled = false;
    await saveShortcut(sc);
  });
}
