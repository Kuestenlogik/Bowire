// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Mocking;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.Mock.Loading;

/// <summary>
/// Watches a recording file on disk and invokes a callback with a freshly
/// parsed <see cref="BowireRecording"/> whenever the file changes. Changes
/// are debounced so a flurry of saves (editors often write-then-rename) only
/// produces a single reload. A parse failure after a change is logged but
/// never throws — the mock keeps serving the previously loaded recording.
/// </summary>
public sealed class RecordingWatcher : IDisposable
{
    private readonly string _path;
    private readonly string? _select;
    private readonly Action<BowireRecording> _onReload;
    private readonly ILogger? _logger;
    private readonly FileSystemWatcher _watcher;
    private readonly System.Threading.Lock _gate = new();
    private readonly TimeSpan _debounce;
    private CancellationTokenSource? _pending;

    /// <summary>Starts watching <paramref name="path"/> right away.</summary>
    /// <param name="path">The recording file; relative paths resolve against the current directory.</param>
    /// <param name="select">The recording name or id to pick from a store with several recordings; null for the only one.</param>
    /// <param name="onReload">Called on a thread-pool thread with each recording that parses after a change.</param>
    /// <param name="logger">Receives reload and parse-failure messages; null for none.</param>
    /// <param name="debounce">Quiet time after the last change before the reload; 200 ms when null.</param>
    /// <exception cref="ArgumentException"><paramref name="path"/> has no directory part.</exception>
    public RecordingWatcher(
        string path,
        string? select,
        Action<BowireRecording> onReload,
        ILogger? logger = null,
        TimeSpan? debounce = null)
    {
        _path = Path.GetFullPath(path);
        _select = select;
        _onReload = onReload;
        _logger = logger;
        _debounce = debounce ?? TimeSpan.FromMilliseconds(200);

        var dir = Path.GetDirectoryName(_path)
            ?? throw new ArgumentException($"Recording path has no directory: {_path}", nameof(path));
        var name = Path.GetFileName(_path);

        _watcher = new FileSystemWatcher(dir, name)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            EnableRaisingEvents = true
        };
        _watcher.Changed += OnChanged;
        _watcher.Created += OnChanged;
        _watcher.Renamed += OnChanged;
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        // Debounce: cancel any pending reload, start a fresh timer. The save
        // that triggered this event may be one of several in a rename-write
        // sequence; only the last one should actually reload.
        CancellationTokenSource newCts;
        lock (_gate)
        {
            _pending?.Cancel();
            _pending = new CancellationTokenSource();
            newCts = _pending;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_debounce, newCts.Token);
                var recording = RecordingLoader.Load(_path, _select);
                _onReload(recording);
                if (_logger?.IsEnabled(LogLevel.Information) == true)
                {
                    _logger?.LogInformation(
                        "Recording reloaded from {Path} (version={Version}, steps={StepCount})",
                        _path, recording.RecordingFormatVersion, recording.Steps.Count);
                }
            }
            catch (OperationCanceledException)
            {
                // Superseded by a later write — ignore, the later reload will run.
            }
            // Reload-from-disk must not crash the watcher loop. Json
            // and IO are the realistic shapes, but the recording schema
            // can carry plugin-author types.
#pragma warning disable CA1031 // Do not catch general exception types
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger?.LogError(ex,
                    "Failed to reload recording from {Path}; keeping previous version in memory.",
                    _path);
            }
        });
    }

    /// <summary>Stops watching and cancels a reload that is still waiting out the debounce.</summary>
    public void Dispose()
    {
        _watcher.Changed -= OnChanged;
        _watcher.Created -= OnChanged;
        _watcher.Renamed -= OnChanged;
        _watcher.Dispose();
        lock (_gate)
        {
            _pending?.Cancel();
            _pending?.Dispose();
            _pending = null;
        }
    }
}
