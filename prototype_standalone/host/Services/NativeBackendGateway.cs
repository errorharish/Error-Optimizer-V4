using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace ErrorOptimizerPrototypeHost.Services;

public sealed record BackendEvent(string EventName, JsonElement Root);

public sealed class NativeBackendGateway : INotifyPropertyChanged, IDisposable
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (System.Collections.Generic.EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly OperationsBridgeHandler _bridge;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private int _seq;
    private bool _disposed;

    private bool _isConnected;
    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                OnPropertyChanged(nameof(ConnectionBadgeText));
                ConnectionChanged?.Invoke();
            }
        }
    }

    private bool _serviceConnected;
    public bool ServiceConnected
    {
        get => _serviceConnected;
        private set
        {
            if (SetProperty(ref _serviceConnected, value))
            {
                OnPropertyChanged(nameof(ConnectionBadgeText));
                ConnectionChanged?.Invoke();
            }
        }
    }

    public string ConnectionBadgeText =>
        ServiceConnected ? "Windows connected (Service)" :
        IsConnected ? "Windows connected (Host)" :
        "Windows not connected";

    public event Action<BackendEvent>? EventReceived;
    public event Action? ConnectionChanged;

    public NativeBackendGateway(Window ownerWindow)
    {
        _bridge = new OperationsBridgeHandler(ownerWindow, OnBridgeMessagePosted);
    }

    public async Task InitializeAsync()
    {
        try
        {
            var hs = await RequestAsync("host:handshake", timeoutMs: 8000).ConfigureAwait(false);
            bool hostOk = hs.ValueKind == JsonValueKind.Object && hs.TryGetProperty("hostConnected", out var hc) && hc.ValueKind == JsonValueKind.True;
            bool svcOk = hs.ValueKind == JsonValueKind.Object && hs.TryGetProperty("serviceConnected", out var sc) && sc.ValueKind == JsonValueKind.True;

            Application.Current?.Dispatcher.Invoke(() =>
            {
                IsConnected = hostOk;
                ServiceConnected = svcOk;
            });
        }
        catch
        {
            Application.Current?.Dispatcher.Invoke(() =>
            {
                IsConnected = false;
                ServiceConnected = false;
            });
        }
    }

    public async Task<JsonElement> RequestAsync(string action, object? payload = null, int timeoutMs = 20000)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NativeBackendGateway));

        string id = $"wpf-{Interlocked.Increment(ref _seq)}";
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        string json = JsonSerializer.Serialize(new { id, action, payload }, JsonOptions);

        _ = Task.Run(async () =>
        {
            try
            {
                await _bridge.HandleMessageAsync(json).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (_pending.TryRemove(id, out var p))
                    p.TrySetException(ex);
            }
        });

        using var cts = new CancellationTokenSource(timeoutMs);
        using var reg = cts.Token.Register(() =>
        {
            if (_pending.TryRemove(id, out var p))
                p.TrySetException(new TimeoutException($"Backend request '{action}' timed out after {timeoutMs}ms."));
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    public async Task<T?> RequestAsync<T>(string action, object? payload = null, int timeoutMs = 20000)
    {
        var el = await RequestAsync(action, payload, timeoutMs).ConfigureAwait(false);
        if (el.ValueKind == JsonValueKind.Undefined || el.ValueKind == JsonValueKind.Null)
            return default;
        return el.Deserialize<T>(JsonOptions);
    }

    private void OnBridgeMessagePosted(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement.Clone();

            if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
            {
                string? id = idEl.GetString();
                if (!string.IsNullOrEmpty(id) && _pending.TryRemove(id, out var tcs))
                {
                    bool ok = !root.TryGetProperty("ok", out var okEl) || okEl.ValueKind != JsonValueKind.False;
                    if (!ok)
                    {
                        string err = root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String
                            ? errEl.GetString() ?? "Backend operation failed."
                            : "Backend operation failed.";
                        tcs.TrySetException(new InvalidOperationException(err));
                    }
                    else
                    {
                        JsonElement result = root.TryGetProperty("result", out var resEl) ? resEl.Clone() : default;
                        tcs.TrySetResult(result);
                    }
                    return;
                }
            }

            if (root.TryGetProperty("event", out var evtEl))
            {
                string evtName = evtEl.ValueKind == JsonValueKind.String
                    ? evtEl.GetString() ?? string.Empty
                    : evtEl.ValueKind == JsonValueKind.Object && evtEl.TryGetProperty("type", out var tEl)
                        ? tEl.GetString() ?? string.Empty
                        : string.Empty;

                if (!string.IsNullOrEmpty(evtName))
                    EventReceived?.Invoke(new BackendEvent(evtName, root));
            }
            else if (root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String)
            {
                string? evtName = typeEl.GetString();
                if (!string.IsNullOrEmpty(evtName))
                    EventReceived?.Invoke(new BackendEvent(evtName, root));
            }
        }
        catch
        {
            // Ignore malformed internal bridge frame
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var kv in _pending)
            kv.Value.TrySetCanceled();
        _pending.Clear();
        _bridge.Dispose();
    }
}
