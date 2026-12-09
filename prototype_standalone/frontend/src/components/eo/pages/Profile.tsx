// User Profile: a local profile on this device. There is no account or sign-in source, so it
// holds only the display name the user enters and summarises preferences saved on this device.
import { useEffect, useRef, useState, type ReactNode } from "react";
import { Link } from "@tanstack/react-router";
import { toast } from "sonner";
import { Gauge, Palette, ShieldCheck, Sparkles, UserRound, type LucideIcon } from "lucide-react";
import { Btn, Card, PageHeader, SectionTitle } from "../kit";
import { PremiumSelect } from "../dropdown";
import { useLocalProfile, saveProfile } from "../profileStore";
import { useSettings, setSettings, useConfigVerification, useSettingsSaveStatus, requestSettingsCategory } from "../settingsStore";
import { useIsBackendConnected } from "@/lib/eo/nativeBridge";
import { THEME_STATE_KEY, applyThemePreset, resolveSaved, useThemeState } from "../themeStore";
import { DISPLAY_NAME_MAX, profileInitials, sanitizeDisplayName } from "@/lib/eo/profile";
import { PERFORMANCE_MODES, unverifiedLabel, verifiedSwitch, type PerformanceMode } from "@/lib/eo/settings";
import { CUSTOM_ID, filterThemes } from "@/lib/eo/theme";
import { MOTION_MODES, motionModeOf, motionPatch, type MotionMode } from "@/lib/eo/quickSettings";
import { ArrowRight } from "lucide-react";

function QuickRow({ icon: Icon, label, saved, children }: { icon: LucideIcon; label: string; saved?: boolean; children: ReactNode }) {
  return (
    <div className="eo-pf-pref">
      <Icon aria-hidden="true" className="h-3.5 w-3.5 shrink-0" />
      <span className="eo-pf-pref-label">
        {label}
        {saved && <span className="eo-pf-saved" role="status"> · Saved</span>}
      </span>
      <div className="eo-pf-pref-control">{children}</div>
    </div>
  );
}

/** True when this device's stored theme now names the chosen preset (read back, not assumed). */
function themePersisted(id: string): boolean {
  try {
    const raw = JSON.parse(window.localStorage.getItem(THEME_STATE_KEY) ?? "null") as { saved?: { preset?: string } } | null;
    return raw?.saved?.preset === id;
  } catch {
    return false;
  }
}

/** Shows "Saved" on one row for a moment, only after its save was confirmed. */
function useSavedFlag() {
  const [key, setKey] = useState<string | null>(null);
  const timer = useRef<number | undefined>(undefined);
  useEffect(() => () => window.clearTimeout(timer.current), []);
  const flash = (k: string) => {
    setKey(k);
    window.clearTimeout(timer.current);
    timer.current = window.setTimeout(() => setKey(null), 1800);
  };
  return [key, flash] as const;
}

