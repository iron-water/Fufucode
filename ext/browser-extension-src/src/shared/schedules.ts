import type { ScheduleConfig } from "./protocol";

const parseHm = (s: string): [number, number] => {
  const m = /^(\d{1,2}):(\d{2})$/.exec(s.trim());
  return m ? [Math.min(23, +m[1]), Math.min(59, +m[2])] : [9, 0];
};
const maxDay = (y: number, m0: number) => new Date(y, m0 + 1, 0).getDate();

export function computeNextRunMs(s: ScheduleConfig, nowMs = Date.now()): number | null {
  if (!s.enabled) return null;
  if (s.mode === "once" && s.runAtMs && s.runAtMs > nowMs) return s.runAtMs;
  const [h, m] = parseHm(s.time);
  const base = new Date(nowMs);
  base.setHours(h, m, 0, 0);

  if (s.mode === "once" || s.mode === "daily") {
    if (base.getTime() <= nowMs) base.setDate(base.getDate() + 1);
    return base.getTime();
  }
  if (s.mode === "weekly") {
    let diff = ((s.dayOfWeek ?? base.getDay()) - base.getDay() + 7) % 7;
    if (diff === 0 && base.getTime() <= nowMs) diff = 7;
    base.setDate(base.getDate() + diff);
    return base.getTime();
  }
  if (s.mode === "monthly") {
    const dom = Math.min(31, Math.max(1, s.dayOfMonth ?? 1));
    const cur = new Date(nowMs);
    for (let k = 0; k < 24; k++) {
      const y = cur.getFullYear() + Math.floor((cur.getMonth() + k) / 12);
      const mo = (cur.getMonth() + k) % 12;
      const c = new Date(y, mo, Math.min(dom, maxDay(y, mo)), h, m, 0, 0);
      if (c.getTime() > nowMs) return c.getTime();
    }
  }
  if (s.mode === "yearly") {
    const mo = Math.min(11, Math.max(0, (s.month ?? 1) - 1));
    const dom = Math.min(31, Math.max(1, s.dayOfMonth ?? 1));
    for (let y = new Date(nowMs).getFullYear(), end = y + 5; y < end; y++) {
      const c = new Date(y, mo, Math.min(dom, maxDay(y, mo)), h, m, 0, 0);
      if (c.getTime() > nowMs) return c.getTime();
    }
  }
  return null;
}

export function formatScheduleSummary(s?: ScheduleConfig): string {
  if (!s?.enabled) return "未开启定时";
  const w = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];
  return s.mode === "once" ? `单次 · ${s.nextRunMs ? new Date(s.nextRunMs).toLocaleString() : s.time}`
    : s.mode === "daily" ? `每天 ${s.time}`
    : s.mode === "weekly" ? `每${w[s.dayOfWeek ?? 1]} ${s.time}`
    : s.mode === "monthly" ? `每月 ${s.dayOfMonth ?? 1} 日 ${s.time}`
    : `每年 ${s.month ?? 1} 月 ${s.dayOfMonth ?? 1} 日 ${s.time}`;
}
