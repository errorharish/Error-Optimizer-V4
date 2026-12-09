using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Models;
using Xunit;

namespace BiosOptimizer.Core.Tests;

public class OneClickProgressTests
{
    private static OneClickActionItem MakeAction(string id, string title, OneClickActionStatus status = OneClickActionStatus.Recommended, bool requiresAdmin = false) => new()
    {
        Id = id,
        Title = title,
        Status = status,
        IsSelected = true,
        RequiresAdmin = requiresAdmin,
        CurrentStateText = "Before",
        TargetStateText = "Optimal"
    };

    [Fact]
    public async Task SingleSelectedOptimization_EmitsGenuineLifecycleAndPercentages()
    {
        var events = new List<OneClickProgressReport>();
        var engine = new OneClickOptimizationEngine((action, result, markVerifying) =>
        {
            markVerifying();
            return (true, true, false, null);
        });

        var plan = new OneClickPlan { Actions = new List<OneClickActionItem> { MakeAction("visual-tweaks", "Windows Visual Responsiveness") } };
        var res = await engine.ExecutePlanAsync(plan, new SynchronousProgress<OneClickProgressReport>(r => events.Add(r)), CancellationToken.None, "run-single");

        Assert.Equal("run-single", res.RunId);
        Assert.Equal(1, res.AppliedCount);
        Assert.Equal(1, res.VerifiedCount);
        Assert.True(res.OverallSuccess);

        var stages = events.Select(e => e.Stage).ToList();
        Assert.Contains("QUEUED", stages);
        Assert.Contains("STARTING", stages);
        Assert.Contains("RUNNING", stages);
        Assert.Contains("VERIFYING", stages);
        Assert.Contains("COMPLETED", stages);

        // Percentage stays 0 until operation 1 reaches terminal COMPLETED
        Assert.All(events.Where(e => e.Stage is "QUEUED" or "STARTING" or "RUNNING" or "VERIFYING"), e => Assert.Equal(0, e.ProgressPercent));
        Assert.Equal(100, events.Last().ProgressPercent);
        Assert.Equal(1, events.Last().CompletedCount);
        Assert.True(events.Last().Operations[0].ReadbackVerified);
    }

    [Fact]
    public async Task TwoSelectedOptimizations_EmitExact0Then50Then100PercentagesAndRecoverViaTracker()
    {
        var events = new List<OneClickProgressReport>();
        var engine = new OneClickOptimizationEngine((action, result, markVerifying) =>
        {
            // Verify mid-execution tracker snapshot after op1 finishes
            if (action.Id == "op-2")
            {
                var snap = OneClickExecutionTracker.GetSnapshot("run-two");
                Assert.NotNull(snap);
                Assert.Equal(1, snap!.CompletedCount);
                Assert.Equal(50, snap.ProgressPercent);
                Assert.Equal(1, snap.RemainingCount);
            }
            markVerifying();
            return (true, true, false, null);
        });

        var plan = new OneClickPlan
        {
            Actions = new List<OneClickActionItem>
            {
                MakeAction("op-1", "Operation One"),
                MakeAction("op-2", "Operation Two"),
            }
        };

        var res = await engine.ExecutePlanAsync(plan, new SynchronousProgress<OneClickProgressReport>(r => events.Add(r)), CancellationToken.None, "run-two");
        Assert.Equal(2, res.AppliedCount);
        Assert.Equal(2, res.TotalProcessed);

        var distinctPcts = events.Select(e => e.ProgressPercent).Distinct().ToList();
        Assert.Equal(new[] { 0, 50, 100 }, distinctPcts);

        var finalSnap = OneClickExecutionTracker.GetSnapshot("run-two");
        Assert.NotNull(finalSnap);
        Assert.True(finalSnap!.IsCompleted);
        Assert.False(finalSnap.IsRunning);
        Assert.Equal(100, finalSnap.ProgressPercent);
    }

    [Fact]
    public async Task MixedResults_ReportFailedAlreadyOptimalUnsupportedRequiresAdminAndSkippedWithoutFakeSuccess()
    {
        var events = new List<OneClickProgressReport>();
        var engine = new OneClickOptimizationEngine((action, result, _) =>
        {
            if (action.Id == "op-fail") return (true, false, false, "Registry write failed: access denied");
            if (action.Id == "op-nochange") return (true, false, true, null);
            return (false, false, false, null);
        });

        var plan = new OneClickPlan
        {
            Actions = new List<OneClickActionItem>
            {
                MakeAction("op-fail", "Failing Operation", OneClickActionStatus.Recommended),
                MakeAction("op-nochange", "Already Optimal Runtime", OneClickActionStatus.Recommended),
                MakeAction("op-already", "Already Optimal Precheck", OneClickActionStatus.AlreadyCompleted),
                MakeAction("op-admin", "Elevated Operation", OneClickActionStatus.RequiresAdmin, requiresAdmin: true),
                MakeAction("op-skip", "Skipped Policy Operation", OneClickActionStatus.Skipped),
            }
        };
        OneClickOptimizationEngine.ApplyRequestedSelection(plan, new[] { "op-fail", "op-nochange", "op-already", "op-admin", "op-skip", "op-unknown-unsupported" }, true);

        var res = await engine.ExecutePlanAsync(plan, new SynchronousProgress<OneClickProgressReport>(r => events.Add(r)), CancellationToken.None, "run-mixed");
        var last = events.Last();

        Assert.Equal(6, last.TotalCount);
        Assert.Equal(6, last.CompletedCount);
        Assert.Equal(100, last.ProgressPercent);
        Assert.Equal(0, last.AppliedCount);
        Assert.Equal(2, last.AlreadyOptimalCount);
        Assert.Equal(1, last.FailedCount);
        Assert.Equal(1, last.RequiresAdminCount);
        Assert.Equal(1, last.UnsupportedCount);

        var opFail = last.Operations.Single(o => o.OperationId == "op-fail");
        Assert.Equal("FAILED", opFail.Result);
        Assert.False(opFail.ReadbackVerified);
        Assert.Contains("Registry write failed", opFail.FailureReason);

        var opAdmin = last.Operations.Single(o => o.OperationId == "op-admin");
        Assert.Equal("REQUIRES_ADMIN", opAdmin.Result);

        var opUnsup = last.Operations.Single(o => o.OperationId == "op-unknown-unsupported");
        Assert.Equal("UNSUPPORTED", opUnsup.Result);

        Assert.False(res.OverallSuccess); // Failed operation must prevent OverallSuccess = true
    }
}
