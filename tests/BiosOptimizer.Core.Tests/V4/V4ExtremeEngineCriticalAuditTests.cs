using System;
using System.Collections.Generic;
using System.Linq;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Profiles;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Tuning;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4;

public class V4ExtremeEngineCriticalAuditTests
{
    private class MockStartupManager : IStartupManager
    {
        public bool DisableCalled { get; private set; }
        public string? DisabledValueName { get; private set; }

        public List<StartupEntryState> GetStartupEntries()
        {
            return new List<StartupEntryState>
            {
                new StartupEntryState
                {
                    Source = "HKCU_RUN",
                    Path = @"Software\Microsoft\Windows\CurrentVersion\Run",
                    ValueName = "TestUtilityApp",
                    DisplayName = "Test Utility Application",
                    ExePath = @"C:\Program Files\TestUtility\testapp.exe",
                    State = StartupState.Enabled
                }
            };
        }

        public bool DisableEntry(string source, string path, string valueName, string? id = null)
        {
            DisableCalled = true;
            DisabledValueName = valueName;
            return true;
        }

        public bool EnableEntry(string source, string path, string valueName, string? id = null) => true;
    }

    private class MockTaskManager : IScheduledTaskManager
    {
        public bool DisableCalled { get; private set; }
        public string? DisabledTaskName { get; private set; }
        private TaskState _currentState = TaskState.Enabled;

        public TaskState GetState(string taskPath) => _currentState;

        public bool Disable(string taskPath)
        {
            DisableCalled = true;
            DisabledTaskName = taskPath;
            _currentState = TaskState.Disabled;
            return true;
        }

        public bool Enable(string taskPath) => true;

        public bool Restore(string taskPath, TaskState originalState)
        {
            _currentState = originalState;
            return true;
        }

        public ScheduledTaskState? FindTask(string taskPath)
        {
            return new ScheduledTaskState
            {
                TaskPath = taskPath,
                TaskName = System.IO.Path.GetFileName(taskPath),
                State = _currentState
            };
        }

        public string LastError => string.Empty;
    }

    private class MockServiceManager : IServiceManager
    {
        public bool StopCalled { get; private set; }
        public bool StartCalled { get; private set; }
        public ServiceStartupType LastStartupTypeSet { get; private set; }
        private readonly ServiceState _state;

        public MockServiceManager(ServiceStartupType startupType, ServiceRunningState runningState)
        {
            _state = new ServiceState
            {
                ServiceName = "MockBackgroundSvc",
                DisplayName = "Mock Background Service",
                StartupType = startupType,
                RunningState = runningState
            };
        }

        public ServiceState? GetService(string serviceName) => _state;
        public ServiceStartupType GetStartupType(string serviceName) => _state.StartupType;
        public ServiceRunningState GetRunningState(string serviceName) => _state.RunningState;

        public bool SetStartupType(string serviceName, ServiceStartupType startupType)
        {
            LastStartupTypeSet = startupType;
            _state.StartupType = startupType;
            return true;
        }

        public bool Start(string serviceName)
        {
            StartCalled = true;
            _state.RunningState = ServiceRunningState.Running;
            return true;
        }

        public bool Stop(string serviceName)
        {
            StopCalled = true;
            _state.RunningState = ServiceRunningState.Stopped;
            return true;
        }

        public bool Restart(string serviceName) => true;
        public List<ServiceState> GetAllServices() => new() { _state };
    }

    private class DummySafetyPolicy : ISafetyPolicy
    {
        public bool IsProtectedTarget(string target) => false;
    }

    private class DummyVerificationEngine : IVerificationEngine
    {
        public bool Verify(string actionId, object expectedState) => true;
    }

    [Fact]
    public void DisableStartupEntry_DisablesPersistenceWithoutCrashingRunningProcesses()
    {
        var mockStartup = new MockStartupManager();
        var handler = new DisableStartupEntryHandler(mockStartup);

        var entry = new OptimizationEntry
        {
            Id = "TEST_STARTUP_DISABLE",
            DisplayName = "Test Utility Application",
            Target = "TestUtilityApp",
            Action = "DisableStartupEntry",
            Category = "Debloater"
        };

        var result = handler.Apply(entry);

        Assert.Equal(ResultStatus.Success, result.Status);
        Assert.True(mockStartup.DisableCalled);
        Assert.Equal("TestUtilityApp", mockStartup.DisabledValueName);
    }

