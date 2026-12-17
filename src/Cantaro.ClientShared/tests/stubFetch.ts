import { mock } from 'bun:test';

export function stubFetch(implementation: (...args: Parameters<typeof fetch>) => ReturnType<typeof fetch>) {
  const stub = Object.assign(mock(implementation), { preconnect: mock(() => {}) });
  globalThis.fetch = stub;
  return stub;
}
