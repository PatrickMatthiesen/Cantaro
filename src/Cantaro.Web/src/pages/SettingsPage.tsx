import { useCallback, useEffect, useRef, useState, type ChangeEvent, type FormEvent, type ReactNode } from 'react';
import { useRouterState } from '@tanstack/react-router';
import { Bell, Check, ChevronRight, Database, Download, Eye, ImagePlus, Palette, Plug, RefreshCw, Shield, SlidersHorizontal, UserRound } from 'lucide-react';
import { authApi, PASSWORD_MIN_LENGTH, BlurredEmail, type ProfilePreferences, type ThemePreference, type User } from '@cantaro/client-shared/auth';
import { MusicPlatformIcon, platformCatalog, platformManager, type PlatformAccountStatus, type PlatformId, type PlaylistSyncService } from '@cantaro/client-shared/music';
import { MediaProviderIcon, mediaApi, mediaProviderCatalog, type MediaProviderAccountStatusDto, type StreamingServiceId } from '@cantaro/client-shared/media';
import { PageShell } from '../components/PageShell';
import { PageSideNavigation, type PageNavigationSection } from '../components/PageNavigation';
import { useAuth } from '../contexts/AuthContext';
import { AvatarCropDialog } from '../components/AvatarCropDialog';
import { GoogleAccountPanel } from '../components/GoogleAccountPanel';
import { DeleteAccountPanel } from '../components/DeleteAccountPanel';
import { AioStreamsPairingPanel } from '../components/AioStreamsPairingPanel';
import { ConnectionCard, type ConnectionState } from '../components/ConnectionCard';
import { useSignInMethods } from '../hooks/useSignInMethods';
import { useGoogleAccountStatus } from '../hooks/useGoogleAccountStatus';
import { MusicPlatformDisconnectReview } from '../music/MusicPlatformDisconnectReview';
import { isWatchProviderVisible, setWatchProviderVisible, watchProviderOptions } from '../settings/watchProviderVisibility';

type SaveState = 'idle' | 'saving' | 'saved';
type SectionId = 'profile' | 'connections' | 'watch-providers' | 'notifications' | 'appearance' | 'sync' | 'security' | 'data';
interface AvatarCropSource { file: File; imageUrl: string }

const settingsNavigationSections: PageNavigationSection[] = [
  {
    title: 'Settings',
    items: [
      { label: 'Profile', to: '/settings', hash: 'profile', icon: <UserRound className="h-4 w-4" />, tone: 'violet' },
      { label: 'Connections', to: '/settings', hash: 'connections', icon: <Plug className="h-4 w-4" />, tone: 'indigo' },
      { label: 'Watch providers', to: '/settings', hash: 'watch-providers', icon: <Eye className="h-4 w-4" />, tone: 'sky' },
      { label: 'Notifications', to: '/settings', hash: 'notifications', icon: <Bell className="h-4 w-4" />, tone: 'sky' },
      { label: 'Appearance', to: '/settings', hash: 'appearance', icon: <Palette className="h-4 w-4" />, tone: 'pink' },
      { label: 'Sync defaults', to: '/settings', hash: 'sync', icon: <SlidersHorizontal className="h-4 w-4" />, tone: 'emerald' },
      { label: 'Security', to: '/settings', hash: 'security', icon: <Shield className="h-4 w-4" />, tone: 'violet' },
      { label: 'Data & privacy', to: '/settings', hash: 'data', icon: <Database className="h-4 w-4" />, tone: 'slate' },
    ],
  },
];

function SettingsSidebar() {
  const location = useRouterState({ select: (state) => state.location });
  const activeHash = location.hash || 'profile';

  return (
    <PageSideNavigation
      activeHash={activeHash}
      activePathname={location.pathname}
      sections={settingsNavigationSections}
      subtitle="Settings"
      footer={(
        <div className="border-t border-border-subtle pt-5 text-sm leading-6 text-content-muted">
          <Shield className="mb-3 h-5 w-5 text-personal-accent-strong" />
        Provider credentials stay encrypted on the Cantaro server.
        </div>
      )}
    />
  );
}

function SettingsSection({ id, title, description, children }: { id: SectionId; title: string; description?: string; children: ReactNode }) {
  return (
    <section id={id} className="scroll-mt-28 border-b border-border-subtle py-8 sm:py-10">
      <header className="mb-6 max-w-2xl">
        <h2 className="text-2xl font-black tracking-tight text-content">{title}</h2>
        {description ? <p className="mt-2 text-sm leading-6 text-content-muted">{description}</p> : null}
      </header>
      {children}
    </section>
  );
}

