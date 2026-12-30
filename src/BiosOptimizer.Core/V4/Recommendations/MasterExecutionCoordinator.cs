#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.V4.Architecture;

namespace BiosOptimizer.Core.V4.Recommendations
{
    public sealed class MasterExecutionCoordinator
    {
        private static readonly Lazy<MasterExecutionCoordinator> _instance = new(() => new MasterExecutionCoordinator());
        public static MasterExecutionCoordinator Instance => _instance.Value;

        private MasterExecutionCoordinator() { }

        public Task<OptimizationExecutionResult> ExecuteRecommendationAsync(string recommendationId, CancellationToken ct = default)
        {
            return Task.FromResult(new OptimizationExecutionResult
            {
                Success = false,
                RecommendationId = recommendationId,
                Message = SharedAggregateStates.AdaptiveEnginePendingMessage,
                LifecycleState = RecommendationLifecycle.Failed,
                Verified = false
            });
        }

        public Task<List<OptimizationExecutionResult>> ExecuteFullOptimizationAsync(
            IEnumerable<string>? selectedIds = null,
            CancellationToken ct = default)
        {
            return Task.FromResult(new List<OptimizationExecutionResult>
            {
                new()
                {
                    Success = false,
                    Message = SharedAggregateStates.AdaptiveEnginePendingMessage,
                    LifecycleState = RecommendationLifecycle.Failed,
                    Verified = false
                }
            });
        }
    }
}
