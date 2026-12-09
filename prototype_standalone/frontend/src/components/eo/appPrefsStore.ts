// Device-local General preferences (remember last page, confirm before closing).
import { useSyncExternalStore } from "react";
import { DEFAULT_APP_PREFS, sanitizeAppPrefs, type AppPrefs } from "@/lib/eo/appPrefs";

const KEY = "eo-app-prefs-v1";
let state: AppPrefs = DEFAULT_APP_PREFS;
let hydrated = false;
const listeners = new Set<() => void>();

function hydrate() {
  if (hydrated || typeof window === "undefined") return;
  hydrated = true;
  try {
    state = sanitizeAppPrefs(JSON.parse(window.localStorage.getItem(KEY) ?? "null"));
  } catch {
    state = DEFAULT_APP_PREFS;
  }
}

export function getAppPrefs(): AppPrefs {
  hydrate();
  return state;
}

export function setAppPrefs(patch: Partial<AppPrefs>) {
  hydrate();
  state = { ...state, ...patch };
  try {
    window.localStorage.setItem(KEY, JSON.stringify(state));
  } catch {}
  listeners.forEach((l) => l());
}

/** Reset Settings: preferences go back to defaults (the remembered page is cleared too). */
export function resetAppPrefs() {
  setAppPrefs(DEFAULT_APP_PREFS);
}

export function useAppPrefs(): AppPrefs {
  return useSyncExternalStore(
    (l) => {
      listeners.add(l);
      return () => listeners.delete(l);
    },
    getAppPrefs,
    () => DEFAULT_APP_PREFS,
  );
}