function SaveButton({ state, children = 'Save changes', type = 'submit', onClick }: { state: SaveState; children?: ReactNode; type?: 'submit' | 'button'; onClick?: () => void }) {
  return (
    <button type={type} onClick={onClick} disabled={state === 'saving'} className="inline-flex min-h-11 min-w-36 items-center justify-center gap-2 bg-personal-accent px-5 text-sm font-bold text-personal-accent-content transition-colors hover:bg-personal-accent-hover focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-focus disabled:opacity-60">
      {state === 'saving' ? <RefreshCw className="h-4 w-4 animate-spin" /> : state === 'saved' ? <Check className="h-4 w-4" /> : null}
      {state === 'saving' ? 'Saving…' : state === 'saved' ? 'Saved' : children}
    </button>
  );
}

function Toggle({
  checked,
  disabled = false,
  onChange,
  title,
  detail,
}: {
  checked: boolean;
  disabled?: boolean;
  onChange: (checked: boolean) => void;
  title: string;
  detail: string;
}) {
  return (
    <label className={`flex items-center justify-between gap-5 border-b border-border-subtle py-4 last:border-0 ${disabled ? 'cursor-not-allowed opacity-65' : 'cursor-pointer'}`}>
      <span><strong className="block text-sm text-content">{title}</strong><span className="mt-1 block text-xs leading-5 text-content-muted">{detail}</span></span>
      <input type="checkbox" checked={checked} disabled={disabled} onChange={(event) => onChange(event.target.checked)} className="peer sr-only" />
      <span className="relative h-7 w-12 shrink-0 rounded-full bg-surface-subtle transition peer-checked:bg-accent peer-focus-visible:ring-2 peer-focus-visible:ring-focus peer-focus-visible:ring-offset-2 peer-disabled:bg-surface-subtle after:absolute after:top-1 after:left-1 after:h-5 after:w-5 after:rounded-full after:bg-surface after:shadow after:transition-transform peer-checked:after:translate-x-5 peer-disabled:after:bg-surface-raised" aria-hidden />
    </label>
  );
}

function ProfileSection({ profile, onProfile }: { profile: User; onProfile: (profile: User) => void }) {
  const [displayName, setDisplayName] = useState(profile.displayName);
  const [state, setState] = useState<SaveState>('idle');
  const [error, setError] = useState<string | null>(null);
  const [cropSource, setCropSource] = useState<AvatarCropSource | null>(null);
  const [isUploading, setIsUploading] = useState(false);
  const inputRef = useRef<HTMLInputElement>(null);

  useEffect(() => {
    const objectUrl = cropSource?.imageUrl;
    return () => {
      if (objectUrl) URL.revokeObjectURL(objectUrl);
    };
  }, [cropSource]);

  const uploadAvatar = async (event: ChangeEvent<HTMLInputElement>) => {
    const file = event.target.files?.[0];
    if (!file) return;
    setError(null);
    setCropSource({ file, imageUrl: URL.createObjectURL(file) });
    event.target.value = '';
  };

  const closeCropper = () => {
    setCropSource(null);
  };

  const confirmAvatar = async (avatar: Blob) => {
    setIsUploading(true);
    setError(null);
    try {
      onProfile(await authApi.uploadAvatar(avatar));
      closeCropper();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Failed to upload avatar');
      throw reason;
    } finally {
      setIsUploading(false);
    }
  };

  const save = async (event: FormEvent) => {
    event.preventDefault(); setState('saving'); setError(null);
    try { onProfile(await authApi.updateProfile(displayName)); setState('saved'); window.setTimeout(() => setState('idle'), 1600); }
    catch (reason) { setError(reason instanceof Error ? reason.message : 'Failed to update profile'); setState('idle'); }
  };

  return (
    <>
      <SettingsSection id="profile" title="A face for your library" description="This is how Cantaro addresses you across music, media, and shared activity.">
      <div className="grid gap-7 md:grid-cols-[auto_1fr] md:items-center">
        <div className="relative mx-auto md:mx-0">
          <div className="h-32 w-32 overflow-hidden bg-personal-accent text-personal-accent-content">
            {profile.avatarUrl ? <img src={profile.avatarUrl} alt={`${profile.displayName} avatar`} className="h-full w-full object-cover" /> : <span className="flex h-full items-center justify-center text-4xl font-black">{profile.displayName.charAt(0).toUpperCase()}</span>}
          </div>
          <button type="button" onClick={() => inputRef.current?.click()} className="absolute -right-3 -bottom-3 flex h-11 w-11 items-center justify-center border border-border-strong bg-surface text-content transition-colors hover:bg-surface-hover focus-visible:outline-2 focus-visible:outline-focus" aria-label="Choose a new avatar"><ImagePlus className="h-5 w-5" /></button>
          <input ref={inputRef} type="file" accept="image/png,image/jpeg,image/webp" className="sr-only" onChange={uploadAvatar} />
        </div>
        <form onSubmit={save} className="space-y-4">
          <label className="block"><span className="text-xs font-bold text-content-muted">Display name</span><input value={displayName} maxLength={100} required onChange={(event) => setDisplayName(event.target.value)} className="mt-2 min-h-11 w-full border border-border-strong bg-surface px-4 text-sm font-bold text-content outline-none transition-colors focus:border-focus focus-visible:outline-2 focus-visible:outline-focus" /></label>
          <label className="block">
            <span className="text-xs font-bold text-content-muted">Email</span>
            <div className="mt-2 min-h-11 w-full border border-border-subtle bg-surface-subtle px-4 py-3 text-sm text-content-muted">
              <BlurredEmail email={profile.email} blur={profile.preferences.blurEmailAddress} />
            </div>
          </label>
          {error ? <p className="text-sm font-semibold text-rose-600" role="alert">{error}</p> : null}
          <div className="flex flex-wrap gap-3"><SaveButton state={state} />{profile.avatarUrl ? <button type="button" onClick={async () => onProfile(await authApi.deleteAvatar())} className="min-h-11 px-4 text-sm font-bold text-content-muted hover:bg-danger-surface hover:text-danger-content">Remove photo</button> : null}</div>
        </form>
      </div>
      </SettingsSection>
      {cropSource ? <AvatarCropDialog file={cropSource.file} imageUrl={cropSource.imageUrl} isSaving={isUploading} onCancel={closeCropper} onConfirm={confirmAvatar} /> : null}
    </>
  );
}

