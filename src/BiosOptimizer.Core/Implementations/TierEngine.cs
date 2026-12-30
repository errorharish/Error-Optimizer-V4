#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Architecture;

namespace BiosOptimizer.Core.Implementations;

public class TierEngine : ITierEngine
{
    private readonly IProfileRepository _profileRepo;
    private readonly IEnvironmentDetector _envDetector;
    private readonly IActionRegistry _actionRegistry;
    private readonly IProcessSnapshot _processSnapshot;
    private readonly IBackupManager _backupManager;

    public TierEngine(
        IProfileRepository profileRepo,
        IEnvironmentDetector envDetector,
        IActionRegistry actionRegistry,
        IProcessSnapshot processSnapshot,
        IBackupManager backupManager)
    {
        _profileRepo = profileRepo;
        _envDetector = envDetector;
        _actionRegistry = actionRegistry;
        _processSnapshot = processSnapshot;
        _backupManager = backupManager;
    }

    public Task<OptimizationPreview> PreviewAsync(string tierId, CancellationToken cancellationToken)
    {
        return Task.FromResult(new OptimizationPreview());
    }

    public Task<List<OptimizationResult>> ApplyAsync(
        string tierId,
        ConfirmationContext confirmation,
        bool dryRun,
        CancellationToken cancellationToken,
        IProgress<OptimizationResult>? progress = null,
        HashSet<string>? allowedItemIds = null)
    {
        var pending = new List<OptimizationResult>
        {
            new()
            {
                ItemId = ProfileRepository.NormalizeProfileId(tierId),
                Status = ResultStatus.NotApplicable,
                Message = SharedAggregateStates.AdaptiveEnginePendingMessage
            }
        };
        progress?.Report(pending[0]);
        return Task.FromResult(pending);
    }

    public Task<List<OptimizationResult>> ApplyAsync(
        ProfileDef profile,
        ConfirmationContext confirmation,
        bool dryRun,
        CancellationToken cancellationToken,
        IProgress<OptimizationResult>? progress = null,
        HashSet<string>? allowedItemIds = null)
        => ApplyAsync(profile?.Id ?? "Normal", confirmation, dryRun, cancellationToken, progress, allowedItemIds);
}
