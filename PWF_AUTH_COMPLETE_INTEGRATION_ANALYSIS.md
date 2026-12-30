# PWF AUTH → ERROR OPTIMIZER V4 | Complete Integration Analysis

**Document Scope:** Technical Verification & Integration Blueprint (Analysis Only — Zero Source Modifications)  
**Target SDK Package:** `PWFAuth` `.NET 8.0` NuGet `1.11.1` (`C:\Users\zion\.nuget\packages\pwfauth\1.11.1\lib\net8.0\PWFAuth.dll`, verified via reflection and `PWFAuth.xml`)  
**Workspace Audited:** `D:\SOFTWARE PROJECTS\ERROR OPTIMIZER`

---

## 1. Executive Summary

ERROR OPTIMIZER V4 already possesses a substantial PWF Auth integration built around a single centralized `PwfClient` session ([PwfAuthSdkSession.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Core/Implementations/Licensing/PwfAuthSdkSession.cs)), a centralized licensing coordinator ([PwfLicensingService.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Core/Implementations/Licensing/PwfLicensingService.cs)), DPAPI key persistence ([DpapiLicenseStore.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Core/Implementations/Licensing/DpapiLicenseStore.cs)), encrypted/RSA-verified OTA updates ([AutoUpdateService.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Core/Implementations/Updates/AutoUpdateService.cs)), Named Pipe + In-Process authorization ([NamedPipeServer.Licensing.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Service/NamedPipeServer.Licensing.cs), [IpcAuthorizationPolicy.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.IPC/Security/IpcAuthorizationPolicy.cs)), background worker gating ([AdaptiveProcessWorker.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Service/Workers/AdaptiveProcessWorker.cs), [AutoOptimizeWorker.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Service/Workers/AutoOptimizeWorker.cs)), and synchronized React/WebView2 views ([LicenseView.tsx](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/prototype_standalone/frontend/src/components/eo/LicenseView.tsx), [SettingsCenter.tsx](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/prototype_standalone/frontend/src/components/eo/SettingsCenter.tsx), [Profile.tsx](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/prototype_standalone/frontend/src/components/eo/pages/Profile.tsx), [UpdatesView.tsx](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/prototype_standalone/frontend/src/components/eo/UpdatesView.tsx)).

However, forensic comparison against `PWFAuth 1.11.1`, official PWF Auth documentation, and ERROR OPTIMIZER V4's non-negotiable security/policy constraints reveals **specific verified gaps** before PWF Auth becomes a complete, conflict-free Single Source of Truth:

1. **CRITICAL POLICY CONFLICT — HWID Reset Flow:** The codebase currently exposes and invokes customer self-service HWID reset (`ResetHardwareIdAsync` via `IpcMessageType.ResetLicenseDevice`, `license:reset-device`, and `"Reset to This Device"` UI), whereas the required policy is **No customer self-service HWID reset — Admin must approve and execute resets through PWF Auth**. In addition, `PWFAuth 1.11.1` explicitly marks `PwfClient.RequestHardwareResetAsync` `[Obsolete]`.
2. **Add-on Entitlement Gating & Redemption Missing in Optimization Pipeline:** `PwfLicensingService` synchronizes `Addons` (`Entitlements`) and reacts to `AddonsChanged`, and the UI renders them, **but** no optimization engine/planner gates advanced features by `HasAddon(code)`, and `PwfClient.RedeemAddonAsync(addonKey)` is not wired.
3. **Partial Hardcoded Fallbacks Still Present Outside Core Licensing:** `SettingsCenter.tsx` (`SystemSection` displays `"ERROR OPTIMIZER — VERSION V4"` and `"desktop-ui"`), `MiscPages.tsx` (`AboutPage` renders `"/favicon.png"` and 4 static social links when PWF Auth links are absent/unsynced), and `Shell.tsx` (`"ERROR OPTIMIZER"`, `"V4 · Professional"`) do not fully bind to `ecosystem.logoUrl` / `ecosystem.appName` / `ecosystem.currentAppVersion`.
4. **Error Code Granularity Gaps:** `PwfErrorCodes.ClockSkew` maps to generic `NetworkError`, `OpenAccessLimit` / server IP-rule blocks (`BLOCKED`) map to `InvalidKey`, and `CLIENT_TOO_OLD` update enforcement replies are not explicitly routed into `IUpdateService`.
5. **Protected Files & Customer Variables Only Partially Integrated:** `GetResourceAsync` currently exposes SHA-256 metadata only (`FetchProtectedResourceMetadataAsync`) with no runtime consumption or `LoadModuleAsync` usage; `GetVariablesAsync` is read-only (`SetVariableAsync`, `DeleteVariableAsync`, `GetVariableAsync` are not exposed).
6. **Upload Size Constraint for Setup.exe OTA:** Standalone ZIP (~78.4 MB) fits within the ~95 MB PWF Auth dashboard upload cap, while the full bundled Setup EXE (~107.6 MB) exceeds it and requires external HTTPS CDN URLs or smaller installer packaging.

---

## 2. Verified `PWFAuth 1.11.1` `.NET 8.0` SDK & HTTP Surface

All types, constants, attributes, methods, and events verified directly from `PWFAuth.dll` (`1.11.1`) and `PWFAuth.xml`:

