import { useEffect } from 'react';
import { MediaProviderIcon, mediaProviderCatalog, mediaProviderPanelId, ProviderPanel } from '@cantaro/client-shared/media';

interface MediaProvidersPageProps {
  hash?: string;
}

function MediaProvidersHeader() {
  return (
    <header className="border-y border-border-subtle py-7">
      <div className="max-w-2xl">
        <p className="text-sm font-semibold text-personal-accent">Connections</p>
        <h1 className="mt-2 text-3xl font-black tracking-tight text-content sm:text-4xl">Media providers</h1>
        <p className="mt-3 text-sm leading-6 text-content-muted">
          Connect a tracking service to bring its library and progress into Cantaro. Your saved
          Cantaro library remains available when a provider cannot be reached.
        </p>
      </div>
    </header>
  );
}

export function MediaProvidersPage({ hash = '' }: MediaProvidersPageProps) {
  useEffect(() => {
    const encodedId = hash.startsWith('#') ? hash.slice(1) : hash;
    if (!encodedId) return;

    let panelId: string;
    try {
      panelId = decodeURIComponent(encodedId);
    } catch {
      return;
    }

    const provider = mediaProviderCatalog.find((item) => mediaProviderPanelId(item.id) === panelId);
    if (!provider) return;

    const target = document.getElementById(panelId);
    if (!(target instanceof HTMLElement)) return;

    target.scrollIntoView({ block: 'start', behavior: 'instant' });
    target.focus({ preventScroll: true });
  }, [hash]);

  return (
    <div className="mx-auto max-w-5xl">
      <MediaProvidersHeader />

      <section className="divide-y divide-border-subtle border-b border-border-subtle" aria-label="Media provider accounts">
        {mediaProviderCatalog.map((provider) => (
          <div
            key={provider.id}
            id={mediaProviderPanelId(provider.id)}
            tabIndex={-1}
            role="region"
            aria-label={`${provider.name} connection`}
            className="scroll-mt-6 focus-visible:outline-2 focus-visible:outline-focus"
          >
            <ProviderPanel
              providerId={provider.id}
              name={provider.name}
              icon={<MediaProviderIcon providerId={provider.iconId} className="h-12 w-12" aria-hidden />}
              description={provider.description}
            />
          </div>
        ))}
      </section>
    </div>
  );
}
