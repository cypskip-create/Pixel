import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { BUILTIN_TOOLS, ToolRegistry } from '../src/main/agent/tools';
import { PythonAgentBridge, resolvePythonAgentRuntimePaths } from '../src/main/services/pythonAgentBridge';

describe('Standalone desktop packaging & Skydive integration', () => {
  it('resolves bundled python-runtime and agent_service.py when packaged without using process.cwd()', () => {
    const fakeResources = mkdtempSync(join(tmpdir(), 'pixel-pkg-res-'));
    try {
      mkdirSync(join(fakeResources, 'python-runtime'), { recursive: true });
      mkdirSync(join(fakeResources, 'python'), { recursive: true });
      writeFileSync(join(fakeResources, 'python-runtime', 'python.exe'), '');
      writeFileSync(join(fakeResources, 'python', 'agent_service.py'), '');

      const resolved = resolvePythonAgentRuntimePaths({
        isPackaged: true,
        resourcesPath: fakeResources,
        cwd: 'C:\\Windows\\System32',
        platform: 'win32',
      });
      expect(resolved.pythonExecutable).toBe(join(fakeResources, 'python-runtime', 'python.exe'));
      expect(resolved.scriptPath).toBe(join(fakeResources, 'python', 'agent_service.py'));
      expect(resolved.pythonRoot).toBe(join(fakeResources, 'python'));
    } finally {
      rmSync(fakeResources, { recursive: true, force: true });
    }
  });

  it('registers all HeyClicky/Skydive passive screen-drawing tools and upgraded computer_use actions', () => {
    const registry = new ToolRegistry([...BUILTIN_TOOLS]);
    const expectedDrawTools = [
      'screen_draw_stroke',
      'screen_draw_box',
      'screen_draw_circle',
      'screen_draw_callout',
      'screen_draw_spotlight',
      'screen_draw_pointer_flight',
      'screen_draw_undo',
      'screen_draw_clear',
    ];
    for (const name of expectedDrawTools) {
      const def = registry.get(name);
      expect(def, `Missing tool ${name}`).toBeDefined();
      expect(def?.changesState).toBe(false);
    }

    const cu = registry.get('computer_use');
    expect(cu).toBeDefined();
    const actions = ((cu?.parameters as { properties?: { action?: { enum?: string[] } } }).properties?.action?.enum) ?? [];
    expect(actions).toContain('fast_capture');
    expect(actions).toContain('batch');
    expect(actions).toContain('move');
  });

  it('runs real Python Skydive lifecycle RPCs (start, steer, setSpeed, pause, resume, stop) over stdio', async () => {
    const bridge = new PythonAgentBridge();
    try {
      const started = await bridge.skydiveStart('Open Notepad and write notes', 'fastest');
      expect(started.state).toBe('watching');
      expect(started.speedTier).toBe('fastest');

      const steered = await bridge.skydiveSteer('Add a bullet list');
      expect(steered.pendingSteeringCount).toBe(1);

      const paused = await bridge.skydivePause('Human moved mouse');
      expect(paused.state).toBe('paused_human');

      const resumed = await bridge.skydiveResume();
      expect(resumed.state).toBe('watching');

      const slowed = await bridge.skydiveSetSpeed('careful');
      expect(slowed.speedTier).toBe('careful');

      const stopped = await bridge.skydiveStop('Esc x2');
      expect(stopped.state).toBe('stopped');
    } finally {
      await bridge.dispose();
    }
  }, 15_000);
});
