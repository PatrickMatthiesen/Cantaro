export const TRACK_TABLE_PAGE_SIZE = 100;

interface TrackPageSlice<T> {
  page: number;
  totalPages: number;
  startIndex: number;
  endIndex: number;
  items: T[];
}

export function sliceTrackPage<T>(
  tracks: readonly T[],
  requestedPage: number,
  pageSize = TRACK_TABLE_PAGE_SIZE,
): TrackPageSlice<T> {
  const safePageSize = Math.max(1, pageSize);
  const totalPages = Math.max(1, Math.ceil(tracks.length / safePageSize));
  const page = Math.min(Math.max(1, Math.trunc(requestedPage)), totalPages);
  const startIndex = (page - 1) * safePageSize;
  const endIndex = Math.min(startIndex + safePageSize, tracks.length);

  return {
    page,
    totalPages,
    startIndex,
    endIndex,
    items: tracks.slice(startIndex, endIndex),
  };
}
