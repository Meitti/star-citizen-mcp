import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';
import { createWindowsBridge } from '../windows-bridge.mjs';

const root = fileURLToPath(new URL('../', import.meta.url));
const skip = process.platform !== 'win32';

test('the worker survives a rejected preflight without touching game controls', { skip }, async () => {
  const call = createWindowsBridge();
  const point = { x: 50, y: 50 };
  try {
    await assert.rejects(call('pilot_prepare', { frame: 'stale', aim: point, target: point, anchors: [point, point] }), /fresh cockpit image/);
    const status = await call('status');
    assert.equal(typeof status.running, 'boolean');
    assert.equal(typeof status.foreground, 'boolean');
  } finally {
    call.close();
  }
});

test('visual tracking matches a moved marker and rejects ambiguous or missing HUD features', { skip }, async () => {
  const script = String.raw`
$ErrorActionPreference = 'Stop'
$sources = [IO.File]::ReadAllText((Join-Path $env:SC_MCP_TEST_ROOT 'windows-game.cs'))
$sources += [Environment]::NewLine + [IO.File]::ReadAllText((Join-Path $env:SC_MCP_TEST_ROOT 'windows-pilot.cs'))
$sources += @'

public static class PilotFixture
{
    private static void Marker(Graphics g, int x, int y)
    {
        g.DrawRectangle(Pens.White, x - 5, y - 5, 10, 10);
        g.FillRectangle(Brushes.White, x + 2, y, 3, 3);
    }

    public static string Run()
    {
        using (var bitmap = new Bitmap(240, 160, PixelFormat.Format24bppRgb))
        using (var image = new PilotFrame(240, 160))
        using (Graphics drawing = Graphics.FromImage(bitmap))
        {
            drawing.Clear(Color.Black);
            Marker(drawing, 130, 90);
            Marker(drawing, 50, 40);
            image.Update(bitmap);
            var target = new PilotPatch(image, 130, 90);
            var anchor = new PilotPatch(image, 50, 40);
            drawing.Clear(Color.Black);
            Marker(drawing, 119, 93);
            Marker(drawing, 50, 40);
            image.Update(bitmap);
            int x = 130, y = 90;
            if (!anchor.StillAtReference(image) || !target.Find(image, ref x, ref y, 30) || x != 119 || y != 93)
                throw new Exception("Failed to identify the moving marker and the fixed HUD element.");
            Marker(drawing, 141, 88);
            image.Update(bitmap);
            if (target.Find(image, ref x, ref y, 30))
                throw new Exception("An ambiguous marker was accepted.");
            drawing.Clear(Color.Black);
            image.Update(bitmap);
            if (anchor.StillAtReference(image) || target.Find(image, ref x, ref y, 30))
                throw new Exception("An absent HUD feature or marker was accepted.");
        }
        return "tracker passed";
    }
}
'@
Add-Type -TypeDefinition $sources -ReferencedAssemblies 'System.Drawing.dll'
[PilotFixture]::Run()
`;
  const { stdout } = await promisify(execFile)('powershell.exe', [
    '-NoProfile', '-NonInteractive', '-EncodedCommand', Buffer.from(script, 'utf16le').toString('base64'),
  ], { env: { ...process.env, SC_MCP_TEST_ROOT: root }, windowsHide: true, timeout: 12_000 });
  assert.equal(stdout.trim(), 'tracker passed');
});
