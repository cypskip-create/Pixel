/**
 * Pixel Skydive Live Desktop Session Orchestrator (Electron Main Process).
 *
 * Bridges PixelNative.exe (fast GDI screen capture, SendInput batched mouse/keyboard/Unicode,
 * human mouse-override & global double-Escape detection), Python's SkydiveEngine (multi-provider
 * vision-action planning + real-time safety monitor), and Electron's capture-excluded transparent
 * screen-drawing overlay (`setContentProtection(true)`).
 */

import { screen } from 'electron';
import type { SkydiveSessionSnapshot, SkydiveSpeedTier } from '../../shared/types';
import type { NativeHelper } from '../services/nativeHelper';
import type { PythonAgentBridge } from '../services/pythonAgentBridge';

export interface SkydiveProviderPayload {
  provider: string;
  model: string;
  baseUrl?: string;
  apiKey?: string | null;
  fallbacks?: Array<{
    provider: string;
    model: string;
    baseUrl?: string;
    apiKey?: string | null;
  }>;
}

export interface SkydiveSessionDeps {
  bridge: PythonAgentBridge;
  nativeHelper: NativeHelper;
  getProviderPayload: () => SkydiveProviderPayload;
  isEmergencyStopped: () => boolean;
  publishDrawing: (snapshot: import('../../shared/types').ScreenDrawingSceneSnapshot) => Promise<void>;
  clearDrawing: () => void;
  onUpdate: (snapshot: SkydiveSessionSnapshot) => void;
  onAudit?: (summary: string, detail?: string, outcome?: 'ok' | 'denied' | 'error' | 'cancelled') => void;
  maxStepsPerSession?: number;
}

const DEFAULT_MAX_STEPS = 40;
const HUMAN_MOUSE_DRIFT_PX = 38;
const WATCHDOG_INTERVAL_MS = 90;

export class SkydiveSessionController {
  private active = false;
  private loopRunning = false;
  private watchdogTimer: ReturnType<typeof setInterval> | null = null;
  private lastKnownCursor: { x: number; y: number } | null = null;
  private agentDrivingMouse = false;
  private latestSnapshot: SkydiveSessionSnapshot = {
    sessionId: null,
    goal: '',
    speedTier: 'normal',
    state: 'idle',
    narration: '',
    stepCount: 0,
    actionCount: 0,
    startedAt: 0,
    updatedAt: Date.now(),
    pendingSteeringCount: 0,
    recentSteps: [],
    pendingSafety: null,
    lastError: null,
    pauseReason: null,
  };
  private safetyResolver: ((approved: boolean) => void) | null = null;
  private wakeResolver: (() => void) | null = null;

  constructor(private readonly deps: SkydiveSessionDeps) {}

  getSnapshot(): SkydiveSessionSnapshot {
    return this.latestSnapshot;
  }

  private emit(snapshot: SkydiveSessionSnapshot): SkydiveSessionSnapshot {
    this.latestSnapshot = snapshot;
    this.deps.onUpdate(snapshot);
    return snapshot;
  }

  private wakeLoop(): void {
    const fn = this.wakeResolver;
    this.wakeResolver = null;
    fn?.();
  }

  private sleepInterruptible(ms: number): Promise<void> {
    return new Promise((resolve) => {
      const timer = setTimeout(() => {
        if (this.wakeResolver === wake) this.wakeResolver = null;
        resolve();
      }, ms);
      const wake = () => {
        clearTimeout(timer);
        resolve();
      };
      this.wakeResolver = wake;
    });
  }