function getConnectionState(status?: PlatformAccountStatus | MediaProviderAccountStatusDto): ConnectionState {
  if (!status) return 'retry';
  if (status.needsReconnect || status.connectionState === 'reconnect_required') return 'reconnect';
  return status.isConnected ? 'connected' : 'connect';
}

function MusicConnectionCard({ item, status, busy, onAction }: { item: (typeof platformCatalog)[number]; status?: PlatformAccountStatus; busy: boolean; onAction: () => void }) {
  const connected = Boolean(status?.isConnected);
  const detail = status?.displayName || (connected ? 'Account connected' : 'Music platform');
  return <ConnectionCard name={item.name} detail={detail} icon={<MusicPlatformIcon platformId={item.id} className="h-10 w-10 shrink-0" />} implemented={item.implemented} state={getConnectionState(status)} busy={busy} onAction={onAction} />;
}

function MediaConnectionCard({ item, status, busyKey, onAction }: { item: (typeof mediaProviderCatalog)[number]; status?: MediaProviderAccountStatusDto; busyKey: string | null; onAction: () => void }) {
  const connected = Boolean(status?.isConnected);
  const detail = status?.displayName || (connected ? 'Account connected' : 'Media provider');
  return <ConnectionCard name={item.name} detail={detail} icon={<MediaProviderIcon providerId={item.iconId} className="h-10 w-10 shrink-0" aria-hidden />} implemented={item.implemented} state={getConnectionState(status)} busy={busyKey === `media-${item.id}`} onAction={onAction} />;
}

function isSyncService(platformId: PlatformId): platformId is PlaylistSyncService {
  return platformId === 'youtube' || platformId === 'spotify';
}

function collectSettledEntries<K extends string, V>(results: PromiseSettledResult<readonly [K, V]>[]): Record<K, V> {
  const entries: Array<readonly [K, V]> = [];
  for (const result of results) {
    if (result.status === 'fulfilled') entries.push(result.value);
  }
  return Object.fromEntries(entries) as Record<K, V>;
}

