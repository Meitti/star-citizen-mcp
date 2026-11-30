import assert from 'node:assert/strict';
import { test } from 'node:test';
import { setTimeout as sleep } from 'node:timers/promises';
import { createAutopilot } from '../autopilot.mjs';

const linedUp = { aligned: true, offsetX: 0.001, offsetY: 0, correction: false };
const turning = { aligned: false, offsetX: 0.018, offsetY: 0, correction: true };

async function waitFor(pilot, state) {
  for (let i = 0; i < 100 && pilot.status().state !== state; i++) await sleep(25);
  assert.equal(pilot.status().state, state);
  return pilot.status();
}

test('alignment waits for three stable readings and releases control', async () => {
  const steps = [turning, linedUp, linedUp, linedUp];
  const calls = [];
  const pilot = createAutopilot(async (action) => {
    calls.push(action);
    if (action === 'pilot_prepare') return turning;
    if (action === 'pilot_step') return steps.shift();
  });
  await pilot.start({}, 0);
  const result = await waitFor(pilot, 'completed');
  assert.equal(result.corrections, 1);
  assert.equal(result.offsetX, linedUp.offsetX);
  assert.deepEqual(calls, ['pilot_prepare', 'pilot_step', 'pilot_step', 'pilot_step', 'pilot_step', 'pilot_release']);
});

test('cancellation during a correction waits for the key to release and sends no more steps', async () => {
  const calls = [];
  let notifyStep, finishStep;
  const inStep = new Promise((resolve) => { notifyStep = resolve; });
  const stepDone = new Promise((resolve) => { finishStep = resolve; });
  const pilot = createAutopilot(async (action) => {
    calls.push(action);
    if (action === 'pilot_prepare') return turning;
    if (action === 'pilot_step') {
      notifyStep();
      await stepDone;
      return turning;
    }
  });
  await pilot.start({}, 10);
  await inStep;
  assert.equal(pilot.stop().state, 'stopping');
  assert.equal(pilot.isActive(), true);
  finishStep();
  await waitFor(pilot, 'stopped');
  assert.deepEqual(calls, ['pilot_prepare', 'pilot_step', 'pilot_release']);
});

test('a tracking error during heading hold stops the run and releases control', async () => {
  let steps = 0;
  let released = false;
  const pilot = createAutopilot(async (action) => {
    if (action === 'pilot_release') {
      released = true;
      return;
    }
    if (action === 'pilot_step' && ++steps > 3) throw new Error('Marker lost.');
    return linedUp;
  });
  await pilot.start({}, 1);
  await waitFor(pilot, 'holding');
  const result = await waitFor(pilot, 'stopped');
  assert.equal(result.reason, 'Marker lost.');
  assert.equal(released, true);
});