### 2.1 Transport & Security Primitives
- **Base Origin Enforced by SDK:** `https://pwfauth.com` (`PwfClientOptions.BaseUrl`; `ServerAuth.ValidateOrigin` rejects any other origin including localhost; responses signed with `PWF-REPLY-V2` / `PWF-REPLY-V1`).
- **Cryptographic Envelope:** `CryptoEnvelope` (AES-256-CBC + HMAC-SHA256 with keys derived from 64-char hex `AppSecret`, `±300s` replay window, `AutoCorrectClock` auto-offset recovery).
- **Hardware Binding (`PWFAuth.HardwareId`):** Reads 64-bit registry `Cryptography\MachineGuid` (`HardwareId.Get()`), zero `wmic`/`reg.exe` dependency; migrates legacy 32-bit/host-name bindings seamlessly via `hwid_prev` (`HardwareId.GetPrevious()`). Throws `PwfHardwareIdException` if unavailable.

### 2.2 Complete `PwfClient` Public API (`PWFAuth.dll 1.11.1`)
- **State Properties & Events:**
  - `LicenseKey`, `SupportId`, `SessionId`, `HardwareId`, `HeartbeatIntervalSeconds`, `IsSignedIn`, `IReadOnlyList<PwfAddon> Addons`
  - `bool HasAddon(string code)`
  - `event EventHandler<SessionEndedEventArgs> SessionEnded`
  - `event EventHandler AddonsChanged`
- **License-Key & Session Lifecycle Methods:**
  - `Task<PwfResponse> LoginAsync(string licenseKey, CancellationToken)`
  - `Task<PwfResponse> CheckKeyAsync(string licenseKey, CancellationToken)` *(reads key status/entitlements without opening a session or consuming a device seat)*
  - `Task<PwfResponse> HeartbeatAsync(CancellationToken)` / `void StartHeartbeat()` / `void StopHeartbeat()` / `Task RunHeartbeatAsync(CancellationToken)`
  - `Task<PwfResponse> LogoutAsync(CancellationToken)` *(ends server session; does **not** unbind HWID)*
- **Dynamic App Settings, Messages, Slides & Social Telemetry:**
  - `Task<PwfResponse> GetAppInfoAsync(CancellationToken)`
  - `Task<PwfResponse> GetTextsAsync(CancellationToken)` *(requires active session; merges per-key overrides over app defaults)*
  - `Task<PwfResponse> GetSlidesAsync(CancellationToken)`
  - `Task<PwfResponse> TrackSocialClickAsync(int linkId, CancellationToken)`
- **Add-ons, Protected Resources & Dynamic Variables:**
  - `Task<IReadOnlyList<PwfAddon>> GetAddonsAsync(CancellationToken)`
  - `Task<PwfAddon> RedeemAddonAsync(string addonKey, CancellationToken)`
  - `Task<byte[]> GetResourceAsync(string name, CancellationToken)` *(signed-in session required; per-customer marked + SHA-256 verified)*
  - `Task<Assembly> LoadModuleAsync(string name, CancellationToken)` *(signed-in session required; loads watermarked .NET assembly from memory via `byte[]`, never touches disk)*
  - `Task<string?> GetVariableAsync(string name, CancellationToken)`
  - `Task SetVariableAsync(string name, string value, CancellationToken)` *(key ≤64 chars, value ≤4 KB)*
  - `Task<bool> DeleteVariableAsync(string name, CancellationToken)`
  - `Task<IReadOnlyDictionary<string, string>> GetVariablesAsync(CancellationToken)`
- **OTA Updates, HWID Reset & Trials:**
  - `Task<PwfResponse> CheckUpdateAsync(string currentVersion, string channel, CancellationToken)` (`channel`: `"stable"`, `"beta"`, `"alpha"`)
  - `Task<PwfResponse> ResetHardwareIdAsync(string licenseKey, string reason, CancellationToken)` *(instant self-service unbind when dashboard allows)*
  - `Task<PwfResponse> RequestHardwareResetAsync(string licenseKey, string reason, CancellationToken)` **`[Obsolete("Reset requests are not shown in the PWF Auth dashboard yet. Use ResetHardwareIdAsync for an instant self-service reset.")]`**
  - `Task<PwfResponse> CreateTrialAsync(CancellationToken)` *(opt-in per application)*
- **User Account Methods (Unused in `LicenseKeyOnly` Mode):**
  - `RegisterAccountAsync`, `AccountLoginAsync`, `ChangeAccountPasswordAsync`, `RegisterAccountWithKeyAsync`, `RedeemKeyAsync(username, password, key)`, `RedeemKeyAsync(key)`
- **Raw Transport Escape Hatches:**
  - `PostEnvelopeAsync`, `GetEnvelopeAsync`, `PostPlainAsync`

### 2.3 Verified `PwfErrorCodes` Constants (`PWFAuth 1.11.1`)
- `"MISSING_FIELDS"`, `"INVALID_KEY"`, `"INVALID_CREDENTIALS"`, `"HWID_MISMATCH"`, `"DEVICE_LIMIT"`, `"OPEN_ACCESS_LIMIT"`, `"EXPIRED"`, `"BANNED"`, `"PAUSED"`, `"MAINTENANCE"`, `"SESSION_EXPIRED"`, `"SESSION_MISMATCH"`, `"SESSION_REVOKED"`, `"HWID_RESET"`, `"TRIAL_DISABLED"`, `"TRIAL_USED"`, `"TRIAL_LIMIT"`, `"KEY_NOT_ACTIVE"`, `"NO_HWID"`, `"RATE_LIMITED"`, `"SELF_RESET_DISABLED"`, `"KEY_REQUIRED"`, `"KEY_ALREADY_USED"`, `"KEY_IN_USE"`, `"KEY_REDEEMED"`, `"ALREADY_LIFETIME"`, `"USERNAME_EXISTS"`, `"ADDON_KEY_NOT_FOUND"`, `"ADDON_KEY_USED"`, `"ADDON_UNAVAILABLE"`, `"NETWORK_LOST"`, `"CLOCK_SKEW"`
- Helper: `PwfErrorCodes.EndsSession(string errorCode)` classifies fatal termination codes (`BANNED`, `PAUSED`, `EXPIRED`, `HWID_RESET`, `MAINTENANCE`, `SESSION_REVOKED`, `SESSION_EXPIRED`, `SESSION_MISMATCH`, `KEY_REDEEMED`, etc.).