function ConnectionsSection() {
  const [music, setMusic] = useState<Partial<Record<PlatformId, PlatformAccountStatus>>>({});
  const [media, setMedia] = useState<Record<string, MediaProviderAccountStatusDto>>({});
  const [busy, setBusy] = useState<string | null>(null);
  const [disconnectService, setDisconnectService] = useState<PlaylistSyncService | null>(null);
  const [connectionError, setConnectionError] = useState<string | null>(null);
  const [isLoadingConnections, setIsLoadingConnections] = useState(true);
  const loadGenerationRef = useRef(0);

  const load = useCallback(async () => {
    const generation = ++loadGenerationRef.current;
    setIsLoadingConnections(true);
    const implementedMusic = platformCatalog.filter((item) => item.implemented);
    const implementedMedia = mediaProviderCatalog.filter((item) => item.implemented);
    const [musicResults, mediaResults] = await Promise.all([
      Promise.allSettled(implementedMusic.map(async (item) => [item.id, await platformManager.status(item.id)] as const)),
      Promise.allSettled(implementedMedia.map(async (item) => [item.id, await mediaApi.getProviderStatus(item.id)] as const)),
    ]);

    if (generation !== loadGenerationRef.current) return;
    setMusic(collectSettledEntries(musicResults));
    setMedia(collectSettledEntries(mediaResults));
    setIsLoadingConnections(false);

    const hasFailures = [...musicResults, ...mediaResults].some((result) => result.status === 'rejected');
    setConnectionError(hasFailures ? 'Some connection statuses could not be loaded.' : null);
  }, []);

  useEffect(() => {
    void load();
    return () => { loadGenerationRef.current += 1; };
  }, [load]);

  const handleMusicAction = async (item: (typeof platformCatalog)[number]) => {
    setConnectionError(null);
    const state = getConnectionState(music[item.id]);
    if (state === 'retry') {
      await load();
      return;
    }
    if (state === 'connected') {
      if (isSyncService(item.id)) setDisconnectService(item.id);
      return;
    }
    try {
      await platformManager.connect(item.id, { route: '/settings#connections', trigger: 'settings' });
    } catch (reason) {
      setConnectionError(reason instanceof Error ? reason.message : `Could not connect ${item.name}.`);
    }
  };

  const disconnectMediaProvider = async (item: (typeof mediaProviderCatalog)[number]) => {
    if (!window.confirm(`Disconnect ${item.name}?`)) return;
    setBusy(`media-${item.id}`);
    try {
      await mediaApi.disconnectProvider(item.id);
      await load();
    } catch (reason) {
      setConnectionError(reason instanceof Error ? reason.message : `Could not disconnect ${item.name}.`);
    } finally {
      setBusy(null);
    }
  };

  const handleMediaAction = async (item: (typeof mediaProviderCatalog)[number]) => {
    setConnectionError(null);
    const state = getConnectionState(media[item.id]);
    if (state === 'retry') {
      if (!isLoadingConnections) await load();
      return;
    }
    if (state === 'connected') {
      await disconnectMediaProvider(item);
      return;
    }
    try {
      await mediaApi.connectProvider(item.id, { route: '/settings', trigger: 'settings' });
    } catch (reason) {
      setConnectionError(reason instanceof Error ? reason.message : `Could not connect ${item.name}.`);
    }
  };

  return (
    <SettingsSection id="connections" title="Connected services">
      {connectionError ? <p className="mb-4 text-sm font-semibold text-danger-content" role="alert">{connectionError}</p> : null}
      {disconnectService ? (
        <div className="mb-5">
          <MusicPlatformDisconnectReview
            service={disconnectService}
            open
            onClose={() => setDisconnectService(null)}
            onDisconnected={() => {
              setDisconnectService(null);
              void load();
            }}
          />
        </div>
      ) : null}
      <div className="grid gap-x-8 lg:grid-cols-2">
        {platformCatalog.map(item => <MusicConnectionCard key={item.id} item={item} status={music[item.id]} busy={isLoadingConnections || disconnectService !== null} onAction={() => void handleMusicAction(item)} />)}
        {mediaProviderCatalog.map(item => <MediaConnectionCard key={item.id} item={item} status={media[item.id]} busyKey={busy} onAction={() => void handleMediaAction(item)} />)}
        <AioStreamsPairingPanel />
      </div>
    </SettingsSection>
  );
}

