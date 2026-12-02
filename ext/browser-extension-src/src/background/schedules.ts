import { computeNextRunMs } from "../shared/schedules";
import type { ShortcutWorkflow } from "../shared/protocol";
import { listShortcuts, saveShortcut } from "./teach";
import { notifyUser } from "./notifications";

const ALARM_PREFIX = "fufucode:sched:";

export async function syncAllShortcutAlarms(): Promise<void> {
  const shortcuts = await listShortcuts();
  const existing = await chrome.alarms.getAll();
  const keep = new Set<string>();

  for (const sc of shortcuts) {
    if (!sc.schedule?.enabled) continue;
    const alarmName = `${ALARM_PREFIX}${sc.id}`;
    const nextMs = computeNextRunMs(sc.schedule, Date.now());
    if (!nextMs) continue;
    keep.add(alarmName);
    sc.schedule.nextRunMs = nextMs;
    await saveShortcut(sc);
    await chrome.alarms.create(alarmName, { when: nextMs });
  }

  for (const al of existing) {
    if (al.name.startsWith(ALARM_PREFIX) && !keep.has(al.name)) {
      await chrome.alarms.clear(al.name);
    }
  }
}

export function initScheduleListener(
  onTriggerShortcut: (workflow: ShortcutWorkflow) => Promise<void>
): void {
  chrome.alarms.onAlarm.addListener(async (alarm) => {
    if (!alarm.name.startsWith(ALARM_PREFIX)) return;
    const id = alarm.name.slice(ALARM_PREFIX.length);
    const list = await listShortcuts();
    const sc = list.find((w) => w.id === id);
    if (!sc?.schedule?.enabled) return;

    try {
      await notifyUser("Fufucode 定时任务触发", `正在执行 /${sc.slash} · ${sc.title}`, 1);
      await onTriggerShortcut(sc);
      sc.schedule.lastRunMs = Date.now();
      sc.schedule.lastError = undefined;
    } catch (err) {
      sc.schedule.lastError = err instanceof Error ? err.message : String(err);
      await notifyUser("Fufucode 定时任务失败", sc.schedule.lastError, 2);
    }

    if (sc.schedule.mode === "once") {
      sc.schedule.enabled = false;
      sc.schedule.nextRunMs = undefined;
    } else {
      sc.schedule.nextRunMs = computeNextRunMs(sc.schedule, Date.now() + 1000) ?? undefined;
    }
    await saveShortcut(sc);
    await syncAllShortcutAlarms();
  });
}