  async start(goal: string, speedTier: SkydiveSpeedTier = 'normal'): Promise<SkydiveSessionSnapshot> {
    if (this.deps.isEmergencyStopped()) {
      throw new Error('Emergency Stop is active. Clear it before starting Skydive.');
    }
    const cleanGoal = goal.trim();
    if (!cleanGoal) {
      throw new Error('Enter a goal or speak an instruction to start Skydive.');
    }

    // Reset any stale double-Escape trigger before starting.
    try {
      const cur = await this.deps.nativeHelper.call('get_cursor_pos', { resetEscape: true });
      this.lastKnownCursor = { x: cur.x, y: cur.y };
    } catch {
      this.lastKnownCursor = null;
    }

    const snap = await this.deps.bridge.skydiveStart(cleanGoal, speedTier);
    this.active = true;
    this.emit(snap);
    this.deps.onAudit?.('Skydive session started', `${speedTier} · ${cleanGoal.slice(0, 120)}`, 'ok');
    this.startWatchdog();
    if (!this.loopRunning) {
      void this.runLoop();
    } else {
      this.wakeLoop();
    }
    return snap;
  }

  async stop(reason = 'Stopped by user'): Promise<SkydiveSessionSnapshot> {
    this.active = false;
    this.stopWatchdog();
    if (this.safetyResolver) {
      const resolve = this.safetyResolver;
      this.safetyResolver = null;
      resolve(false);
    }
    this.wakeLoop();
    this.deps.clearDrawing();
    const snap = await this.deps.bridge.skydiveStop(reason).catch(() => ({
      ...this.latestSnapshot,
      state: 'stopped' as const,
      narration: reason,
      pauseReason: reason,
      pendingSafety: null,
      updatedAt: Date.now(),
    }));
    this.deps.onAudit?.('Skydive session stopped', reason, 'cancelled');
    return this.emit(snap);
  }

  async pause(reason = 'Paused — You have control'): Promise<SkydiveSessionSnapshot> {
    const snap = await this.deps.bridge.skydivePause(reason);
    this.wakeLoop();
    return this.emit(snap);
  }

  async resume(): Promise<SkydiveSessionSnapshot> {
    if (this.deps.isEmergencyStopped()) {
      throw new Error('Emergency Stop is active.');
    }
    try {
      const cur = await this.deps.nativeHelper.call('get_cursor_pos', { resetEscape: true });
      this.lastKnownCursor = { x: cur.x, y: cur.y };
    } catch {
      // ignore
    }
    const snap = await this.deps.bridge.skydiveResume();
    this.active = true;
    this.emit(snap);
    this.startWatchdog();
    if (!this.loopRunning) {
      void this.runLoop();
    } else {
      this.wakeLoop();
    }
    return snap;
  }

  async steer(instruction: string): Promise<SkydiveSessionSnapshot> {
    const clean = instruction.trim();
    if (!clean) return this.latestSnapshot;
    const snap = await this.deps.bridge.skydiveSteer(clean);
    this.emit(snap);
    this.deps.onAudit?.('Skydive steering', clean.slice(0, 120), 'ok');
    if (!this.active && snap.state === 'watching') {
      this.active = true;
      this.startWatchdog();
      if (!this.loopRunning) void this.runLoop();
    } else {
      this.wakeLoop();
    }
    return snap;
  }

  async setSpeed(speedTier: SkydiveSpeedTier): Promise<SkydiveSessionSnapshot> {
    const snap = await this.deps.bridge.skydiveSetSpeed(speedTier);
    return this.emit(snap);
  }

  async confirmSafety(approved: boolean): Promise<SkydiveSessionSnapshot> {
    const resolver = this.safetyResolver;
    this.safetyResolver = null;
    if (resolver) {
      resolver(approved);
    } else if (!approved) {
      return this.pause('Sensitive action declined by user.');
    }
    return this.latestSnapshot;
  }

  async status(): Promise<SkydiveSessionSnapshot> {
    try {
      const snap = await this.deps.bridge.skydiveStatus();
      this.latestSnapshot = {
        ...snap,
        lastPlanMs: this.latestSnapshot.lastPlanMs,
        lastCaptureMs: this.latestSnapshot.lastCaptureMs,
      };
      return this.latestSnapshot;
    } catch {
      return this.latestSnapshot;
    }
  }

