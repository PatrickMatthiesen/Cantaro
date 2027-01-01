import { createFileRoute } from '@tanstack/react-router';
import { RequireAuth } from '../components/AppShell';
import { MediaLayout } from '../media/MediaLayout';

export const Route = createFileRoute('/media')({
  component: () => <RequireAuth><MediaLayout /></RequireAuth>,
});
