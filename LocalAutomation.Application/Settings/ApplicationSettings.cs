using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using LocalAutomation.Runtime;
using Microsoft.Extensions.Logging;

namespace LocalAutomation.Application;

/// <summary>
/// Stores durable application-wide preferences for one launcher host.
/// </summary>
[PersistedSettings("app")]
public sealed class ApplicationSettings : INotifyPropertyChanged
{
    private bool _enablePerformanceTelemetry;
    private bool _revealHiddenTasks;
    private double _minimumPerformanceTelemetryMilliseconds;
    private double _minimumVisiblePerformanceTelemetryScopeMilliseconds;
    private LogLevel _displayMinimumLogLevel = LogLevel.Debug;
    private LogLevel _fileMinimumLogLevel = LogLevel.Trace;
    private readonly string _defaultOutputRootPath;
    private readonly string _defaultTempRootPath;
    private string _outputRootPath;
    private string _tempRootPath;

    /// <summary>
    /// Creates one application-settings instance with host-specific path defaults.
    /// </summary>
    public ApplicationSettings(string? defaultOutputRootPath = null, string? defaultTempRootPath = null)
    {
        _defaultOutputRootPath = string.IsNullOrWhiteSpace(defaultOutputRootPath) ? OutputPaths.DefaultRootPath : defaultOutputRootPath.Trim();
        _defaultTempRootPath = string.IsNullOrWhiteSpace(defaultTempRootPath) ? OutputPaths.GetDefaultTempRootPath() : defaultTempRootPath.Trim();
        _outputRootPath = _defaultOutputRootPath;
        _tempRootPath = _defaultTempRootPath;
    }

    /// <summary>
    /// Raised whenever one persisted application preference changes.
    /// </summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Gets or sets the shared root directory under which automation output is written.
    /// </summary>
    [DisplayName("Output root path")]
    [Description("Controls the base folder used for generated automation output, archives, reports, and temporary run artifacts.")]
    [PathEditor(PathEditorKind.Directory, Title = "Select output root folder")]
    [PersistedValue(PersistenceScope.Global)]
    public string OutputRootPath
    {
        get => _outputRootPath;
        set => SetProperty(ref _outputRootPath, string.IsNullOrWhiteSpace(value) ? _defaultOutputRootPath : value.Trim());
    }

    /// <summary>
    /// Gets or sets the shared root directory under which temporary automation workspaces are written.
    /// </summary>
    [DisplayName("Temp root path")]
    [Description("Controls the base folder used for temporary run workspaces and scratch files. Defaults to a folder under the system TEMP directory.")]
    [PathEditor(PathEditorKind.Directory, Title = "Select temp root folder")]
    [PersistedValue(PersistenceScope.Global)]
    public string TempRootPath
    {
        get => _tempRootPath;
        set => SetProperty(ref _tempRootPath, string.IsNullOrWhiteSpace(value) ? _defaultTempRootPath : value.Trim());
    }

    /// <summary>
    /// Gets or sets whether performance telemetry should be written to the shared shell log output.
    /// </summary>
    [DisplayName("Enable performance telemetry")]
    [Description("Writes readable application-wide timing diagnostics to the application log for troubleshooting instrumented workflows across the shell and automation stack.")]
    [PersistedValue(PersistenceScope.Global)]
    public bool EnablePerformanceTelemetry
    {
        get => _enablePerformanceTelemetry;
        set => SetProperty(ref _enablePerformanceTelemetry, value);
    }

    /// <summary>
    /// Gets or sets the minimum duration in milliseconds required before a completed root telemetry activity is logged.
    /// </summary>
    [DisplayName("Minimum root telemetry time (ms)")]
    [Description("Suppresses completed root performance telemetry traces shorter than this duration so the log only includes slower top-level workflows. Set to 0 to log every captured root trace.")]
    [PersistedValue(PersistenceScope.Global)]
    public double MinimumPerformanceTelemetryMilliseconds
    {
        get => _minimumPerformanceTelemetryMilliseconds;
        set => SetMilliseconds(ref _minimumPerformanceTelemetryMilliseconds, value);
    }

    /// <summary>
    /// Gets or sets the minimum duration in milliseconds required before a nested telemetry scope remains visible in
    /// the logged timing tree.
    /// </summary>
    [DisplayName("Minimum visible nested telemetry scope time (ms)")]
    [Description("Keeps nested performance telemetry scopes visible only when they reach at least this duration. Shorter nested scopes are collapsed out of the printed timing tree. Set to 0 to keep every nested scope visible.")]
    [PersistedValue(PersistenceScope.Global)]
    public double MinimumVisiblePerformanceTelemetryScopeMilliseconds
    {
        get => _minimumVisiblePerformanceTelemetryScopeMilliseconds;
        set => SetMilliseconds(ref _minimumVisiblePerformanceTelemetryScopeMilliseconds, value);
    }

    /// <summary>
    /// Gets or sets the minimum severity that remains visible in the workspace log panes.
    /// </summary>
    [DisplayName("Display log level")]
    [Description("Shows only log entries at or above this severity in the app and session log panes. This filter is retroactive, so lowering it reveals older buffered entries that were previously hidden.")]
    [PersistedValue(PersistenceScope.Global)]
    public LogLevel DisplayMinimumLogLevel
    {
        get => _displayMinimumLogLevel;
        set => SetProperty(ref _displayMinimumLogLevel, NormalizeLogLevel(value));
    }

    /// <summary>
    /// Gets or sets the minimum severity written to durable launch and session log files.
    /// </summary>
    [DisplayName("File log level")]
    [Description("Writes only log entries at or above this severity to durable launch and session log files. Changing this setting affects future file output and does not rewrite existing files.")]
    [PersistedValue(PersistenceScope.Global)]
    public LogLevel FileMinimumLogLevel
    {
        get => _fileMinimumLogLevel;
        set => SetProperty(ref _fileMinimumLogLevel, NormalizeLogLevel(value));
    }

    /// <summary>
    /// Gets or sets whether graph views should reveal tasks that are normally collapsed as internal implementation
    /// detail.
    /// </summary>
    [DisplayName("Reveal hidden tasks")]
    [Description("Shows graph tasks that are normally collapsed, including internal body nodes and any authored tasks marked as hidden.")]
    [PersistedValue(PersistenceScope.Global)]
    public bool RevealHiddenTasks
    {
        get => _revealHiddenTasks;
        set => SetProperty(ref _revealHiddenTasks, value);
    }

    /// <summary>
    /// Normalizes persisted or UI-provided log levels to defined enum values.
    /// </summary>
    private static LogLevel NormalizeLogLevel(LogLevel value)
    {
        return Enum.IsDefined(typeof(LogLevel), value) ? value : LogLevel.Trace;
    }

    /// <summary>
    /// Stores a changed preference value and raises the property-changed event for the provided preference name.
    /// </summary>
    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    /// <summary>
    /// Stores a finite, non-negative duration and ignores changes smaller than the 0.001 ms tolerance.
    /// </summary>
    private void SetMilliseconds(ref double field, double value, [CallerMemberName] string? propertyName = null)
    {
        double normalizedValue = double.IsFinite(value) ? Math.Max(0, value) : 0;
        if (Math.Abs(field - normalizedValue) >= 0.001)
        {
            SetProperty(ref field, normalizedValue, propertyName);
        }
    }
}
