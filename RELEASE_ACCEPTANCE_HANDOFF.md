# ERROR OPTIMIZER V4 — External Release Acceptance Handoff

## Baseline
- **Repository:** `https://github.com/errorharish/Error-Optimizer-V4.git`
- **Branch:** `v4-maximum-performance`
- **Application Source Baseline:** `6cfdfb5e58f966e80eb455941da2512899f6e9ce`
- **Acceptance Script Commit:** `803153aa8d9cc20d4632255e10ada329981a65bf`
- **Acceptance Script:** `scripts/run_vm_release_acceptance.ps1`
- **Current Status:** `RELEASE BUILT — LIVE ACCEPTANCE PARTIAL`

## Release Artifacts (Unsigned — Built from `6cfdfb5`)
| Artifact | Path | Size | SHA-256 |
| --- | --- | ---: | --- |
| Standalone EXE | `dist/standalone/ERROR OPTIMIZER V4 Standalone.exe` | `86,524,679` bytes | `EF84B503195014649D0C7ED483617968B415DA8265FBAD6F7359E1A2BC3B31BC` |
| Setup Installer | `dist/release/ERROR OPTIMIZER V4 SETUP.exe` | `112,666,120` bytes | `104FFD9F6A4634974A4BED3ED99051136CF52E09997443DD298A5AD101A269E2` |

---

## 1. Isolated Windows VM Acceptance
**Required environment:** Disposable Windows 10/11 VM with Brave Browser and Mozilla Firefox installed (do **not** run on a production or developer workstation).

**Command:**
```powershell
.\scripts\run_vm_release_acceptance.ps1 -InstallAndUninstall -ConfirmDisposableVm
```

**Manual checks on the VM:**
1. **Startup:** Enable *Start With Windows* + *Start Minimized*, sign out and sign back in; verify single process launches minimized and `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\ERROR OPTIMIZER V4` + `StartupApproved\Run = 0x02` exist with no duplicate scheduled task.
2. **Brave policy (`debloat.browser.brave_background`):** Apply in Nexus → Debloat, verify `HKLM\SOFTWARE\Policies\BraveSoftware\Brave\BackgroundModeEnabled = 0 (REG_DWORD)`, confirm in `brave://policy`, revert and verify original state restored, re-apply and verify idempotency.
3. **Firefox policy (`debloat.browser.firefox_bg_update`):** Apply in Nexus → Debloat, verify `HKLM\SOFTWARE\Policies\Mozilla\Firefox\BackgroundAppUpdate = 0 (REG_DWORD)`, confirm in `about:policies`, revert and verify original state restored, re-apply and verify idempotency.
4. **Install/Uninstall:** Confirm `Setup.exe` exit `0`, app launches cleanly, `unins000.exe` exit `0`, `HKCU\...\Run` entry removed, and install directory removed.

**Pass criteria:** All exit codes `0`, browser policies recognized and reversible, no leftover startup entry or install directory after uninstall.

---

## 2. Live Disposable PWF Auth License Acceptance
**Required:** One disposable PWF Auth test key (never revoke a customer/production license).

**Sequence:**
1. Activate disposable key → confirm `Active` state and authorized optimization succeeds.
2. Expire or revoke the key on PWF Auth server → trigger refresh/heartbeat.
3. Confirm `%ProgramData%\ErrorOptimizer\license-revocation-recovery.json` records `authorizationLocked: true`, `triggerStatus`, stopped engines, and rollback counts.
4. Confirm protected IPC calls and `AutoOptimizeEngine.ExecuteAsync` reject execution with `LICENSE_REVOCATION_LOCKED`.
5. Renew/reactivate valid key → confirm `authorizationLocked: false`, `state: "Idle"`, and normal licensed operation resumes without blindly reapplying removed optimizations.

**Pass criteria:** Lock enforced during expiry/revocation, recovery JSON persisted accurately, clean unlock on renewal.

---

## 3. Authenticode Code Signing
**Required host:** Windows build/signing host with Windows SDK (`signtool.exe`) and an authorized OV/EV code-signing certificate with accessible private key (do **not** use self-signed certificates for production).

**Command:**
```powershell
.\scripts\run_vm_release_acceptance.ps1 -SignArtifacts -CertThumbprint <THUMBPRINT>
```

**Pass criteria:** `signtool sign` and `signtool verify /pa /all` exit `0` for both `ERROR OPTIMIZER V4 Standalone.exe` and `ERROR OPTIMIZER V4 SETUP.exe`, trusted RFC 3161 timestamp present, and final SHA-256 hashes recorded.

---

## Final Release Sign-Off Checklist
- [ ] Isolated Windows VM install / launch / sign-out-sign-in / uninstall passed
- [ ] Brave & Firefox policy apply / browser recognition / rollback / idempotency passed
- [ ] Disposable PWF Auth live expiry/revocation → lock → renewal unlock passed
- [ ] Authenticode signing & `signtool verify /pa /all` passed for both artifacts
- [ ] Final post-signing SHA-256 hashes recorded
