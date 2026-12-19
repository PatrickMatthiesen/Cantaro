import type { ButtonHTMLAttributes, HTMLAttributes } from 'react';

const glassSurfaceClass = 'border border-border-subtle bg-surface';

interface GlassCardProps extends HTMLAttributes<HTMLDivElement> {
  interactive?: boolean;
  hoverGradient?: string;
}

export function GlassCard({
  interactive = false,
  hoverGradient,
  className = '',
  children,
  ...rest
}: GlassCardProps) {
  return (
    <div
      className={`relative overflow-hidden ${glassSurfaceClass} ${interactive ? 'transition-colors duration-200 hover:bg-surface-hover' : ''
        } ${className}`}
      {...rest}
    >
      {hoverGradient ? (
        <span
          className={`pointer-events-none absolute inset-0 bg-linear-to-br ${hoverGradient} opacity-0 transition-opacity duration-200 group-hover:opacity-10`}
          aria-hidden
        />
      ) : null}
      <div className="relative">{children}</div>
    </div>
  );
}

interface GradientButtonProps extends ButtonHTMLAttributes<HTMLButtonElement> {
  gradient?: string;
  tone?: 'primary' | 'dark' | 'soft';
}

export function GradientButton({
  gradient,
  tone = 'primary',
  className = '',
  children,
  ...rest
}: GradientButtonProps) {
  const toneClass =
    tone === 'dark'
      ? 'bg-action text-action-content hover:bg-action-hover'
      : tone === 'soft'
        ? 'border border-border-strong bg-surface text-content hover:bg-surface-hover'
        : 'bg-personal-accent text-personal-accent-content hover:bg-personal-accent-hover';

  return (
    <button
      className={`inline-flex min-h-11 items-center justify-center gap-2 px-4 text-sm font-bold transition-colors duration-200 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-focus ${toneClass} disabled:cursor-not-allowed disabled:bg-surface-subtle disabled:text-content-subtle disabled:hover:bg-surface-subtle ${className}`}
      {...rest}
    >
      {children}
    </button>
  );
}

interface StatusBadgeProps {
  status: 'connected' | 'available' | 'warning';
}

export function StatusBadge({ status }: StatusBadgeProps) {
  const map = {
    connected: 'border-success-border bg-success-surface text-success-content',
    available: 'border-info-border bg-info-surface text-info-content',
    warning: 'border-warning-border bg-warning-surface text-warning-content',
  } as const;

  return (
    <span className={`inline-flex items-center border px-2.5 py-1 text-xs font-semibold ${map[status]}`}>
      {status}
    </span>
  );
}
