import { useEffect, useState } from 'react';

const mobileSearchQuery = '(max-width: 47.99rem)';

function readMobileSearchViewport(): boolean {
  return typeof window !== 'undefined'
    && typeof window.matchMedia === 'function'
    && window.matchMedia(mobileSearchQuery).matches;
}

export function useMobileSearchViewport(): boolean {
  const [isMobile, setIsMobile] = useState(readMobileSearchViewport);

  useEffect(() => {
    if (typeof window.matchMedia !== 'function') return;
    const mediaQuery = window.matchMedia(mobileSearchQuery);
    const update = () => setIsMobile(mediaQuery.matches);
    update();
    mediaQuery.addEventListener('change', update);
    return () => mediaQuery.removeEventListener('change', update);
  }, []);

  return isMobile;
}