### 2.4 Server-Only / Out-of-Client PWF Auth Features
- **Developer API (`/api/v1`, `Authorization: Bearer pwf_...`):** Generates, searches, extends, bans/pauses, deletes, and resets HWIDs on keys programmatically. Must remain strictly on a secure developer backend/bot — **never inside desktop binaries**.
- **Webhooks (`X-Webhook-Signature-V2` HMAC-SHA256):** Server-to-server HTTP POST deliveries (up to 10 endpoints/app or Discord webhook) for `key.created`, `key.activated`, `key.redeemed`, `key.banned`, `key.paused`, `key.hwid_reset`, `key.suspected_leak`, `app.revoked`, `order.completed`, `order.refunded`, `account.registered`, `trial.created`.
- **Stores & Resellers:** Stripe, SellAuth, Shoppex, Sell.app e-commerce provisioning & vendor credit/reseller portals.

---

## 3. Complete PWF Auth Integration Matrix

| Feature | Capability | API / SDK | Access | Backend | Frontend | Sync | Status | Action |
|---|---|---|---|---|---|---|---|---|
| **General / App Settings** | Controls app display name, version, download URL, logo URL, login welcome message, maintenance state & message | `PwfClient.GetAppInfoAsync(ct)` (`/api/app/info.php`) | Customer (App Secret) | Implemented in `PwfAuthSdkSession.FetchEcosystemSnapshotAsync`, `PwfLicensingService.RefreshEcosystemAsync`, offline cache `pwf_ecosystem_cache.json` | Rendered in `LicenseView.tsx`, `SettingsCenter.tsx`, `Profile.tsx`; `MiscPages.tsx` (`AboutPage`) & `Shell.tsx` have fallback static identity | Startup (`InitializeAsync`), Login, 15m Worker (`LicenseSessionMonitorWorker`), Manual (`license:refresh-ecosystem`) | **Partial** (core synced; minor shell/Settings static text leftovers) | Wire `eco.logoUrl` / `eco.appName` / `eco.currentAppVersion` consistently into `Shell.tsx`, `AboutPage`, and `SettingsCenter.tsx` System section (showing PWF values when present, host build version fallback only when unsynced) |
| **Licensing & Key Activation** | License-key-only auth (`LoginAsync`), pre-login non-consuming check (`CheckKeyAsync`), clean logout (`LogoutAsync`), DPAPI storage | `LoginAsync`, `CheckKeyAsync`, `LogoutAsync`, `HardwareId.Get/GetPrevious` | Customer (Key + App Secret) | `PwfLicensingService`, `PwfAuthSdkSession`, `DpapiLicenseStore`, `PwfAppSecretResolver`, `NamedPipeServer.Licensing.cs`, `InProcessBackend` | `LicenseView.tsx` (Activation Gate + Dashboard), `licenseStore.ts`, `Shell.tsx` | Startup, Login, Manual | **Existing** | Optionally call `CheckKeyAsync` before `LoginAsync` on manual re-check or when showing key info without consuming a seat on `DeviceLimit` |
| **User Accounts Mode** | Username/password registration, login, password change, key redemption | `RegisterAccountAsync`, `AccountLoginAsync`, `ChangeAccountPasswordAsync`, `RegisterAccountWithKeyAsync`, `RedeemKeyAsync` | Customer | Intentionally omitted (`LicenseKeyOnly` mode) | Intentionally omitted (`authMode: "LicenseKeyOnly"`) | N/A | **Unsupported (By Design)** | Keep excluded per ERROR OPTIMIZER V4 LicenseKeyOnly policy; reject `KEY_REDEEMED` with explicit guidance |
| **Welcome, Success, Refusal & Runtime Messages** | Server-controlled welcome banners, invalid/banned/expired/refusal messages, runtime termination text, per-key overrides | `PwfResponse.Message`, `SessionEndedEventArgs.Message`, `GetTextsAsync(ct)` | Customer (Signed-in for `GetTextsAsync`) | `PwfLicensingService.ResolveRemoteFailureText`, `ApplyTextsResponse`, `RemoteTexts` map | `LicenseView.tsx`, `SettingsCenter.tsx`, `Profile.tsx` | Login, Active 15m Poll, Manual | **Partial** | Map `OpenAccessLimit`, `KeyRedeemed`, `ClockSkew`, and `Blocked` rules cleanly in `MapErrorCode` and source fallback strings via `RemoteTexts` keys before falling back to local defaults |
| **Expiry, Duration & Clock Sync** | Subscription expiration UTC, days remaining, lifetime flag, server clock drift recovery (`±300s`) | `LoginAsync`/`HeartbeatAsync` (`expires_at`, `days_remaining`), `PwfErrorCodes.Expired`, `PwfErrorCodes.ClockSkew`, `PwfClientOptions.AutoCorrectClock` | Customer / Server | `PwfAuthSdkSession.ParseResponse`, `PwfLicensingService.MapErrorCode` | `LicenseView.tsx`, `SettingsCenter.tsx`, `Profile.tsx` | Login, Runtime Heartbeat | **Partial** | Separate `PwfErrorCodes.ClockSkew` into its own actionable status/message (sync Windows time) instead of mapping into generic `NetworkError` |
| **HWID Binding & Admin Approval** | Locks key to 64-bit Windows `MachineGuid`; Admin resets HWID in Dashboard/Server -> active PC evicted on next heartbeat | `HardwareId.Get()`, `PwfErrorCodes.HwidMismatch`, `DeviceLimit`, `HwidReset`, `SelfResetDisabled` (`RequestHardwareResetAsync` is **`[Obsolete]`** in SDK 1.11.1; `/api/v1` Admin reset is **Server-only**) | Admin (Reset in PWF Dashboard / `/api/v1`); Customer (`LoginAsync` read) | `PwfLicensingService.ResetDeviceAsync` currently calls `ResetHardwareIdAsync`; `NamedPipeServer` exposes `ResetLicenseDevice` | `LicenseView.tsx` currently shows `"Reset to This Device"` CTA & modal | Login, Runtime Heartbeat (`HWID_RESET`) | **Policy Mismatch / Gap** | **Remove/disable customer self-service HWID reset** (`ResetDeviceAsync`, `license:reset-device`, `"Reset to This Device"` button/modal); turn Self-Service Reset **OFF** in PWF Dashboard; replace UI on `HwidMismatch`/`DeviceLimitReached` with Support ID + Customer Portal/Discord instructions and `"Re-check After Admin Reset"` button |
| **Social Links & Contact** | Dynamic community/support URLs, labels, enable flags, sort order, portal link, server-side click tracking | `GetAppInfoAsync` (`social_links`, `customer_portal_url`), `TrackSocialClickAsync(linkId)` | Customer | `PwfAuthSdkSession.ApplyAppInfoResponse`, `TrackSocialClickAsync`, `OperationsBridgeHandler.cs` (`window:open-external`) | `PwfEcosystemWidgets.tsx`, `LicenseView.tsx`, `SettingsCenter.tsx`, `Profile.tsx`, `MiscPages.tsx` (`AboutPage`) | Startup, Login, 15m Poll, Manual | **Existing** | Keep dynamic pipeline; ensure `AboutPage` never displays stale static URLs once PWF Auth connects (already done when `socialLinks.length > 0`) |
| **Add-ons & Entitlements** | Feature/tier add-ons attached to keys, real-time add-on updates on heartbeat, key redemption | `PwfClient.Addons`, `HasAddon(code)`, `AddonsChanged`, `GetAddonsAsync(ct)`, `RedeemAddonAsync(addonKey)` | Customer / Admin | `PwfLicensingService` syncs `Entitlements` & handles `AddonsChanged`; `RedeemAddonAsync` missing; **no engine/planner reads `Entitlements`** | Rendered in `LicenseView.tsx`, `SettingsCenter.tsx`, `Profile.tsx`; no Redeem Add-on input | Login, Runtime Heartbeat (`AddonsChanged`), Manual | **Partial / Missing** | Wire `RedeemAddonAsync` (if add-on keys are sold separately) and enforce add-on gating (`HasEntitlement(code)`) cleanly inside `UniversalEligibilityEngine` / `NamedPipeServer` for designated add-on features |
| **Protected Files & In-Memory Modules** | Server-hosted watermarked files (`GetResourceAsync`, SHA-256 verified) and diskless .NET DLLs (`LoadModuleAsync`, `Assembly.Load`) unlocked by session & add-ons | `GetResourceAsync(name, ct)`, `LoadModuleAsync(name, ct)` (`/api/app/files`) | Customer (Signed-in Session + optional Add-on lock) | `FetchProtectedResourceMetadataAsync` only computes SHA-256 metadata (`IpcMessageType.FetchProtectedResourceMetadata`) | Shows `protectedResource` metadata card if fetched | Manual | **Partial / Missing** | Use `GetResourceAsync` / `LoadModuleAsync` only if sensitive non-local profiles or licensed modules should live server-side; reconcile `Assembly.Load` with `ApplicationIntegrityGuard` / Obfuscar before enabling |
| **Updates, Channels & Mandatory Updates** | OTA release checks across `stable`/`beta`/`alpha`, mandatory & scheduled-mandatory enforcement, min-version, OS/arch/rollout gating, ZIP delivery | `CheckUpdateAsync(ver, channel, ct)`, HTTPS ZIP stream, `IReleaseIntegrityVerifier` (RSA-SHA256), `UpdateInstallerRunner` rollback | Customer (Signed-in Session for PWF updates) | `AutoUpdateService`, `UpdateInstallerRunner`, `NamedPipeServer.Updates.cs` | `UpdatesView.tsx`, `UpdateNotificationModal.tsx`, `Shell.tsx` badge | Startup (`useUpdateBoot`), Manual (`update:check`, `update:set-channel`) | **Existing (Gap on `CLIENT_TOO_OLD` + Setup size)** | Wire `CLIENT_TOO_OLD` heartbeat/API errors to trigger forced `CheckForUpdatesAsync` + upgrade lock UI; host Setup EXE (>95 MB) externally or trim bundle if distributed via PWF Auth Updates |
| **Texts & Slides** | Dynamic announcement cards (title, subtitle, image, link, CTA) and remote UI/error strings with per-key overrides | `GetSlidesAsync(ct)`, `GetTextsAsync(ct)` | Customer | `ApplySlidesResponse`, `ApplyTextsResponse`, cached safely in `pwf_ecosystem_cache.json` (`IsStaleCache`) | `PwfAnnouncementsGrid` across `LicenseView`, `SettingsCenter`, `Profile` | Startup (`Slides`), Login (`Texts`+`Slides`), 15m Poll, Manual | **Existing** | Add slide click analytics only if server SDK adds click tracking; extend `RemoteTexts` consumption to update/eligibility notices if desired |
| **Customers & User Variables** | Per-customer server-stored KV metadata (`max 64 char name`, `4 KB value`), `SupportId`, self-reset metadata | `GetVariablesAsync`, `GetVariableAsync`, `SetVariableAsync`, `DeleteVariableAsync`, `PwfClient.SupportId` | Customer (Key-scoped) / Admin | `GetVariablesAsync` read into `CustomerVariables`; `SetVariableAsync` / `DeleteVariableAsync` not wired | `CustomerVariables` displayed in `LicenseView`, `SettingsCenter`, `Profile` | Login, 15m Poll, Manual | **Partial** | Optionally expose whitelisted non-sensitive preference sync (`SetVariableAsync`/`DeleteVariableAsync`) for cross-PC backup of user profile/channel preference (never store local paths or secrets) |
| **Rules & Access Restrictions** | Server-side IP, CIDR, VPN, country, and HWID blocking before key validation | Server-side gateway refusal (`BLOCKED` / `RULE_BLOCKED` message & HTTP 403/429) | Server / Admin | Currently falls through to `InvalidKey` in `MapErrorCode` | Displays `failureReason` generically as rejection | Pre-Login / Runtime | **Partial** | Map explicit rule/VPN/geo refusal codes/messages cleanly to a distinct user-facing access-restricted refusal reason |
| **Sessions, Heartbeats & Kill Switch** | Server session keep-alive (`~30s`), kill-switch enforcement (`Banned`/`Paused`/`Expired`/`Maintenance`/`HwidReset`/`Revoked`), network/clock budget | `StartHeartbeat()`, `StopHeartbeat()`, `SessionEnded` (`MaxHeartbeatFailures=3`, `MaxRateLimitedBeats=10`) | Customer / Server | `PwfLicensingService.OnSdkSessionEnded`, `NamedPipeServer` gate, `InProcessBackend`, `AdaptiveProcessWorker`, `AutoOptimizeWorker` | Immediate route lock via `Shell.tsx` + toast/banner in `LicenseView.tsx` | Runtime Continuous | **Existing** | Audit any remaining secondary background timers (e.g., telemetry/policy supervisors) to confirm zero mutating jobs run when `!IsLicenseActive()` |
| **Webhooks** | Asynchronous notifications (`key.*`, `order.*`, `trial.*`, `app.revoked`, `key.suspected_leak`) signed with `X-Webhook-Signature-V2` | Server-to-server HTTP POST (`t=...,v1=hmac_sha256`) | **Server / Admin Only** | Not implemented (desktop app cannot act as a public webhook server safely) | Not applicable | Server Push (Out-of-Band) | **Unsupported (Client) / Server-Side Only** | Keep PWF Auth webhooks aimed at backend ops/Discord/order automation; client convergence relies on `StartHeartbeat()` + 15m ecosystem polling + manual Sync |
| **Stores & Resellers** | Automated key delivery on Stripe/SellAuth/Shoppex/Sell.app checkout; reseller credits & pricing | Store checkout / Webhook provisioning; Reseller Web Portal | **Server / Admin / Store** | None required in desktop binary (use `social_links` / `customer_portal_url`) | Dynamic store/support buttons via `PwfSocialLinksBar` | N/A | **Unsupported (Client) / Server-Side** | Configure store checkout URLs inside PWF Auth `social_links` if desired; never embed store/API secrets in desktop client |
| **Trials** | Opt-in 1-click free hardware-bound trial generation per device/IP | `PwfClient.CreateTrialAsync(ct)` (`TRIAL_DISABLED`, `TRIAL_USED`, `TRIAL_LIMIT`) | Customer | Not implemented | Not implemented | Optional Pre-Login | **Missing (Optional)** | Only implement if ERROR OPTIMIZER V4 launches opt-in free trials in PWF Auth; ensure trial expiry transitions cleanly to full activation |
| **Developer API (`/api/v1`)** | Admin key CRUD, extend days, ban/unban, server HWID reset, key lookup | `https://pwfauth.com/api/v1` (`Bearer pwf_...`) | **Admin / Server Only** | Strictly forbidden (`PwfAppSecretResolver` explicitly rejects `pwf_*` tokens with `APP_SECRET_INVALID`) | Never exposed | Server Automation Only | **Unsupported (Client Forbidden)** | Retain strict prohibition; use exclusively from trusted server/admin automation (e.g., support Discord bot performing Admin HWID resets) |

