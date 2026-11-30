import { randomUUID } from 'node:crypto';
import { performance } from 'node:perf_hooks';
import { setTimeout as sleep } from 'node:timers/promises';

const alignmentTimeoutMs = 18_000;
const settleMs = 175;
const stableFrames = 3;

export function createAutopilot(callWindows) {
  let flight;
  let latest = { state: 'idle' };

  function status() {
    return { ...latest };
  }

  async function start(points, holdSeconds, signal) {
    if (flight) throw new Error('Stop the ongoing autopilot before starting another.');
    if (signal?.aborted) throw new Error('Autopilot start was cancelled.');
    const session = { id: randomUUID(), abort: new AbortController(), holdSeconds, corrections: 0 };
    flight = session;
    latest = { id: session.id, state: 'checking', holdSeconds, corrections: 0 };
    const cancelStart = () => session.abort.abort();
    signal?.addEventListener('abort', cancelStart, { once: true });
    let prepared = false;
    try {
      const reading = await callWindows('pilot_prepare', points);
      prepared = true;
      if (session.abort.signal.aborted) throw new Error('Autopilot start was cancelled.');
      latest = { ...latest, state: 'aligning', offsetX: reading.offsetX, offsetY: reading.offsetY };
      void fly(session);
      return status();
    } catch (error) {
      try {
        if (prepared) await callWindows('pilot_release');
      } finally {
        flight = undefined;
        latest = { ...latest, state: 'stopped', reason: error.message };
      }
      throw error;
    } finally {
      signal?.removeEventListener('abort', cancelStart);
    }
  }

  async function fly(session) {
    const { signal } = session.abort;
    const alignBy = performance.now() + alignmentTimeoutMs;
    let holdUntil;
    let stable = 0;
    let state = 'completed';
    let reason = 'Marker aligned.';
    try {
      while (!signal.aborted) {
        await sleep(settleMs, undefined, { signal });
        const now = performance.now();
        if (holdUntil === undefined && now >= alignBy) {
          throw new Error('The marker did not align before the time limit.');
        }
        if (holdUntil !== undefined && now >= holdUntil) {
          if (stable < stableFrames) throw new Error('The marker was out of alignment when the hold interval ended.');
          reason = 'The heading hold interval ended with the marker aligned.';
          break;
        }
        const reading = await callWindows('pilot_step');
        if (signal.aborted) break;
        session.corrections += Number(reading.correction);
        stable = reading.aligned ? stable + 1 : 0;
        latest = {
          ...latest,
          offsetX: reading.offsetX,
          offsetY: reading.offsetY,
          corrections: session.corrections,
        };
        if (holdUntil === undefined && stable >= stableFrames) {
          if (session.holdSeconds === 0) break;
          holdUntil = performance.now() + session.holdSeconds * 1000;
          latest.state = 'holding';
        }
      }
    } catch (error) {
      state = 'stopped';
      reason = error.message;
    } finally {
      if (signal.aborted) {
        state = 'stopped';
        reason = 'Stopped by the player.';
      }
      try {
        await callWindows('pilot_release');
      } catch (error) {
        state = 'stopped';
        reason = `${reason} The helper reported: ${error.message}`;
      } finally {
        latest = { ...latest, state, reason, corrections: session.corrections };
        flight = undefined;
      }
    }
  }

  function stop() {
    if (flight) {
      latest = { ...latest, state: 'stopping' };
      flight.abort.abort();
    }
    return status();
  }

  return { start, status, stop, isActive: () => flight !== undefined };
}