function useThemeAutosave(
  preferences: ProfilePreferences,
  setPreferences: (preferences: ProfilePreferences) => void,
  onProfile: (profile: User) => void,
) {
  const [themeSaveState, setThemeSaveState] = useState<SaveState>('idle');
  const [themeSaveError, setThemeSaveError] = useState<string | null>(null);
  const themeSaveTimerRef = useRef<number | null>(null);
  const themeSaveResetTimerRef = useRef<number | null>(null);
  const pendingThemePreferencesRef = useRef<ProfilePreferences | null>(null);
  const themeSaveVersionRef = useRef(0);

  const clearThemeSaveTimer = useCallback(() => {
    if (themeSaveTimerRef.current === null) return;
    window.clearTimeout(themeSaveTimerRef.current);
    themeSaveTimerRef.current = null;
  }, []);

  const clearThemeSaveResetTimer = useCallback(() => {
    if (themeSaveResetTimerRef.current === null) return;
    window.clearTimeout(themeSaveResetTimerRef.current);
    themeSaveResetTimerRef.current = null;
  }, []);

  const commitThemePreferences = useCallback(async (nextPreferences: ProfilePreferences, version: number) => {
    setThemeSaveState('saving');
    setThemeSaveError(null);
    clearThemeSaveResetTimer();

    try {
      const updatedProfile = await authApi.updatePreferences(nextPreferences);
      if (version !== themeSaveVersionRef.current) return;

      pendingThemePreferencesRef.current = null;
      onProfile(updatedProfile);
      setThemeSaveState('saved');
      themeSaveResetTimerRef.current = window.setTimeout(() => setThemeSaveState('idle'), 1400);
    } catch (reason) {
      if (version === themeSaveVersionRef.current) {
        setThemeSaveError(reason instanceof Error ? reason.message : 'Failed to save appearance setting.');
        setThemeSaveState('idle');
      }
    }
  }, [clearThemeSaveResetTimer, onProfile]);

  const flushThemeSave = useCallback(() => {
    const pendingPreferences = pendingThemePreferencesRef.current;
    if (!pendingPreferences) return;

    clearThemeSaveTimer();
    pendingThemePreferencesRef.current = null;
    const version = ++themeSaveVersionRef.current;
    void commitThemePreferences(pendingPreferences, version);
  }, [clearThemeSaveTimer, commitThemePreferences]);

  useEffect(() => {
    const flushOnPageHide = () => flushThemeSave();
    window.addEventListener('pagehide', flushOnPageHide);

    return () => {
      window.removeEventListener('pagehide', flushOnPageHide);
      flushThemeSave();
      clearThemeSaveResetTimer();
    };
  }, [clearThemeSaveResetTimer, flushThemeSave]);

  useEffect(() => {
    const theme = preferences.theme;
    const resolved = theme === 'system' ? (window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light') : theme;
    document.documentElement.dataset.theme = resolved;
    document.documentElement.style.colorScheme = resolved;
  }, [preferences.theme]);

  const previewTheme = useCallback((theme: ThemePreference) => {
    if (theme === preferences.theme) return;

    const nextPreferences = { ...preferences, theme };
    setPreferences(nextPreferences);
    pendingThemePreferencesRef.current = nextPreferences;
    const version = ++themeSaveVersionRef.current;
    clearThemeSaveTimer();
    clearThemeSaveResetTimer();
    setThemeSaveState('saving');
    themeSaveTimerRef.current = window.setTimeout(() => {
      pendingThemePreferencesRef.current = null;
      themeSaveTimerRef.current = null;
      void commitThemePreferences(nextPreferences, version);
    }, 700);
  }, [clearThemeSaveResetTimer, clearThemeSaveTimer, commitThemePreferences, preferences, setPreferences]);

  return { previewTheme, themeSaveError, themeSaveState };
}

function WatchProviderToggle({
  name,
  visible,
  disabled,
  onChange,
}: {
  name: string;
  visible: boolean;
  disabled: boolean;
  onChange: (visible: boolean) => void;
}) {
  return (
    <label className={`flex items-center justify-between gap-5 border-b border-border-subtle py-4 last:border-0 ${disabled ? 'cursor-not-allowed opacity-65' : 'cursor-pointer'}`}>
      <span className="min-w-0">
        <strong className="block text-sm text-content">{name}</strong>
      </span>
      <input
        type="checkbox"
        checked={visible}
        disabled={disabled}
        onChange={event => onChange(event.target.checked)}
        className="peer sr-only"
        aria-label={`${name} watch links`}
      />
      <span className="relative h-7 w-12 shrink-0 rounded-full bg-surface-subtle transition peer-checked:bg-accent peer-focus-visible:ring-2 peer-focus-visible:ring-focus peer-focus-visible:ring-offset-2 peer-disabled:bg-surface-subtle after:absolute after:top-1 after:left-1 after:h-5 after:w-5 after:rounded-full after:bg-surface after:shadow after:transition-transform peer-checked:after:translate-x-5 peer-disabled:after:bg-surface-raised" aria-hidden />
    </label>
  );
}

function useSavePreferences(onProfile: (profile: User) => void, failureMessage: string) {
  const [state, setState] = useState<SaveState>('idle');
  const [error, setError] = useState<string | null>(null);

  const save = async (preferences: ProfilePreferences) => {
    setState('saving');
    setError(null);
    try {
      onProfile(await authApi.updatePreferences(preferences));
      setState('saved');
      window.setTimeout(() => setState('idle'), 1600);
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : failureMessage);
      setState('idle');
    }
  };

  return { state, setState, error, setError, save };
}

