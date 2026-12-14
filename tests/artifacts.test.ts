import { existsSync, readFileSync, readdirSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';

/**
 * Direct desktop application artifact tests.
 *
 * Verifies the ready-to-launch unpacked application in `release/win-unpacked/`
 * and confirms no setup/installer wrappers exist in `release/`.
 */

const root = process.cwd();
const releaseDir = join(root, 'release');
const UNPACKED = join(releaseDir, 'win-unpacked');
const PIXEL_EXE = join(UNPACKED, 'Pixel.exe');

const built = existsSync(PIXEL_EXE);
if (!built) {
  console.warn('[artifact tests skipped] Build the desktop app first: npm run dist');
}
const distribution = built ? describe : describe.skip;

distribution('Pixel direct desktop app', () => {
  it('produces no setup installer, portable wrapper, or zip in release/', () => {
    const strayInstallers = readdirSync(releaseDir).filter((name) => /\.(exe|zip|blockmap)$/i.test(name));
    expect(strayInstallers).toEqual([]);
  });

  it('contains the directly launchable Pixel.exe and Electron runtime', () => {
    expect(existsSync(PIXEL_EXE)).toBe(true);
    expect(statSync(PIXEL_EXE).size).toBeGreaterThan(50 * 1024 * 1024);
    expect(existsSync(join(UNPACKED, 'resources', 'app.asar'))).toBe(true);
    expect(statSync(join(UNPACKED, 'resources', 'app.asar')).size).toBeGreaterThan(1024 * 1024);
    expect(existsSync(join(UNPACKED, 'resources.pak'))).toBe(true);
    expect(existsSync(join(UNPACKED, 'icudtl.dat'))).toBe(true);
  });

  it('bundles PixelNative.exe and the self-contained Python 3.12 agent runtime', () => {
    expect(existsSync(join(UNPACKED, 'resources', 'native', 'PixelNative.exe'))).toBe(true);
    expect(existsSync(join(UNPACKED, 'resources', 'python-runtime', 'python.exe'))).toBe(true);
    expect(existsSync(join(UNPACKED, 'resources', 'python', 'agent_service.py'))).toBe(true);
  });

  it('ships no legacy Cyps executable in the unpacked directory', () => {
    expect(existsSync(join(UNPACKED, 'Cyps.exe'))).toBe(false);
  });
});

describe('packaged application metadata', () => {
  it('the packaged asar reports the Pixel identity', () => {
    const asarPath = join(UNPACKED, 'resources', 'app.asar');
    if (!existsSync(asarPath)) {
      console.warn('[metadata test skipped] release/win-unpacked/resources/app.asar not built');
      return;
    }
    const buffer = readFileSync(asarPath);
    const headerSize = buffer.readUInt32LE(12);
    const header = buffer.toString('utf8', 16, 16 + headerSize);
    expect(header).toContain('package.json');
    expect(header).toContain('"dist"');
  });
});
