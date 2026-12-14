"""Pixel Skydive — Real-Time Live Desktop Control, Adaptive Vision Planning & Safety Engine.

Inspired by OpenAI Skydive (high-speed continuous screen observation, natural voice/text
steering, smooth on-screen visual annotations, human-first mouse override, double-Escape
emergency stop, and real-time destructive-action safety brakes), built Python-first and
multi-provider (OpenAI, Google Gemini, Anthropic, OpenRouter, DeepSeek, Ollama).
"""

from __future__ import annotations

import json
import re
import threading
import time
import uuid
from dataclasses import dataclass, field
from typing import Any, Callable, Optional

from .multimodal import is_vision_capable_model
from .providers import ProviderConfig, stream_provider, stream_with_fallback
from .screen_drawing import normalize_to_display

VALID_SPEED_TIERS = frozenset({"careful", "normal", "fastest"})

SPEED_TIER_CONFIG: dict[str, dict[str, Any]] = {
    "careful": {"label": "Careful", "settleMs": 420, "maxActionsPerBatch": 2, "captureIntervalMs": 650},
    "normal": {"label": "Normal", "settleMs": 180, "maxActionsPerBatch": 4, "captureIntervalMs": 320},
    "fastest": {"label": "Fastest", "settleMs": 60, "maxActionsPerBatch": 6, "captureIntervalMs": 140},
}

DESTRUCTIVE_TEXT_PATTERN = re.compile(
    r"\b(delete|remove\s+all|erase|format|wipe|empty\s+trash|uninstall|shutdown|restart|"
    r"purchase|buy\s+now|place\s+order|checkout|pay\s+now|wire\s+transfer|send\s+money|"
    r"send\s+email|publish|post\s+publicly|rm\s+-rf|del\s+/|format\s+c:|reg\s+delete)\b",
    re.IGNORECASE,
)

DESTRUCTIVE_KEY_COMBOS = frozenset({
    "shift+delete",
    "alt+f4",
    "ctrl+shift+delete",
})

PASSWORD_CONTEXT_PATTERN = re.compile(
    r"\b(password|passcode|pin\s+code|otp|2fa|two[- ]factor|credit\s+card|cvv|ssn|secret\s+key|api[_\s-]?key)\b",
    re.IGNORECASE,
)

SKYDIVE_SYSTEM_PROMPT = """You are Pixel Skydive, a real-time Windows desktop computer-use agent.
You receive a live screenshot of the user's desktop (plus cursor position, active window title, and recent actions)
and output a SINGLE valid JSON object (no markdown fences, no commentary outside JSON) describing your next micro-batch of actions.

Coordinate rules:
- The screenshot image has exact pixel dimensions imageWidth x imageHeight (given in the user prompt).
- Return all coordinates (x, y, toX, toY, bounds, start, end, anchor) in that EXACT imageWidth x imageHeight coordinate space.
- Pixel automatically maps those coordinates to physical screen pixels and transparent overlay DIPs.

JSON schema:
{
  "status": "continue" | "done" | "need_user",
  "narration": "Concise 1-sentence status of what you see and are doing next (spoken/shown in live HUD).",
  "annotations": [
    {
      "kind": "pointer_flight" | "box" | "circle" | "arrow" | "callout" | "spotlight",
      "label": "Short caption",
      "start": {"x": 0, "y": 0},
      "end": {"x": 0, "y": 0},
      "bounds": {"x": 0, "y": 0, "width": 80, "height": 32},
      "anchor": {"x": 0, "y": 0},
      "durationMs": 3500
    }
  ],
  "actions": [
    {
      "kind": "click" | "double_click" | "right_click" | "middle_click" | "move" | "drag" | "scroll" | "type" | "key" | "wait",
      "x": 640,
      "y": 360,
      "toX": 700,
      "toY": 400,
      "delta": -4,
      "text": "text to type",
      "pressEnter": false,
      "key": "Ctrl+L",
      "durationMs": 200,
      "targetDescription": "e.g. Address bar or Send button",
      "requiresConfirmation": false
    }
  ]
}

Speed & batching rules:
- Batch obvious consecutive steps in one response (e.g., click search box -> type query with pressEnter=true) to minimize latency!
- Keep batches short (1 to maxActionsPerBatch steps) whenever the screen layout will change significantly after an action.
- Always include 1 clean visual annotation (e.g. pointer_flight or box around your target) so the user can watch your intent live.
- NEVER type passwords, 2FA codes, or payment credentials; return status="need_user" instead.
- Set requiresConfirmation=true on any destructive or irreversible action (sending an email/message, deleting files, submitting purchases).
- When the goal is visibly achieved on screen, return status="done" with actions=[] and a clear final narration.
"""


