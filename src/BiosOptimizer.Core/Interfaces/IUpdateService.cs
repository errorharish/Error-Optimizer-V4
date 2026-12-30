#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.Interfaces
{
    public sealed record ReleaseIntegrityCheckOutcome(
        bool IsVerified,
        bool IsSignatureInvalid,
        int VerifiedFileCount,
        string DiagnosticSummary);

    public interface IReleaseIntegrityVerifier
    {
        ReleaseIntegrityCheckOutcome VerifyReleaseDirectory(string directoryPath);
    }

    public interface IUpdateService : IDisposable
    {
        UpdateStatusSnapshot CurrentState { get; }
        event EventHandler<UpdateStatusSnapshot>? StateChanged;

        Task<UpdateOperationResult> CheckForUpdatesAsync(CancellationToken ct = default);
        Task<UpdateOperationResult> DownloadUpdateAsync(CancellationToken ct = default);
        Task<UpdateOperationResult> SkipVersionAsync(string version, CancellationToken ct = default);
        Task<UpdateOperationResult> SetChannelAsync(string channel, CancellationToken ct = default);
        Task<UpdateOperationResult> PrepareAndLaunchInstallerAsync(CancellationToken ct = default);
    }
}