function WatchProviderVisibilitySection({ profile, onProfile }: { profile: User; onProfile: (profile: User) => void }) {
  const [preferences, setPreferences] = useState(profile.preferences);
  const { state, setState, error, setError, save } = useSavePreferences(onProfile, 'Failed to save watch-provider visibility');

  useEffect(() => setPreferences(profile.preferences), [profile.preferences]);

  const change = (providerId: StreamingServiceId, visible: boolean) => {
    setError(null);
    setState('idle');
    setPreferences(current => setWatchProviderVisible(current, providerId, visible));
  };

  return (
    <SettingsSection id="watch-providers" title="Watch providers">
      <div className="overflow-hidden border-y border-border-subtle px-1" aria-busy={state === 'saving'}>
        {watchProviderOptions.map(provider => (
          <WatchProviderToggle
            key={provider.id}
            name={provider.name}
            visible={isWatchProviderVisible(preferences, provider.id)}
            disabled={state === 'saving'}
            onChange={visible => change(provider.id, visible)}
          />
        ))}
      </div>
      <div className="mt-5 flex items-center justify-between gap-4">
        {state !== 'idle' ? <p className="text-xs font-bold text-content-muted" role="status">{state === 'saving' ? 'Saving watch providers…' : 'Watch providers saved'}</p> : <span />}
        <SaveButton state={state} type="button" onClick={() => void save(preferences)} />
      </div>
      {error ? <p className="mt-3 text-sm text-danger-content" role="alert">{error}</p> : null}
    </SettingsSection>
  );
}

function PreferencesSections({ profile, onProfile }: { profile: User; onProfile: (profile: User) => void }) {
  const [preferences, setPreferences] = useState(profile.preferences);
  const { state, error, setError, save } = useSavePreferences(onProfile, 'Failed to save preferences.');
  const { previewTheme, themeSaveError, themeSaveState } = useThemeAutosave(preferences, setPreferences, onProfile);
  useEffect(() => setPreferences(profile.preferences), [profile.preferences]);
  const change = <K extends keyof ProfilePreferences>(key: K, value: ProfilePreferences[K]) => {
    setError(null);
    setPreferences(current => ({ ...current, [key]: value }));
  };
  const saveFooter = (
    <>
      <div className="mt-5 flex justify-end"><SaveButton state={state} type="button" onClick={() => void save(preferences)} /></div>
      {error ? <p className="mt-3 text-right text-sm font-semibold text-danger-content" role="alert">{error}</p> : null}
    </>
  );

  return <>
    <SettingsSection id="notifications" title="Notification defaults" description="Choose which events should become in-app notices as Cantaro's notification center comes online.">
      <div className="overflow-hidden border-y border-border-subtle px-1"><Toggle checked={preferences.notifyOnSyncSuccess} onChange={value => change('notifyOnSyncSuccess', value)} title="Successful syncs" detail="Let me know when a playlist finishes syncing." /><Toggle checked={preferences.notifyOnSyncFailure} onChange={value => change('notifyOnSyncFailure', value)} title="Sync failures" detail="Surface provider errors and syncs that need attention." /><Toggle checked={preferences.notifyOnMediaReview} onChange={value => change('notifyOnMediaReview', value)} title="Media review queue" detail="Flag new observations that need a match decision." /></div>{saveFooter}
    </SettingsSection>
    <SettingsSection id="appearance" title="Choose your listening room" description="Follow your device or set a consistent Cantaro appearance everywhere you sign in.">
      <div className="grid gap-3 sm:grid-cols-3">{(['system','light','dark'] as ThemePreference[]).map(theme => <button key={theme} type="button" onClick={() => previewTheme(theme)} className={`border p-4 text-left transition-colors focus-visible:outline-2 focus-visible:outline-focus ${preferences.theme === theme ? 'border-personal-accent bg-surface-hover' : 'border-border-subtle hover:border-border-strong hover:bg-surface-hover'}`}><span className={`mb-4 block h-16 border border-border-subtle ${theme === 'dark' ? 'bg-slate-950' : theme === 'light' ? 'bg-white' : 'bg-linear-to-r from-white to-slate-950'}`} /><strong className="text-content capitalize">{theme}</strong></button>)}</div>
      <p className="mt-4 text-right text-xs font-bold text-content-muted" role="status">
        {themeSaveState === 'saving' ? 'Saving appearance…' : themeSaveState === 'saved' ? 'Appearance saved' : 'Appearance saves automatically'}
      </p>
      {themeSaveError ? <p className="mt-2 text-right text-xs font-bold text-danger-content" role="alert">{themeSaveError}</p> : null}
    </SettingsSection>
    <SettingsSection id="sync" title="Sync and media defaults" description="New playlist sync sessions begin with these rules. Your media preference controls which released episodes Cantaro highlights.">
      <div className="overflow-hidden border-y border-border-subtle px-1"><Toggle checked={preferences.keepPlaylistOrder} onChange={value => change('keepPlaylistOrder', value)} title="Preserve song order" detail="Keep the source playlist sequence intact." /><Toggle checked={preferences.keepPlaylistMetadata} onChange={value => change('keepPlaylistMetadata', value)} title="Preserve playlist metadata" detail="Carry title, description, and artwork where providers allow it." /><Toggle checked={preferences.hideUnavailableTracks} onChange={value => change('hideUnavailableTracks', value)} title="Hide unavailable tracks" detail="Keep missing or region-blocked tracks out of sync previews." /><Toggle checked={preferences.scheduledSync} onChange={value => change('scheduledSync', value)} title="Scheduled sync by default" detail="Prepare imported playlists for future automatic sync runs." /></div>
      <label className="mt-5 block max-w-md">
        <span className="text-xs font-black tracking-wider text-content-muted uppercase">Prefer watching</span>
        <select
          value={preferences.preferredMediaReleaseTrack}
          onChange={event => change('preferredMediaReleaseTrack', event.target.value)}
          className="mt-2 min-h-11 w-full border border-border-strong bg-surface px-4 text-sm font-bold text-content outline-none focus:border-focus focus-visible:outline-2 focus-visible:outline-focus"
        >
          <option value="sub:en">English subtitles</option>
          <option value="dub:en">English dub</option>
        </select>
        <span className="mt-2 block text-xs leading-5 text-content-muted">
          The red episode-progress segment follows this choice, with English subtitles used when no English dub is known. Release schedules are provided by{' '}
          <a href="https://animeschedule.net" target="_blank" rel="noopener noreferrer" className="underline hover:text-content">AnimeSchedule.net</a>.
        </span>
      </label>
      {saveFooter}
    </SettingsSection>
  </>;
}