def _now_ms() -> int:
    return int(time.time() * 1000)


def extract_json_object(raw_text: str) -> Optional[dict[str, Any]]:
    """Robustly extract the first valid JSON object from model output."""
    text = (raw_text or "").strip()
    if not text:
        return None
    # Strip markdown code fences if present
    if text.startswith("```"):
        text = re.sub(r"^```(?:json)?\s*", "", text, flags=re.IGNORECASE)
        text = re.sub(r"\s*```$", "", text)
    try:
        parsed = json.loads(text)
        if isinstance(parsed, dict):
            return parsed
    except json.JSONDecodeError:
        pass
    # Scan for balanced {...}
    start = text.find("{")
    if start < 0:
        return None
    depth = 0
    in_str = False
    escaped = False
    for idx in range(start, len(text)):
        ch = text[idx]
        if in_str:
            if escaped:
                escaped = False
            elif ch == "\\":
                escaped = True
            elif ch == '"':
                in_str = False
            continue
        if ch == '"':
            in_str = True
        elif ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0:
                candidate = text[start : idx + 1]
                try:
                    parsed = json.loads(candidate)
                    if isinstance(parsed, dict):
                        return parsed
                except json.JSONDecodeError:
                    return None
    return None


def evaluate_skydive_safety(
    actions: list[dict[str, Any]],
    *,
    narration: str = "",
    active_window_title: str = "",
) -> dict[str, Any]:
    """Real-time safety monitor for Skydive actions.

    Returns:
      {
        "decision": "allow" | "confirm" | "block",
        "reason": str,
        "flaggedIndices": list[int],
      }
    """
    flagged: list[int] = []
    reasons: list[str] = []

    if PASSWORD_CONTEXT_PATTERN.search(active_window_title or ""):
        for idx, act in enumerate(actions):
            if str(act.get("kind") or "").lower() == "type":
                return {
                    "decision": "block",
                    "reason": "Blocked typing into a password or authentication screen. Enter credentials yourself and resume.",
                    "flaggedIndices": [idx],
                }

    for idx, act in enumerate(actions):
        kind = str(act.get("kind") or "").lower()
        target_desc = str(act.get("targetDescription") or "")
        text_val = str(act.get("text") or "")
        key_val = str(act.get("key") or "").strip().lower().replace(" ", "")

        if PASSWORD_CONTEXT_PATTERN.search(target_desc):
            if kind == "type":
                return {
                    "decision": "block",
                    "reason": f"Blocked typing into sensitive field ({target_desc}). Please enter credentials manually.",
                    "flaggedIndices": [idx],
                }

        if act.get("requiresConfirmation") is True:
            flagged.append(idx)
            reasons.append(f"Action {idx + 1} ({kind}: {target_desc or 'flagged'}) requested confirmation.")
            continue

        if kind == "key" and key_val in DESTRUCTIVE_KEY_COMBOS:
            flagged.append(idx)
            reasons.append(f"Shortcut '{act.get('key')}' can close or permanently delete items.")
            continue

        combined = f"{target_desc} {text_val}"
        if DESTRUCTIVE_TEXT_PATTERN.search(combined):
            flagged.append(idx)
            reasons.append(f"Potentially irreversible or destructive action detected ({target_desc or text_val[:48]}).")

    if not flagged and DESTRUCTIVE_TEXT_PATTERN.search(narration or "") and len(actions) > 0:
        flagged.append(0)
        reasons.append(f"Planned step appears sensitive: {narration[:100]}")

    if flagged:
        return {
            "decision": "confirm",
            "reason": " ".join(reasons[:2]),
            "flaggedIndices": flagged,
        }
    return {"decision": "allow", "reason": "", "flaggedIndices": []}


