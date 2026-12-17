import { useMemo, useState } from 'react';
import { Outlet } from '@tanstack/react-router';
import type { GlobalHeadingState } from '../components/AppShell';
import { MediaPageShell } from './MediaPageShell';
import { MediaShellContext } from './mediaShellContext';

const defaultMediaHeading: GlobalHeadingState = {
  eyebrow: 'Cantaro · Media',
  title: 'Media',
};

function MediaSectionHeader({ heading }: { heading: GlobalHeadingState }) {
  if (heading.hidden) {
    return null;
  }

  return (
    <header className="mb-6 flex flex-wrap items-end justify-between gap-3">
      <div>
        <p className="text-sm font-semibold text-content-muted">{heading.eyebrow}</p>
        <h1 className="mt-1 text-3xl font-black text-content sm:text-4xl">{heading.title}</h1>
        {heading.details?.map((detail) => (
          <p key={detail} className="mt-1 text-sm text-content-muted">{detail}</p>
        ))}
      </div>
    </header>
  );
}

export function MediaLayout() {
  const [heading, setHeading] = useState(defaultMediaHeading);
  const contextValue = useMemo(() => ({ setHeading }), [setHeading]);

  return (
    <MediaPageShell>
      <MediaShellContext.Provider value={contextValue}>
        <MediaSectionHeader heading={heading} />
        <div className="space-y-5">
          <Outlet />
        </div>
      </MediaShellContext.Provider>
    </MediaPageShell>
  );
}
