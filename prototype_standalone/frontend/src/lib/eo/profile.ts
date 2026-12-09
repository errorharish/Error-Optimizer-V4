// Local User Profile rules. There is no account or sign-in source, so the profile is local to
// this device and holds only what the user enters themselves. Pure (no React, no storage).

export const DISPLAY_NAME_MAX = 32;

export interface LocalProfile {
  /** Name the user typed in; empty when they have not set one. Never inferred. */
  displayName: string;
}

export const DEFAULT_PROFILE: LocalProfile = { displayName: "" };

/** Trims, collapses whitespace, strips control characters and caps the length. */
export function sanitizeDisplayName(raw: unknown): string {
  if (typeof raw !== "string") return "";
  return raw
    .replace(/[\u0000-\u001f\u007f]/g, "")
    .replace(/\s+/g, " ")
    .trim()
    .slice(0, DISPLAY_NAME_MAX)
    .trim();
}

export function sanitizeProfile(raw: unknown): LocalProfile {
  const r = (raw && typeof raw === "object" ? raw : {}) as Record<string, unknown>;
  return { displayName: sanitizeDisplayName(r["displayName"]) };
}

/** Sidebar trigger subtitle: the user's own name, or a neutral description of the profile. */
export const profileSubtitle = (p: LocalProfile) => p.displayName || "Local profile";

/** Up to two initials from the user's own name; null when no name is set (an icon is shown). */
export function profileInitials(p: LocalProfile): string | null {
  const words = p.displayName.split(" ").filter(Boolean);
  if (!words.length) return null;
  const first = words[0]!.charAt(0);
  const last = words.length > 1 ? words[words.length - 1]!.charAt(0) : "";
  return (first + last).toUpperCase();
}
