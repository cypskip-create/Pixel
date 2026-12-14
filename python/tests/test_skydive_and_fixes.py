"""Unit tests for Pixel Skydive engine, safety brakes, coordinate mapping, and Phase 5 bug fixes."""

from __future__ import annotations

import io
import json
import unittest

from pixel_agent.protocol import HERMES_MEMORY_TOOL_DEF, PixelAgentProtocolServer
from pixel_agent.providers import ProviderConfig, ProviderTurnResult, _normalize_tool_spec
from pixel_agent.skydive import (
    SkydiveEngine,
    evaluate_skydive_safety,
    extract_json_object,
    map_plan_coordinates,
)


class SkydiveAndCoreFixesTests(unittest.TestCase):
    def test_extract_json_object_handles_fences_and_prose(self) -> None:
        raw = 'Here is the plan:\n```json\n{"status":"continue","narration":"Clicking Search","actions":[{"kind":"click","x":100,"y":200}]}\n```'
        parsed = extract_json_object(raw)
        self.assertIsNotNone(parsed)
        assert parsed is not None
        self.assertEqual(parsed["status"], "continue")
        self.assertEqual(parsed["actions"][0]["x"], 100)

    def test_safety_monitor_blocks_passwords_and_flags_destructive(self) -> None:
        # Password typing must be blocked immediately
        blocked = evaluate_skydive_safety(
            [{"kind": "type", "text": "hunter2", "targetDescription": "Password input"}],
            active_window_title="Sign In",
        )
        self.assertEqual(blocked["decision"], "block")

        # Window title indicating password screen also blocks typing
        blocked_win = evaluate_skydive_safety(
            [{"kind": "type", "text": "123456"}],
            active_window_title="Enter 2FA Passcode",
        )
        self.assertEqual(blocked_win["decision"], "block")

        # Destructive shortcut requires confirmation
        confirm_key = evaluate_skydive_safety([{"kind": "key", "key": "Shift+Delete"}])
        self.assertEqual(confirm_key["decision"], "confirm")

        # Sending email / deleting files requires confirmation
        confirm_send = evaluate_skydive_safety(
            [{"kind": "click", "x": 400, "y": 500, "targetDescription": "Send Email button"}]
        )
        self.assertEqual(confirm_send["decision"], "confirm")

        # Normal navigation is allowed
        allowed = evaluate_skydive_safety(
            [{"kind": "click", "x": 200, "y": 100, "targetDescription": "Search box"}],
            narration="Clicking the search box.",
        )
        self.assertEqual(allowed["decision"], "allow")

    def test_coordinate_mapping_scales_to_physical_and_dip(self) -> None:
        plan = {
            "status": "continue",
            "narration": "Clicking center",
            "actions": [
                {"kind": "click", "x": 683, "y": 384},
                {"kind": "type", "text": "hello world", "pressEnter": True},
            ],
            "annotations": [
                {"kind": "pointer_flight", "start": {"x": 0, "y": 0}, "end": {"x": 683, "y": 384}, "label": "Target"},
            ],
        }
        mapped = map_plan_coordinates(
            plan,
            image_width=1366,
            image_height=768,
            screen_width=2560,
            screen_height=1440,
            display_width=1920,
            display_height=1080,
            max_actions=4,
        )
        self.assertEqual(len(mapped["actions"]), 2)
        self.assertEqual(mapped["actions"][0]["x"], 1280)
        self.assertEqual(mapped["actions"][0]["y"], 720)
        self.assertEqual(mapped["annotations"][0]["end"]["x"], 960.0)
        self.assertEqual(mapped["annotations"][0]["end"]["y"], 540.0)

    def test_skydive_engine_lifecycle_steering_and_plan_step(self) -> None:
        engine = SkydiveEngine()
        started = engine.start("Open Notepad and write hello", speed_tier="fastest")
        self.assertEqual(started["state"], "watching")
        self.assertEqual(started["speedTier"], "fastest")

        steered = engine.steer("Actually write hello world")
        self.assertEqual(steered["pendingSteeringCount"], 1)

        def _fake_provider(_cfg, _msgs, _tools, _cancel, _on_delta, _on_reasoning):
            return ProviderTurnResult(
                content=json.dumps({
                    "status": "continue",
                    "narration": "Clicking Notepad area and typing hello world",
                    "annotations": [{"kind": "box", "bounds": {"x": 100, "y": 100, "width": 200, "height": 50}, "label": "Editor"}],
                    "actions": [
                        {"kind": "click", "x": 200, "y": 125},
                        {"kind": "type", "text": "hello world", "pressEnter": True},
                    ],
                })
            )

        out = engine.plan_step(
            frame_base64="AAAA",
            image_width=1366,
            image_height=768,
            screen_width=1920,
            screen_height=1080,
            display_width=1920,
            display_height=1080,
            provider_config=ProviderConfig(provider="openai", model="gpt-4o", api_key="sk-test"),
            provider_call=_fake_provider,
        )
        self.assertTrue(out["ok"])
        self.assertEqual(out["safety"]["decision"], "allow")
        self.assertEqual(len(out["plan"]["actions"]), 2)
        self.assertEqual(out["session"]["state"], "acting")
        self.assertEqual(out["session"]["pendingSteeringCount"], 0)

        paused = engine.pause("User moved mouse")
        self.assertEqual(paused["state"], "paused_human")
        resumed = engine.resume()
        self.assertEqual(resumed["state"], "watching")
        stopped = engine.stop("Esc x2")
        self.assertEqual(stopped["state"], "stopped")

    def test_skydive_protocol_rpcs(self) -> None:
        buf = io.StringIO()
        srv = PixelAgentProtocolServer(stdin=io.StringIO(), stdout=buf)
        srv.handle_message({"id": "1", "method": "skydive.start", "params": {"goal": "Check email", "speedTier": "careful"}})
        srv.handle_message({"id": "2", "method": "skydive.set_speed", "params": {"speedTier": "fastest"}})
        srv.handle_message({"id": "3", "method": "skydive.steer", "params": {"instruction": "Only read unread"}})
        srv.handle_message({"id": "4", "method": "skydive.stop", "params": {"reason": "Done"}})

        frames = [json.loads(line) for line in buf.getvalue().splitlines() if line.strip()]
        self.assertEqual(len(frames), 4)
        self.assertTrue(all(f["ok"] for f in frames))
        self.assertEqual(frames[0]["result"]["speedTier"], "careful")
        self.assertEqual(frames[1]["result"]["speedTier"], "fastest")
        self.assertEqual(frames[2]["result"]["pendingSteeringCount"], 1)
        self.assertEqual(frames[3]["result"]["state"], "stopped")

    def test_normalize_tool_spec_accepts_hermes_memory_nested_shape(self) -> None:
        normalized = _normalize_tool_spec(HERMES_MEMORY_TOOL_DEF)
        self.assertIsNotNone(normalized)
        assert normalized is not None
        self.assertEqual(normalized["name"], "memory")
        self.assertIn("action", normalized["parameters"]["properties"])


if __name__ == "__main__":
    unittest.main()