    [Fact]
    public void DisableScheduledTask_DisablesTriggerSafely()
    {
        var mockTaskMgr = new MockTaskManager();
        var handler = new DisableScheduledTaskHandler(mockTaskMgr);

        var entry = new OptimizationEntry
        {
            Id = "TEST_TASK_DISABLE",
            DisplayName = "Test Telemetry Task",
            Target = @"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
            Action = "DisableScheduledTask",
            Category = "Debloater"
        };

        var result = handler.Apply(entry);

        Assert.Equal(ResultStatus.Success, result.Status);
        Assert.True(mockTaskMgr.DisableCalled);
    }

    [Fact]
    public void SetServiceStartup_ManualStartup_DoesNotStopRunningService()
    {
        var mockSvc = new MockServiceManager(ServiceStartupType.Automatic, ServiceRunningState.Running);
        var handler = new SetServiceStartupHandler(mockSvc, new DummySafetyPolicy(), new DummyVerificationEngine());

        var entry = new OptimizationEntry
        {
            Id = "TEST_SVC_MANUAL",
            DisplayName = "Mock Service to Manual",
            Target = "MockBackgroundSvc",
            Action = "SetServiceStartup",
            Value = "Manual",
            Category = "Pro"
        };

        var result = handler.Apply(entry);

        Assert.Equal(ResultStatus.Success, result.Status);
        Assert.Equal(ServiceStartupType.Manual, mockSvc.LastStartupTypeSet);
        Assert.False(mockSvc.StopCalled, "Setting startup to Manual must not forcefully terminate running service.");
    }

    [BiosOptimizer.Tests.Isolation.LiveFact]
    public void PurgeStandbyList_ReturnsAlreadyOptimized_WhenMemoryIsOptimalOrWorkloadProtected()
    {
        var handler = new PurgeStandbyListHandler();
        var entry = new OptimizationEntry
        {
            Id = "TEST_STANDBY_PURGE",
            DisplayName = "Intelligent Standby Memory Purge",
            Target = "StandbyList",
            Action = "PurgeStandbyList",
            Category = "Core Optimization"
        };

        var result = handler.Apply(entry);

        // In healthy conditions or with active processes, it must be either Success or AlreadyOptimized (never unhandled exception)
        Assert.True(result.Status == ResultStatus.Success || result.Status == ResultStatus.AlreadyOptimized);
        Assert.NotEmpty(result.Message);
    }

    [Fact]
    public void ActionRegistry_ContainsAllRequiredActionHandlers()
    {
        var registry = new ActionRegistry();
        registry.RegisterHandler(new DisableStartupEntryHandler(new MockStartupManager()));
        registry.RegisterHandler(new DisableScheduledTaskHandler(new MockTaskManager()));
        registry.RegisterHandler(new SetServiceStartupHandler(new MockServiceManager(ServiceStartupType.Automatic, ServiceRunningState.Stopped), new DummySafetyPolicy(), new DummyVerificationEngine()));
        registry.RegisterHandler(new PurgeStandbyListHandler());
        registry.RegisterHandler(new EvaluatePlatformKeyStatusHandler());
        registry.RegisterHandler(new EvaluateDbxRevocationListHandler());
        registry.RegisterHandler(new EvaluateFirmwareTpmVersionHandler());
        registry.RegisterHandler(new EvaluateModernStandbyS0ixHandler());

        Assert.NotNull(registry.GetHandler("DisableStartupEntry"));
        Assert.NotNull(registry.GetHandler("DisableScheduledTask"));
        Assert.NotNull(registry.GetHandler("SetServiceStartup"));
        Assert.NotNull(registry.GetHandler("PurgeStandbyList"));
        Assert.NotNull(registry.GetHandler("EvaluatePlatformKeyStatus"));
        Assert.NotNull(registry.GetHandler("EvaluateDbxRevocationList"));
        Assert.NotNull(registry.GetHandler("EvaluateFirmwareTpmVersion"));
        Assert.NotNull(registry.GetHandler("EvaluateModernStandbyS0ix"));
    }

    [Fact]
    public void CoreOptimizationProfiles_LoadAndValidate()
    {
        var baseDir = AppContext.BaseDirectory;
        var profilesDir = System.IO.Path.Combine(baseDir, "profiles");
        if (!System.IO.Directory.Exists(profilesDir))
        {
            profilesDir = System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "profiles");
        }

        var repo = new ProfileRepository(profilesDir);
        var expectedProfiles = new[] { "Normal", "Pro", "Ultimate", "MaximumPerformance", "BiosSafe", "Debloat" };

        foreach (var pName in expectedProfiles)
        {
            // Resolved profile = what execution uses (built-in fallbacks such as Ultimate only 'extends' Pro).
            var profile = repo.LoadResolvedProfile(pName);
            Assert.NotNull(profile);
            Assert.NotEmpty(profile!.Entries);
        }
    }
}
