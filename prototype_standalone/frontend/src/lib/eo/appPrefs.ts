// App-only preferences (General): saved on this device, never sent to the system engine.
// Pure rules; storage lives in components/eo/appPrefsStore.ts.

export interface AppPrefs {
  /** Reopen the last page instead of the Dashboard when the app starts. */
  rememberLastPage: boolean;
  /** Ask before the title-bar Close button closes the window. */
  confirmExit: boolean;
  /** Slug of the last opened page ("" = Dashboard). */
  lastPage: string;
}

export const DEFAULT_APP_PREFS: AppPrefs = { rememberLastPage: false, confirmExit: false, lastPage: "" };

export function sanitizeAppPrefs(raw: unknown): AppPrefs {
  const r = (raw && typeof raw === "object" ? raw : {}) as Record<string, unknown>;
  const d = DEFAULT_APP_PREFS;
  return {
    rememberLastPage: typeof r["rememberLastPage"] === "boolean" ? r["rememberLastPage"] : d.rememberLastPage,
    confirmExit: typeof r["confirmExit"] === "boolean" ? r["confirmExit"] : d.confirmExit,
    lastPage: typeof r["lastPage"] === "string" ? r["lastPage"] : d.lastPage,
  };
}

/** The page to reopen at startup, or null to stay on the Dashboard. */
export function restoreTarget(startSlug: string, prefs: AppPrefs, isPage: (slug: string) => boolean): string | null {
  if (startSlug !== "" || !prefs.rememberLastPage || !prefs.lastPage) return null;
  return isPage(prefs.lastPage) ? prefs.lastPage : null;
}
