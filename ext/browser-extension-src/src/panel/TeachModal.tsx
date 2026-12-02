import React, { useMemo, useRef, useState } from "react";
import { Mic, MicOff, Play, Square, Trash2, X } from "lucide-react";
import { computeNextRunMs, formatScheduleSummary } from "../shared/schedules";
import type { RecordedStep, ScheduleConfig, ShortcutWorkflow } from "../shared/protocol";

interface TeachModalProps {
  open: boolean;
  recording: boolean;
  steps: RecordedStep[];
  activeUrl: string;
  onStart: () => void;
  onStop: () => void;
  onClear: () => void;
  onSaveShortcut: (sc: Partial<ShortcutWorkflow>) => void;
  onClose: () => void;
}

export function TeachModal(props: TeachModalProps) {
  const { open, recording, steps, activeUrl, onStart, onStop, onClear, onSaveShortcut, onClose } = props;
  const [slash, setSlash] = useState("check-flow");
  const [title, setTitle] = useState("录制的网页工作流");
  const [narration, setNarration] = useState("");
  const [listening, setListening] = useState(false);
  const [schedEnabled, setSchedEnabled] = useState(false);
  const [schedMode, setSchedMode] = useState<ScheduleConfig["mode"]>("daily");
  const [schedTime, setSchedTime] = useState("09:00");
  const [schedDow, setSchedDow] = useState(1);
  const [schedDom, setSchedDom] = useState(1);
  const [schedMonth, setSchedMonth] = useState(1);

  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  const recRef = useRef<any>(null);

  const previewSchedule: ScheduleConfig | undefined = useMemo(() => {
    if (!schedEnabled) return undefined;
    const base: ScheduleConfig = {
      id: "preview",
      enabled: true,
      mode: schedMode,
      time: schedTime,
      dayOfWeek: schedDow,
      dayOfMonth: schedDom,
      month: schedMonth
    };
    base.nextRunMs = computeNextRunMs(base) ?? undefined;
    return base;
  }, [schedEnabled, schedMode, schedTime, schedDow, schedDom, schedMonth]);

  if (!open) return null;

  const toggleVoice = () => {
    if (listening && recRef.current) {
      recRef.current.stop();
      setListening(false);
      return;
    }
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const SR = (window as any).SpeechRecognition || (window as any).webkitSpeechRecognition;
    if (!SR) {
      setNarration((prev) => (prev ? prev + "\n" : "") + "[当前浏览器未开启 Web Speech 识别，请直接文字补充]");
      return;
    }
    const rec = new SR();
    rec.lang = "zh-CN";
    rec.continuous = true;
    rec.interimResults = false;
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    rec.onresult = (e: any) => {
      const chunks: string[] = [];
      for (let i = e.resultIndex; i < e.results.length; i++) {
        if (e.results[i].isFinal) chunks.push(e.results[i][0].transcript);
      }
      if (chunks.length) setNarration((p) => (p ? p + " " : "") + chunks.join(" "));
    };
    rec.onend = () => setListening(false);
    rec.onerror = () => setListening(false);
    recRef.current = rec;
    setListening(true);
    rec.start();
  };

  let domain = "*";
  try {
    domain = new URL(activeUrl).hostname;
  } catch {
    domain = "*";
  }

  return (
    <div className="modal-mask">
      <div className="modal-card">
        <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
          <strong style={{ fontSize: 14 }}>Teach 动作录制 + 定时快捷指令</strong>
          <button className="btn-ghost" onClick={onClose}>
            <X size={14} />
          </button>
        </div>

        <div className="chip-row">
          {!recording ? (
            <button className="btn-primary" onClick={onStart}>
              <Play size={12} />
              <span>开始录制当前标签页</span>
            </button>
          ) : (
            <button className="btn-danger" onClick={onStop}>
              <Square size={12} />
              <span>停止录制</span>
            </button>
          )}
          <button className="btn-ghost" onClick={onClear} disabled={steps.length === 0}>
            <Trash2 size={12} />
            <span>清空步骤 ({steps.length})</span>
          </button>
          <button className={`btn-ghost ${listening ? "active" : ""}`} onClick={toggleVoice}>
            {listening ? <MicOff size={12} /> : <Mic size={12} />}
            <span>{listening ? "停止语音旁白" : "语音旁白"}</span>
          </button>
        </div>

        <div style={{ display: "grid", gridTemplateColumns: "1fr 1fr", gap: 8 }}>
          <input className="input" placeholder="slash 命令（如 check-pr）" value={slash} onChange={(e) => setSlash(e.target.value)} />
          <input className="input" placeholder="快捷指令标题" value={title} onChange={(e) => setTitle(e.target.value)} />
        </div>

        <textarea
          className="textarea"
          rows={3}
          placeholder="可选语音/文字旁白，将与录制动作一起合成可执行工作流提示词…"
          value={narration}
          onChange={(e) => setNarration(e.target.value)}
        />

        {steps.length > 0 && (
          <div className="card-box" style={{ maxHeight: 140, overflowY: "auto", fontSize: 11.5 }}>
            {steps.map((s, i) => (
              <div key={i} style={{ padding: "2px 0", borderBottom: "1px solid var(--border)" }}>
                <strong>{i + 1}. {s.kind}</strong> · {s.name || s.selector}
                {s.value ? ` = ${s.value}` : ""}
              </div>
            ))}
          </div>
        )}

        <div className="card-box" style={{ display: "flex", flexDirection: "column", gap: 8 }}>
          <label style={{ display: "flex", alignItems: "center", gap: 8, cursor: "pointer" }}>
            <input type="checkbox" checked={schedEnabled} onChange={(e) => setSchedEnabled(e.target.checked)} />
            <span style={{ fontWeight: 600 }}>开启 Chrome Alarms 定时巡检</span>
          </label>
          {schedEnabled && (
            <div className="chip-row">
              <select
                className="select"
                value={schedMode}
                onChange={(e) => setSchedMode(e.target.value as ScheduleConfig["mode"])}
              >
                <option value="once">单次</option>
                <option value="daily">每天</option>
                <option value="weekly">每周</option>
                <option value="monthly">每月</option>
                <option value="yearly">每年</option>
              </select>
              <input className="input" type="time" value={schedTime} onChange={(e) => setSchedTime(e.target.value)} />
              {schedMode === "weekly" && (
                <select className="select" value={schedDow} onChange={(e) => setSchedDow(Number(e.target.value))}>
                  {["周日", "周一", "周二", "周三", "周四", "周五", "周六"].map((n, idx) => (
                    <option key={idx} value={idx}>{n}</option>
                  ))}
                </select>
              )}
              {(schedMode === "monthly" || schedMode === "yearly") && (
                <input
                  className="input"
                  type="number"
                  min={1}
                  max={31}
                  style={{ width: 65 }}
                  value={schedDom}
                  onChange={(e) => setSchedDom(Number(e.target.value))}
                />
              )}
              {schedMode === "yearly" && (
                <input
                  className="input"
                  type="number"
                  min={1}
                  max={12}
                  style={{ width: 65 }}
                  value={schedMonth}
                  onChange={(e) => setSchedMonth(Number(e.target.value))}
                />
              )}
              {previewSchedule && (
                <span style={{ fontSize: 11.5, color: "var(--muted)" }}>{formatScheduleSummary(previewSchedule)}</span>
              )}
            </div>
          )}
        </div>

        <div style={{ display: "flex", justifyContent: "flex-end", gap: 8 }}>
          <button className="btn-ghost" onClick={onClose}>关闭</button>
          <button
            className="btn-primary"
            disabled={!slash.trim() || (steps.length === 0 && !narration.trim())}
            onClick={() => {
              onSaveShortcut({
                slash: slash.trim().replace(/^\/+/, ""),
                title: title.trim() || slash.trim(),
                domain,
                steps,
                narration: narration.trim(),
                schedule: previewSchedule
              });
              onClose();
            }}
          >
            保存为 /{slash.trim().replace(/^\/+/, "")}
          </button>
        </div>
      </div>
    </div>
  );
}