function PasswordSection() {
  const [currentPassword, setCurrentPassword] = useState(''); const [newPassword, setNewPassword] = useState(''); const [message, setMessage] = useState<string | null>(null); const [state, setState] = useState<SaveState>('idle');
  return <SettingsSection id="security" title="Change your password" description="Updating your password refreshes your current Cantaro session without exposing credentials to connected services."><form onSubmit={async event => { event.preventDefault(); setState('saving'); setMessage(null); try { await authApi.changePassword(currentPassword, newPassword); setCurrentPassword(''); setNewPassword(''); setMessage('Password changed.'); setState('saved'); } catch (reason) { setMessage(reason instanceof Error ? reason.message : 'Password change failed'); setState('idle'); } }} className="grid gap-4 md:grid-cols-2"><input type="password" autoComplete="current-password" required placeholder="Current password" value={currentPassword} onChange={event => setCurrentPassword(event.target.value)} className="min-h-11 border border-border-strong bg-surface px-4 text-sm text-content outline-none focus:border-focus focus-visible:outline-2 focus-visible:outline-focus" /><input type="password" autoComplete="new-password" minLength={PASSWORD_MIN_LENGTH} required placeholder="New password" value={newPassword} onChange={event => setNewPassword(event.target.value)} className="min-h-11 border border-border-strong bg-surface px-4 text-sm text-content outline-none focus:border-focus focus-visible:outline-2 focus-visible:outline-focus" /><div className="flex items-center gap-4 md:col-span-2"><SaveButton state={state}>Change password</SaveButton>{message ? <p className="text-sm text-content-muted" role="status">{message}</p> : null}</div></form></SettingsSection>;
}

function GoogleSecuritySection({ localLoginEnabled }: { localLoginEnabled: boolean }) {
  const { status, error } = useGoogleAccountStatus(true);
  if (error) return <p role="alert" className="py-8 text-sm text-danger-content">{error}</p>;
  if (!status) return <p role="status" className="py-8 text-sm text-content-muted">Loading security settings…</p>;
  return <>
    <section className="pt-8"><GoogleAccountPanel /></section>
    {localLoginEnabled && status.hasPassword ? <PasswordSection /> : <SettingsSection id="security" title="Account security" description="Sign-in is managed by Google. Manage your password and recovery options in your Google account."><a href="https://myaccount.google.com/security" className="text-sm text-content underline underline-offset-4">Open Google account security</a></SettingsSection>}
  </>;
}

function SecuritySection() {
  const { methods, error } = useSignInMethods();
  if (error) return <p role="alert" className="py-8 text-sm text-danger-content">{error}</p>;
  if (!methods) return <p role="status" className="py-8 text-sm text-content-muted">Loading security settings…</p>;
  return methods.googleEnabled ? <GoogleSecuritySection localLoginEnabled={methods.localLoginEnabled} /> : <PasswordSection />;
}
function withBlurEmailAddress(profile: User, blurEmailAddress: boolean) {
  return {
    ...profile,
    preferences: {
      ...profile.preferences,
      blurEmailAddress,
    },
  };
}

async function recoverBlurEmailAddressPreference(profile: User, fallbackBlurEmailAddress: boolean) {
  try {
    const currentProfile = await authApi.getCurrentUser();
    const blurEmailAddress = typeof currentProfile.preferences.blurEmailAddress === 'boolean'
      ? currentProfile.preferences.blurEmailAddress
      : fallbackBlurEmailAddress;

    return {
      blurEmailAddress,
      profile: withBlurEmailAddress(currentProfile, blurEmailAddress),
    };
  } catch {
    return {
      blurEmailAddress: fallbackBlurEmailAddress,
      profile: withBlurEmailAddress(profile, fallbackBlurEmailAddress),
    };
  }
}