---

## 4. Detailed Reuse vs. Gap Assessment (Exact Codebase Audit)

### 4.1 Already Implemented & Production-Grade (Reuse As-Is)
- **Single SDK Instance & Envelope Hardening:** [PwfAuthSdkSession.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Core/Implementations/Licensing/PwfAuthSdkSession.cs) owns exactly one `PwfClient` instance, sets `RaiseEventsOnCapturedContext = false` for safe service-thread signaling, parses `AppInfo`, `Slides`, `Texts`, `Addons`, `Variables`, and extended update manifests (`MinimumCompatibleVersion`, `RolloutPercentage`, `ScheduledMandatoryAtUtc`, `SupportedOs`, `SupportedArch`).
- **App Secret Guardrails:** [PwfAppSecretResolver.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Core/Implementations/Licensing/PwfAppSecretResolver.cs) resolves `EO_PWFAUTH_APP_SECRET` cleanly (env -> obfuscated embedded getter -> assembly metadata) and explicitly rejects `pwf_*` Developer API keys.
- **DPAPI Persistence & Offline Stale Marking:** [DpapiLicenseStore.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Core/Implementations/Licensing/DpapiLicenseStore.cs) encrypts `license.dat` via Windows DPAPI + ACL hardening (`LocalMachine`/`CurrentUser`), while [PwfLicensingService.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Core/Implementations/Licensing/PwfLicensingService.cs) caches non-sensitive ecosystem metadata in `pwf_ecosystem_cache.json` with `IsStaleCache = true` when offline.
- **Authorization Fail-Closed Gates:**
  - [NamedPipeServer.Licensing.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Service/NamedPipeServer.Licensing.cs) denies all mutating optimization routes unless `snap.IsLicensed && snap.Status == LicenseActivationStatus.Active`.
  - [InProcessBackend.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Service/InProcessBackend.cs) enforces `TryAuthorizeProtectedOperation`.
  - [AdaptiveProcessWorker.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Service/Workers/AdaptiveProcessWorker.cs) and [AutoOptimizeWorker.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Service/Workers/AutoOptimizeWorker.cs) both subscribe to `ILicensingService.StateChanged` and check `IsLicenseActive()` before executing background optimizations.
