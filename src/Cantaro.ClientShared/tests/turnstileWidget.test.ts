import { expect, mock, test } from 'bun:test';
import { act, createElement } from 'react';
import { TurnstileWidget } from '../src/auth/TurnstileWidget';
import { createTestRoot } from './testDom';
import { stubFetch } from './stubFetch';

test('a failed Turnstile script is removed and the retry loads a new script', async () => {
  const { root, container, window, cleanup } = createTestRoot({ turnstile: undefined });
  const originalFetch = globalThis.fetch;
  stubFetch(async () =>
    Response.json({ enabled: true, siteKey: 'test-key' }));
  const render = mock(() => 'widget');
  const onToken = mock();
  try {
    await act(async () => root.render(createElement(TurnstileWidget, {
      action: 'login', onConfigured: mock(), onToken,
    })));
    const scripts = () => Array.from(window.document.querySelectorAll('script'));
    const first = scripts()[0]!;
    await act(async () => first.dispatchEvent(new window.Event('error')));
    expect(scripts()).toHaveLength(0);
    expect(onToken).toHaveBeenLastCalledWith(null);

    const retry = container.querySelector('button')!;
    expect(retry.textContent).toBe('Retry bot check');
    await act(async () => retry.dispatchEvent(new window.Event('click', { bubbles: true })));
    expect(scripts()).toHaveLength(1);
    expect(scripts()[0]).not.toBe(first);

    globalThis.window.turnstile = { render, reset: mock(), remove: mock() };
    await act(async () => scripts()[0]!.dispatchEvent(new window.Event('load')));
    expect(render).toHaveBeenCalledTimes(1);
    expect(container.querySelector('button')).toBeNull();
  } finally {
    await cleanup();
    globalThis.fetch = originalFetch;
  }
});
