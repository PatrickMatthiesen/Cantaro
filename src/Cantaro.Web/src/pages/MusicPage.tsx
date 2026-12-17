import { MusicHomeDashboard } from '../music/MusicHomeDashboard';
import { MusicLibraryPanel } from '../music/MusicLibraryPanel';
import { MusicPageShell } from '../music/MusicPageShell';
import { MusicPlatformsPage } from '../music/MusicPlatformsPage';
import { useConnectedMusicPlatforms } from '../music/useConnectedMusicPlatforms';

export function MusicRootPage() {
  const { connectedPlatformIds, isCheckingConnectedAccounts } = useConnectedMusicPlatforms();

  if (isCheckingConnectedAccounts) {
    return (
      <MusicPageShell>
        <div className="flex min-h-[360px] items-center justify-center border-y border-border-subtle bg-surface">
          <div className="flex items-center gap-3 text-sm font-semibold text-content-muted">
            <span className="h-2.5 w-2.5 animate-pulse rounded-full bg-personal-accent" aria-hidden />
            Checking connected platforms
          </div>
        </div>
      </MusicPageShell>
    );
  }

  return connectedPlatformIds.length > 0 ? (
    <MusicLibraryPanel>
      {(library) => <MusicHomeDashboard library={library} />}
    </MusicLibraryPanel>
  ) : (
    <MusicPlatformsPage />
  );
}
