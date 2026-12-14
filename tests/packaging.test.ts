import { existsSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import yaml from 'js-yaml';
import {
  APP_NAME,
  LEGACY_APP_NAMES,
  MIGRATED_ENTRIES,
  describeMigration,
  hasExistingState,
  migrateLegacyData,
} from '../src/main/startup/user-data';
import type { MigrationFileSystem } from '../src/main/startup/user-data';

const root = process.cwd();

/* ------------------------------------------------------------------ *
 * Packaging configuration (direct unpacked desktop app, no installer)
 * ------------------------------------------------------------------ */

interface BuilderConfig {
  appId: string;
  productName: string;
  win: {
    executableName?: string;
    target: Array<{ target: string; arch: string[] } | string>;
  };
  nsis?: unknown;
  portable?: unknown;
  files: string[];
  extraResources: Array<{ from: string; to: string }>;
}

function loadConfig(): BuilderConfig {
  return yaml.load(readFileSync(join(root, 'electron-builder.yml'), 'utf8')) as BuilderConfig;
}

describe('packaging identity', () => {
  const config = loadConfig();

  it('keeps the stable appId and Pixel product identity', () => {
    expect(config.appId).toBe('com.cyps.companion');
    expect(config.productName).toBe('Pixel');
    expect(config.win.executableName).toBe('Pixel');
  });

  it('builds ONLY the direct unpacked desktop app (no NSIS installer or self-extracting wrapper)', () => {
    const targets = config.win.target.map((entry) =>
      typeof entry === 'string' ? entry : entry.target,
    );
    expect(targets).toEqual(['dir']);
    expect(targets).not.toContain('nsis');
    expect(targets).not.toContain('portable');
    expect(targets).not.toContain('zip');
    expect(config.nsis).toBeUndefined();
    expect(config.portable).toBeUndefined();
  });

  it('has removed all legacy NSIS installer scripts', () => {
    expect(existsSync(join(root, 'build', 'installer.nsh'))).toBe(false);
    expect(existsSync(join(root, 'build', 'dir-check.nsh'))).toBe(false);
  });

  it('still ships only compiled output', () => {
    expect(config.files).toContain('dist/**/*');
    expect(config.files).toContain('package.json');
  });

  it('does not ship the package-local Playwright browser cache', () => {
    expect(config.files).toContain('!**/.local-browsers/**');
  });

  it('bundles PixelNative.exe, standalone Python runtime, agent service, and optional voice runtime', () => {
    expect(config.extraResources).toEqual(expect.arrayContaining([
      expect.objectContaining({ from: 'native/bin/PixelNative.exe', to: 'native/PixelNative.exe' }),
      expect.objectContaining({ from: 'python/runtime', to: 'python-runtime' }),
      expect.objectContaining({ from: 'python/agent_service.py', to: 'python/agent_service.py' }),
      expect.objectContaining({ from: 'python/dist/PixelVoiceWorker', to: 'voice-runtime' }),
    ]));
    expect(existsSync(join(root, 'scripts', 'build-app.ps1'))).toBe(true);
    expect(existsSync(join(root, 'scripts', 'build-python-runtime.ps1'))).toBe(true);
    expect(existsSync(join(root, 'scripts', 'build-voice-worker.ps1'))).toBe(true);
    expect(existsSync(join(root, 'python', 'VOICE_RUNTIME_NOTICES.md'))).toBe(true);
  });
});

describe('package.json', () => {
  const pkg = JSON.parse(readFileSync(join(root, 'package.json'), 'utf8')) as {
    name: string;
    productName: string;
    version: string;
    main: string;
    scripts: Record<string, string>;
  };

  it('is named Pixel and points at the compiled main bundle', () => {
    expect(pkg.name).toBe('pixel');
    expect(pkg.productName).toBe('Pixel');
    expect(pkg.version).toBe('0.2.1');
    expect(pkg.main).toBe('dist/main/main/main.js');
  });

  it('builds the direct desktop app in place with no installer scripts', () => {
    expect(pkg.scripts['build:app']).toContain('scripts/build-app.ps1');
    expect(pkg.scripts.pack).toContain('scripts/build-app.ps1');
    expect(pkg.scripts.dist).toContain('scripts/build-app.ps1');
    expect(pkg.scripts['dist:with-voice']).toContain('-WithVoice');
    expect(pkg.scripts['diagnose:installer']).toBeUndefined();
    expect(pkg.scripts['repair:install']).toBeUndefined();
  });

  it('uses PowerShell-safe Python probes and a deterministic Node smoke test for the frozen runtime', () => {
    const script = readFileSync(join(root, 'scripts', 'build-voice-worker.ps1'), 'utf8');
    const harness = readFileSync(join(root, 'scripts', 'smoke-frozen-voice-worker.mjs'), 'utf8');
    expect(script).toContain('sys.version_info[0] * 100 + sys.version_info[1]');
    expect(script).not.toContain('print(f"{sys.version_info');
    expect(script).toContain('Get-PythonRuntimeInfo');
    expect(script).toContain('smoke-frozen-voice-worker.mjs');
    expect(script).not.toContain('ProcessStartInfo');
    expect(harness).toContain("op: 'runtime_smoke_test'");
    expect(harness).toContain('onnxCpuProvider');
    expect(harness).toContain('espeakReady');
    expect(harness).toContain('frameHex');
  });
});

/* ------------------------------------------------------------------ *
 * User-data migration
 * ------------------------------------------------------------------ */

/** In-memory filesystem so migration policy can be tested without a profile. */
class MemoryFs implements MigrationFileSystem {
  readonly files = new Map<string, string>();
  readonly dirs = new Set<string>();

  /** Windows path.join uses backslashes; normalise keys so comparisons hold. */
  private static normalise(path: string): string {
    return path.split(String.fromCharCode(92)).join('/');
  }

  exists(path: string): boolean {
    const key = MemoryFs.normalise(path);
    if (this.files.has(key) || this.dirs.has(key)) return true;
    const prefix = key + '/';
    return [...this.files.keys()].some((file) => file.startsWith(prefix));
  }

  isDirectory(path: string): boolean {
    const key = MemoryFs.normalise(path);
    if (this.dirs.has(key)) return true;
    const prefix = key + '/';
    return [...this.files.keys()].some((file) => file.startsWith(prefix));
  }

  readdir(path: string): string[] {
    const prefix = MemoryFs.normalise(path) + '/';
    const names = new Set<string>();
    for (const key of [...this.files.keys(), ...this.dirs]) {
      if (!key.startsWith(prefix)) continue;
      const rest = key.slice(prefix.length);
      if (rest.length === 0) continue;
      names.add(rest.split('/')[0]);
    }
    return [...names];
  }

  mkdir(path: string): void {
    this.dirs.add(MemoryFs.normalise(path));
  }

  copy(from: string, to: string): void {
    const value = this.files.get(MemoryFs.normalise(from));
    if (value === undefined) throw new Error('ENOENT: ' + from);
    this.files.set(MemoryFs.normalise(to), value);
  }
}

const TARGET = 'C:/Users/me/AppData/Roaming/Pixel';
const LEGACY_LOWER = 'C:/Users/me/AppData/Roaming/cyps';
const LEGACY_UPPER = 'C:/Users/me/AppData/Roaming/Cyps';

describe('user-data migration', () => {
  it('uses Pixel as the product name and knows the legacy folder names', () => {
    expect(APP_NAME).toBe('Pixel');
    expect([...LEGACY_APP_NAMES]).toEqual(['cyps', 'Cyps']);
  });

  it('reports a fresh install when no legacy data exists', () => {
    const fs = new MemoryFs();
    const result = migrateLegacyData({ targetDir: TARGET, legacyDirs: [LEGACY_LOWER], fs });
    expect(result.migrated).toBe(false);
    expect(describeMigration(result)).toMatch(/no legacy/i);
  });

  it('copies settings, credentials, history and executions from the Cyps folder', () => {
    const fs = new MemoryFs();
    fs.dirs.add(LEGACY_LOWER);
    fs.files.set(`${LEGACY_LOWER}/settings.json`, '{"theme":"dark"}');
    fs.files.set(`${LEGACY_LOWER}/credentials/deepseek.key`, 'encrypted-blob');
    fs.files.set(`${LEGACY_LOWER}/history/history.index.json`, '["a"]');
    fs.files.set(`${LEGACY_LOWER}/executions/runs.json`, '[]');

    const result = migrateLegacyData({ targetDir: TARGET, legacyDirs: [LEGACY_LOWER], fs });

    expect(result.migrated).toBe(true);
    expect(result.source).toBe(LEGACY_LOWER);
    expect(result.filesCopied).toBe(4);
    expect(fs.files.get(`${TARGET}/settings.json`)).toBe('{"theme":"dark"}');
    expect(fs.files.get(`${TARGET}/credentials/deepseek.key`)).toBe('encrypted-blob');
    expect(fs.files.get(`${TARGET}/history/history.index.json`)).toBe('["a"]');
    expect(fs.files.get(`${TARGET}/executions/runs.json`)).toBe('[]');
  });

  it('leaves the legacy folder untouched so it remains a backup', () => {
    const fs = new MemoryFs();
    fs.dirs.add(LEGACY_LOWER);
    fs.files.set(`${LEGACY_LOWER}/settings.json`, '{"a":1}');

    migrateLegacyData({ targetDir: TARGET, legacyDirs: [LEGACY_LOWER], fs });

    expect(fs.files.get(`${LEGACY_LOWER}/settings.json`)).toBe('{"a":1}');
    expect(fs.dirs.has(LEGACY_LOWER)).toBe(true);
  });

  it('never overwrites existing Pixel data', () => {
    const fs = new MemoryFs();
    fs.dirs.add(LEGACY_LOWER);
    fs.files.set(`${LEGACY_LOWER}/settings.json`, '{"legacy":true}');
    fs.dirs.add(TARGET);
    fs.files.set(`${TARGET}/settings.json`, '{"pixel":true}');

    const result = migrateLegacyData({ targetDir: TARGET, legacyDirs: [LEGACY_LOWER], fs });

    expect(result.migrated).toBe(false);
    expect(fs.files.get(`${TARGET}/settings.json`)).toBe('{"pixel":true}');
  });

  it('handles the capitalised legacy folder defensively', () => {
    const fs = new MemoryFs();
    fs.dirs.add(LEGACY_UPPER);
    fs.files.set(`${LEGACY_UPPER}/settings.json`, '{"upper":true}');

    const result = migrateLegacyData({
      targetDir: TARGET,
      legacyDirs: [LEGACY_LOWER, LEGACY_UPPER],
      fs,
    });

    expect(result.source).toBe(LEGACY_UPPER);
    expect(fs.files.get(`${TARGET}/settings.json`)).toBe('{"upper":true}');
  });

  it('prefers the lower-case folder, which is what the shipped build used', () => {
    const fs = new MemoryFs();
    fs.dirs.add(LEGACY_LOWER);
    fs.dirs.add(LEGACY_UPPER);
    fs.files.set(`${LEGACY_LOWER}/settings.json`, '{"lower":true}');
    fs.files.set(`${LEGACY_UPPER}/settings.json`, '{"upper":true}');

    const result = migrateLegacyData({
      targetDir: TARGET,
      legacyDirs: [LEGACY_LOWER, LEGACY_UPPER],
      fs,
    });

    expect(result.source).toBe(LEGACY_LOWER);
  });

  it('skips a partial legacy install without failing startup', () => {
    const fs = new MemoryFs();
    fs.dirs.add(LEGACY_LOWER);
    // A folder exists but there is no settings.json to migrate.
    const result = migrateLegacyData({ targetDir: TARGET, legacyDirs: [LEGACY_LOWER], fs });
    expect(result.migrated).toBe(false);
    expect(fs.files.size).toBe(0);
  });

  it('reports a copy error as a warning rather than throwing', () => {
    const fs = new MemoryFs();
    fs.dirs.add(LEGACY_LOWER);
    fs.files.set(`${LEGACY_LOWER}/settings.json`, '{}');
    const originalCopy = fs.copy.bind(fs);
    fs.copy = () => {
      throw new Error('EPERM');
    };

    const result = migrateLegacyData({ targetDir: TARGET, legacyDirs: [LEGACY_LOWER], fs });
    expect(result.migrated).toBe(false);
    expect(result.warnings.join(' ')).toContain('EPERM');
    fs.copy = originalCopy;
  });

  it('only migrates known state entries', () => {
    expect([...MIGRATED_ENTRIES]).toEqual([
      'settings.json',
      'credentials',
      'history',
      'executions',
    ]);
    expect(MIGRATED_ENTRIES).not.toContain('logs');
  });

  it('detects existing state via settings.json', () => {
    const fs = new MemoryFs();
    expect(hasExistingState(TARGET, fs)).toBe(false);
    fs.dirs.add(TARGET);
    fs.files.set(`${TARGET}/settings.json`, '{}');
    expect(hasExistingState(TARGET, fs)).toBe(true);
  });
});

/* ------------------------------------------------------------------ *
 * Startup logging
 * ------------------------------------------------------------------ */
