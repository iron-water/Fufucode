import type { ScheduleConfig } from "./protocol";

function parseTime(hhmm: string): { hour: number; minute: number } {
  const m = /^(\d{1,2}):(\d{2})$/.exec(hhmm.trim());
  if (!m) return { hour: 9, minute: 0 };
  const hour = Math.min(23, Math.max(0, Number(m[1])));
  const minute = Math.min(59, Math.max(0, Number(m[2])));
  return { hour, minute };
}

function daysInMonth(year: number, monthIndex0: number): number {
  return new Date(year, monthIndex0 + 1, 0).getDate();
}

export function computeNextRunMs(schedule: ScheduleConfig, nowMs = Date.now()): number | null {
  if (!schedule.enabled) return null;

  if (schedule.mode === "once") {
    if (schedule.runAtMs && schedule.runAtMs > nowMs) return schedule.runAtMs;
    const { hour, minute } = parseTime(schedule.time);
    const candidate = new Date(nowMs);
    candidate.setHours(hour, minute, 0, 0);
    if (candidate.getTime() <= nowMs) candidate.setDate(candidate.getDate() + 1);
    return candidate.getTime();
  }

  const { hour, minute } = parseTime(schedule.time);

  if (schedule.mode === "daily") {
    const candidate = new Date(nowMs);
    candidate.setHours(hour, minute, 0, 0);
    if (candidate.getTime() <= nowMs) candidate.setDate(candidate.getDate() + 1);
    return candidate.getTime();
  }

  if (schedule.mode === "weekly") {
    const targetDow = Math.min(6, Math.max(0, schedule.dayOfWeek ?? new Date(nowMs).getDay()));
    const candidate = new Date(nowMs);
    candidate.setHours(hour, minute, 0, 0);
    let diff = (targetDow - candidate.getDay() + 7) % 7;
    if (diff === 0 && candidate.getTime() <= nowMs) diff = 7;
    candidate.setDate(candidate.getDate() + diff);
    return candidate.getTime();
  }

  if (schedule.mode === "monthly") {
    const desiredDay = Math.min(31, Math.max(1, schedule.dayOfMonth ?? 1));
    const cur = new Date(nowMs);
    for (let offset = 0; offset < 24; offset++) {
      const y = cur.getFullYear() + Math.floor((cur.getMonth() + offset) / 12);
      const m = (cur.getMonth() + offset) % 12;
      const clampedDay = Math.min(desiredDay, daysInMonth(y, m));
      const candidate = new Date(y, m, clampedDay, hour, minute, 0, 0);
      if (candidate.getTime() > nowMs) return candidate.getTime();
    }
    return null;
  }

  if (schedule.mode === "yearly") {
    const desiredMonth0 = Math.min(11, Math.max(0, (schedule.month ?? 1) - 1));
    const desiredDay = Math.min(31, Math.max(1, schedule.dayOfMonth ?? 1));
    const curYear = new Date(nowMs).getFullYear();
    for (let offset = 0; offset < 5; offset++) {
      const y = curYear + offset;
      const clampedDay = Math.min(desiredDay, daysInMonth(y, desiredMonth0));
      const candidate = new Date(y, desiredMonth0, clampedDay, hour, minute, 0, 0);
      if (candidate.getTime() > nowMs) return candidate.getTime();
    }
    return null;
  }

  return null;
}

export function formatScheduleSummary(schedule?: ScheduleConfig): string {
  if (!schedule?.enabled) return "未开启定时";
  switch (schedule.mode) {
    case "once":
      return schedule.nextRunMs
        ? `单次 · ${new Date(schedule.nextRunMs).toLocaleString()}`
        : `单次 · ${schedule.time}`;
    case "daily":
      return `每天 ${schedule.time}`;
    case "weekly": {
      const names = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];
      return `每${names[schedule.dayOfWeek ?? 1]} ${schedule.time}`;
    }
    case "monthly":
      return `每月 ${schedule.dayOfMonth ?? 1} 日 ${schedule.time}`;
    case "yearly":
      return `每年 ${schedule.month ?? 1} 月 ${schedule.dayOfMonth ?? 1} 日 ${schedule.time}`;
  }
}
