using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using LocalAutomation.Application;
using LocalAutomation.Runtime;

namespace LocalAutomation.Avalonia.ViewModels;

/// <summary>
/// Wraps an operation target with the display fields and execution sessions shown by its sidebar entry.
/// </summary>
public sealed class TargetListItemViewModel : ViewModelBase
{
    private readonly TargetDiscoveryService _targets;
    // Backs the read-only session list so every membership change also maintains the running-state subscription.
    private readonly ObservableCollection<RuntimeWorkspaceTabViewModel> _sessions = new();
    private bool _isSelected;

    /// <summary>
    /// Creates a target list item for the provided operation target.
    /// </summary>
    public TargetListItemViewModel(TargetDiscoveryService targets, IOperationTarget target)
    {
        _targets = targets ?? throw new ArgumentNullException(nameof(targets));
        if (!_targets.IsTarget(target))
        {
            // Keep host-facing validation errors aligned with the active launcher identity so shell-specific UIs do not leak
            // the generic LocalAutomation product name in user-visible diagnostics.
            throw new ArgumentException($"Target is not recognized by the registered {App.ShellIdentity.ApplicationName} target catalog.", nameof(target));
        }

        Target = target;
        Sessions = new ReadOnlyObservableCollection<RuntimeWorkspaceTabViewModel>(_sessions);
    }

    /// <summary>
    /// Gets the underlying runtime target instance.
    /// </summary>
    public IOperationTarget Target { get; }

    /// <summary>
    /// Gets the display name shown in the target list.
    /// </summary>
    public string DisplayName => _targets.GetDisplayName(Target);

    /// <summary>
    /// Gets the target type label shown in summaries and list rows.
    /// </summary>
    public string TypeName => _targets.GetTypeName(Target);

    /// <summary>
    /// Gets the filesystem path or location backing the target.
    /// </summary>
    public string TargetPath => _targets.GetTargetPath(Target);

    /// <summary>
    /// Gets the open execution sessions started for this target, newest first.
    /// </summary>
    public ReadOnlyObservableCollection<RuntimeWorkspaceTabViewModel> Sessions { get; }

    /// <summary>
    /// Gets whether any open session of this target is still running, which prevents removal of the target.
    /// </summary>
    public bool HasRunningSession => _sessions.Any(session => session.IsRunning);

    /// <summary>
    /// Gets or sets whether the main area currently shows the setup of this target.
    /// </summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>
    /// Adds a newly started session above the older sessions of this target.
    /// </summary>
    public void AddSession(RuntimeWorkspaceTabViewModel session)
    {
        ArgumentNullException.ThrowIfNull(session);

        _sessions.Insert(0, session);
        session.PropertyChanged += HandleSessionPropertyChanged;
        RaisePropertyChanged(nameof(HasRunningSession));
    }

    /// <summary>
    /// Removes a closed session and returns whether it belonged to this target.
    /// </summary>
    public bool RemoveSession(RuntimeWorkspaceTabViewModel session)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (!_sessions.Remove(session))
        {
            return false;
        }

        session.PropertyChanged -= HandleSessionPropertyChanged;
        RaisePropertyChanged(nameof(HasRunningSession));
        return true;
    }

    /// <summary>
    /// Re-evaluates the removal guard when one session starts or stops running.
    /// </summary>
    private void HandleSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.PropertyName) ||
            string.Equals(e.PropertyName, nameof(RuntimeWorkspaceTabViewModel.IsRunning), StringComparison.Ordinal))
        {
            RaisePropertyChanged(nameof(HasRunningSession));
        }
    }
}
