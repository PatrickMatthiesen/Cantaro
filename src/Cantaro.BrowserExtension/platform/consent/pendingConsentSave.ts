import type { ConsentChoices } from './consentRepository';

const PENDING_CONSENT_STORAGE_KEY = 'cantaro.pendingConsentSave.v1';
const PENDING_CONSENT_TTL_MS = 60_000;

export interface PendingConsentSave extends ConsentChoices {
  baseUrl: string;
  expiresAt: number;
}

let inMemoryPending: PendingConsentSave | null = null;

export async function recordPendingConsentSave(
  baseUrl: string,
  choices: ConsentChoices,
): Promise<void> {
  const pending: PendingConsentSave = {
    baseUrl,
    watchTracking: choices.watchTracking,
    catalogCollection: choices.catalogCollection,
    musicLyrics: choices.musicLyrics,
    expiresAt: Date.now() + PENDING_CONSENT_TTL_MS,
  };
  inMemoryPending = pending;
  await browser.storage?.session?.set?.({ [PENDING_CONSENT_STORAGE_KEY]: pending }).catch(() => undefined);
}

export async function clearPendingConsentSave(): Promise<void> {
  inMemoryPending = null;
  await browser.storage?.session?.remove?.(PENDING_CONSENT_STORAGE_KEY).catch(() => undefined);
}

export async function takePendingConsentSave(): Promise<PendingConsentSave | null> {
  let candidate = inMemoryPending;
  if (!candidate && browser.storage?.session?.get) {
    const stored = await browser.storage.session.get(PENDING_CONSENT_STORAGE_KEY).catch(() => ({}));
    const raw = (stored as Record<string, unknown>)[PENDING_CONSENT_STORAGE_KEY];
    if (raw && typeof raw === 'object'
      && typeof (raw as PendingConsentSave).baseUrl === 'string'
      && typeof (raw as PendingConsentSave).expiresAt === 'number') {
      candidate = raw as PendingConsentSave;
    }
  }
  await clearPendingConsentSave();
  if (!candidate || candidate.expiresAt < Date.now()) return null;
  return candidate;
}
