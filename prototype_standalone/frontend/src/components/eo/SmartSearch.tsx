// Inline global search in an independent floating glass card with a live dropdown below.
import { useLocation, useNavigate } from "@tanstack/react-router";
import { Circle, Search, ArrowUpRight, X } from "lucide-react";
import { Fragment, useCallback, useEffect, useId, useMemo, useRef, useState } from "react";
import { hrefFor } from "@/lib/eo/registry";
import {
  commandGroup,
  highlightSegments,
  searchPages,
  type SearchEntry,
} from "@/lib/eo/smartSearch";
import { ICONS } from "./icons";

function Hl({ text, q }: { text: string; q: string }) {
  return (
    <>
      {highlightSegments(text, q).map((s, i) =>
        s.hit ? (
          <mark key={i} className="eo-ss-hit">
            {s.text}
          </mark>
        ) : (
          <Fragment key={i}>{s.text}</Fragment>
        ),
      )}
    </>
  );
}

type Section = { label: string; items: { entry: SearchEntry; keyword?: string | undefined }[] };

export function SmartSearch() {
  const navigate = useNavigate();
  const loc = useLocation();
  const slug = loc.pathname.replace(/^\//, "");
  const [query, setQuery] = useState("");
  const [open, setOpen] = useState(false);
  const [active, setActive] = useState(0);

  const rootRef = useRef<HTMLDivElement>(null);
  const inputRef = useRef<HTMLInputElement>(null);
  const listRef = useRef<HTMLDivElement>(null);
  const id = useId();
  const listId = `${id}-list`;

  const trimmed = query.trim();
  const sections: Section[] = useMemo(() => {
    if (!trimmed) return [];
    const results = searchPages(trimmed);
    const labels = [...new Set(results.map((r) => commandGroup(r.entry)))];
    return labels.map((label) => ({
      label,
      items: results
        .filter((r) => commandGroup(r.entry) === label)
        .map((r) => ({ entry: r.entry, keyword: r.matchedKeyword })),
    }));
  }, [trimmed]);
  const flat = useMemo(() => sections.flatMap((s) => s.items), [sections]);
  const showDropdown = open && trimmed.length > 0;

  useEffect(() => setActive(0), [trimmed, open]);
  useEffect(() => {
    if (!showDropdown) return;
    listRef.current
      ?.querySelector<HTMLElement>(`[data-idx="${active}"]`)
      ?.scrollIntoView({ block: "nearest" });
  }, [active, showDropdown]);

  const close = useCallback(() => setOpen(false), []);
  const go = useCallback(
    (entry: SearchEntry) => {
      setOpen(false);
      setQuery("");
      inputRef.current?.blur();
      if (entry.slug !== slug) navigate({ to: hrefFor(entry.slug) as never });
    },
    [navigate, slug],
  );

  // Click-outside dismisses the dropdown.
  useEffect(() => {
    if (!showDropdown) return;
    const onPointerDown = (e: MouseEvent) => {
      if (rootRef.current && !rootRef.current.contains(e.target as Node)) {
        setOpen(false);
      }
    };
    document.addEventListener("mousedown", onPointerDown);
    return () => document.removeEventListener("mousedown", onPointerDown);
  }, [showDropdown]);

  // Single global Ctrl + K (⌘ + K on macOS) listener focuses the inline search input directly.
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && !e.altKey && e.key.toLowerCase() === "k") {
        const target = e.target as HTMLElement | null;
        const isOtherEditable =
          target &&
          target !== inputRef.current &&
          (target.tagName === "INPUT" || target.tagName === "TEXTAREA" || target.isContentEditable);
        if (isOtherEditable) return;
        e.preventDefault();
        inputRef.current?.focus();
        inputRef.current?.select();
        if (inputRef.current?.value.trim()) setOpen(true);
      }
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, []);

  const onKeyDown = (e: React.KeyboardEvent<HTMLInputElement>) => {
    if (e.key === "Escape") {
      e.preventDefault();
      close();
    } else if (e.key === "ArrowDown") {
      if (showDropdown && flat.length) {
        e.preventDefault();
        setActive((a) => (a + 1) % flat.length);
      }
    } else if (e.key === "ArrowUp") {
      if (showDropdown && flat.length) {
        e.preventDefault();
        setActive((a) => (a - 1 + flat.length) % flat.length);
      }
    } else if (e.key === "Enter") {
      const item = showDropdown ? flat[active] : undefined;
      if (item) {
        e.preventDefault();
        go(item.entry);
      }
    }
  };

  const activeId = showDropdown && flat[active] ? `${id}-opt-${active}` : undefined;
  let idx = -1;

  return (
    <div ref={rootRef} className="eo-ss">
      <div className="eo-nav-search-card">
        <Search aria-hidden="true" className="eo-ss-icon" />
        <input
          ref={inputRef}
          type="text"
          role="combobox"
          aria-label="Search pages, optimizations, tools..."
          aria-expanded={showDropdown}
          aria-controls={showDropdown ? listId : undefined}
          aria-autocomplete="list"
          aria-activedescendant={activeId}
          autoComplete="off"
          spellCheck={false}
          placeholder="Search pages, optimizations, tools..."
          value={query}
          onFocus={() => { if (trimmed) setOpen(true); }}
          onChange={(e) => {
            const next = e.target.value;
            setQuery(next);
            setOpen(next.trim().length > 0);
          }}
          onKeyDown={onKeyDown}
          className="eo-ss-input"
        />
        {query.length > 0 && (
          <button
            type="button"
            className="eo-cmd-clear"
            aria-label="Clear search"
            onClick={() => {
              setQuery("");
              setOpen(false);
              inputRef.current?.focus();
            }}
          >
            <X className="h-3.5 w-3.5" aria-hidden="true" />
          </button>
        )}
        <kbd className="eo-ss-kbd" aria-hidden="true">Ctrl + K</kbd>
      </div>

      {showDropdown && (
        <div
          ref={listRef}
          id={listId}
          role="listbox"
          aria-label="Search results"
          className="eo-nav-search-pop"
        >
          {flat.length === 0 ? (
            <div className="eo-nav-search-empty" role="presentation">
              No matching results
            </div>
          ) : (
            sections.map((sec) => (
              <div key={sec.label} role="group" aria-label={sec.label} className="eo-ss-group">
                <div className="eo-ss-group-label" aria-hidden="true">
                  {sec.label}
                </div>
                {sec.items.map(({ entry, keyword }) => {
                  idx += 1;
                  const i = idx;
                  const C = ICONS[entry.icon] ?? Circle;
                  return (
                    <div
                      key={`${sec.label}-${entry.slug}`}
                      id={`${id}-opt-${i}`}
                      role="option"
                      aria-selected={i === active}
                      data-idx={i}
                      className="eo-ss-opt"
                      onPointerMove={() => i !== active && setActive(i)}
                      onPointerDown={(e) => e.preventDefault()}
                      onClick={() => go(entry)}
                    >
                      <span className="eo-ss-opt-icon" aria-hidden="true">
                        <C className="h-3.5 w-3.5" />
                      </span>
                      <span className="eo-ss-opt-body">
                        <span className="eo-ss-opt-title">
                          <Hl text={entry.title} q={trimmed} />
                        </span>
                        <span className="eo-ss-opt-desc">
                          <Hl text={entry.description} q={trimmed} />
                        </span>
                      </span>
                      <span className="eo-ss-opt-meta">
                        <ArrowUpRight aria-hidden="true" className="h-3.5 w-3.5" />
                        {keyword ? (
                          <span className="eo-ss-kw">
                            <Hl text={keyword} q={trimmed} />
                          </span>
                        ) : (
                          <span className="eo-ss-cat">{entry.category}</span>
                        )}
                      </span>
                    </div>
                  );
                })}
              </div>
            ))
          )}
        </div>
      )}
    </div>
  );
}