def map_plan_coordinates(
    plan: dict[str, Any],
    *,
    image_width: float,
    image_height: float,
    screen_x: float = 0.0,
    screen_y: float = 0.0,
    screen_width: float = 1920.0,
    screen_height: float = 1080.0,
    display_x: float = 0.0,
    display_y: float = 0.0,
    display_width: float = 1920.0,
    display_height: float = 1080.0,
    max_actions: int = 4,
) -> dict[str, Any]:
    """Map model-space actions to physical screen coords and annotations to logical display DIPs."""
    iw = max(1.0, float(image_width))
    ih = max(1.0, float(image_height))

    def _to_screen(x: float, y: float) -> tuple[int, int]:
        m = normalize_to_display(
            x,
            y,
            source_width=iw,
            source_height=ih,
            display_x=screen_x,
            display_y=screen_y,
            display_width=screen_width,
            display_height=screen_height,
        )
        return int(round(m["x"])), int(round(m["y"]))

    def _to_dip(x: float, y: float) -> dict[str, float]:
        return normalize_to_display(
            x,
            y,
            source_width=iw,
            source_height=ih,
            display_x=display_x,
            display_y=display_y,
            display_width=display_width,
            display_height=display_height,
        )

    mapped_actions: list[dict[str, Any]] = []
    raw_actions = plan.get("actions") if isinstance(plan.get("actions"), list) else []
    for raw in raw_actions[: max(1, max_actions)]:
        if not isinstance(raw, dict):
            continue
        kind = str(raw.get("kind") or "").strip().lower()
        if kind not in {"click", "double_click", "right_click", "middle_click", "move", "drag", "scroll", "type", "key", "wait"}:
            continue
        item: dict[str, Any] = {"kind": kind}
        if raw.get("targetDescription"):
            item["targetDescription"] = str(raw["targetDescription"])[:120]
        if raw.get("requiresConfirmation") is True:
            item["requiresConfirmation"] = True
        if "x" in raw and "y" in raw:
            try:
                sx, sy = _to_screen(float(raw["x"]), float(raw["y"]))
                item["x"] = sx
                item["y"] = sy
            except (TypeError, ValueError):
                pass
        if "toX" in raw and "toY" in raw:
            try:
                tx, ty = _to_screen(float(raw["toX"]), float(raw["toY"]))
                item["toX"] = tx
                item["toY"] = ty
            except (TypeError, ValueError):
                pass
        if kind == "scroll":
            try:
                item["delta"] = max(-20, min(20, int(raw.get("delta", -4))))
            except (TypeError, ValueError):
                item["delta"] = -4
            if raw.get("horizontal"):
                item["horizontal"] = True
        elif kind == "type":
            text = str(raw.get("text") or "")
            if not text:
                continue
            item["text"] = text[:2000]
            if raw.get("pressEnter"):
                item["pressEnter"] = True
        elif kind == "key":
            key = str(raw.get("key") or "").strip()
            if not key:
                continue
            item["key"] = key[:64]
        elif kind == "wait":
            try:
                item["durationMs"] = max(50, min(3000, int(raw.get("durationMs", 250))))
            except (TypeError, ValueError):
                item["durationMs"] = 250
        mapped_actions.append(item)

    mapped_annotations: list[dict[str, Any]] = []
    raw_anns = plan.get("annotations") if isinstance(plan.get("annotations"), list) else []
    for raw in raw_anns[:4]:
        if not isinstance(raw, dict):
            continue
        kind = str(raw.get("kind") or "").strip().lower()
        if kind not in {"pointer_flight", "box", "circle", "arrow", "callout", "spotlight", "freehand"}:
            continue
        ann: dict[str, Any] = {
            "kind": kind,
            "durationMs": max(1500, min(15000, int(raw.get("durationMs") or 3500))),
        }
        if raw.get("label"):
            ann["label"] = str(raw["label"])[:120]
        if isinstance(raw.get("start"), dict) and "x" in raw["start"] and "y" in raw["start"]:
            ann["start"] = _to_dip(float(raw["start"]["x"]), float(raw["start"]["y"]))
        if isinstance(raw.get("end"), dict) and "x" in raw["end"] and "y" in raw["end"]:
            ann["end"] = _to_dip(float(raw["end"]["x"]), float(raw["end"]["y"]))
        if isinstance(raw.get("anchor"), dict) and "x" in raw["anchor"] and "y" in raw["anchor"]:
            ann["anchor"] = _to_dip(float(raw["anchor"]["x"]), float(raw["anchor"]["y"]))
        if isinstance(raw.get("bounds"), dict):
            b = raw["bounds"]
            try:
                tl = _to_dip(float(b["x"]), float(b["y"]))
                br = _to_dip(float(b["x"]) + float(b["width"]), float(b["y"]) + float(b["height"]))
                ann["bounds"] = {
                    "x": tl["x"],
                    "y": tl["y"],
                    "width": max(8.0, round(br["x"] - tl["x"], 2)),
                    "height": max(8.0, round(br["y"] - tl["y"], 2)),
                }
            except (KeyError, TypeError, ValueError):
                pass
        mapped_annotations.append(ann)

    status = str(plan.get("status") or "continue").strip().lower()
    if status not in {"continue", "done", "need_user"}:
        status = "continue" if mapped_actions else "done"

    return {
        "status": status,
        "narration": str(plan.get("narration") or "").strip()[:280],
        "actions": mapped_actions,
        "annotations": mapped_annotations,
    }


