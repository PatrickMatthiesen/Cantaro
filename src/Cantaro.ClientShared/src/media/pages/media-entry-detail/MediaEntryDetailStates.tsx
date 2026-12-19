import type { ReactNode } from "react";
import { ArrowLeft } from "lucide-react";
import { ActionButton } from "../../../ui";

export function DetailPageLayout({
  children,
  className = "",
}: {
  children: ReactNode;
  className?: string;
}) {
  return <div className={className}>{children}</div>;
}

export function DetailLoadingState() {
  return (
    <DetailPageLayout>
      <div
        className="mx-auto min-h-[34rem] w-full max-w-360 animate-pulse bg-surface-subtle"
        aria-label="Loading media details"
        aria-busy="true"
      />
    </DetailPageLayout>
  );
}

export function DetailErrorState({
  error,
  onNavigateBack,
  onRetry,
}: {
  error: string | null;
  onNavigateBack: () => void;
  onRetry: () => Promise<void>;
}) {
  return (
    <DetailPageLayout>
      <section className="mx-auto grid min-h-[28rem] max-w-3xl content-center gap-5 text-center">
        <div>
          <h1 className="text-2xl font-bold text-content">
            Media details unavailable
          </h1>
          <p className="mt-2 text-content-muted">
            {error ?? "Entry not found"}
          </p>
        </div>
        <div className="flex flex-wrap justify-center gap-3">
          <ActionButton tone="secondary" onClick={onNavigateBack}>
            <ArrowLeft size={18} aria-hidden /> Back to library
          </ActionButton>
          <ActionButton tone="personal" onClick={() => void onRetry()}>
            Try again
          </ActionButton>
        </div>
      </section>
    </DetailPageLayout>
  );
}