export function ProfilePage() {
  const profile = useLocalProfile();
  const [draft, setDraft] = useState(profile.displayName);
  useEffect(() => setDraft(profile.displayName), [profile.displayName]);
  const s = useSettings();
  const cfg = useConfigVerification();
  const connected = useIsBackendConnected();
  const saving = useSettingsSaveStatus().status === "saving";
  const [savedKey, flashSaved] = useSavedFlag();
  const themeState = useThemeState();
  const theme = resolveSaved(themeState);
  const themes = [...filterThemes(themeState, "classic", ""), ...filterThemes(themeState, "custom", "")].filter(
    (t) => t.id !== CUSTOM_ID || t.id === themeState.saved.preset,
  );
  const themeId = themes.some((t) => t.id === themeState.saved.preset) ? themeState.saved.preset : themes[0]?.id ?? "";
  const clean = sanitizeDisplayName(draft);
  const changed = clean !== profile.displayName;
  const initials = profileInitials(profile);

  const save = (name: string) => {
    if (saveProfile({ displayName: name })) toast.success(name ? "Display name saved" : "Display name removed");
    else toast.error("Could not save on this device", { description: "Browser storage is unavailable." });
  };

  return (
    <div className="eo-pf space-y-3">
      <PageHeader title="User Profile" sub="Your local profile on this device." />
      <div className="eo-pf-grid">
        <Card className="eo-pf-identity">
          <SectionTitle title="PROFILE" sub="Stored only on this device. No account is required." />
          <div className="eo-pf-id-row">
            <span className="eo-pf-avatar" aria-hidden="true">
              {initials ?? <UserRound className="h-5 w-5" />}
            </span>
            <form
              className="eo-pf-form"
              onSubmit={(e) => {
                e.preventDefault();
                if (changed) save(clean);
              }}
            >
              <label htmlFor="eo-pf-name" className="eo-pf-label">Display name</label>
              <div className="eo-pf-input-row">
                <input
                  id="eo-pf-name"
                  className="eo-pf-input"
                  value={draft}
                  maxLength={DISPLAY_NAME_MAX}
                  placeholder="Add a display name"
                  autoComplete="nickname"
                  onChange={(e) => setDraft(e.target.value)}
                />
                <Btn variant="primary" size="sm" disabled={!changed} disabledReason="No changes to save" onClick={() => save(clean)}>Save</Btn>
                {profile.displayName && (
                  <Btn size="sm" variant="quiet" onClick={() => save("")}>Remove</Btn>
                )}
              </div>
              <p className="eo-pf-hint">Shown in the sidebar. Up to {DISPLAY_NAME_MAX} characters.</p>
            </form>
          </div>
        </Card>
        <Card className="eo-pf-prefs">
          <SectionTitle title="QUICK SETTINGS" />
          <QuickRow icon={Palette} label="Theme" saved={savedKey === "theme"}>
            <PremiumSelect
              size="sm"
              label="Theme"
              value={themeId}
              display={theme.name}
              options={themes.map((t) => ({ value: t.id, label: t.name }))}
              onChange={(id) => {
                applyThemePreset(id);
                // The theme store writes to this device right after the frame; read it back then.
                window.setTimeout(() => (themePersisted(id) ? flashSaved("theme") : toast.error("Theme could not be saved on this device")), 30);
              }}
            />
          </QuickRow>
          <QuickRow icon={Sparkles} label="Motion" saved={savedKey === "motion"}>
            <PremiumSelect
              size="sm"
              label="Motion"
              value={motionModeOf(s)}
              options={MOTION_MODES.map((m) => ({ value: m, label: m }))}
              onChange={(m: MotionMode) => void setSettings(motionPatch(m)).then((ok) => ok && flashSaved("motion"))}
            />
          </QuickRow>
          <QuickRow icon={Gauge} label="Performance mode" saved={savedKey === "perf"}>
            {unverifiedLabel(cfg) ? (
              <span className="eo-pf-pref-value" title="The system engine has not confirmed this setting.">{unverifiedLabel(cfg)!.label}</span>
            ) : (
              <PremiumSelect
                size="sm"
                label="Performance mode"
                value={s.performanceMode}
                disabled={!connected || saving}
                options={PERFORMANCE_MODES.map((m) => ({ value: m.id, label: m.label }))}
                onChange={(m: PerformanceMode) =>
                  void setSettings({ performanceMode: m }).then((ok) => (ok ? flashSaved("perf") : toast.error("Performance mode was not saved", { description: "The system engine did not confirm the change." })))
                }
              />
            )}
          </QuickRow>
          <Link
            to="/$page"
            params={{ page: "settings" }}
            className="eo-pf-pref eo-pf-pref-link"
            title="Open Settings → Safety & Recovery"
            onClick={() => requestSettingsCategory("safety")}
          >
            <ShieldCheck aria-hidden="true" className="h-3.5 w-3.5 shrink-0" />
            <span className="eo-pf-pref-label">Automatic backup</span>
            <div className="eo-pf-pref-control">
              <span className="eo-pf-pref-value">{unverifiedLabel(cfg) ? "Not verified" : verifiedSwitch(cfg, s.autoBackup).label}</span>
            </div>
          </Link>
          <Link to="/$page" params={{ page: "settings" }} className="eo-pf-more" onClick={() => requestSettingsCategory("appearance")}>
            Customize in Settings <ArrowRight aria-hidden="true" className="h-3 w-3" />
          </Link>
        </Card>
      </div>
    </div>
  );
}
