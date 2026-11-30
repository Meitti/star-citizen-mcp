import { spawn } from 'node:child_process';
import { join } from 'node:path';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';

const helperPath = fileURLToPath(new URL('./windows-game.cs', import.meta.url));
const pilotPath = fileURLToPath(new URL('./windows-pilot.cs', import.meta.url));
const powerShell = join(process.env.SystemRoot ?? 'C:\\Windows', 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');

const workerScript = String.raw`
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
try {
    $sources = [IO.File]::ReadAllText($env:SC_MCP_HELPER_PATH) + [Environment]::NewLine + [IO.File]::ReadAllText($env:SC_MCP_PILOT_PATH)
    Add-Type -TypeDefinition $sources -ReferencedAssemblies 'System.Drawing.dll'
    while ($null -ne ($line = [Console]::ReadLine())) {
        $manual = $false
        try {
            $request = ConvertFrom-Json -InputObject $line
            $argsObject = $request.args
            $action = $request.action
            if ($action -notin 'status', 'pilot_prepare', 'pilot_step', 'pilot_release' -and ($action -ne 'snapshot' -or $argsObject.interaction)) {
                [StarCitizenWindow]::BeginManualInput()
                $manual = $true
            }
            $result = switch ($action) {
                'status' { [StarCitizenWindow]::Status($false) }
                'focus' { [StarCitizenWindow]::Status($true) }
                'snapshot' { [StarCitizenWindow]::Capture($argsObject.interaction, $argsObject.focused) }
                'panel' { [StarCitizenWindow]::ClickFocusedPanel($argsObject.x, $argsObject.y) }
                'shortcut' { [StarCitizenWindow]::Shortcut($argsObject.action) }
                'destination' { [StarCitizenWindow]::TypeDestination($argsObject.text) }
                'flight' { [StarCitizenWindow]::FlightControl($argsObject.action, $argsObject.durationMs) }
                'flight_speed' { [StarCitizenWindow]::FlightSpeed($argsObject.steps) }
                'character' { [StarCitizenWindow]::CharacterControl($argsObject.action, $argsObject.durationMs) }
                'aim' { [StarCitizenWindow]::Aim($argsObject.x, $argsObject.y, $argsObject.durationMs) }
                'look' { [StarCitizenWindow]::Look($argsObject.x, $argsObject.y) }
                'pilot_prepare' {
                    [StarCitizenWindow]::PreparePilot($argsObject.frame, $argsObject.aim.x, $argsObject.aim.y,
                        $argsObject.target.x, $argsObject.target.y, $argsObject.anchors[0].x, $argsObject.anchors[0].y,
                        $argsObject.anchors[1].x, $argsObject.anchors[1].y)
                }
                'pilot_step' { [StarCitizenWindow]::PilotStep() }
                'pilot_release' { [StarCitizenWindow]::ReleasePilot() }
                'click' {
                    [StarCitizenWindow]::Click(
                        $argsObject.window, $argsObject.left, $argsObject.top,
                        $argsObject.nativeWidth, $argsObject.nativeHeight, $argsObject.x, $argsObject.y,
                        $argsObject.button, $argsObject.durationMs
                    )
                }
                'scroll' {
                    [StarCitizenWindow]::Scroll(
                        $argsObject.window, $argsObject.left, $argsObject.top,
                        $argsObject.nativeWidth, $argsObject.nativeHeight, $argsObject.x, $argsObject.y, $argsObject.steps
                    )
                }
                default { throw 'Unknown Star Citizen MCP action.' }
            }
            $response = @{ value = $result }
        } catch {
            $response = @{ error = $_.Exception.GetBaseException().Message }
        } finally {
            if ($manual) { [StarCitizenWindow]::EndManualInput() }
        }
        [Console]::WriteLine((ConvertTo-Json -InputObject $response -Compress -Depth 6))
    }
} catch {
    [Console]::Error.WriteLine($_.Exception.GetBaseException().Message)
    exit 1
} finally {
    if ('StarCitizenWindow' -as [type]) { [void][StarCitizenWindow]::ReleasePilot() }
}
`;

export function createWindowsBridge() {
  let worker;
  let closed = false;
  let pending = Promise.resolve();

  function start() {
    if (process.platform !== 'win32') throw new Error('The Star Citizen desktop helper requires Windows.');
    const child = spawn(powerShell, ['-NoLogo', '-NoProfile', '-NonInteractive', '-EncodedCommand',
      Buffer.from(workerScript, 'utf16le').toString('base64')], {
      env: { ...process.env, SC_MCP_HELPER_PATH: helperPath, SC_MCP_PILOT_PATH: pilotPath },
      windowsHide: true,
      stdio: ['pipe', 'pipe', 'pipe'],
    });
    const connection = { child, request: null, stderr: '' };
    const output = createInterface({ input: child.stdout });
    const fail = (error) => {
      if (worker === connection) worker = undefined;
      connection.request?.finish(error);
      child.stdin.destroy();
    };
    output.on('line', (line) => {
      if (!connection.request) return;
      try {
        const response = JSON.parse(line);
        connection.request.finish(response.error ? new Error(response.error) : null, response.value);
      } catch {
        fail(new Error('The Windows helper returned an invalid response.'));
      }
    });
    child.stderr.setEncoding('utf8').on('data', (chunk) => {
      connection.stderr = (connection.stderr + chunk).slice(-4096);
    });
    child.on('error', fail);
    child.stdin.on('error', fail);
    child.on('close', (code) => {
      output.close();
      fail(new Error(connection.stderr.trim() || `Windows helper exited (${code}).`));
    });
    return connection;
  }

  function send(action, args) {
    if (closed) throw new Error('The MCP connection is closing.');
    const connection = worker ??= start();
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        if (worker === connection) worker = undefined;
        connection.child.stdin.end();
        connection.request?.finish(new Error('Windows did not respond in time.'));
      }, 12_000);
      connection.request = {
        finish(error, value) {
          clearTimeout(timer);
          connection.request = null;
          if (error) reject(error);
          else resolve(value);
        },
      };
      connection.child.stdin.write(`${JSON.stringify({ action, args })}\n`);
    });
  }

  function call(action, args = {}) {
    const result = pending.then(() => send(action, args));
    pending = result.catch(() => {});
    return result;
  }

  call.close = () => {
    closed = true;
    worker?.child.stdin.end();
  };
  return call;
}
