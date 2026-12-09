// Local User Profile saved on this device (display name only). Rules live in src/lib/eo/profile.ts.
import { useSyncExternalStore } from "react";
import { DEFAULT_PROFILE, sanitizeProfile, type LocalProfile } from "@/lib/eo/profile";

export const PROFILE_KEY = "eo-profile-v1";
let state: LocalProfile = DEFAULT_PROFILE;
let hydrated = false;
const listeners = new Set<() => void>();

function hydrate() {
  if (hydrated || typeof window === "undefined") return;
  hydrated = true;
  try {
    const raw = window.localStorage.getItem(PROFILE_KEY);
    if (raw) state = sanitizeProfile(JSON.parse(raw));
  } catch {
    state = DEFAULT_PROFILE;
  }
}

/** Saves the profile; returns false when the browser storage refused the write. */
export function saveProfile(next: LocalProfile): boolean {
  hydrate();
  state = sanitizeProfile(next);
  listeners.forEach((l) => l());
  try {
    window.localStorage.setItem(PROFILE_KEY, JSON.stringify(state));
    return true;
  } catch {
    return false;
  }
}

export function useLocalProfile(): LocalProfile {
  return useSyncExternalStore(
    (l) => {
      listeners.add(l);
      return () => listeners.delete(l);
    },
    () => {
      hydrate();
      return state;
    },
    () => DEFAULT_PROFILE,
  );
}