  private startWatchdog(): void {
    if (this.watchdogTimer) return;
    this.watchdogTimer = setInterval(() => {
      if (!this.active) {
        this.stopWatchdog();
        return;
      }
      if (this.deps.isEmergencyStopped()) {
        void this.stop('Stopped by Emergency Stop');
        return;
      }
      void this.deps.nativeHelper
        .call('get_cursor_pos', { resetEscape: false })
        .then((pos) => {
          if (!this.active) return;
          if (pos.doubleEscapeTriggered) {
            void this.deps.nativeHelper.call('get_cursor_pos', { resetEscape: true }).catch(() => undefined);
            void this.stop('Stopped immediately via Double-Escape (Esc × 2)');
            return;
          }
          // Detect physical user mouse takeover whenever Pixel is NOT actively moving the cursor.
          if (
            !this.agentDrivingMouse &&
            this.lastKnownCursor &&
            (this.latestSnapshot.state === 'watching' || this.latestSnapshot.state === 'planning')
          ) {
            const dx = pos.x - this.lastKnownCursor.x;
            const dy = pos.y - this.lastKnownCursor.y;
            if (dx * dx + dy * dy > HUMAN_MOUSE_DRIFT_PX * HUMAN_MOUSE_DRIFT_PX) {
              this.lastKnownCursor = { x: pos.x, y: pos.y };
              void this.pause('Paused — You moved the mouse (you have control). Click Resume or steer Pixel.');
            }
          } else if (!this.agentDrivingMouse) {
            this.lastKnownCursor = { x: pos.x, y: pos.y };
          }
        })
        .catch(() => undefined);
    }, WATCHDOG_INTERVAL_MS);
    this.watchdogTimer.unref?.();
  }

  private stopWatchdog(): void {
    if (this.watchdogTimer) {
      clearInterval(this.watchdogTimer);
      this.watchdogTimer = null;
    }
  }

