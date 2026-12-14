import { useCallback, useEffect, useState, type FormEvent } from 'react';
import {
  AlertTriangle,
  Check,
  Gauge,
  Pause,
  Pencil,
  Play,
  Send,
  ShieldAlert,
  Square,
  Trash2,
  Zap,
} from 'lucide-react';
import type { SkydiveSessionSnapshot, SkydiveSpeedTier } from '@shared/types';
import { useBridge } from '@/hooks/useBridge';

const EMPTY_SKYDIVE: SkydiveSessionSnapshot = {
  sessionId: null,
  goal: '',
  speedTier: 'normal',
  state: 'idle',
  narration: '',
  stepCount: 0,
  actionCount: 0,
  startedAt: 0,
  updatedAt: 0,
  pendingSteeringCount: 0,
  recentSteps: [],
  pendingSafety: null,
  lastError: null,
  pauseReason: null,
};

const SPEED_OPTIONS: Array<{ id: SkydiveSpeedTier; label: string; desc: string }> = [
  { id: 'careful', label: 'Careful', desc: 'Smooth visible cursor · 1–2 actions/step' },
  { id: 'normal', label: 'Normal', desc: 'Fast ease-out cursor · up to 4 actions/step' },
  { id: 'fastest', label: 'Fastest', desc: 'Instant pointer & typing · up to 6 actions/step' },
];