- **OTA Delivery Pipeline:** [AutoUpdateService.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Core/Implementations/Updates/AutoUpdateService.cs) + [UpdateInstallerRunner.cs](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Core/Implementations/Updates/UpdateInstallerRunner.cs) validate HTTPS, size limits (`100 MB` download / `250 MB` extracted), ZipSlip prevention, ZIP SHA-256 + RSA-SHA256 `IReleaseIntegrityVerifier`, staged installation parity (`Standalone` & `InstalledSetup`), and deterministic startup rollback preserving `settings.json` and DPAPI `license.dat`.
- **UI Synchronization:** [LicenseView.tsx](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/prototype_standalone/frontend/src/components/eo/LicenseView.tsx), [UpdatesView.tsx](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/prototype_standalone/frontend/src/components/eo/UpdatesView.tsx), [UpdateNotificationModal.tsx](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/prototype_standalone/frontend/src/components/eo/UpdateNotificationModal.tsx), [SettingsCenter.tsx](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/prototype_standalone/frontend/src/components/eo/SettingsCenter.tsx), [Profile.tsx](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/prototype_standalone/frontend/src/components/eo/pages/Profile.tsx), and [MiscPages.tsx](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/prototype_standalone/frontend/src/components/eo/pages/MiscPages.tsx) cleanly consume `license:state-changed` and `update:state-changed`.

