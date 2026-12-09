#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BiosOptimizer.Core.Common;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    public sealed class StartupGovernanceLedgerEntry
    {
        public string TargetId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Fingerprint { get; set; } = string.Empty;
        public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastEvaluatedUtc { get; set; } = DateTime.UtcNow;
        public bool IsNewlyDiscovered { get; set; }
        public string GovernanceState { get; set; } = "Discovered";
        public string CanonicalCategory { get; set; } = nameof(CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW);
        public string Reason { get; set; } = string.Empty;
        public bool UserRestoredPin { get; set; }
        public DateTime? LastActionUtc { get; set; }
        public bool? LastActionSucceeded { get; set; }
    }

    public sealed class StartupGovernanceLedgerFile
    {
        public int Version { get; set; } = 1;
        public bool BaselineEstablished { get; set; }
        public DateTime? LastReconciliationUtc { get; set; }
        public DateTime? NextReconciliationDueUtc { get; set; }
        public string NextReconciliationStatus { get; set; } = "Standing by";
        public int GovernedSuccessCount { get; set; }
        public int GovernedFailureCount { get; set; }
        public Dictionary<string, StartupGovernanceLedgerEntry> Entries { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class StartupLedgerReconcileSummary
    {
        public int TotalStartupEntriesDiscovered { get; init; }
        public int ThirdPartyStartupEntriesCount { get; init; }
        public int EligibleGovernanceCandidatesCount { get; init; }
        public int ProtectedStartupEntriesCount { get; init; }
        public int UnknownStartupEntriesCount { get; init; }
        public int NewlyDiscoveredStartupCount { get; init; }
        public int DeferredActiveAppsCount { get; init; }
        public int GovernedSuccessCount { get; init; }
        public int GovernedFailureCount { get; init; }
        public DateTime? LastReconciliationUtc { get; init; }
        public DateTime? NextReconciliationDueUtc { get; init; }
        public string NextReconciliationStatus { get; init; } = string.Empty;
        public List<StartupGovernanceLedgerEntry> NewlyDetectedThisPass { get; } = new();
    }

    /// <summary>
    /// Persistent ledger tracking startup discovery baseline, newly installed or modified startup entries,
    /// active-application deferrals, explicit user rollback pins, and reconciliation timestamps across restarts.
    /// </summary>
    public sealed class StartupGovernanceLedger
    {
        private static readonly Lazy<StartupGovernanceLedger> _instance = new(() => new StartupGovernanceLedger());
        public static StartupGovernanceLedger Instance => _instance.Value;

        private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };
        private readonly string _filePath;
        private readonly object _lock = new();
        private StartupGovernanceLedgerFile _state;

        public StartupGovernanceLedger(string? customPath = null)
        {
            if (!string.IsNullOrWhiteSpace(customPath))
            {
                _filePath = customPath;
            }
            else
            {
                string dir = AppEnvironment.ResolveWritableDataDirectory("AdaptiveProcessManager");
                Directory.CreateDirectory(dir);
                _filePath = Path.Combine(dir, "startup_governance_state.json");
            }

            _state = LoadInternal();
        }

        public StartupLedgerReconcileSummary RecordEvaluation(
            IReadOnlyList<StartupClassificationResult> startupResults,
            IReadOnlyList<ServiceClassificationResult> serviceResults,
            bool isDryRun,
            int governedSuccessDelta,
            int governedFailureDelta,
            DateTime? nextReconciliationDueUtc,
            string nextReconciliationStatus)
        {
            lock (_lock)
            {
                DateTime now = DateTime.UtcNow;
                bool hadBaseline = _state.BaselineEstablished;
                var newlyDetected = new List<StartupGovernanceLedgerEntry>();

                int totalStartup = 0;
                int thirdParty = 0;
                int eligible = 0;
                int protectedCount = 0;
                int unknownCount = 0;
                int deferredCount = 0;

                var activeTargetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                void ProcessItem(
                    string targetId,
                    string displayName,
                    string fingerprint,
                    CandidateLifecycleClass lifecycle,
                    CanonicalLifecycleCategory canonical,
                    string reason,
                    bool isEligibleToManage,
                    bool isEnabledAtStartup,
                    bool includeAsStartupInventory)
                {
                    if (!includeAsStartupInventory) return;

                    activeTargetIds.Add(targetId);
                    totalStartup++;

                    if (canonical is CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE
                        or CanonicalLifecycleCategory.THIRD_PARTY_AUTO_START
                        or CanonicalLifecycleCategory.THIRD_PARTY_SERVICE)
                    {
                        thirdParty++;
                    }
                    else if (lifecycle == CandidateLifecycleClass.Active &&
                             canonical is CanonicalLifecycleCategory.USER_ACTIVE_APPLICATION
                                 or CanonicalLifecycleCategory.USER_MINIMIZED_APPLICATION
                                 or CanonicalLifecycleCategory.USER_TRAY_APPLICATION
                                 or CanonicalLifecycleCategory.ACTIVE_BACKGROUND_TASK)
                    {
                        thirdParty++;
                    }

                    bool isProtectedCat = lifecycle == CandidateLifecycleClass.Protected ||
                                          lifecycle == CandidateLifecycleClass.Ineligible;
                    if (isProtectedCat) protectedCount++;
                    if (lifecycle == CandidateLifecycleClass.Unknown ||
                        canonical == CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW)
                        unknownCount++;
                    if (lifecycle == CandidateLifecycleClass.Active) deferredCount++;
                    if (isEligibleToManage && isEnabledAtStartup) eligible++;

                    bool existed = _state.Entries.TryGetValue(targetId, out var existing);
                    bool changedConfig = existed && !string.Equals(existing!.Fingerprint, fingerprint, StringComparison.Ordinal);

                    string govState = lifecycle switch
                    {
                        CandidateLifecycleClass.Protected => "Protected",
                        CandidateLifecycleClass.Active => "DeferredActiveApp",
                        CandidateLifecycleClass.Unknown => "UnknownNeedsReview",
                        CandidateLifecycleClass.Ineligible => "IneligibleRetained",
                        CandidateLifecycleClass.UnwantedBackground => isEnabledAtStartup
                            ? (existing?.UserRestoredPin == true ? "RestoredByUser" : "ReadyToGovern")
                            : "GovernedDisabled",
                        _ => "UnknownNeedsReview"
                    };

                    if (!existed)
                    {
                        var created = new StartupGovernanceLedgerEntry
                        {
                            TargetId = targetId,
                            DisplayName = displayName,
                            Fingerprint = fingerprint,
                            FirstSeenUtc = now,
                            LastSeenUtc = now,
                            LastEvaluatedUtc = now,
                            IsNewlyDiscovered = hadBaseline,
                            GovernanceState = govState,
                            CanonicalCategory = canonical.ToString(),
                            Reason = reason
                        };
                        _state.Entries[targetId] = created;
                        if (hadBaseline) newlyDetected.Add(created);
                    }
                    else
                    {
                        existing!.DisplayName = displayName;
                        existing.LastSeenUtc = now;
                        existing.LastEvaluatedUtc = now;
                        existing.CanonicalCategory = canonical.ToString();
                        existing.Reason = reason;

                        // Keep New badge visible for newly discovered entries for 15 minutes or until explicitly cleared
                        if (existing.IsNewlyDiscovered && (now - existing.FirstSeenUtc).TotalMinutes > 15)
                        {
                            existing.IsNewlyDiscovered = false;
                        }

                        // If configuration changed externally (e.g. installer re-added or enabled entry), flag & unpin
                        if (changedConfig)
                        {
                            existing.Fingerprint = fingerprint;
                            if (hadBaseline && isEnabledAtStartup)
                            {
                                existing.IsNewlyDiscovered = true;
                                existing.UserRestoredPin = false;
                                newlyDetected.Add(existing);
                            }
                        }

                        if (!existing.UserRestoredPin || govState != "ReadyToGovern")
                        {
                            existing.GovernanceState = govState;
                        }
                    }
                }

                foreach (var st in startupResults)
                {
                    string targetId = BuildStartupTargetId(st.Candidate);
                    string fp = $"{st.Candidate.SourceType}|{st.Candidate.LocationPath}|{st.Candidate.OriginalEnabledState}|{st.Candidate.ExecutablePath}";
                    ProcessItem(
                        targetId,
                        st.Candidate.ValueOrTaskName,
                        fp,
                        st.LifecycleClass,
                        st.CanonicalCategory,
                        st.Reason,
                        st.IsEligibleToManage,
                        st.Candidate.OriginalEnabledState,
                        includeAsStartupInventory: true);
                }

                // Auto-start (or governed-to-Manual third-party) services are part of global startup governance inventory
                foreach (var s in serviceResults)
                {
                    bool isStartupService = s.Service.StartupType is ServiceStartupType.Automatic or ServiceStartupType.AutomaticDelayedStart ||
                                            s.CanonicalCategory == CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE;
                    string targetId = $"svc:{s.Service.ServiceName}";
                    if (!isStartupService && !_state.Entries.ContainsKey(targetId))
                        continue;

                    string fp = $"Service|{s.Service.StartupType}|{s.Service.BinaryPath}|{s.Service.Publisher}";
                    bool isAutoEnabled = s.Service.StartupType is ServiceStartupType.Automatic or ServiceStartupType.AutomaticDelayedStart;
                    ProcessItem(
                        targetId,
                        s.Service.DisplayName,
                        fp,
                        s.LifecycleClass,
                        s.CanonicalCategory,
                        s.Reason,
                        s.IsEligibleToManage,
                        isAutoEnabled,
                        includeAsStartupInventory: true);
                }

                // Prune missing transient entries no longer registered (if older than 5 minutes & not disabled by us)
                var missingIds = _state.Entries
                    .Where(kv => !activeTargetIds.Contains(kv.Key) &&
                                 kv.Value.GovernanceState != "GovernedDisabled" &&
                                 (now - kv.Value.LastSeenUtc).TotalMinutes > 5)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var m in missingIds) _state.Entries.Remove(m);

                _state.BaselineEstablished = true;
                if (!isDryRun)
                {
                    _state.LastReconciliationUtc = now;
                    _state.GovernedSuccessCount += governedSuccessDelta;
                    _state.GovernedFailureCount += governedFailureDelta;
                }
                else if (_state.LastReconciliationUtc == null)
                {
                    _state.LastReconciliationUtc = now;
                }

                _state.NextReconciliationDueUtc = nextReconciliationDueUtc;
                if (!string.IsNullOrWhiteSpace(nextReconciliationStatus))
                    _state.NextReconciliationStatus = nextReconciliationStatus;

                SaveInternal();

                int newCount = _state.Entries.Values.Count(e => e.IsNewlyDiscovered && activeTargetIds.Contains(e.TargetId));
                var summary = new StartupLedgerReconcileSummary
                {
                    TotalStartupEntriesDiscovered = totalStartup,
                    ThirdPartyStartupEntriesCount = thirdParty,
                    EligibleGovernanceCandidatesCount = eligible,
                    ProtectedStartupEntriesCount = protectedCount,
                    UnknownStartupEntriesCount = unknownCount,
                    NewlyDiscoveredStartupCount = newCount,
                    DeferredActiveAppsCount = deferredCount,
                    GovernedSuccessCount = _state.GovernedSuccessCount,
                    GovernedFailureCount = _state.GovernedFailureCount,
                    LastReconciliationUtc = _state.LastReconciliationUtc,
                    NextReconciliationDueUtc = _state.NextReconciliationDueUtc,
                    NextReconciliationStatus = _state.NextReconciliationStatus
                };
                summary.NewlyDetectedThisPass.AddRange(newlyDetected);
                return summary;
            }
        }

        public void MarkTargetOutcome(string targetId, bool success, string governanceState, string reason, bool? userRestoredPin = null)
        {
            if (string.IsNullOrWhiteSpace(targetId)) return;
            lock (_lock)
            {
                if (!_state.Entries.TryGetValue(targetId, out var entry))
                {
                    entry = new StartupGovernanceLedgerEntry { TargetId = targetId, DisplayName = targetId };
                    _state.Entries[targetId] = entry;
                }

                entry.LastEvaluatedUtc = DateTime.UtcNow;
                entry.LastActionUtc = DateTime.UtcNow;
                entry.LastActionSucceeded = success;
                entry.GovernanceState = governanceState;
                entry.Reason = reason;
                if (userRestoredPin.HasValue) entry.UserRestoredPin = userRestoredPin.Value;

                if (success && governanceState == "GovernedDisabled")
                {
                    _state.GovernedSuccessCount++;
                }
                else if (!success && governanceState == "Failed")
                {
                    _state.GovernedFailureCount++;
                }

                _state.LastReconciliationUtc = DateTime.UtcNow;
                SaveInternal();
            }
        }

        public void SetAllRestoredPins()
        {
            lock (_lock)
            {
                foreach (var entry in _state.Entries.Values)
                {
                    if (entry.GovernanceState == "GovernedDisabled")
                    {
                        entry.UserRestoredPin = true;
                        entry.GovernanceState = "RestoredByUser";
                    }
                }
                SaveInternal();
            }
        }

        public bool IsUserRestoredPinned(string targetId)
        {
            if (string.IsNullOrWhiteSpace(targetId)) return false;
            lock (_lock)
            {
                return _state.Entries.TryGetValue(targetId, out var e) && e.UserRestoredPin;
            }
        }

        public StartupGovernanceLedgerEntry? TryGetEntry(string targetId)
        {
            if (string.IsNullOrWhiteSpace(targetId)) return null;
            lock (_lock)
            {
                return _state.Entries.TryGetValue(targetId, out var e) ? e : null;
            }
        }

        public (int SuccessCount, int FailureCount, DateTime? LastUtc, DateTime? NextUtc, string NextStatus) GetSnapshotCounters()
        {
            lock (_lock)
            {
                return (_state.GovernedSuccessCount, _state.GovernedFailureCount, _state.LastReconciliationUtc,
                    _state.NextReconciliationDueUtc, _state.NextReconciliationStatus);
            }
        }

        public void UpdateScheduleStatus(DateTime? nextDueUtc, string nextStatus)
        {
            lock (_lock)
            {
                _state.NextReconciliationDueUtc = nextDueUtc;
                _state.NextReconciliationStatus = nextStatus;
            }
        }

        public static string BuildStartupTargetId(StartupSourceCandidate c) =>
            !string.IsNullOrWhiteSpace(c.OwnerUserSid) &&
            c.SourceType != StartupSourceType.ScheduledTask &&
            !c.UserScope.Contains("LocalMachine", StringComparison.OrdinalIgnoreCase)
                ? $"{c.SourceType}:{c.LocationPath}|{c.ValueOrTaskName}|{c.OwnerUserSid}"
                : $"{c.SourceType}:{c.LocationPath}|{c.ValueOrTaskName}";

        private StartupGovernanceLedgerFile LoadInternal()
        {
            try
            {
                if (File.Exists(_filePath))
                {
                    var loaded = JsonSerializer.Deserialize<StartupGovernanceLedgerFile>(File.ReadAllText(_filePath));
                    if (loaded != null)
                    {
                        loaded.Entries = new Dictionary<string, StartupGovernanceLedgerEntry>(
                            loaded.Entries ?? new(), StringComparer.OrdinalIgnoreCase);
                        return loaded;
                    }
                }
            }
            catch { }
            return new StartupGovernanceLedgerFile();
        }

        private void SaveInternal()
        {
            try
            {
                string tmp = _filePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_state, _jsonOptions));
                if (File.Exists(_filePath)) File.Delete(_filePath);
                File.Move(tmp, _filePath);
            }
            catch { }
        }
    }
}
