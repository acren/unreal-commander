using System;
using System.ComponentModel;
using LocalAutomation.Application;
using LocalAutomation.Avalonia.Diagnostics;
using LocalAutomation.Core;

namespace LocalAutomation.Avalonia.ViewModels;

/// <summary>
/// Drives the global application settings page and saves host-wide preferences through the shared debounced
/// background persistence mechanism.
/// </summary>
public sealed class SettingsViewModel : ViewModelBase, IDisposable
{
    private static readonly TimeSpan SaveDebounceDelay = TimeSpan.FromMilliseconds(300);

    private readonly ApplicationSettingsService _applicationSettingsService;
    private readonly DebouncedBackgroundSaver<PersistedSettingsWriteBatch> _settingsSaver;
    private bool _disposed;

    /// <summary>
    /// Creates the settings view model around global settings and the shared persistence saver.
    /// </summary>
    public SettingsViewModel(ApplicationSettingsService applicationSettingsService, PersistedSettingsBatchSaver settingsBatchSaver)
    {
        _applicationSettingsService = applicationSettingsService ?? throw new ArgumentNullException(nameof(applicationSettingsService));
        settingsBatchSaver = settingsBatchSaver ?? throw new ArgumentNullException(nameof(settingsBatchSaver));
        _settingsSaver = new DebouncedBackgroundSaver<PersistedSettingsWriteBatch>(
            debounceDelay: SaveDebounceDelay,
            saveState: settingsBatchSaver.Save,
            mergeStates: static (earlier, later) => earlier.Merge(later),
            handleSaveException: HandleSaveException);
        _applicationSettingsService.Settings.PropertyChanged += HandleApplicationSettingsChanged;
    }

    /// <summary>
    /// Gets the shared application settings object rendered directly by the property grid.
    /// </summary>
    public object Settings => _applicationSettingsService.Settings;

    /// <summary>
    /// Saves any pending settings changes immediately.
    /// </summary>
    public void FlushPendingSave()
    {
        // Every edit already queued its values, so without a queued edit there is nothing to write.
        _settingsSaver.Flush();
    }

    /// <summary>
    /// Unsubscribes from the shared settings instance when the shell closes.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _applicationSettingsService.Settings.PropertyChanged -= HandleApplicationSettingsChanged;
        _settingsSaver.Dispose();
    }

    /// <summary>
    /// Applies any immediate runtime side effects and queues a debounced save whenever the user edits a global setting.
    /// </summary>
    private void HandleApplicationSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Apply runtime-facing settings immediately so the shell reflects telemetry and output-path updates without
        // requiring a restart.
        _applicationSettingsService.Apply();

        PerformanceTelemetryListener.Start(
            _applicationSettingsService.Settings.EnablePerformanceTelemetry,
            TimeSpan.FromMilliseconds(_applicationSettingsService.Settings.MinimumPerformanceTelemetryMilliseconds),
            TimeSpan.FromMilliseconds(_applicationSettingsService.Settings.MinimumVisiblePerformanceTelemetryScopeMilliseconds));
        // Capture a detached persisted-value batch immediately so the background saver never touches the live settings
        // object after the UI continues processing.
        _settingsSaver.RequestSave(_applicationSettingsService.Capture());
    }

    /// <summary>
    /// Logs background save failures into the shared application log so settings persistence issues remain visible.
    /// </summary>
    private static void HandleSaveException(Exception exception)
    {
        ApplicationLogService.LogError(exception, "Failed to save global application settings.");
    }
}
