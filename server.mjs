import { randomUUID } from 'node:crypto';
import { McpServer } from '@modelcontextprotocol/server';
import { serveStdio } from '@modelcontextprotocol/server/stdio';
import * as z from 'zod/v4';
import { createAutopilot } from './autopilot.mjs';
import { createWindowsBridge } from './windows-bridge.mjs';

const snapshotLifetimeMs = 90_000;
const pilotSnapshotLifetimeMs = 20_000;
const callWindows = createWindowsBridge();
const autopilot = createAutopilot(callWindows);
let stopGeneration = 0;

function disconnect() {
  stopGeneration++;
  autopilot.stop();
  callWindows.close();
}

process.stdin.once('end', disconnect);
process.stdin.once('close', disconnect);

function textResult(value, isError = false) {
  return {
    content: [{ type: 'text', text: typeof value === 'string' ? value : JSON.stringify(value) }],
    ...(isError ? { isError: true } : {}),
  };
}

function createServer() {
  const server = new McpServer(
    { name: 'star-citizen-local', version: '0.2.0-alpha.1' },
    { instructions: 'Use only for actions the player requested. Use fresh screenshots to target and verify input. For autopilot, verify a clear route in open space and first-person cockpit with a visible navigation marker. Autopilot steers toward the selected marker and holds that heading. The player controls speed and clearance. Stop the autopilot before other input. Shortcuts use the game’s default bindings.' },
  );
  let snapshot;
  let pending = Promise.resolve();
  const emptySchema = z.strictObject({});
  const readOnly = { readOnlyHint: true, openWorldHint: false };
  const gameAction = { readOnlyHint: false, destructiveHint: false, openWorldHint: true };

  // Serialize requests so a click cannot use a capture invalidated by another tool call.
  function run(handler, allowDuringPilot = false) {
    return (args, context) => {
      const result = pending.then(() => {
        if (context?.signal?.aborted) throw new Error('The request was cancelled.');
        if (autopilot.isActive() && !allowDuringPilot) {
          throw new Error('Stop the autopilot and wait for it to release control before sending other input.');
        }
        return handler(args, context);
      }).catch((error) => textResult(error.message, true));
      pending = result;
      return result;
    };
  }

  server.registerTool('game_status', {
    description: 'Check whether the Star Citizen game window is open and in the foreground.',
    inputSchema: emptySchema,
    annotations: readOnly,
  }, run(async () => textResult(await callWindows('status')), true));

  server.registerTool('focus_game', {
    description: 'Ask Windows to bring Star Citizen to the foreground. If Windows declines, the player can select the window.',
    inputSchema: emptySchema,
    annotations: { ...gameAction, idempotentHint: true, openWorldHint: false },
  }, run(async () => {
    snapshot = undefined;
    return textResult(await callWindows('focus'));
  }));

  server.registerTool('game_snapshot', {
    description: 'Capture the visible game area while Star Citizen is in the foreground. Returns a JPEG and its coordinate bounds and snapshot ID.',
    inputSchema: emptySchema,
    annotations: readOnly,
  }, run(() => capture(false), true));

  async function capture(interaction, focused = false) {
    snapshot = undefined;
    const { image, ...bounds } = await callWindows('snapshot', { interaction, focused });
    snapshot = { ...bounds, id: randomUUID(), capturedAt: performance.now() };
    return {
      content: [
        { type: 'text', text: JSON.stringify({ snapshotId: snapshot.id, width: snapshot.width, height: snapshot.height }) },
        { type: 'image', mimeType: 'image/jpeg', data: image },
      ],
    };
  }

  const imagePoint = z.strictObject({
    x: z.number().int().min(0).describe('Horizontal pixel in the latest game_snapshot.'),
    y: z.number().int().min(0).describe('Vertical pixel in the latest game_snapshot.'),
  });
  const startPilot = run(async ({ snapshotId, aim, target, anchors, holdSeconds, generation }, context) => {
    if (generation !== stopGeneration) throw new Error('Autopilot start was stopped before the preflight check.');
    if (snapshot?.id !== snapshotId || !snapshot.pilotFrame ||
      performance.now() - snapshot.capturedAt > pilotSnapshotLifetimeMs) {
      throw new Error('Take a new first-person game_snapshot before starting autopilot.');
    }
    const frame = snapshot.pilotFrame;
    snapshot = undefined;
    return textResult(await autopilot.start({ frame, aim, target, anchors }, holdSeconds, context?.signal));
  });

  server.registerTool('game_autopilot_start', {
    description: 'In a verified first-person cockpit with a clear path in open space, steer toward one visible navigation HUD marker. It checks two fixed HUD features, tracks the marker between small turns, and stops if the HUD, marker, or focus is lost. Speed stays under player control. Call game_autopilot_status for the result. Escape or game_autopilot_stop returns steering to the player.',
    inputSchema: z.strictObject({
      snapshotId: z.uuid().describe('A game_snapshot taken within the last 20 seconds.'),
      aim: imagePoint.describe('The center of the neutral flight reticle.'),
      target: imagePoint.describe('The center of a distinctive, visible navigation marker.'),
      anchors: z.tuple([imagePoint, imagePoint]).describe('Two separate, high-contrast cockpit HUD symbols that stay fixed when the ship turns.'),
      holdSeconds: z.number().int().min(0).max(60).default(0).describe('Seconds to keep the marker centered after alignment. Zero stops once aligned.'),
    }),
    annotations: gameAction,
  }, (args, context) => startPilot({ ...args, generation: stopGeneration }, context));

  server.registerTool('game_autopilot_status', {
    description: 'Read the current or last autopilot run state, heading offset, corrections, and stop reason.',
    inputSchema: emptySchema,
    annotations: readOnly,
  }, () => textResult(autopilot.status()));

  server.registerTool('game_autopilot_stop', {
    description: 'Cancel autopilot immediately. Any in-progress steering pulse releases its key before control is returned.',
    inputSchema: emptySchema,
    annotations: { ...gameAction, idempotentHint: true },
  }, () => {
    stopGeneration++;
    return textResult(autopilot.stop());
  });

  server.registerTool('game_inspect_interaction', {
    description: 'Hold F briefly while capturing the panel or item in view. With focused true, also hold the right mouse button to focus the panel.',
    inputSchema: z.strictObject({ focused: z.boolean().default(false) }),
    annotations: gameAction,
  }, run(({ focused }) => capture(true, focused)));

  server.registerTool('game_click_focused_panel', {
    description: 'Hold F and the right mouse button to focus the current panel, move the mouse by a short relative offset, and left click. Inspect the focused panel first.',
    inputSchema: z.strictObject({
      x: z.number().int().min(-600).max(600),
      y: z.number().int().min(-600).max(600),
    }),
    annotations: gameAction,
  }, run(async (args) => {
    snapshot = undefined;
    return textResult(await callWindows('panel', args));
  }));

  const snapshotPoint = z.strictObject({
    snapshotId: z.uuid(),
    ...imagePoint.shape,
  });

  async function pointAction(action, { snapshotId, x, y, ...details }) {
    if (!snapshot || snapshot.id !== snapshotId || performance.now() - snapshot.capturedAt > snapshotLifetimeMs) {
      return textResult('Capture the game again before sending pointer input.', true);
    }
    const { width, height, nativeWidth, nativeHeight, window, left, top } = snapshot;
    if (x >= width || y >= height) return textResult('The point is outside the captured game area.', true);
    snapshot = undefined;
    return textResult(await callWindows(action, {
      window, left, top, nativeWidth, nativeHeight, ...details,
      x: Math.floor((x + 0.5) * nativeWidth / width),
      y: Math.floor((y + 0.5) * nativeHeight / height),
    }));
  }

  server.registerTool('game_click', {
    description: 'Click at a point observed in the latest game_snapshot. Defaults to a left click. Capture again after any click.',
    inputSchema: snapshotPoint.extend({
      button: z.enum(['left', 'right']).default('left'),
      durationMs: z.number().int().min(40).max(5000).default(55),
    }),
    annotations: gameAction,
  }, run((args) => pointAction('click', args)));

  server.registerTool('game_scroll', {
    description: 'Scroll on a game menu or map at a point observed in the latest game_snapshot. Use negative steps for down and positive steps for up.',
    inputSchema: snapshotPoint.extend({ steps: z.number().int().min(-12).max(12).refine((steps) => steps !== 0) }),
    annotations: gameAction,
  }, run((args) => pointAction('scroll', args)));

  server.registerTool('game_shortcut', {
    description: 'Press a default interface shortcut: mobiGlas (F1), starmap (F2), game menu/back (Escape), camera (F4), free_look (Z), set_route (R with a map destination selected), or map_pin (T, while pointing at a location in the map).',
    inputSchema: z.strictObject({ action: z.enum(['mobiglas', 'starmap', 'menu', 'set_route', 'camera', 'free_look', 'map_pin']) }),
    annotations: gameAction,
  }, run(async ({ action }) => {
    snapshot = undefined;
    return textResult(await callWindows('shortcut', { action }));
  }));

  server.registerTool('game_destination_text', {
    description: 'Type a location name when the observed starmap search box is focused.',
    inputSchema: z.strictObject({ text: z.string().regex(/^[A-Za-z0-9 -]{1,64}$/) }),
    annotations: gameAction,
  }, run(async ({ text }) => {
    snapshot = undefined;
    return textResult(await callWindows('destination', { text }));
  }));

  server.registerTool('game_flight_control', {
    description: 'Send one short default flight input while the game is foreground. Confirm the live cockpit state first, and use quantum_jump only while in QT mode on a verified locked destination.',
    inputSchema: z.strictObject({
      action: z.enum([
        'flight_ready', 'thrusters', 'contact_atc', 'landing_gear', 'auto_land', 'master_mode', 'operator_mode',
        'pitch_up', 'pitch_down', 'yaw_left', 'yaw_right', 'roll_left', 'roll_right',
        'up', 'down', 'forward', 'reverse', 'left', 'right', 'brake', 'cruise', 'ping',
        'light_amplification', 'quantum_jump',
      ]),
      durationMs: z.number().int().min(40).max(5000).default(80),
    }),
    annotations: gameAction,
  }, run(async ({ action, durationMs }) => {
    snapshot = undefined;
    return textResult(await callWindows('flight', { action, durationMs }));
  }));

  server.registerTool('game_flight_aim', {
    description: 'Nudge the virtual flight stick using a bounded relative mouse movement, then return it by the opposite movement. Use only in the cockpit with menus closed.',
    inputSchema: z.strictObject({
      x: z.number().int().min(-400).max(400),
      y: z.number().int().min(-400).max(400),
      durationMs: z.number().int().min(40).max(5000),
    }),
    annotations: gameAction,
  }, run(async (args) => {
    snapshot = undefined;
    return textResult(await callWindows('aim', args));
  }));

  server.registerTool('game_flight_speed', {
    description: 'Step the flight speed limiter with Left Alt and the mouse wheel without moving the flight cursor. Use negative steps to reduce the limit and positive steps to increase it. Verify the resulting limit in the cockpit.',
    inputSchema: z.strictObject({ steps: z.number().int().min(-12).max(12).refine((steps) => steps !== 0) }),
    annotations: gameAction,
  }, run(async (args) => {
    snapshot = undefined;
    return textResult(await callWindows('flight_speed', args));
  }));

  server.registerTool('game_character_control', {
    description: 'Use a default walking or interaction control. Use exit_seat only when the ship is parked. Confirm the interaction prompt before pressing interact.',
    inputSchema: z.strictObject({
      action: z.enum(['forward', 'reverse', 'left', 'right', 'interact', 'use_panel', 'exit_seat', 'jump_forward', 'flashlight', 'inventory', 'sprint']),
      durationMs: z.number().int().min(40).max(5000).default(80),
    }),
    annotations: gameAction,
  }, run(async (args) => {
    snapshot = undefined;
    return textResult(await callWindows('character', args));
  }));

  server.registerTool('game_look', {
    description: 'Move the camera by a bounded relative mouse amount while on foot or in the external free-look camera. Use game_flight_aim to steer a ship.',
    inputSchema: z.strictObject({
      x: z.number().int().min(-1200).max(1200),
      y: z.number().int().min(-1200).max(1200),
    }),
    annotations: gameAction,
  }, run(async (args) => {
    snapshot = undefined;
    return textResult(await callWindows('look', args));
  }));
  return server;
}

await serveStdio(createServer);