function useBlurEmailAddressPreference(profile: User, onProfile: (profile: User) => void) {
  const [privacyState, setPrivacyState] = useState<SaveState>('idle');
  const [privacyError, setPrivacyError] = useState<string | null>(null);
  const [blurEmailAddress, setBlurEmailAddressValue] = useState(profile.preferences.blurEmailAddress);
  const privacyStateRef = useRef(privacyState);
  useEffect(() => {
    privacyStateRef.current = privacyState;
  }, [privacyState]);
  useEffect(() => {
    if (privacyStateRef.current === 'saving') return;
    setBlurEmailAddressValue(profile.preferences.blurEmailAddress);
  }, [profile.preferences.blurEmailAddress]);

  const setBlurEmailAddress = async (nextBlurEmailAddress: boolean) => {
    if (privacyState === 'saving') {
      return;
    }

    const previousBlurEmailAddress = !nextBlurEmailAddress;
    setBlurEmailAddressValue(nextBlurEmailAddress);
    setPrivacyState('saving');
    setPrivacyError(null);
    try {
      const updatedProfile = await authApi.updatePreferences({ ...profile.preferences, blurEmailAddress: nextBlurEmailAddress });
      if (updatedProfile.preferences.blurEmailAddress !== nextBlurEmailAddress) {
        throw new Error('We could not save that privacy setting. Please try again in a moment.');
      }

      onProfile(updatedProfile);
      setBlurEmailAddressValue(updatedProfile.preferences.blurEmailAddress);
      setPrivacyState('saved');
      window.setTimeout(() => setPrivacyState('idle'), 1600);
    } catch (reason) {
      const recovered = await recoverBlurEmailAddressPreference(profile, previousBlurEmailAddress);
      onProfile(recovered.profile);
      setBlurEmailAddressValue(recovered.blurEmailAddress);
      setPrivacyError(reason instanceof Error ? reason.message : 'Failed to save privacy setting.');
      setPrivacyState('idle');
    }
  };

  return { blurEmailAddress, privacyError, privacyState, setBlurEmailAddress };
}

function DataSection({ profile, onProfile }: { profile: User; onProfile: (profile: User) => void }) {

  const { blurEmailAddress, privacyError, privacyState, setBlurEmailAddress } = useBlurEmailAddressPreference(profile, onProfile);

  return <SettingsSection id="data" title="Data and privacy" description="Take a portable copy of your Cantaro data, reduce stream-visible account details, or permanently remove your account."><div className="mb-5 overflow-hidden border-y border-border-subtle px-1"><Toggle checked={blurEmailAddress} disabled={privacyState === 'saving'} onChange={value => void setBlurEmailAddress(value)} title="Blur account email on screen" detail="Obscure your email anywhere Cantaro shows it, useful while streaming or sharing your screen." />{privacyState !== 'idle' ? <p className="pb-4 text-right text-xs font-bold text-content-muted" role="status">{privacyState === 'saving' ? 'Saving privacy setting…' : 'Privacy setting saved'}</p> : null}{privacyError ? <p className="pb-4 text-right text-xs font-bold text-danger-content" role="alert">{privacyError}</p> : null}</div><div className="grid gap-5 md:grid-cols-2"><a href="/api/profile/export" className="group flex items-center gap-4 border-y border-border-subtle py-5 transition-colors hover:bg-surface-hover"><span className="flex h-11 w-11 items-center justify-center bg-info-surface text-info-content"><Download className="h-5 w-5" /></span><span className="flex-1"><strong className="block text-sm text-content">Export my data</strong><span className="text-xs text-content-muted">Download JSON and your avatar as a ZIP.</span></span><ChevronRight className="h-4 w-4 text-content-subtle" /></a><DeleteAccountPanel /></div></SettingsSection>;
}

export function SettingsPage() {
  const { user, setProfile } = useAuth();
  if (!user) return null;
  return <PageShell sidebar={<SettingsSidebar />}><div className="mx-auto max-w-5xl"><header className="border-b border-border-subtle pb-7"><h1 className="text-3xl font-black tracking-[-.03em] text-content sm:text-4xl">Settings</h1><p className="mt-2 max-w-2xl text-sm leading-6 text-content-muted">Your profile, connected services, sync defaults, security, and archive ownership.</p></header><ProfileSection profile={user} onProfile={setProfile} /><ConnectionsSection /><WatchProviderVisibilitySection profile={user} onProfile={setProfile} /><PreferencesSections profile={user} onProfile={setProfile} /><SecuritySection /><DataSection profile={user} onProfile={setProfile} /></div></PageShell>;
}