@dataclass
class SkydiveSessionRecord:
    session_id: str
    goal: str
    speed_tier: str = "normal"
    state: str = "idle"
    narration: str = ""
    step_count: int = 0
    action_count: int = 0
    started_at: int = field(default_factory=_now_ms)
    updated_at: int = field(default_factory=_now_ms)
    last_frame_hash: str = ""
    steering_queue: list[str] = field(default_factory=list)
    history: list[dict[str, Any]] = field(default_factory=list)
    pending_safety: Optional[dict[str, Any]] = None
    last_error: Optional[str] = None
    pause_reason: Optional[str] = None

    def snapshot(self) -> dict[str, Any]:
        tier_cfg = SPEED_TIER_CONFIG.get(self.speed_tier, SPEED_TIER_CONFIG["normal"])
        return {
            "sessionId": self.session_id,
            "goal": self.goal,
            "speedTier": self.speed_tier,
            "tierConfig": tier_cfg,
            "state": self.state,
            "narration": self.narration,
            "stepCount": self.step_count,
            "actionCount": self.action_count,
            "startedAt": self.started_at,
            "updatedAt": self.updated_at,
            "pendingSteeringCount": len(self.steering_queue),
            "recentSteps": self.history[-10:],
            "pendingSafety": self.pending_safety,
            "lastError": self.last_error,
            "pauseReason": self.pause_reason,
        }