### 4.2 Confirmed Integration Gaps & Defects

1. **Self-Service HWID Reset Violation (Priority 0):**
   - Current code exposes customer-initiated HWID unbinding via `PwfLicensingService.ResetDeviceAsync` ([PwfLicensingService.cs#L251-L377](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Core/Implementations/Licensing/PwfLicensingService.cs#L251-L377)), `IpcMessageType.ResetLicenseDevice` ([NamedPipeServer.Licensing.cs#L66-L94](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Service/NamedPipeServer.Licensing.cs#L66-L94), [IpcAuthorizationPolicy.cs#L110](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.IPC/Security/IpcAuthorizationPolicy.cs#L110)), `license:reset-device` ([OperationsBridgeHandler.cs#L224-L241](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/prototype_standalone/host/Services/OperationsBridgeHandler.cs#L224-L241)), and `"Reset to This Device"` ([LicenseView.tsx#L584-L605](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/prototype_standalone/frontend/src/components/eo/LicenseView.tsx#L584-L605)).
   - Additionally, `PWFAuth 1.11.1` marks `PwfClient.RequestHardwareResetAsync` **`[Obsolete]`**, noting the dashboard panel does not display queued requests yet. Therefore, the compliant workflow is:
     - Disable self-service resets in PWF Auth Panel (`App Settings → Customers → Off`), AND
     - Retire/block customer self-service reset triggers in ERROR OPTIMIZER V4, replacing them with an Admin-Reset Assistance panel showing `SupportId` (`support_id`), `MaskedDeviceId`, Customer Portal/Discord support links, and a `"Re-check Activation"` button once the admin approves & resets the key in PWF Auth.
     - Note: When an admin resets a key via PWF Auth Panel (or `/api/v1`), the previously bound PC automatically receives `PwfErrorCodes.HwidReset` on its heartbeat (`SessionEnded`), immediately revoking its session cleanly.

2. **Add-on Entitlement Enforcement & Redemption (Priority 1):**
   - `PwfLicensingService` records `Entitlements` (`Code`, `Name`, `IsLifetime`, `ExpiresAtUtc`, `DaysRemaining`) and updates them live via `AddonsChanged`, **but** no optimization planner or executor consults them, nor can a user redeem an add-on key (`RedeemAddonAsync`) inside the UI.
   - If premium optimization modules are sold via add-ons, `ILicensingService.HasEntitlement(string code)` should gate those specific optimizations cleanly in `UniversalEligibilityEngine` / `NamedPipeServer` while preserving base licensed V3/V4 functionality and SafetyKernel R01–R28.

3. **Remaining Hardcoded UI Metadata (`Shell`, `SettingsCenter`, `AboutPage`) (Priority 1):**
   - [MiscPages.tsx](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/prototype_standalone/frontend/src/components/eo/pages/MiscPages.tsx#L2567) (`AboutPage`) renders static `"/favicon.png"` even when `eco.logoUrl` is provided by PWF Auth, and falls back to 4 hardcoded community URLs when `eco.socialLinks` is empty/offline.
   - [SettingsCenter.tsx](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/prototype_standalone/frontend/src/components/eo/SettingsCenter.tsx#L939-L941) (`SystemSection`) displays static `"ERROR OPTIMIZER — VERSION V4"` / `"desktop-ui"` rather than reading `license.snapshot.ecosystem.appName` and `update.snapshot.installedVersion`.
   - [Shell.tsx](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/prototype_standalone/frontend/src/components/eo/Shell.tsx#L355-L362) (`eo-dock-logo`) shows static brand text rather than honoring `eco.appName` / `eco.logoUrl` when synchronized.

4. **`ClockSkew`, `CLIENT_TOO_OLD`, `OpenAccessLimit`, and `Rule Blocked` Mapping (Priority 2):**
   - `PwfErrorCodes.ClockSkew` maps to `LicenseActivationStatus.NetworkError` ([PwfLicensingService.cs#L930](file:///D:/SOFTWARE%20PROJECTS/ERROR%20OPTIMIZER/src/BiosOptimizer.Core/Implementations/Licensing/PwfLicensingService.cs#L930)), hiding the real remediation (fixing Windows clock drift > 300s).
   - `CLIENT_TOO_OLD` (forced minimum-version refusal) and IP/VPN/Country rule blocks (`BLOCKED`) are not distinguished as dedicated status variants, so rule blocks risk mapping to `InvalidKey` and `CLIENT_TOO_OLD` does not automatically open Update Center / `CheckForUpdatesAsync`.

5. **User Variables Read/Write & Protected Module Integrity (Priority 2):**
   - `SetVariableAsync` / `DeleteVariableAsync` are available in `PwfClient` but unexposed in `ILicensingService`, preventing cross-PC persistence of non-sensitive customer settings (e.g., chosen release channel or device tag) on PWF Auth servers.
   - `LoadModuleAsync` provides in-memory `.NET` module loading for tamper-resistant remote payloads, requiring explicit coordination with `ApplicationIntegrityGuard` (which validates files on disk) and Obfuscar before use.

6. **Installer Upload Constraint for PWF Auth Updates (Release/Ops Gap):**
   - Measured sizes show Standalone ZIP (`82,241,021` bytes / `78.43 MB`) fits within PWF Auth's ~`95 MB` dashboard upload limit, while `ERROR OPTIMIZER V4 SETUP.exe` (`107,553,522` bytes) exceeds it. If `InstalledSetup` updates use PWF Auth Updates directly, either host the signed UnifiedInstall ZIP on HTTPS CDN referenced by PWF Auth's external download URL field or split optional prerequisites out of the self-extracting SFX wrapper.

---

## 5. Required Runtime Behaviour Summary (Single Source of Truth Flow)

```mermaid
flowchart LR
  PWF["PWF Auth Cloud (pwfauth.com)"] -->|"GetAppInfoAsync + GetSlidesAsync (Startup/15m)"| Core["PwfLicensingService + AutoUpdateService"]
  PWF -->|"LoginAsync + GetTextsAsync + GetAddonsAsync + GetVariablesAsync"| Core
  PWF -->|"StartHeartbeat (~30s) -> SessionEnded / AddonsChanged"| Core
  PWF -->|"CheckUpdateAsync (stable/beta/alpha)"| Core
  Core -->|"Offline Cached Fallback (IsStaleCache=true)"| Cache["pwf_ecosystem_cache.json + DPAPI license.dat"]
  Core -->|"NamedPipeServer / InProcessBackend Gate + Read-only Sync"| UI["React SPA (License, Settings, Profile, Updates, About, Shell)"]
  Admin["PWF Auth Admin Dashboard / Server /api/v1"] -->|"HWID Reset / Ban / Pause / Texts / Releases"| PWF
```

- **Changes Reflected Without Rebuilding EXE:** Welcome text, remote refusal/runtime messages (`GetTextsAsync`), announcements (`GetSlidesAsync`), maintenance lock (`maintenance` flag), social links + labels + enable/order, `logo_url`, `download_url`, customer add-ons (`AddonsChanged`), customer variables, rules/VPN blocks, and OTA update releases (`CheckUpdateAsync`) all propagate at startup, login, every heartbeat (~30s for kill switch/add-ons), and every 15-minute `LicenseSessionMonitorWorker` sync without shipping a new EXE.

---

## 6. Security & Permission Boundaries

1. **Never Embed Developer API (`pwf_*`) or Webhook Secrets in Desktop Binaries:** All administrative actions (key generation, Admin HWID resets, banning, extending duration, webhook signature verification) remain on PWF Auth Dashboard or trusted server infrastructure.
2. **Envelope Secret (`EO_PWFAUTH_APP_SECRET`) Protection:** Keep injection through build/CI environment variables (`PwfEmbeddedSecret` + Obfuscar) and runtime guard (`PwfAppSecretResolver`); never expose `AppSecret` or plaintext license keys over WebView2 bridge, frontend storage (`localStorage`/`sessionStorage`), `settings.json`, or logs.
3. **No Customer Self-Service HWID Reset:** Enforcement must occur both **server-side** (`Self-service HWID reset = OFF` in PWF Auth Panel) and **client-side** (remove `ResetDeviceAsync` / `ResetLicenseDevice` / `license:reset-device` / UI reset CTA) so customer transfers strictly require Admin verification via `SupportId`.
4. **OTA Integrity Preserved:** Every PWF Auth update package MUST pass `TryValidatePwfUpdatePayload` (HTTPS + SHA-256 + byte cap) and `TryExtractAndVerifyReleaseZip` (ZipSlip + RSA-SHA256 `IReleaseIntegrityVerifier`) before `UpdateInstallerRunner` executes a detached swap with rollback recovery.

---

## 7. Recommended Implementation Order

1. **Phase A — Enforce Admin-Only HWID Reset Policy (Strict Constraint Closure)**
   - Disable self-service resets in PWF Auth Dashboard; remove or fail-close `ResetHardwareIdAsync` wiring across `PwfAuthSdkSession`, `PwfLicensingService`, `NamedPipeServer.Licensing.cs`, `IpcAuthorizationPolicy.cs`, `OperationsBridgeHandler.cs`, `licenseStore.ts`, and `LicenseView.tsx` (`canOfferDeviceReset` / reset confirmation modal).
   - Replace conflict UX on `HwidMismatch` / `DeviceLimitReached` / `SelfResetDisabled` with Support ID copy, Masked HWID display, dynamic support links (`social_links` / `customer_portal_url`), and `"Re-check Activation"`.
2. **Phase B — Explicit Protocol Status & Fallback Cleanup**
   - Add dedicated status mapping for `ClockSkew` (clock sync guidance), `CLIENT_TOO_OLD` (triggers `IUpdateService.CheckForUpdatesAsync`), `OpenAccessLimit`, and IP/VPN rule blocks (`Blocked`).
   - Replace remaining static branding in `Shell.tsx`, `AboutPage` (`MiscPages.tsx`), and `SettingsCenter.tsx` (`SystemSection`) with synchronized PWF Auth values whenever available (`eco.appName`, `eco.logoUrl`, `eco.currentAppVersion`), removing static fallback social links on `AboutPage` when synchronized.
3. **Phase C — Add-on Feature Gating & Customer Variables**
   - Expose `HasEntitlement(string code)` in `ILicensingService` and integrate add-on gating cleanly into target catalog/planner entries (`UniversalEligibilityEngine`) without weakening SafetyKernel or base licensed features; wire `RedeemAddonAsync` if add-on key redemption is enabled.
   - Add scoped `SetVariableAsync` / `DeleteVariableAsync` persistence (e.g., update channel sync) via IPC.
4. **Phase D — Protected Files / OTA Packaging Alignment**
   - Decide whether any server-delivered `.bin` config or `.NET` module should leverage `GetResourceAsync` / `LoadModuleAsync` (integrating with `ApplicationIntegrityGuard`).
   - Ensure `Setup` OTA ZIP packaging fits `<95 MB` or points PWF Auth update manifest download URL to signed HTTPS CDN storage.

---

## 8. Focused Tests Required (Next Implementation Pass)

1. **Policy & Status Mapping Tests (`tests\BiosOptimizer.Core.Tests\V4\PwfLicensingServiceTests.cs`):**
   - Assert customer reset IPC (`ResetLicenseDevice`) is removed/denied and never invokes `PwfClient.ResetHardwareIdAsync`.
   - Verify `HwidReset` event on active session terminates licensing immediately and prompts reactivation once admin reset completes.
   - Verify `ClockSkew`, `OpenAccessLimit`, `KeyRedeemed`, `CLIENT_TOO_OLD`, and rule-block errors map to exact user-safe diagnostics.
   - Verify `RedeemAddonAsync` updates `Entitlements` cleanly and `HasEntitlement` gates add-on-protected operations while base V3/V4 remain accessible.
2. **IPC & Bridge Security Tests (`PipeAndBridgeSecurityTests`, `OperationsBridgeHandler` tests):**
   - Assert removed self-reset bridge action fails closed; verify `AppSecret` and plaintext keys never appear in serialized snapshots or logs; verify `GetResourceAsync` / `SetVariableAsync` validation and size caps.
3. **Frontend Component & Store Tests (`licensing.test.tsx`, `pwf-ui-ecosystem.test.tsx`, `updates.test.tsx`):**
   - Verify `HwidMismatch` / `DeviceLimitReached` renders Admin HWID Reset instructions with `SupportId`, `Customer Portal`, support social links, and `"Re-check Activation"` (zero self-reset button).
   - Verify `AboutPage`, `Shell`, and `SettingsCenter` render PWF Auth `appName`, `logoUrl`, and dynamic links without static overrides when synced.
   - Verify `CLIENT_TOO_OLD` prompts Update Center action.
4. **OTA Integrity Tests (`AutoUpdateServiceTests.cs`):**
   - Verify PWF Auth ZIP release verification (SHA-256 + RSA-2048 + `MinimumCompatibleVersion` + `RolloutPercentage` + `ScheduledMandatoryAtUtc` + rollback) across both `Standalone` and `InstalledSetup`.
