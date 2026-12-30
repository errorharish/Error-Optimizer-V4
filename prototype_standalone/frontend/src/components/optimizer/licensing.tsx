import { createContext, useContext, useEffect, useRef, useState, type ReactNode } from "react";
import { Link, useRouterState } from "@tanstack/react-router";
import {
  ArrowRight,
  Check,
  CircleHelp,
  KeyRound,
  LockKeyhole,
  Minus,
  Monitor,
  RotateCw,
  ShieldCheck,
  TriangleAlert,
  X,
  Zap,
} from "lucide-react";
import { postHostFireAndForget } from "@/lib/eo/hostRpc";
import {
  getLicensingAdapter,
  licenseKeyError,
  parseLicenseResult,
  type LicenseStatus,
} from "@/lib/licensing";
import { useDemo } from "./engine";
import { Logo, Shell } from "./shared";

type Phase =
  | "initializing"
  | "checking"
  | "activating"
  | "validating"
  | "unavailable"
  | "connection-failed"
  | LicenseStatus;
interface LicenseContext {
  phase: Phase;
  busy: boolean;
  error: string | null;
  connected: boolean;
  check: () => void;
  activate: (key: string) => void;
}
const Context = createContext<LicenseContext | null>(null);
export function useLicense() {
  const context = useContext(Context);
  if (!context) throw new Error("Licensing provider required");
  return context;
}
export function LicensingProvider({ children }: { children: ReactNode }) {
  const [phase, setPhase] = useState<Phase>("initializing");
  const [error, setError] = useState<string | null>(null);
  const [connected, setConnected] = useState(false);
  const controller = useRef<AbortController | null>(null);
  const locked = useRef(false);
  async function run(key?: string) {
    if (locked.current) return;
    if (key !== undefined) {
      const invalid = licenseKeyError(key);
      if (invalid) {
        setError(invalid);
        return;
      }
    }
    const adapter = getLicensingAdapter();
    setConnected(!!adapter);
    if (!adapter) {
      setPhase("unavailable");
      setError(
        key === undefined
          ? null
          : "Activation is unavailable. Connect the ERROR OPTIMIZER licensing service first.",
      );
      return;
    }
    locked.current = true;
    const active = new AbortController();
    controller.current = active;
    // Bound a stalled host operation; late responses cannot grant access.
    let timeout: ReturnType<typeof setTimeout>;
    const deadline = new Promise<never>((_resolve, reject) => {
      timeout = setTimeout(() => {
        active.abort();
        reject(new Error("Licensing timeout"));
      }, 20000);
    });
    setError(null);
    try {
      let result;
      if (key !== undefined) {
        setPhase("activating");
        await Promise.race([adapter.activate(key.trim(), active.signal), deadline]);
        if (active.signal.aborted) throw new Error("Cancelled");
        setPhase("validating");
        result = await Promise.race([adapter.validate(active.signal), deadline]);
      } else {
        setPhase("checking");
        result = await Promise.race([adapter.check(active.signal), deadline]);
        if (active.signal.aborted) throw new Error("Cancelled");
        if (parseLicenseResult(result).status === "valid") {
          setPhase("validating");
          result = await Promise.race([adapter.validate(active.signal), deadline]);
        }
      }
      if (!active.signal.aborted) setPhase(parseLicenseResult(result).status);
    } catch {
      if (controller.current === active) {
        setPhase("connection-failed");
        setError("We couldn’t reach the licensing service. Check your connection and try again.");
      }
    } finally {
      clearTimeout(timeout!);
      if (controller.current === active) {
        locked.current = false;
        controller.current = null;
      }
    }
  }
  useEffect(() => {
    void run();
    return () => {
      const active = controller.current;
      controller.current = null;
      active?.abort();
      locked.current = false;
    };
  }, []);
  const busy = ["initializing", "checking", "activating", "validating"].includes(phase);
  return (
    <Context.Provider
      value={{
        phase,
        busy,
        error,
        connected,
        check: () => {
          void run();
        },
        activate: (key) => {
          void run(key);
        },
      }}
    >
      {children}
    </Context.Provider>
  );
}
const statuses: Record<Phase, string> = {
  initializing: "Initializing application",
  checking: "Checking existing license",
  activating: "Activating license",
  validating: "Validating license",
  unavailable: "Licensing service not connected",
  "connection-failed": "Connection failed",
  "not-found": "No license found",
  valid: "License valid",
  invalid: "License invalid",
  expired: "License expired",
  revoked: "License revoked",
};
export function LicensedWorkspace({ children }: { children: ReactNode }) {
  const path = useRouterState({ select: (s) => s.location.pathname });
  const { phase, connected } = useLicense();
  const { state } = useDemo();
  useEffect(() => {
    const root = document.documentElement.classList;
    root.toggle("light-theme", !!state.settings["themeLight"]);
    root.toggle("accent-neutral", !!state.settings["accentNeutral"]);
    root.toggle("accent-sage", !state.settings["accentNeutral"] && !!state.settings["accentSage"]);
    root.toggle("no-motion", state.settings["Animations & Motions"] === false);
  }, [state.settings]);
  if (path === "/" || path === "/license") return <>{children}</>;
  // Existing pages remain explicitly labelled simulations when no host is connected.
  // A connected desktop host never gets a demo escape from a rejected license.
  if (phase === "initializing" || (connected && phase !== "valid")) return <LicenseScreen />;
  return <Shell>{children}</Shell>;
}
export function LicenseScreen() {
  const { phase, busy, error, connected, check, activate } = useLicense();
  const { desktop } = useDemo();
  const [key, setKey] = useState("");
  const [showHelp, setShowHelp] = useState(false);
  const loading = phase === "initializing" || phase === "checking" || phase === "validating";
  const valid = phase === "valid";
  const failure = ["invalid", "expired", "revoked", "connection-failed"].includes(phase);
  return (
    <div className="license-launcher">
      <header
        className="license-topbar"
        onMouseDown={(e) => {
          if (!desktop.isDesktop || e.button !== 0) return;
          const target = e.target as HTMLElement | null;
          if (target?.closest("button, a, input, select, textarea, [role='button']")) {
            return;
          }
          postHostFireAndForget("window:drag");
        }}
      >
        <div className="license-wordmark">
          <Logo />
          <div>
            <b>ERROR OPTIMIZER</b>
            <span>
              V4 <i>PRO</i>
            </span>
          </div>
        </div>
        <div className="license-topbar-right">
          <span className="license-top-label">
            <LockKeyhole size={13} /> License authentication
          </span>
          {desktop.isDesktop && (
            <div className="win-controls" aria-label="Window controls">
              <span className="win-ctrl-divider" aria-hidden="true" />
              <button
                type="button"
                className="win-ctrl-btn"
                aria-label="Minimize"
                title="Minimize"
                onClick={() => postHostFireAndForget("window:minimize")}
              >
                <Minus size={16} strokeWidth={2} aria-hidden="true" />
              </button>
              <button
                type="button"
                className="win-ctrl-btn close"
                aria-label="Close"
                title="Close"
                onClick={() => postHostFireAndForget("window:close")}
              >
                <X size={16} strokeWidth={2} aria-hidden="true" />
              </button>
            </div>
          )}
        </div>
      </header>
      <main className="license-main">
        <section className="license-layout" aria-label="Product licensing">
          <aside className="license-intro">
            <div className="license-edition">
              <Zap size={14} /> PROFESSIONAL EDITION
            </div>
            <h1>
              Your workspace.
              <br />
              Ready when you are.
            </h1>
            <p>
              Precision tools for a better Windows experience.
              <br className="license-desktop-break" /> Activate your license to access ERROR
              OPTIMIZER V4.
            </p>
            <div className="license-product-summary">
              <div className="license-product-icon">
                <Monitor size={25} strokeWidth={1.4} />
              </div>
              <div>
                <b>ERROR OPTIMIZER V4</b>
                <span>Windows optimization workspace</span>
              </div>
            </div>
            <ol className="license-steps" aria-label="Activation steps">
              <li data-active={!valid}>
                <span>{valid ? <Check size={12} /> : "01"}</span>
                <div>
                  <b>Activate your license</b>
                  <small>Enter the key provided with your purchase.</small>
                </div>
              </li>
              <li data-active={valid}>
                <span>02</span>
                <div>
                  <b>Verify your access</b>
                  <small>Your license is validated by the licensing service.</small>
                </div>
              </li>
              <li>
                <span>03</span>
                <div>
                  <b>Open your workspace</b>
                  <small>Continue to your optimization dashboard.</small>
                </div>
              </li>
            </ol>
            <div className="license-intro-bottom">
              <ShieldCheck size={15} />
              <span>No system changes during activation.</span>
            </div>
          </aside>
          <div
            className="license-form-panel"
            key={loading ? "loading" : valid ? "valid" : "activation"}
          >
            <div className="license-panel-eyebrow">
              <span>PRODUCT LICENSE</span>
              <span className="label-pill">V4.0.0</span>
            </div>
            <div className="license-key-icon">
              {valid ? <ShieldCheck size={23} /> : <KeyRound size={23} />}
            </div>
            <h2>
              {loading
                ? "Preparing your workspace"
                : valid
                  ? "You’re ready to go"
                  : "Activate your license"}
            </h2>
            <p className="license-description">
              {loading
                ? "Checking licensing availability before opening the application."
                : valid
                  ? "Your license has been validated. Your workspace is ready."
                  : "Enter your license key to verify your access and unlock your workspace."}
            </p>
            {loading ? (
              <div className="license-loading" role="status">
                <span className="spinner" />
                <b>{statuses[phase]}</b>
                <small>Please keep this window open.</small>
              </div>
            ) : valid ? (
              <>
                <div className="license-status" data-success="true" role="status">
                  <ShieldCheck size={17} />
                  <div>
                    <b>License valid</b>
                    <p>Access confirmed by the licensing service.</p>
                  </div>
                </div>
                <Link className="license-continue primary" to="/dashboard">
                  Open workspace <ArrowRight size={16} />
                </Link>
              </>
            ) : (
              <>
                <form
                  onSubmit={(e) => {
                    e.preventDefault();
                    activate(key);
                  }}
                  aria-busy={busy}
                >
                  <label htmlFor="license-key">License key</label>
                  <div className="license-input-wrap" data-error={!!error}>
                    <KeyRound size={16} />
                    <input
                      id="license-key"
                      type="text"
                      placeholder="Enter your license key"
                      autoComplete="off"
                      spellCheck={false}
                      value={key}
                      disabled={busy}
                      aria-describedby="license-key-hint license-feedback"
                      aria-invalid={!!error}
                      onChange={(e) => setKey(e.target.value)}
                    />
                  </div>
                  <small id="license-key-hint">
                    Paste your key exactly as it appears in your purchase confirmation.
                  </small>
                  <button className="primary license-activate" type="submit" disabled={busy}>
                    {busy ? (
                      <>
                        <span className="spinner" />
                        Activating license
                      </>
                    ) : (
                      <>
                        Activate license <ArrowRight size={16} />
                      </>
                    )}
                  </button>
                </form>
                <div
                  id="license-feedback"
                  role={error || failure ? "alert" : "status"}
                  className="license-status"
                  data-failure={!!error || failure}
                >
                  {error || failure ? <TriangleAlert size={17} /> : <LockKeyhole size={17} />}
                  <div>
                    <b>{statuses[phase]}</b>
                    <p>
                      {error ??
                        (phase === "unavailable"
                          ? "This frontend is ready to connect to the desktop licensing service. No license has been checked or activated."
                          : phase === "expired"
                            ? "Renew your license, then check again or enter a new key."
                            : phase === "revoked"
                              ? "This license no longer grants access. Contact your license provider."
                              : phase === "invalid"
                                ? "Check your key and try again."
                                : "Activate a license to continue to your workspace.")}
                    </p>
                  </div>
                </div>
                <div className="license-rescan">
                  <span>Already have an activated license?</span>
                  <button type="button" className="text-button" disabled={busy} onClick={check}>
                    <RotateCw size={12} /> Check again
                  </button>
                </div>
              </>
            )}
            <div className="license-help">
              <button
                className="text-button"
                type="button"
                aria-expanded={showHelp}
                onClick={() => setShowHelp((value) => !value)}
              >
                <CircleHelp size={14} /> Need help with activation?
              </button>
              {showHelp && (
                <p>
                  Use the key from your purchase confirmation. If your key is missing, expired or
                  revoked, contact the provider you purchased it from. Activation requires the
                  connected desktop licensing service.
                </p>
              )}
            </div>
          </div>
        </section>
        {!connected && !busy && (
          <div className="license-preview-note">
            <span className="label-pill">FRONTEND PREVIEW</span>
            <p>The workspace contains simulated operations, not licensed application access.</p>
            <Link to="/dashboard">
              Preview demo workspace <ArrowRight size={13} />
            </Link>
          </div>
        )}
      </main>
      <footer className="license-bottom">
        <span>
          ERROR OPTIMIZER V4 <span className="footer-dot">·</span> Version 4.0.0
        </span>
        <span>
          <ShieldCheck size={13} /> {valid ? "License verified" : "License activation required"}
        </span>
      </footer>
    </div>
  );
}