class SkydiveEngine:
    """Thread-safe Python Skydive state machine and multi-provider vision-action planner."""

    def __init__(self) -> None:
        self._lock = threading.RLock()
        self._session: Optional[SkydiveSessionRecord] = None
        self._cancel_event = threading.Event()

    def status(self) -> dict[str, Any]:
        with self._lock:
            if self._session is None:
                return {
                    "sessionId": None,
                    "goal": "",
                    "speedTier": "normal",
                    "tierConfig": SPEED_TIER_CONFIG["normal"],
                    "state": "idle",
                    "narration": "",
                    "stepCount": 0,
                    "actionCount": 0,
                    "startedAt": 0,
                    "updatedAt": _now_ms(),
                    "pendingSteeringCount": 0,
                    "recentSteps": [],
                    "pendingSafety": None,
                    "lastError": None,
                    "pauseReason": None,
                }
            return self._session.snapshot()

    def start(self, goal: str, *, speed_tier: str = "normal") -> dict[str, Any]:
        clean_goal = (goal or "").strip()
        if not clean_goal:
            raise ValueError("Skydive requires a non-empty goal or instruction.")
        tier = speed_tier.strip().lower() if isinstance(speed_tier, str) else "normal"
        if tier not in VALID_SPEED_TIERS:
            tier = "normal"
        with self._lock:
            self._cancel_event.clear()
            self._session = SkydiveSessionRecord(
                session_id=f"sky_{uuid.uuid4().hex[:10]}",
                goal=clean_goal,
                speed_tier=tier,
                state="watching",
                narration=f"Starting Skydive ({tier}): {clean_goal[:120]}",
            )
            return self._session.snapshot()

    def set_speed(self, speed_tier: str) -> dict[str, Any]:
        tier = (speed_tier or "normal").strip().lower()
        if tier not in VALID_SPEED_TIERS:
            tier = "normal"
        with self._lock:
            if self._session is not None:
                self._session.speed_tier = tier
                self._session.updated_at = _now_ms()
            return self.status()

    def steer(self, instruction: str) -> dict[str, Any]:
        clean = (instruction or "").strip()
        if not clean:
            return self.status()
        with self._lock:
            if self._session is None:
                self._cancel_event.clear()
                self._session = SkydiveSessionRecord(
                    session_id=f"sky_{uuid.uuid4().hex[:10]}",
                    goal=clean,
                    state="watching",
                    narration=f"Starting Skydive: {clean[:120]}",
                )
            else:
                self._session.steering_queue.append(clean[:600])
                if self._session.state == "paused_human":
                    self._session.state = "watching"
                    self._session.pause_reason = None
                self._session.narration = f"Steering received: {clean[:120]}"
                self._session.updated_at = _now_ms()
            return self._session.snapshot()

    def pause(self, reason: str = "Paused by user") -> dict[str, Any]:
        with self._lock:
            if self._session is not None and self._session.state not in {"stopped", "completed"}:
                self._session.state = "paused_human"
                self._session.pause_reason = reason
                self._session.narration = reason
                self._session.updated_at = _now_ms()
            return self.status()

    def resume(self) -> dict[str, Any]:
        with self._lock:
            if self._session is not None and self._session.state in {"paused_human", "awaiting_safety"}:
                self._session.state = "watching"
                self._session.pause_reason = None
                self._session.pending_safety = None
                self._session.narration = "Resuming Skydive..."
                self._session.updated_at = _now_ms()
            return self.status()

    def stop(self, reason: str = "Stopped by user") -> dict[str, Any]:
        self._cancel_event.set()
        with self._lock:
            if self._session is not None:
                self._session.state = "stopped"
                self._session.pause_reason = reason
                self._session.pending_safety = None
                self._session.narration = reason
                self._session.updated_at = _now_ms()
            return self.status()

    def record_execution(self, summary: str, *, action_count: int = 0, state: Optional[str] = None) -> dict[str, Any]:
        with self._lock:
            if self._session is not None:
                self._session.action_count += max(0, int(action_count))
                self._session.history.append({
                    "step": self._session.step_count,
                    "at": _now_ms(),
                    "summary": summary[:220],
                    "actions": action_count,
                })
                if len(self._session.history) > 30:
                    self._session.history = self._session.history[-30:]
                if state:
                    self._session.state = state
                self._session.updated_at = _now_ms()
            return self.status()

    def plan_step(
        self,
        *,
        frame_base64: str,
        frame_format: str = "image/jpeg",
        image_width: int = 1366,
        image_height: int = 768,
        screen_x: float = 0.0,
        screen_y: float = 0.0,
        screen_width: float = 1920.0,
        screen_height: float = 1080.0,
        display_x: float = 0.0,
        display_y: float = 0.0,
        display_width: float = 1920.0,
        display_height: float = 1080.0,
        cursor_x: int = 0,
        cursor_y: int = 0,
        active_window_title: str = "",
        active_process_name: str = "",
        frame_hash: str = "",
        provider_config: ProviderConfig,
        fallback_configs: Optional[list[ProviderConfig]] = None,
        uia_elements_summary: str = "",
        provider_call: Optional[Callable[..., Any]] = None,
    ) -> dict[str, Any]:
        """Plan one high-speed Skydive step from the live desktop frame."""
        with self._lock:
            if self._session is None or self._session.state in {"stopped", "completed", "paused_human"}:
                return {"ok": False, "error": "No active Skydive session.", "session": self.status()}
            self._session.state = "planning"
            self._session.step_count += 1
            step_num = self._session.step_count
            goal = self._session.goal
            tier = self._session.speed_tier
            steerings = list(self._session.steering_queue)
            self._session.steering_queue.clear()
            recent_hist = list(self._session.history[-6:])
            self._session.last_frame_hash = frame_hash
            self._session.updated_at = _now_ms()

        tier_cfg = SPEED_TIER_CONFIG.get(tier, SPEED_TIER_CONFIG["normal"])
        max_actions = int(tier_cfg["maxActionsPerBatch"])

        # Pick a vision-capable provider from primary or fallbacks when available.
        effective_primary = provider_config
        effective_fallbacks = list(fallback_configs or [])
        if not is_vision_capable_model(effective_primary.model):
            vision_fb = next((fb for fb in effective_fallbacks if is_vision_capable_model(fb.model)), None)
            if vision_fb is not None:
                effective_fallbacks = [fb for fb in effective_fallbacks if fb is not vision_fb]
                effective_primary = vision_fb

        use_vision = bool(frame_base64) and is_vision_capable_model(effective_primary.model)
        if not use_vision and not uia_elements_summary:
            msg = (
                f"Active model '{effective_primary.model}' does not support vision input. "
                "Configure a vision-capable provider (OpenAI GPT-4o/5, Gemini 2.5 Flash/Pro, Claude Sonnet, or OpenRouter) in Settings for live Skydive."
            )
            with self._lock:
                if self._session:
                    self._session.state = "error"
                    self._session.last_error = msg
                    self._session.narration = msg
            return {"ok": False, "error": msg, "session": self.status()}

        hist_lines = "\n".join(f"- Step {h.get('step')}: {h.get('summary')}" for h in recent_hist) or "(none yet)"
        steering_block = (
            "\nNEW LIVE USER STEERING (highest priority — adapt immediately):\n"
            + "\n".join(f"- {s}" for s in steerings)
            if steerings
            else ""
        )
        context_text = (
            f"GOAL: {goal}\n"
            f"SPEED TIER: {tier} (maxActionsPerBatch={max_actions})\n"
            f"STEP: {step_num}\n"
            f"SCREENSHOT RESOLUTION: {image_width}x{image_height} (physical screen: {int(screen_width)}x{int(screen_height)})\n"
            f"CURRENT CURSOR (physical): ({cursor_x}, {cursor_y})\n"
            f"ACTIVE WINDOW: {active_window_title or 'Desktop'} ({active_process_name or 'unknown'})\n"
            f"RECENT ACTIONS:\n{hist_lines}"
            f"{steering_block}"
        )
        if uia_elements_summary:
            context_text += f"\nVISIBLE UI ELEMENTS:\n{uia_elements_summary[:3000]}"

        user_content: Any
        if use_vision:
            user_content = [
                {"type": "text", "text": context_text},
                {"type": "image_url", "image_url": {"url": f"data:{frame_format};base64,{frame_base64}"}},
            ]
        else:
            user_content = context_text

        messages = [
            {"role": "system", "content": SKYDIVE_SYSTEM_PROMPT},
            {"role": "user", "content": user_content},
        ]

        t0 = time.monotonic()
        try:
            if provider_call is not None:
                res = provider_call(effective_primary, messages, [], self._cancel_event, lambda _: None, lambda _: None)
            elif effective_fallbacks:
                res, _used = stream_with_fallback(
                    effective_primary,
                    effective_fallbacks,
                    messages,
                    [],
                    cancel_event=self._cancel_event,
                    on_delta=lambda _: None,
                    on_reasoning=lambda _: None,
                )
            else:
                res = stream_provider(
                    effective_primary,
                    messages,
                    [],
                    cancel_event=self._cancel_event,
                    on_delta=lambda _: None,
                    on_reasoning=lambda _: None,
                )
        except Exception as exc:
            err_msg = str(exc)
            with self._lock:
                if self._session:
                    self._session.state = "error"
                    self._session.last_error = err_msg
                    self._session.narration = f"Skydive error: {err_msg[:140]}"
            return {"ok": False, "error": err_msg, "session": self.status()}

        plan_ms = int((time.monotonic() - t0) * 1000)
        parsed = extract_json_object(getattr(res, "content", "") or "")
        if not parsed:
            err_msg = "Vision model returned non-JSON plan; retrying on next frame."
            with self._lock:
                if self._session:
                    self._session.state = "watching"
                    self._session.narration = err_msg
            return {"ok": False, "error": err_msg, "planMs": plan_ms, "session": self.status()}

        mapped = map_plan_coordinates(
            parsed,
            image_width=image_width,
            image_height=image_height,
            screen_x=screen_x,
            screen_y=screen_y,
            screen_width=screen_width,
            screen_height=screen_height,
            display_x=display_x,
            display_y=display_y,
            display_width=display_width,
            display_height=display_height,
            max_actions=max_actions,
        )

        safety = evaluate_skydive_safety(
            mapped["actions"],
            narration=mapped["narration"],
            active_window_title=active_window_title,
        )

        with self._lock:
            if self._session is not None and self._session.state not in {"stopped", "paused_human"}:
                self._session.narration = mapped["narration"] or self._session.narration
                if mapped["status"] == "done":
                    self._session.state = "completed"
                elif mapped["status"] == "need_user" or safety["decision"] == "block":
                    self._session.state = "paused_human"
                    self._session.pause_reason = safety["reason"] or mapped["narration"] or "Waiting for your input."
                elif safety["decision"] == "confirm":
                    self._session.state = "awaiting_safety"
                    self._session.pending_safety = {
                        "reason": safety["reason"],
                        "actions": mapped["actions"],
                        "narration": mapped["narration"],
                    }
                else:
                    self._session.state = "acting" if mapped["actions"] else "watching"
                self._session.updated_at = _now_ms()

        return {
            "ok": True,
            "plan": mapped,
            "safety": safety,
            "planMs": plan_ms,
            "session": self.status(),
        }
