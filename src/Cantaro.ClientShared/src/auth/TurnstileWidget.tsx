import { useEffect, useRef, useState, type RefObject } from 'react';

interface TurnstileApi {
  render: (container: HTMLElement, options: {
    sitekey: string;
    action: string;
    callback: (token: string) => void;
    'expired-callback': () => void;
    'error-callback': () => void;
  }) => string | number;
  reset: (widgetId?: string | number) => void;
  remove: (widgetId: string | number) => void;
}

declare global {
  interface Window {
    turnstile?: TurnstileApi;
  }
}

interface TurnstileConfiguration {
  enabled: boolean;
  siteKey?: string;
}

let turnstileScriptPromise: Promise<void> | undefined;

function loadTurnstileScript(): Promise<void> {
  if (window.turnstile) {
    return Promise.resolve();
  }

  if (turnstileScriptPromise) {
    return turnstileScriptPromise;
  }

  let script: HTMLScriptElement | undefined;
  turnstileScriptPromise = new Promise<void>((resolve, reject) => {
    script = document.createElement('script');
    script.src = 'https://challenges.cloudflare.com/turnstile/v0/api.js?render=explicit';
    script.async = true;
    script.defer = true;
    const failure = () => reject(new Error('Turnstile script failed to load.'));
    script.addEventListener('load', () => {
      if (window.turnstile) resolve();
      else failure();
    }, { once: true });
    script.addEventListener('error', failure, { once: true });
    document.head.appendChild(script);
  }).catch((error: unknown) => {
    turnstileScriptPromise = undefined;
    script?.remove();
    throw error;
  });

  return turnstileScriptPromise;
}

export interface TurnstileWidgetProps {
  action: string;
  onConfigured: (enabled: boolean) => void;
  onToken: (token: string | null) => void;
  resetKey?: number;
}

function useTurnstileConfiguration(onConfigured: (enabled: boolean) => void) {
  const configuredCallbackRef = useRef(onConfigured);
  const [configuration, setConfiguration] = useState<TurnstileConfiguration | null>(null);
  const [error, setError] = useState(false);

  useEffect(() => {
    configuredCallbackRef.current = onConfigured;
  }, [onConfigured]);

  useEffect(() => {
    const controller = new AbortController();
    void fetch('/api/auth/turnstile', { credentials: 'include', signal: controller.signal })
      .then(async (response) => {
        if (!response.ok) throw new Error('Turnstile configuration could not be loaded.');
        return response.json() as Promise<TurnstileConfiguration>;
      })
      .then((value) => {
        if (controller.signal.aborted) return;
        if (value.enabled && !value.siteKey) throw new Error('Turnstile site key is missing.');
        setConfiguration(value);
        configuredCallbackRef.current(value.enabled);
      })
      .catch(() => {
        if (controller.signal.aborted) return;
        setError(true);
        configuredCallbackRef.current(true);
      });

    return () => controller.abort();
  }, []);

  return { configuration, error };
}

function useTurnstileRenderer(
  configuration: TurnstileConfiguration | null,
  action: string,
  onToken: (token: string | null) => void,
  resetKey: number,
) {
  const containerRef = useRef<HTMLDivElement>(null);
  const widgetRef = useRef<string | number | undefined>(undefined);
  const tokenCallbackRef = useRef(onToken);
  const [error, setError] = useState(false);

  useEffect(() => {
    tokenCallbackRef.current = onToken;
  }, [onToken]);

  useEffect(() => {
    if (!configuration?.enabled || !configuration.siteKey || !containerRef.current) {
      return;
    }

    const siteKey = configuration.siteKey;

    let cancelled = false;
    setError(false);
    void loadTurnstileScript()
      .then(() => {
        if (cancelled || !containerRef.current || !window.turnstile) return;
        widgetRef.current = window.turnstile.render(containerRef.current, {
          sitekey: siteKey,
          action,
          callback: (token) => {
            if (cancelled) return;
            setError(false);
            tokenCallbackRef.current(token);
          },
          'expired-callback': () => {
            if (!cancelled) tokenCallbackRef.current(null);
          },
          'error-callback': () => {
            if (!cancelled) {
              setError(true);
              tokenCallbackRef.current(null);
            }
          },
        });
      })
      .catch(() => {
        if (cancelled) return;
        setError(true);
        tokenCallbackRef.current(null);
      });

    return () => {
      cancelled = true;
      if (widgetRef.current !== undefined) {
        window.turnstile?.remove(widgetRef.current);
        widgetRef.current = undefined;
      }
    };
  }, [action, configuration]);

  useEffect(() => {
    if (resetKey <= 0) return;
    if (window.turnstile && widgetRef.current !== undefined) {
      window.turnstile.reset(widgetRef.current);
      tokenCallbackRef.current(null);
    }
  }, [resetKey]);

  return { containerRef, error };
}

function TurnstileStatus({ container, failed, onRetry }: {
  container?: RefObject<HTMLDivElement | null>;
  failed: boolean;
  onRetry: () => void;
}) {
  return (
    <div className="space-y-2" aria-live="polite">
      {container && <div ref={container} />}
      {failed && (
        <div className="text-sm text-danger-content">
          <p>Bot protection could not load.</p>
          <button type="button" className="underline" onClick={onRetry}>Retry bot check</button>
        </div>
      )}
    </div>
  );
}

function TurnstileAttempt({
  action, onConfigured, onToken, resetKey = 0, onRetry,
}: TurnstileWidgetProps & { onRetry: () => void }) {
  const { configuration, error: configurationError } = useTurnstileConfiguration(onConfigured);
  const { containerRef, error: rendererError } = useTurnstileRenderer(configuration, action, onToken, resetKey);
  if (configuration?.enabled) {
    return <TurnstileStatus container={containerRef} failed={configurationError || rendererError} onRetry={onRetry} />;
  }
  if (configurationError) return <TurnstileStatus failed onRetry={onRetry} />;
  return null;
}

export function TurnstileWidget(props: TurnstileWidgetProps) {
  const [attempt, setAttempt] = useState(0);
  return (
    <TurnstileAttempt
      key={attempt}
      {...props}
      onRetry={() => {
        props.onToken(null);
        setAttempt((current) => current + 1);
      }}
    />
  );
}
