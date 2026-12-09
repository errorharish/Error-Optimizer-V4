// Sidebar User Profile entry: a compact menu of the profile-related destinations
// (User Profile, Settings, About). No account source exists, so the trigger shows only the
// display name the user entered on the profile page, never an inferred identity.
import { useRef, useState } from "react";
import { Link, useLocation } from "@tanstack/react-router";
import { ChevronRight, Info, Settings, UserRound, type LucideIcon } from "lucide-react";
import { Popover, PopoverAnchor, PopoverContent } from "@/components/ui/popover";
import { Btn } from "./kit";
import { PROFILE_MENU, isProfileMenuSlug } from "@/lib/eo/registry";
import { profileInitials, profileSubtitle } from "@/lib/eo/profile";
import { useLocalProfile } from "./profileStore";

const MENU_ICONS: Record<string, LucideIcon> = { UserRound, Settings, Info };

export function ProfileMenu() {
  const [open, setOpen] = useState(false);
  // After choosing a destination focus moves to the new page, not back to the trigger, so the
  // sidebar can collapse instead of staying expanded around a focused trigger.
  const chose = useRef(false);
  const profile = useLocalProfile();
  const slug = useLocation({ select: (l) => l.pathname.replace(/^\/+|\/+$/g, "") });
  const active = isProfileMenuSlug(slug);
  const initials = profileInitials(profile);
  return (
    <Popover open={open} onOpenChange={setOpen}>
      <PopoverAnchor asChild>
        <div className="eo-profile-anchor" data-active={active || undefined}>
          <Btn
            variant="quiet"
            className="eo-dock-brand eo-profile-trigger"
            label="User profile"
            title="User profile, Settings and About"
            expanded={open}
            controls="eo-profile-panel"
            pressed={open}
            onClick={() => setOpen(!open)}
          >
            <span className="eo-dock-brand-mark" aria-hidden="true">
              {initials ? <span className="eo-profile-initials">{initials}</span> : <UserRound className="h-4 w-4" />}
            </span>
            <span className="eo-dock-brand-text">USER PROFILE<span>{profileSubtitle(profile)}</span></span>
            <ChevronRight aria-hidden="true" className="eo-profile-chevron h-3 w-3" />
          </Btn>
        </div>
      </PopoverAnchor>
      <PopoverContent
        id="eo-profile-panel"
        aria-label="User profile menu"
        side="right"
        align="end"
        sideOffset={10}
        collisionPadding={12}
        className="eo-shell-pop eo-profile-panel"
        onCloseAutoFocus={(e) => {
          if (!chose.current) return;
          chose.current = false;
          e.preventDefault();
          document.getElementById("main-content")?.focus({ preventScroll: true });
        }}
      >
        <nav className="eo-profile-menu" aria-label="User profile">
          {PROFILE_MENU.map((m) => {
            const Icon = MENU_ICONS[m.icon] ?? UserRound;
            const current = slug === m.slug;
            return (
              <Link
                key={m.slug}
                to="/$page"
                params={{ page: m.slug }}
                className="eo-profile-item"
                aria-current={current ? "page" : undefined}
                onClick={() => {
                  chose.current = true;
                  setOpen(false);
                }}
              >
                <Icon aria-hidden="true" className="h-3.5 w-3.5 shrink-0" />
                <span className="eo-profile-item-text">
                  <span>{m.label}</span>
                  <span>{m.hint}</span>
                </span>
              </Link>
            );
          })}
        </nav>
      </PopoverContent>
    </Popover>
  );
}
