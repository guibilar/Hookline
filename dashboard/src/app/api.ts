import { HttpErrorResponse } from '@angular/common/http';
import { DestroyRef, Injectable, inject, signal } from '@angular/core';

export interface Endpoint {
  id: string;
  url: string;
  description: string;
  enabled: boolean;
  maxConcurrency: number;
  eventTypes: string[];
  consecutiveFailures: number;
  circuit: 'closed' | 'open' | 'half_open';
  circuitOpenUntil: string | null;
  pendingCount: number;
  deadCount: number;
}

export interface Delivery {
  id: string;
  eventId: string;
  eventType: string;
  endpointId: string;
  url: string;
  status: 'pending' | 'succeeded' | 'dead';
  attemptCount: number;
  nextAttemptAt: string | null;
  createdAt: string;
  completedAt: string | null;
  lastStatusCode: number | null;
  lastError: string | null;
}

export interface Attempt {
  id: string;
  deliveryId: string;
  startedAt: string;
  durationMs: number;
  statusCode: number | null;
  error: string | null;
  responseBody: string | null;
}

export interface EventDetail {
  id: string;
  type: string;
  body: string;
  traceId: string | null;
  createdAt: string;
  deliveries: Delivery[];
  attempts: Attempt[];
}

/** The API key. It stays in this browser tab only. */
@Injectable({ providedIn: 'root' })
export class Session {
  readonly key = signal(sessionStorage.getItem('hookline-key') ?? '');
  readonly rejected = signal(false);

  signIn(key: string) {
    sessionStorage.setItem('hookline-key', key);
    this.rejected.set(false);
    this.key.set(key);
  }

  signOut() {
    sessionStorage.removeItem('hookline-key');
    this.key.set('');
  }

  reject() {
    this.signOut();
    this.rejected.set(true);
  }
}

/** The first problem that the API names, or a general text. */
export function errorText(e: unknown): string {
  if (e instanceof HttpErrorResponse) {
    const first = Object.values(e.error?.errors ?? {})[0] as string[] | undefined;
    return first?.[0] ?? e.error?.detail ?? (e.status === 0 ? 'The API does not answer.' : `The API answered ${e.status}.`);
  }
  return 'The request failed.';
}

/** A second click on "Replay" gets the answer 409: the delivery is in the queue already, and that is the goal. */
export const isInQueue = (e: unknown) => e instanceof HttpErrorResponse && e.status === 409;

/** Runs the function now and every 3 seconds, until the component is destroyed. */
export function poll(load: () => void) {
  const timer = setInterval(() => document.hidden || load(), 3000);
  inject(DestroyRef).onDestroy(() => clearInterval(timer));
}

export const STATUS_LABEL = { pending: 'Waiting', succeeded: 'Delivered', dead: 'Dead' } as const;

/** The URL without the scheme: "https://" is in every row and hides the part that is different. */
export const shortUrl = (url: string) => url.replace(/^https:\/\//, '');

/** "12 s ago" or "in 3 min". */
export function relative(time: string): string {
  const seconds = Math.round((Date.parse(time) - Date.now()) / 1000);
  const size = Math.abs(seconds);
  if (size < 2) return 'now';
  const [n, unit] =
    size < 60 ? [size, 's'] : size < 3600 ? [Math.round(size / 60), 'min'] : size < 86400 ? [Math.round(size / 3600), 'h'] : [Math.round(size / 86400), 'd'];
  return seconds < 0 ? `${n}\u00a0${unit} ago` : `in ${n}\u00a0${unit}`;
}

/** An error code of the API in words. */
export function answer(statusCode: number | null, error: string | null): string {
  if (statusCode) return `HTTP ${statusCode}`;
  if (error === 'timeout') return 'No answer in time';
  if (error === 'secret_unreadable') return 'Secret not readable: make a new one';
  if (error === 'blocked_address') return 'Private address blocked';
  if (error?.startsWith('connection: ')) return `No connection (${error.slice(12)})`;
  return error ?? '';
}