export function SkydivePanel(): React.JSX.Element {
  const bridge = useBridge();
  const [session, setSession] = useState<SkydiveSessionSnapshot>(EMPTY_SKYDIVE);
  const [goal, setGoal] = useState('');
  const [steerDraft, setSteerDraft] = useState('');
  const [speedTier, setSpeedTier] = useState<SkydiveSpeedTier>('normal');
  const [drawingInteractive, setDrawingInteractive] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (bridge.kind !== 'ready' || !bridge.bridge.skydive) return;
    let active = true;
    void bridge.bridge.skydive
      .status()
      .then((snap) => {
        if (!active) return;
        setSession(snap);
        setSpeedTier(snap.speedTier);
      })
      .catch(() => undefined);
    const unsub = bridge.bridge.skydive.onUpdate((snap) => {
      if (!active) return;
      setSession(snap);
      setSpeedTier(snap.speedTier);
    });
    return () => {
      active = false;
      unsub();
    };
  }, [bridge]);

  const isRunning =
    session.state === 'watching' ||
    session.state === 'planning' ||
    session.state === 'acting' ||
    session.state === 'paused_human' ||
    session.state === 'awaiting_safety';

  const handleStart = useCallback(
    async (event: FormEvent) => {
      event.preventDefault();
      if (bridge.kind !== 'ready' || !bridge.bridge.skydive) return;
      const clean = goal.trim();
      if (!clean) return;
      setBusy(true);
      setError(null);
      try {
        const snap = await bridge.bridge.skydive.start(clean, speedTier);
        setSession(snap);
      } catch (err) {
        setError(err instanceof Error ? err.message : 'Could not start Skydive.');
      } finally {
        setBusy(false);
      }
    },
    [bridge, goal, speedTier],
  );

  const handleSteer = useCallback(
    async (event: FormEvent) => {
      event.preventDefault();
      if (bridge.kind !== 'ready' || !bridge.bridge.skydive) return;
      const clean = steerDraft.trim();
      if (!clean) return;
      setSteerDraft('');
      setError(null);
      try {
        const snap = await bridge.bridge.skydive.steer(clean);
        setSession(snap);
      } catch (err) {
        setError(err instanceof Error ? err.message : 'Could not send steering instruction.');
      }
    },
    [bridge, steerDraft],
  );

  const handleSpeed = useCallback(
    async (tier: SkydiveSpeedTier) => {
      setSpeedTier(tier);
      if (bridge.kind !== 'ready' || !bridge.bridge.skydive) return;
      try {
        const snap = await bridge.bridge.skydive.setSpeed(tier);
        setSession(snap);
      } catch {
        // local preference still updated
      }
    },
    [bridge],
  );

  const toggleDrawing = useCallback(async () => {
    if (bridge.kind !== 'ready' || !bridge.bridge.drawing) return;
    const next = !drawingInteractive;
    try {
      await bridge.bridge.drawing.setInteractive(next);
      setDrawingInteractive(next);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Could not toggle screen drawing.');
    }
  }, [bridge, drawingInteractive]);

  const clearDrawing = useCallback(async () => {
    if (bridge.kind !== 'ready' || !bridge.bridge.drawing) return;
    try {
      await bridge.bridge.drawing.clear();
      setDrawingInteractive(false);
    } catch {
      // ignore
    }
  }, [bridge]);

  const statusColor =
    session.state === 'acting' || session.state === 'planning' || session.state === 'watching'
      ? 'bg-[var(--color-accent)]/20 text-[var(--color-accent)] border-[var(--color-accent)]/40'
      : session.state === 'paused_human' || session.state === 'awaiting_safety'
        ? 'bg-white/15 text-[var(--color-ink)] border-white/30'
        : session.state === 'error'
          ? 'bg-white/10 text-[var(--color-ink)] border-white/25'
          : 'bg-white/10 text-[var(--color-ink-muted)] border-white/15';

  return (
    <div className="flex h-full w-full flex-col overflow-y-auto px-6 py-5 text-[var(--color-ink)]">
      <div className="mx-auto flex w-full max-w-4xl flex-col gap-5">
        <div className="flex flex-wrap items-center justify-between gap-3 border-b border-white/10 pb-4">
          <div className="flex items-center gap-3">
            <div className="flex h-10 w-10 items-center justify-center rounded-xl bg-[var(--color-accent)]/20 text-[var(--color-accent)]">
              <Zap className="h-5 w-5" />
            </div>
            <div>
              <h1 className="text-lg font-semibold tracking-tight">Pixel Skydive</h1>
              <p className="text-xs text-[var(--color-ink-muted)]">
                High-speed live desktop control · On-screen annotations · Move mouse to take over · Press Esc × 2 to stop
              </p>
            </div>
          </div>
          <div className="flex items-center gap-2">
            <span className={`inline-flex items-center gap-1.5 rounded-full border px-3 py-1 text-xs font-medium ${statusColor}`}>
              <span className="h-2 w-2 rounded-full bg-current" />
              {session.state.replace('_', ' ')}
            </span>
            <button
              type="button"
              onClick={() => void toggleDrawing()}
              className="inline-flex items-center gap-1.5 rounded-lg border border-white/15 bg-white/5 px-3 py-1.5 text-xs font-medium hover:bg-white/10"
            >
              <Pencil className="h-3.5 w-3.5" />
              {drawingInteractive ? 'Exit Draw Mode' : 'Draw on Screen'}
            </button>
            <button
              type="button"
              onClick={() => void clearDrawing()}
              className="inline-flex items-center gap-1.5 rounded-lg border border-white/15 bg-white/5 px-2.5 py-1.5 text-xs hover:bg-white/10"
              title="Clear all screen drawings"
            >
              <Trash2 className="h-3.5 w-3.5" />
            </button>
          </div>
        </div>

        {error && (
          <div className="flex items-center gap-2 rounded-xl border border-white/25 bg-white/10 px-4 py-3 text-sm text-[var(--color-ink)]">
            <AlertTriangle className="h-4 w-4 shrink-0 text-[var(--color-accent)]" />
            <span>{error}</span>
          </div>
        )}

        {/* Speed Tier Selector */}
        <div className="grid grid-cols-1 gap-2.5 sm:grid-cols-3">
          {SPEED_OPTIONS.map((opt) => {
            const active = speedTier === opt.id;
            return (
              <button
                key={opt.id}
                type="button"
                onClick={() => void handleSpeed(opt.id)}
                className={`flex flex-col items-start gap-1 rounded-xl border px-3.5 py-2.5 text-left transition ${
                  active
                    ? 'border-[var(--color-accent)] bg-[var(--color-accent)]/15 text-[var(--color-ink)]'
                    : 'border-white/10 bg-white/[0.03] text-[var(--color-ink-muted)] hover:bg-white/[0.06]'
                }`}
              >
                <span className="flex items-center gap-1.5 text-xs font-semibold">
                  <Gauge className="h-3.5 w-3.5" />
                  {opt.label}
                </span>
                <span className="text-[11px] opacity-80">{opt.desc}</span>
              </button>
            );
          })}
        </div>

        {/* Launch / Active Controls */}
        <form onSubmit={(e) => void handleStart(e)} className="flex flex-col gap-2.5 rounded-xl border border-white/10 bg-white/[0.03] p-4">
          <label htmlFor="skydive-goal-input" className="text-xs font-medium text-[var(--color-ink-muted)]">
            What should Pixel do on your desktop?
          </label>
          <div className="flex gap-2">
            <input
              id="skydive-goal-input"
              type="text"
              value={goal}
              onChange={(e) => setGoal(e.target.value)}
              placeholder="e.g. Open Notepad, write a quick project checklist, or navigate to Settings..."
              className="flex-1 rounded-lg border border-white/15 bg-black/30 px-3.5 py-2 text-sm text-[var(--color-ink)] placeholder:text-white/35 focus:border-[var(--color-accent)] focus:outline-none"
            />
            <button
              type="submit"
              disabled={busy || !goal.trim()}
              className="inline-flex items-center gap-1.5 rounded-lg bg-[var(--color-accent)] px-4 py-2 text-sm font-medium text-white transition hover:opacity-95 disabled:opacity-45"
            >
              <Zap className="h-4 w-4" />
              {isRunning ? 'Restart' : 'Start Skydive'}
            </button>
          </div>
        </form>

        {/* Safety Confirmation Banner */}
        {session.state === 'awaiting_safety' && session.pendingSafety && (
          <div className="flex flex-col gap-3 rounded-xl border border-[var(--color-accent)]/60 bg-[var(--color-surface-raised)] p-4">
            <div className="flex items-start gap-2.5">
              <ShieldAlert className="mt-0.5 h-5 w-5 shrink-0 text-[var(--color-accent)]" />
              <div className="flex-1">
                <div className="text-sm font-semibold text-[var(--color-ink)]">Safety Brake — Confirmation Needed</div>
                <p className="mt-1 text-xs text-[var(--color-ink-muted)]">{session.pendingSafety.reason}</p>
                {session.pendingSafety.narration && (
                  <p className="mt-1 text-xs text-white/75">Planned step: {session.pendingSafety.narration}</p>
                )}
              </div>
            </div>
            <div className="flex items-center gap-2">
              <button
                type="button"
                onClick={() => bridge.kind === 'ready' && void bridge.bridge.skydive?.confirmSafety(true)}
                className="inline-flex items-center gap-1.5 rounded-lg bg-[var(--color-accent)] px-3.5 py-1.5 text-xs font-medium text-white hover:opacity-90"
              >
                <Check className="h-3.5 w-3.5" />
                Allow & Continue
              </button>
              <button
                type="button"
                onClick={() => bridge.kind === 'ready' && void bridge.bridge.skydive?.confirmSafety(false)}
                className="inline-flex items-center gap-1.5 rounded-lg border border-white/20 bg-white/5 px-3.5 py-1.5 text-xs font-medium hover:bg-white/10"
              >
                Decline & Pause
              </button>
            </div>
          </div>
        )}

        {/* Live Session Controls + Steering */}
        {isRunning && (
          <div className="flex flex-col gap-3 rounded-xl border border-white/10 bg-white/[0.03] p-4">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <div className="text-xs text-[var(--color-ink-muted)]">
                <strong className="text-[var(--color-ink)]">Live Narration:</strong>{' '}
                {session.narration || 'Watching desktop...'}
              </div>
              <div className="flex items-center gap-2">
                {session.state === 'paused_human' ? (
                  <button
                    type="button"
                    onClick={() => bridge.kind === 'ready' && void bridge.bridge.skydive?.resume()}
                    className="inline-flex items-center gap-1.5 rounded-lg bg-[var(--color-accent)] px-3 py-1.5 text-xs font-medium text-white hover:opacity-90"
                  >
                    <Play className="h-3.5 w-3.5" />
                    Resume
                  </button>
                ) : (
                  <button
                    type="button"
                    onClick={() => bridge.kind === 'ready' && void bridge.bridge.skydive?.pause()}
                    className="inline-flex items-center gap-1.5 rounded-lg border border-white/15 bg-white/5 px-3 py-1.5 text-xs font-medium hover:bg-white/10"
                  >
                    <Pause className="h-3.5 w-3.5" />
                    Pause
                  </button>
                )}
                <button
                  type="button"
                  onClick={() => bridge.kind === 'ready' && void bridge.bridge.skydive?.stop()}
                  className="inline-flex items-center gap-1.5 rounded-lg border border-white/25 bg-white/15 px-3 py-1.5 text-xs font-medium text-white hover:bg-white/20"
                >
                  <Square className="h-3.5 w-3.5" />
                  Stop (Esc × 2)
                </button>
              </div>
            </div>

            <form onSubmit={(e) => void handleSteer(e)} className="flex gap-2">
              <input
                type="text"
                value={steerDraft}
                onChange={(e) => setSteerDraft(e.target.value)}
                placeholder="Redirect Pixel mid-task (e.g. 'Actually click the second tab instead')..."
                className="flex-1 rounded-lg border border-white/15 bg-black/30 px-3 py-1.5 text-xs text-[var(--color-ink)] placeholder:text-white/35 focus:border-[var(--color-accent)] focus:outline-none"
              />
              <button
                type="submit"
                disabled={!steerDraft.trim()}
                className="inline-flex items-center gap-1 rounded-lg border border-white/15 bg-white/10 px-3 py-1.5 text-xs font-medium hover:bg-white/15 disabled:opacity-40"
              >
                <Send className="h-3.5 w-3.5" />
                Steer
              </button>
            </form>
          </div>
        )}

        {/* Telemetry & Live Step Timeline */}
        <div className="flex flex-col gap-2 rounded-xl border border-white/10 bg-white/[0.02] p-4">
          <div className="flex flex-wrap items-center justify-between gap-2 text-xs text-[var(--color-ink-muted)]">
            <span className="font-semibold text-[var(--color-ink)]">Live Execution Feed</span>
            <div className="flex items-center gap-3">
              <span>Steps: <strong>{session.stepCount}</strong></span>
              <span>Actions: <strong>{session.actionCount}</strong></span>
              {typeof session.lastCaptureMs === 'number' && (
                <span>Capture: <strong>{session.lastCaptureMs}ms</strong></span>
              )}
              {typeof session.lastPlanMs === 'number' && (
                <span>Plan: <strong>{session.lastPlanMs}ms</strong></span>
              )}
            </div>
          </div>
          {session.recentSteps.length === 0 ? (
            <div className="py-6 text-center text-xs text-[var(--color-ink-muted)]">
              No actions yet. Start a Skydive goal above or toggle <strong>Draw on Screen</strong> to annotate directly over your desktop.
            </div>
          ) : (
            <ul className="flex flex-col gap-1.5">
              {[...session.recentSteps].reverse().map((st, idx) => (
                <li
                  key={`${st.step}-${st.at}-${idx}`}
                  className="flex items-center justify-between gap-3 rounded-lg border border-white/5 bg-black/20 px-3 py-2 text-xs"
                >
                  <span className="truncate">
                    <span className="mr-2 font-mono text-[11px] text-[var(--color-accent)]">#{st.step}</span>
                    {st.summary}
                  </span>
                  <span className="shrink-0 text-[11px] text-[var(--color-ink-muted)]">
                    {st.actions} action{st.actions === 1 ? '' : 's'}
                  </span>
                </li>
              ))}
            </ul>
          )}
        </div>
      </div>
    </div>
  );
}
