import { Fragment } from 'react';
import { Link } from '@tanstack/react-router';
import type { MusicLibrarySongArtistCredit } from '@cantaro/client-shared/music';

export function ArtistName({ credit }: { credit: MusicLibrarySongArtistCredit }) {
  const name = credit.creditedName || credit.name;
  return credit.artistId ? (
    <Link
      to="/music/artists/$artistId"
      params={{ artistId: credit.artistId }}
      className="relative hover:underline focus-visible:outline-2 focus-visible:outline-focus"
    >
      {name}
    </Link>
  ) : name;
}

export function ArtistNames({ credits, fallback }: { credits?: MusicLibrarySongArtistCredit[]; fallback?: string }) {
  if (!credits?.length) return fallback || 'Unknown artist';
  if (fallback && fallback !== 'Unknown artist' && !credits.some((credit) => credit.artistId)) return fallback;
  const ordered = [...credits].sort((a, b) => a.position - b.position);
  return ordered.map((credit, index) => (
    <Fragment key={credit.position}>
      {index > 0 ? ordered[index - 1].joinPhrase ?? ', ' : null}
      <ArtistName credit={credit} />
    </Fragment>
  ));
}
