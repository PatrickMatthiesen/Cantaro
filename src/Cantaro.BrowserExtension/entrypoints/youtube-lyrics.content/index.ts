import { startYouTubeLyrics } from '../../features/music/youtube/startYouTubeLyrics';

export default defineContentScript({
  registration: 'runtime',
  main(ctx) {
    startYouTubeLyrics(ctx);
  },
});