  private async runLoop(): Promise<void> {
    if (this.loopRunning) return;
    this.loopRunning = true;
    const maxSteps = this.deps.maxStepsPerSession ?? DEFAULT_MAX_STEPS;

    try {
      while (this.active && !this.deps.isEmergencyStopped()) {
        const curState = this.latestSnapshot.state;
        if (curState === 'paused_human' || curState === 'awaiting_safety') {
          await this.sleepInterruptible(300);
          continue;
        }
        if (curState === 'stopped' || curState === 'completed' || curState === 'error') {
          this.active = false;
          break;
        }
        if (this.latestSnapshot.stepCount >= maxSteps) {
          await this.pause(`Reached safety ceiling of ${maxSteps} steps. Click Resume to continue or Stop.`);
          continue;
        }

        // 1. Fast GDI screen capture (~25ms JPEG @ 1366x768)
        const primaryDisplay = screen.getPrimaryDisplay();
        const scale = primaryDisplay.scaleFactor || 1;
        const physX = Math.round(primaryDisplay.bounds.x * scale);
        const physY = Math.round(primaryDisplay.bounds.y * scale);
        const physW = Math.round(primaryDisplay.bounds.width * scale);
        const physH = Math.round(primaryDisplay.bounds.height * scale);

        const capStart = Date.now();
        let frame;
        try {
          frame = await this.deps.nativeHelper.call('capture_screen_fast', {
            x: physX,
            y: physY,
            width: physW,
            height: physH,
            maxWidth: 1366,
            maxHeight: 768,
            quality: 78,
            format: 'jpeg',
          });
        } catch (capErr) {
          await this.stop(`Screen capture failed: ${capErr instanceof Error ? capErr.message : String(capErr)}`);
          break;
        }
        const captureMs = Date.now() - capStart;
        if (!this.active || frame.doubleEscapeTriggered) {
          if (frame.doubleEscapeTriggered) await this.stop('Stopped via Double-Escape (Esc × 2)');
          break;
        }
        this.lastKnownCursor = { x: frame.cursorX, y: frame.cursorY };

        const fg = await this.deps.nativeHelper.call('foreground_window', {}).catch(() => null);
        const providerPayload = this.deps.getProviderPayload();

        // 2. Plan next micro-batch + visual annotations in Python SkydiveEngine
        const planned = await this.deps.bridge.skydivePlanStep({
          frameBase64: frame.base64,
          frameFormat: frame.format,
          imageWidth: frame.width,
          imageHeight: frame.height,
          screenX: frame.screenX,
          screenY: frame.screenY,
          screenWidth: frame.screenWidth,
          screenHeight: frame.screenHeight,
          displayX: primaryDisplay.bounds.x,
          displayY: primaryDisplay.bounds.y,
          displayWidth: primaryDisplay.bounds.width,
          displayHeight: primaryDisplay.bounds.height,
          cursorX: frame.cursorX,
          cursorY: frame.cursorY,
          activeWindowTitle: fg?.title ?? '',
          activeProcessName: fg?.processName ?? '',
          frameHash: frame.frameHash,
          provider: providerPayload,
        });

        this.emit({
          ...planned.session,
          lastCaptureMs: captureMs,
          lastPlanMs: planned.planMs,
        });

        if (!this.active || this.deps.isEmergencyStopped()) break;
        if (!planned.ok || !planned.plan) {
          if (planned.session.state === 'error') {
            this.active = false;
            break;
          }
          await this.sleepInterruptible(350);
          continue;
        }

        // 3. Draw on-screen annotations live on Pixel's capture-excluded transparent overlay
        if (planned.plan.annotations.length > 0) {
          await this.deps.bridge.drawingClear().catch(() => undefined);
          let latestDraw = null;
          for (const ann of planned.plan.annotations) {
            latestDraw = await this.deps.bridge.drawingAdd(ann).catch(() => null);
          }
          if (latestDraw) {
            await this.deps.publishDrawing(latestDraw).catch(() => undefined);
          }
        }

        if (planned.plan.status === 'done') {
          this.active = false;
          this.deps.onAudit?.('Skydive completed', planned.plan.narration, 'ok');
          break;
        }
        if (planned.plan.status === 'need_user' || planned.safety?.decision === 'block') {
          continue;
        }

        // 4. Real-time safety brake confirmation if flagged
        if (planned.safety?.decision === 'confirm') {
          const approved = await new Promise<boolean>((resolve) => {
            this.safetyResolver = resolve;
          });
          if (!this.active || this.deps.isEmergencyStopped()) break;
          if (!approved) {
            await this.pause('Sensitive action declined. Tell Pixel how to proceed or click Resume.');
            continue;
          }
          await this.deps.bridge.skydiveResume();
        }

        // 5. Execute micro-batch in ONE high-speed native SendInput round-trip
        const actions = planned.plan.actions;
        if (actions.length > 0) {
          this.agentDrivingMouse = true;
          try {
            const execRes = await this.deps.nativeHelper.call('desktop_batch', {
              steps: actions,
              speedTier: this.latestSnapshot.speedTier,
              detectHumanOverride: true,
            });
            this.lastKnownCursor = { x: execRes.cursorX, y: execRes.cursorY };

            if (execRes.doubleEscapeTriggered) {
              await this.stop('Stopped immediately via Double-Escape (Esc × 2)');
              break;
            }
            if (execRes.humanOverride) {
              await this.pause('Paused — You moved the mouse (you have control).');
              continue;
            }

            const updated = await this.deps.bridge.skydiveRecordExecution(
              planned.plan.narration || `Executed ${execRes.executedCount} action(s)`,
              execRes.executedCount,
              'watching',
            );
            this.emit({ ...updated, lastCaptureMs: captureMs, lastPlanMs: planned.planMs });
          } finally {
            this.agentDrivingMouse = false;
          }
        }

        const settleMs = this.latestSnapshot.tierConfig?.settleMs ?? 180;
        await this.sleepInterruptible(settleMs);
      }
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      await this.stop(`Skydive encountered an error: ${msg}`);
    } finally {
      this.agentDrivingMouse = false;
      this.loopRunning = false;
      this.stopWatchdog();
    }
  }
}
