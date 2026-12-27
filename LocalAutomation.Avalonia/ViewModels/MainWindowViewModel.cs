using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using LocalAutomation.Application;
using LocalAutomation.Core;
using LocalAutomation.Extensions.Abstractions;
using LocalAutomation.Runtime;
using RuntimeExecutionPlan = LocalAutomation.Runtime.ExecutionPlan;
using RuntimeExecutionSession = LocalAutomation.Runtime.ExecutionSession;

namespace LocalAutomation.Avalonia.ViewModels;

/// <summary>
/// Drives the Avalonia shell by exposing target selection, operation selection, command preview, and generic option
/// editing through the shared LocalAutomation services instead of extension-specific runtime types.
/// </summary>
public sealed class MainWindowViewModel : ViewModelBase, IDisposable
{
    [Flags]
    private enum SelectionTransitionState
    {
        None = 0,
        ApplyingTargetState = 1,
        HydratingSessionSelection = 2,
        RestoringSession = 4,
        ApplyingOperationState = 8
    }

    private static readonly TimeSpan SessionSaveDebounceDelay = TimeSpan.FromMilliseconds(350);

    private readonly OperationSessionService _operationSession;
    private readonly TargetDiscoveryService _targets;
    private readonly OperationCatalogService _operations;
    private readonly ExecutionSessionService _execution;
    private readonly OptionEditorService _optionEditors;
    private readonly OperationParameterSession _parameterSession;
    private readonly SessionPersistenceService _sessionPersistence;
    private readonly DebouncedBackgroundSaver<SessionSnapshot> _sessionSnapshotSaver;
    private readonly DebouncedBackgroundSaver<PersistedSettingsWriteBatch> _targetOptionValuesSaver;
    private ObservableCollection<OperationDescriptor> _availableOperations = new();
    private Operation? _currentOperation;
    private OperationId? _selectedOperationId;
    private SessionSnapshot _sessionSnapshot = new();
    private string _status = $"Add a target path to begin using the {App.ShellIdentity.ApplicationName} shell.";
    private SelectionTransitionState _selectionTransitionState;
    private bool _operationParametersRefreshQueued;
    // Tracks non-saving persisted-settings reloads scheduled after the selected target changes on disk.
    private bool _persistedSettingsReloadQueued;
    private bool _disposed;

    /// <summary>
    /// Creates the Avalonia main-window view model around the exact application services used by the shell.
    /// </summary>
    public MainWindowViewModel(
        OperationSessionService operationSession,
        PersistedSettingsBatchSaver settingsBatchSaver,
        TargetDiscoveryService targets,
        OperationCatalogService operations,
        ExecutionSessionService execution,
        OptionEditorService optionEditors,
        ContextActionService contextActions,
        ApplicationSettingsService applicationSettingsService,
        SettingsViewModel settings,
        SessionPersistenceService sessionPersistence)
    {
        _operationSession = operationSession ?? throw new ArgumentNullException(nameof(operationSession));
        settingsBatchSaver = settingsBatchSaver ?? throw new ArgumentNullException(nameof(settingsBatchSaver));
        _targets = targets ?? throw new ArgumentNullException(nameof(targets));
        _operations = operations ?? throw new ArgumentNullException(nameof(operations));
        _execution = execution ?? throw new ArgumentNullException(nameof(execution));
        _optionEditors = optionEditors ?? throw new ArgumentNullException(nameof(optionEditors));
        contextActions = contextActions ?? throw new ArgumentNullException(nameof(contextActions));
        applicationSettingsService = applicationSettingsService ?? throw new ArgumentNullException(nameof(applicationSettingsService));
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _sessionPersistence = sessionPersistence ?? throw new ArgumentNullException(nameof(sessionPersistence));
        _parameterSession = _operationSession.CreateParameterSession();
        _sessionSnapshotSaver = new DebouncedBackgroundSaver<SessionSnapshot>(
            debounceDelay: SessionSaveDebounceDelay,
            saveState: _sessionPersistence.Save,
            handleSaveException: HandleSessionSaveException);
        _targetOptionValuesSaver = new DebouncedBackgroundSaver<PersistedSettingsWriteBatch>(
            debounceDelay: SessionSaveDebounceDelay,
            saveState: settingsBatchSaver.Save,
            mergeStates: static (earlier, later) => earlier.Merge(later),
            handleSaveException: HandleTargetSettingsSaveException);
        _parameterSession.PropertyChanged += HandleOperationParametersChanged;
        Target = new TargetPanelViewModel(targets, contextActions, SetStatus, HandleSelectedTargetChanged, SaveSessionState);
        ExecutionWorkspace = new ExecutionWorkspaceViewModel(applicationSettingsService, execution, SetStatus);
        ExecutionWorkspace.PropertyChanged += HandleExecutionWorkspacePropertyChanged;
        ExecutionWorkspace.RuntimeTabs.CollectionChanged += HandleRuntimeTabsChanged;
        RestoreSessionState();
    }

    /// <summary>
    /// Gets the view model that owns the target list and target-scoped actions.
    /// </summary>
    public TargetPanelViewModel Target { get; }

    /// <summary>
    /// Gets the view model that edits and saves the global application settings.
    /// </summary>
    public SettingsViewModel Settings { get; }

    /// <summary>
    /// Gets the operations compatible with the current target selection.
    /// </summary>
    public ObservableCollection<OperationDescriptor> AvailableOperations
    {
        get => _availableOperations;
        private set => SetProperty(ref _availableOperations, value);
    }

    /// <summary>
    /// Gets the editable option sets for the current target and operation selection.
    /// </summary>
    public ObservableCollection<OptionSetViewModel> EnabledOptionSets { get; } = new();

    /// <summary>
    /// Gets the runtime panel view model that owns task tabs, selected-task metrics, and runtime actions.
    /// </summary>
    public ExecutionWorkspaceViewModel ExecutionWorkspace { get; }

    /// <summary>
    /// Gets the currently selected target row from the target panel.
    /// </summary>
    public TargetListItemViewModel? SelectedTarget => Target.SelectedTarget;

    /// <summary>
    /// Gets the currently selected operation descriptor resolved from the current compatible operation list.
    /// </summary>
    public OperationDescriptor? SelectedOperation
    {
        get => ResolveOperationById(AvailableOperations, _selectedOperationId);
        set => SelectedOperationId = value?.Id;
    }

    /// <summary>
    /// Gets or sets the stable identifier of the currently selected operation so the picker can preserve selection
    /// across operation-list refreshes without depending on object identity.
    /// </summary>
    public OperationId? SelectedOperationId
    {
        get => _selectedOperationId;
        set
        {
            OperationId? normalizedOperationId = ResolveAvailableOperationById(value)?.Id;
            if (_selectedOperationId == normalizedOperationId)
            {
                return;
            }

            // Resolve the requested identifier against the currently compatible operations so user-driven picker
            // changes always activate a runtime operation that the selected target can actually execute.
            ApplySelectedOperationSelection(normalizedOperationId);
        }
    }

    /// <summary>
    /// Applies a selected operation identifier to both the view-model state and the runtime parameter session.
    /// </summary>
    private void ApplySelectedOperationSelection(OperationId? selectedOperationId)
    {
        Operation? previousOperation = _currentOperation;
        OperationParameters previousParameters = _parameterSession.RawValue;
        OperationId? previousSelectedOperationId = _selectedOperationId;
        OperationDescriptor? selectedOperation = ResolveAvailableOperationById(selectedOperationId);

        if (previousSelectedOperationId == selectedOperationId)
        {
            return;
        }

        /* Use the caller-member overload here because the span name should track the current method directly while the
           attached tags carry the operation-specific selection context. */
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity()
            .SetTag("operation.id", selectedOperationId?.Value ?? string.Empty)
            .SetTag("operation.name", selectedOperation?.DisplayName ?? string.Empty)
            .SetTag("previous_operation.id", previousSelectedOperationId?.Value ?? string.Empty)
            .SetTag("target.type", GetSelectedTargetTypeId()?.Value ?? string.Empty)
            .SetTag("available_operation.count", AvailableOperations.Count);

        // Capture the current target-scoped option values before changing the selected operation because operation
        // switches can temporarily remove option sets like compiler settings from the live parameter model.
        if (!IsSelectionTransitionActive(SelectionTransitionState.HydratingSessionSelection | SelectionTransitionState.ApplyingTargetState | SelectionTransitionState.RestoringSession) && SelectedTarget?.Target != null)
        {
            QueueTargetOptionValuePersistence(SelectedTarget.Target);
            RememberOperationForTargetType(SelectedTarget.Target, previousSelectedOperationId);
        }

        _selectedOperationId = selectedOperationId;
        RaisePropertyChanged(nameof(SelectedOperationId));
        RaisePropertyChanged(nameof(SelectedOperation));

        // Batch operation activation, option-set enablement, and persisted-value hydration into one transition so the
        // binding layer does not re-run validation and command preview after every intermediate parameter mutation.
        using (BeginSelectionTransition(SelectionTransitionState.ApplyingOperationState))
        {
            if (!TryApplySelectedOperation(selectedOperation, previousOperation, previousParameters, previousSelectedOperationId))
            {
                return;
            }

            if (!IsSelectionTransitionActive(SelectionTransitionState.HydratingSessionSelection | SelectionTransitionState.ApplyingTargetState))
            {
                RefreshEnabledOptionSets();
                ApplyPersistedSettingsForSelectedTarget();
            }
        }

        RaiseDerivedStateChanged();
        RefreshVisibleExecutionPlan();

        SaveSessionState();
    }

    /// <summary>
    /// Gets whether the operation picker currently has a valid target and at least one compatible operation to show.
    /// </summary>
    public bool IsOperationPickerEnabled => SelectedTarget != null && AvailableOperations.Count > 0;

    /// <summary>
    /// Gets the inline helper text shown by the operation picker before the user chooses an operation.
    /// </summary>
    public string OperationPickerPlaceholderText
    {
        get
        {
            if (SelectedTarget == null)
            {
                return "Select a target first";
            }

            if (AvailableOperations.Count == 0)
            {
                return "No operations available";
            }

            return "Select an operation...";
        }
    }

    /// <summary>
    /// Gets the current status message shown in the header area.
    /// </summary>
    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    /// <summary>
    /// Gets whether the current selection can produce a command preview string for copying.
    /// </summary>
    public bool CanCopyCommand => !string.IsNullOrWhiteSpace(_operationSession.GetPrimaryCommandText(_currentOperation, _parameterSession.RawValue));

    /// <summary>
    /// Gets whether the selected operation currently passes its execution requirements.
    /// </summary>
    public bool CanExecute => _operationSession.CanExecute(_currentOperation, _parameterSession.RawValue);

    /// <summary>
    /// Gets whether the execute warning panel should be shown.
    /// </summary>
    public bool ShowExecuteDisabledReason => !CanExecute;

    /// <summary>
    /// Gets the current execution blocking reason shown in the warning panel.
    /// </summary>
    public string ExecuteDisabledReason => _operationSession.GetExecuteDisabledReason(_currentOperation, _parameterSession.RawValue) ?? string.Empty;

    /// <summary>
    /// Gets the current command preview text.
    /// </summary>
    public string VisibleCommand => _operationSession.GetVisibleCommandText(_currentOperation, _parameterSession.RawValue);

    /// <summary>
    /// Gets the current operation button label.
    /// </summary>
    public string ExecuteButtonText => SelectedOperation?.DisplayName ?? "Execute";

    /// <summary>
    /// Gets the first command preview line for clipboard copy actions.
    /// </summary>
    public string? PrimaryCommandText => _operationSession.GetPrimaryCommandText(_currentOperation, _parameterSession.RawValue);

    /// <summary>
    /// Gets the current previewable execution plan for the selected target, operation, and options.
    /// </summary>
    public RuntimeExecutionPlan? VisibleExecutionPlan => _operationSession.GetExecutionPlan(_currentOperation, _parameterSession.RawValue);

    /// <summary>
    /// Flushes any queued session, target-setting, and application-setting saves immediately so the most recent UI edits
    /// are persisted before shutdown.
    /// </summary>
    public void FlushPendingSessionState()
    {
        // Capture one final detached copy of the current shell state so shutdown waits for background persistence
        // without touching live UI-owned objects from worker threads.
        _targetOptionValuesSaver.Flush(CaptureTargetOptionValues(SelectedTarget?.Target));
        _sessionSnapshotSaver.Flush(CaptureSessionSnapshot());
        Settings.FlushPendingSave();
    }

    /// <summary>
    /// Detaches the view model from persistence subscriptions and disposes the background savers once the host window
    /// is closing.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _parameterSession.PropertyChanged -= HandleOperationParametersChanged;
        ExecutionWorkspace.PropertyChanged -= HandleExecutionWorkspacePropertyChanged;
        ExecutionWorkspace.RuntimeTabs.CollectionChanged -= HandleRuntimeTabsChanged;
        _targetOptionValuesSaver.Dispose();
        _sessionSnapshotSaver.Dispose();
    }

    /// <summary>
    /// Records a transient shell note in the shared log/output stream now that the window no longer reserves space for
    /// a dedicated status banner.
    /// </summary>
    public void SetStatus(string message)
    {
        Status = message;
        ApplicationLogService.LogInformation(message);
    }

    /// <summary>
    /// Selects a target and shows its setup in the main area.
    /// </summary>
    public void ShowTarget(TargetListItemViewModel target)
    {
        ArgumentNullException.ThrowIfNull(target);

        Target.SelectedTarget = target;
        ExecutionWorkspace.SelectedRuntimeTab = ExecutionWorkspace.PlanPreviewTab;
    }

    /// <summary>
    /// Closes the finished sessions of a target and removes the target. A target with a running session cannot be removed.
    /// </summary>
    public async Task RemoveTargetAsync(TargetListItemViewModel target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.HasRunningSession)
        {
            throw new InvalidOperationException($"Target '{target.DisplayName}' cannot be removed while one of its sessions is running.");
        }

        // Closing a session also removes it from the target, so iterate over a copy.
        foreach (RuntimeWorkspaceTabViewModel session in target.Sessions.ToList())
        {
            await ExecutionWorkspace.CloseRuntimeTabAsync(session);
        }

        Target.RemoveTarget(target);
    }

    /// <summary>
    /// Starts the current operation through the shared execution runtime and begins streaming logs into the shell.
    /// </summary>
    public void Execute()
    {
        if (_currentOperation == null || SelectedTarget is not { } target)
        {
            SetStatus("Select a target and an operation before executing.");
            return;
        }

        // Refresh target-local settings from disk before validating or starting the operation so branch changes to files
        // such as .ucmdr.json cannot leave stale option values in the operation that is about to run.
        ReloadPersistedSettingsForSelectedTarget();

        if (!CanExecute)
        {
            SetStatus(ExecuteDisabledReason);
            return;
        }

        // Attach the execution workspace and shared session registry before the runner starts so early task-state
        // transitions, especially the initial Running state, are not missed by the UI.
        RuntimeExecutionSession session = _execution.StartExecution(_currentOperation, _parameterSession.RawValue, session =>
        {
            target.AddSession(ExecutionWorkspace.AttachExecutionSession(session));
        });
        SetStatus($"Started {session.OperationName} for {session.TargetName}.");
    }

    /// <summary>
    /// Responds to parameter changes by refreshing only derived shell state that depends on live parameter values.
    /// The enabled option-set list depends on the selected operation and target, not on edits within an existing
    /// option card, so rebuilding the cards here would recreate property-grid editors on every keystroke.
    /// </summary>
    private void HandleOperationParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Ignore nested parameter notifications while session hydration is still rebuilding target, operation, and
        // option state. Refreshing too early can treat restored options as invalid and replace them with defaults.
        if (IsSelectionTransitionActive(SelectionTransitionState.RestoringSession | SelectionTransitionState.ApplyingTargetState | SelectionTransitionState.ApplyingOperationState))
        {
            return;
        }

        if (string.Equals(e.PropertyName, nameof(OperationParameters.Target), StringComparison.Ordinal))
        {
            QueuePersistedSettingsReload();
            return;
        }

        QueueOperationParametersRefresh();
    }

    /// <summary>
    /// Coalesces bursts of nested option and parameter notifications into one deferred shell refresh so one property
    /// edit does not synchronously rerun validation, command preview, and persistence capture many times.
    /// </summary>
    private void QueueOperationParametersRefresh()
    {
        if (_operationParametersRefreshQueued)
        {
            return;
        }

        _operationParametersRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _operationParametersRefreshQueued = false;
            if (_disposed)
            {
                return;
            }

            if (IsSelectionTransitionActive(SelectionTransitionState.RestoringSession | SelectionTransitionState.ApplyingTargetState | SelectionTransitionState.ApplyingOperationState))
            {
                return;
            }

            RaiseDerivedStateChanged();
            RefreshVisibleExecutionPlan();
            SaveSessionState();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Queues a persisted-settings reload without saving current option values after the target changes on disk.
    /// </summary>
    private void QueuePersistedSettingsReload()
    {
        if (_persistedSettingsReloadQueued || _disposed)
        {
            return;
        }

        // Descriptor watcher events mean the target's source files changed externally, so any delayed option save may
        // contain stale values from the previous branch or file state and must not overwrite the refreshed files.
        _targetOptionValuesSaver.CancelPending();
        _persistedSettingsReloadQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _persistedSettingsReloadQueued = false;
            if (_disposed)
            {
                return;
            }

            if (IsSelectionTransitionActive(SelectionTransitionState.RestoringSession | SelectionTransitionState.ApplyingTargetState | SelectionTransitionState.ApplyingOperationState))
            {
                return;
            }

            ReloadPersistedSettingsForSelectedTarget();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Recreates option instances and reapplies the selected target's persisted settings from disk.
    /// </summary>
    private void ReloadPersistedSettingsForSelectedTarget()
    {
        if (SelectedTarget?.Target == null)
        {
            return;
        }

        // Resetting option sets is required because removed persisted keys should fall back to option defaults rather
        // than leaving older in-memory values behind after a branch switch or settings-file edit.
        ResetOptionSetsAndApplyPersistedSettingsForSelectedTarget();
        RaiseDerivedStateChanged();
        RefreshVisibleExecutionPlan();
    }

    /// <summary>
    /// Captures the current target-scoped option values for one target into a detached batch that can be written later
    /// by the shared background saver.
    /// </summary>
    private PersistedSettingsWriteBatch CaptureTargetOptionValues(IOperationTarget? target)
    {
        if (target == null)
        {
            return new PersistedSettingsWriteBatch();
        }

        return _operationSession.CaptureOptionValues(_parameterSession.OptionSets, target);
    }

    /// <summary>
    /// Queues a detached copy of the current target-scoped option values so operation or target switches can persist
    /// the outgoing editor state before the live option objects are replaced.
    /// </summary>
    private void QueueTargetOptionValuePersistence(IOperationTarget? target)
    {
        PersistedSettingsWriteBatch batch = CaptureTargetOptionValues(target);
        if (batch.IsEmpty)
        {
            return;
        }

        _targetOptionValuesSaver.RequestSave(batch);
    }

    /// <summary>
    /// Remembers the selected operation for the provided target type so target switches can restore the user's last
    /// compatible operation preference for that target kind.
    /// </summary>
    private void RememberOperationForTargetType(IOperationTarget? target, OperationId? operationId)
    {
        if (target == null || operationId == null)
        {
            // Preserve the last successful remembered operation for this target type when target changes temporarily
            // leave the selection empty during refresh or hydration. Writing null here would erase the preference that
            // the next target switch is trying to restore.
            return;
        }

        TargetTypeId? targetTypeId = _targets.GetTargetTypeId(target);
        if (targetTypeId == null)
        {
            return;
        }

        Dictionary<TargetTypeId, OperationId?> typedSelections = _sessionSnapshot.TypedSelectedOperationIdsByTargetType;
        typedSelections[targetTypeId.Value] = operationId;
        _sessionSnapshot.TypedSelectedOperationIdsByTargetType = typedSelections;
    }

    /// <summary>
    /// Restores the selected target's layered option settings into the live editing state.
    /// </summary>
    private void RestoreSelectedTargetState()
    {
        ResetOptionSetsAndApplyPersistedSettingsForSelectedTarget();
    }

    /// <summary>
    /// Rebuilds default option sets for the current operation and then overlays the selected target's persisted values.
    /// </summary>
    private void ResetOptionSetsAndApplyPersistedSettingsForSelectedTarget()
    {
        using (BeginSelectionTransition(SelectionTransitionState.ApplyingTargetState))
        {
            _parameterSession.ResetOptionSets();

            RefreshEnabledOptionSets();
            ApplyPersistedSettingsForSelectedTarget();
        }
    }

    /// <summary>
    /// Restores the last persisted shell state so the Avalonia shell reopens with the previous targets, selection, and
    /// editable options.
    /// </summary>
    private void RestoreSessionState()
    {
        using (BeginSelectionTransition(SelectionTransitionState.RestoringSession))
        {
            _sessionSnapshot = _sessionPersistence.Load();
            Collection<TargetSessionSnapshot> restoredSnapshots = new();

            foreach (TargetSessionSnapshot targetSnapshot in _sessionSnapshot.Targets)
            {
                if (_sessionPersistence.TryRestoreTarget(targetSnapshot, out IOperationTarget? target) && target != null)
                {
                    Target.AddTargetItem(new TargetListItemViewModel(_targets, target));
                    restoredSnapshots.Add(targetSnapshot);
                }
            }

            // Keep only snapshots that successfully restored so nested per-target state survives startup; do not
            // replace them with fresh empty snapshots before the restore pass can apply option values.
            _sessionSnapshot.Targets = restoredSnapshots.ToList();
            Target.NewTargetPath = _sessionSnapshot.PendingTargetPath;

            TargetListItemViewModel? restoredSelection = Target.Targets.FirstOrDefault(item =>
                _sessionPersistence.CreateTargetSnapshot(item.Target).TypedKey == _sessionSnapshot.TypedSelectedTargetKey);

            // Apply the restored target and operation together before recomputing enabled option sets so the hydration
            // pass does not temporarily coerce to a different operation and replace persisted values with defaults.
            using (BeginSelectionTransition(SelectionTransitionState.HydratingSessionSelection))
            {
                Target.SelectedTarget = restoredSelection ?? Target.Targets.FirstOrDefault();
                RefreshOperationSelection();
            }

            RestoreSelectedTargetState();
            RaiseDerivedStateChanged();
            RefreshVisibleExecutionPlan();

            if (Target.SelectedTarget != null)
            {
                Status = $"Restored {Target.Targets.Count} target(s) from the previous Avalonia session.";
            }
        }

        RaiseDerivedStateChanged();
        RefreshVisibleExecutionPlan();
    }

    /// <summary>
    /// Persists the current shell state after user-driven selection or option changes.
    /// </summary>
    private void SaveSessionState()
    {
        if (IsSelectionTransitionActive(SelectionTransitionState.RestoringSession | SelectionTransitionState.ApplyingTargetState))
        {
            return;
        }

        // Persist the current target's layered option values alongside the shell snapshot so all host-managed state
        // uses the same debounced background save behavior.
        _targetOptionValuesSaver.RequestSave(CaptureTargetOptionValues(SelectedTarget?.Target));
        _sessionSnapshotSaver.RequestSave(CaptureSessionSnapshot());
    }

    /// <summary>
    /// Builds a detached session snapshot from the current UI state so the background saver can persist it without
    /// reading mutable view-model collections later.
    /// </summary>
    private SessionSnapshot CaptureSessionSnapshot()
    {
        RememberOperationForTargetType(Target.SelectedTarget?.Target, SelectedOperationId);
        _sessionSnapshot.Targets = Target.Targets.Select(item =>
        {
            TargetSessionSnapshot snapshot = _sessionPersistence.CreateTargetSnapshot(item.Target);
            snapshot.TypedTargetTypeId = _targets.GetTargetTypeId(item.Target) ?? snapshot.TypedTargetTypeId;
            snapshot.Path = _targets.GetTargetPath(item.Target);
            snapshot.TypedKey = TargetKeyUtility.BuildTargetKey(snapshot.TypedTargetTypeId, snapshot.Path);
            return snapshot;
        }).ToList();
        _sessionSnapshot.TypedSelectedTargetKey = Target.SelectedTarget?.Target == null ? null : _sessionPersistence.CreateTargetSnapshot(Target.SelectedTarget.Target).TypedKey;
        _sessionSnapshot.PendingTargetPath = Target.NewTargetPath;
        return _sessionPersistence.CloneSnapshot(_sessionSnapshot);
    }

    /// <summary>
    /// Applies shell-level side effects after the target panel changes the selected target.
    /// </summary>
    private void HandleSelectedTargetChanged(TargetListItemViewModel? previousTarget, TargetListItemViewModel? selectedTarget)
    {
        ApplySelectedTargetChange(previousTarget, selectedTarget);
        RefreshTargetRowSelection();
    }

    /// <summary>
    /// Updates the target rows when the main area changes between target setup, a session, the application log, and the
    /// settings.
    /// </summary>
    private void HandleExecutionWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.PropertyName) ||
            string.Equals(e.PropertyName, nameof(ExecutionWorkspaceViewModel.IsSetupSelected), StringComparison.Ordinal))
        {
            RefreshTargetRowSelection();
        }
    }

    /// <summary>
    /// Removes a closed session from its target so the sidebar shows only sessions that the workspace still owns.
    /// </summary>
    private void HandleRuntimeTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Remove)
        {
            return;
        }

        foreach (RuntimeWorkspaceTabViewModel closedTab in e.OldItems!)
        {
            // Each session belongs to one target, so stop at the first target that owned it.
            _ = Target.Targets.Any(target => target.RemoveSession(closedTab));
        }
    }

    /// <summary>
    /// Marks the selected target's row only while the main area shows its setup, because a session row is marked otherwise.
    /// </summary>
    private void RefreshTargetRowSelection()
    {
        foreach (TargetListItemViewModel target in Target.Targets)
        {
            target.IsSelected = ExecutionWorkspace.IsSetupSelected && ReferenceEquals(target, SelectedTarget);
        }
    }

    /// <summary>
    /// Rebuilds the compatible operation list for the currently selected target and preserves the active selection when
    /// it remains valid.
    /// </summary>
    private void RefreshOperationSelection(OperationId? currentSelectionCandidate = null)
    {
        OperationId? previousSelectedOperationId = currentSelectionCandidate ?? _selectedOperationId;
        IReadOnlyList<OperationDescriptor> compatibleOperations = _operations.GetAvailableOperations(SelectedTarget?.Target);

        OperationId? retainedOperationId = _operationSession.ResolveSelectedOperationId(
            compatibleOperations,
            previousSelectedOperationId,
            GetRememberedOperationIdForSelectedTargetType());

        // Publish the rebuilt compatible list and the resolved selected item together so the picker never observes a
        // transient state where the retained operation id points at a list that no longer contains its descriptor.
        AvailableOperations = new ObservableCollection<OperationDescriptor>(compatibleOperations);
        ApplySelectedOperationSelection(retainedOperationId);
    }

    /// <summary>
    /// Applies the newly selected operation by creating the matching runtime operation and parameter object while
    /// preserving the current target and any reusable option state.
    /// </summary>
    private bool TryApplySelectedOperation(
        OperationDescriptor? selectedOperation,
        Operation? previousOperation,
        OperationParameters previousParameters,
        OperationId? previousSelectedOperationId)
    {
        /* The activation span is the method boundary itself, so the caller-member overload keeps the telemetry name in
           sync with future method renames while preserving the detailed activation tags below. */
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity()
            .SetTag("operation.id", selectedOperation?.Id.Value ?? string.Empty)
            .SetTag("operation.name", selectedOperation?.DisplayName ?? string.Empty)
            .SetTag("target.type", SelectedTarget?.Target?.GetType().Name ?? string.Empty)
            .SetTag("previous_option_set.count", previousParameters.OptionsInstances.Count);

        try
        {
            _currentOperation = selectedOperation != null ? _operationSession.CreateOperation(selectedOperation.OperationType) : null;
            OperationParameters replacementParameters = _currentOperation?.CreateParameters(previousParameters) ?? new OperationParameters();
            _parameterSession.Replace(replacementParameters, SelectedTarget?.Target as IOperationTarget);
            activity.SetTag("new_option_set.count", replacementParameters.OptionsInstances.Count);
            return true;
        }
        catch (Exception ex)
        {
            activity.SetTag("error.type", ex.GetType().FullName ?? ex.GetType().Name);
            HandleOperationActivationFailure(selectedOperation, previousOperation, previousParameters, previousSelectedOperationId, ex);
            return false;
        }
    }

    /// <summary>
    /// Restores the previous operation state when activation fails so the binding surface never exposes raw exceptions
    /// or leaves the shell with partially-applied runtime state.
    /// </summary>
    private void HandleOperationActivationFailure(
        OperationDescriptor? requestedSelection,
        Operation? previousOperation,
        OperationParameters previousParameters,
        OperationId? previousSelectedOperationId,
        Exception ex)
    {
        _selectedOperationId = previousSelectedOperationId;
        _currentOperation = previousOperation;
        _parameterSession.Replace(previousParameters, SelectedTarget?.Target as IOperationTarget);
        RaisePropertyChanged(nameof(SelectedOperationId));
        RaisePropertyChanged(nameof(SelectedOperation));
        RaiseDerivedStateChanged();
        ApplicationLogService.LogError(ex, "Failed to activate operation '{OperationName}'.", requestedSelection?.DisplayName ?? "<none>");
        SetStatus($"Failed to load '{requestedSelection?.DisplayName ?? "the selected operation"}'. See the application log for details.");
    }

    /// <summary>
    /// Applies the selected target to the live parameter state, refreshes the compatible operation list, restores any
    /// persisted target-specific state, and then queues persistence for the updated selection.
    /// </summary>
    private void ApplySelectedTargetChange(TargetListItemViewModel? previousTarget, TargetListItemViewModel? selectedTarget)
    {
        IOperationTarget? previousOperationTarget = previousTarget?.Target;
        TargetTypeId? previousTargetTypeId = previousOperationTarget == null ? null : _targets.GetTargetTypeId(previousOperationTarget);
        TargetTypeId? selectedTargetTypeId = selectedTarget?.Target == null ? null : _targets.GetTargetTypeId(selectedTarget.Target);
        if (!IsSelectionTransitionActive(SelectionTransitionState.HydratingSessionSelection | SelectionTransitionState.RestoringSession | SelectionTransitionState.ApplyingTargetState) && previousOperationTarget != null)
        {
            QueueTargetOptionValuePersistence(previousOperationTarget);
            RememberOperationForTargetType(previousOperationTarget, _selectedOperationId);
        }

        if (!IsSelectionTransitionActive(SelectionTransitionState.HydratingSessionSelection))
        {
            // Keep target-change side effects suppressed from the moment the live parameter target flips to the new
            // target until the compatible operation list has been recomputed. Otherwise the parameter target change can
            // trigger a session save that records the old operation under the new target type before restore runs.
            using (BeginSelectionTransition(SelectionTransitionState.ApplyingTargetState))
            {
                _parameterSession.Target = selectedTarget?.Target as IOperationTarget;

                // Only carry the current selection forward when the target type stays the same. When the target type
                // changes, prefer that type's remembered operation instead of temporarily applying the old target's
                // operation to the new target.
                OperationId? currentSelectionCandidate = previousTargetTypeId == selectedTargetTypeId ? _selectedOperationId : null;
                RefreshOperationSelection(currentSelectionCandidate);
            }

            RestoreSelectedTargetState();
            RaiseDerivedStateChanged();
            RefreshVisibleExecutionPlan();
        }
        else
        {
            _parameterSession.Target = selectedTarget?.Target as IOperationTarget;
        }

        SaveSessionState();
    }

    /// <summary>
    /// Returns the last remembered operation identifier for the currently selected target type when one exists.
    /// </summary>
    private OperationId? GetRememberedOperationIdForSelectedTargetType()
    {
        TargetTypeId? selectedTargetTypeId = GetSelectedTargetTypeId();
        if (selectedTargetTypeId == null)
        {
            return null;
        }

        if (!_sessionSnapshot.TypedSelectedOperationIdsByTargetType.TryGetValue(selectedTargetTypeId.Value, out OperationId? rememberedOperationId))
        {
            return null;
        }

        return rememberedOperationId;
    }

    /// <summary>
    /// Recomputes the currently visible execution plan and publishes it to the runtime workspace so target, operation,
    /// option, and restore flows all refresh the preview through the same path.
    /// </summary>
    private void RefreshVisibleExecutionPlan()
    {
        /* Trace the shell-level preview refresh separately from the application-service/runtime plan build so the
           telemetry tree can show whether option-edit sluggishness is in UI orchestration or plan construction. */
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("RefreshVisibleExecutionPlan")
            .SetTag("operation.id", _selectedOperationId?.Value ?? string.Empty)
            .SetTag("operation.name", _currentOperation?.OperationName ?? string.Empty)
            .SetTag("target.type", SelectedTarget?.Target?.GetType().Name ?? string.Empty)
            .SetTag("target.present", SelectedTarget?.Target != null);

        RuntimeExecutionPlan? plan = VisibleExecutionPlan;
        activity.SetTag("plan.has_result", plan != null)
            .SetTag("plan.task.count", plan?.Tasks.Count ?? 0);
        ExecutionWorkspace.UpdatePlanPreview(plan);
    }

    /// <summary>
    /// Returns the currently compatible operation descriptor for the provided stable identifier.
    /// </summary>
    private OperationDescriptor? ResolveAvailableOperationById(OperationId? operationId)
    {
        return ResolveOperationById(AvailableOperations, operationId);
    }

    /// <summary>
    /// Returns the operation descriptor with the provided identifier from the supplied compatible operation list.
    /// </summary>
    private static OperationDescriptor? ResolveOperationById(IEnumerable<OperationDescriptor> operations, OperationId? operationId)
    {
        if (operations == null)
        {
            throw new ArgumentNullException(nameof(operations));
        }

        if (operationId == null)
        {
            return null;
        }

        return operations.FirstOrDefault(descriptor => descriptor.Id == operationId.Value);
    }

    /// <summary>
    /// Returns the descriptor id of the currently selected target type so operation memory can be shared across targets
    /// of the same kind.
    /// </summary>
    private TargetTypeId? GetSelectedTargetTypeId()
    {
        return SelectedTarget?.Target == null ? null : _targets.GetTargetTypeId(SelectedTarget.Target);
    }

    /// <summary>
    /// Returns whether any of the provided transition states are currently suppressing selection side effects.
    /// </summary>
    private bool IsSelectionTransitionActive(SelectionTransitionState transitionState)
    {
        return (_selectionTransitionState & transitionState) != SelectionTransitionState.None;
    }

    /// <summary>
    /// Marks one selection transition state as active for the lifetime of the returned scope so nested restore flows
    /// can suppress saves and refreshes without juggling multiple boolean fields.
    /// </summary>
    private IDisposable BeginSelectionTransition(SelectionTransitionState transitionState)
    {
        _selectionTransitionState |= transitionState;
        return new SelectionTransitionScope(this, transitionState);
    }

    /// <summary>
    /// Clears one transition flag when a scoped target or session update finishes.
    /// </summary>
    private void EndSelectionTransition(SelectionTransitionState transitionState)
    {
        _selectionTransitionState &= ~transitionState;
    }

    /// <summary>
    /// Tracks one active transition flag and clears it automatically when the surrounding update scope exits.
    /// </summary>
    private sealed class SelectionTransitionScope : IDisposable
    {
        private readonly MainWindowViewModel _owner;
        private readonly SelectionTransitionState _transitionState;
        private bool _disposed;

        /// <summary>
        /// Creates a scope that keeps one transition flag active until disposal.
        /// </summary>
        public SelectionTransitionScope(MainWindowViewModel owner, SelectionTransitionState transitionState)
        {
            _owner = owner;
            _transitionState = transitionState;
        }

        /// <summary>
        /// Clears the transition flag once the guarded update finishes.
        /// </summary>
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _owner.EndSelectionTransition(_transitionState);
        }
    }

    /// <summary>
    /// Rebuilds the editable option-set list for the currently selected operation and target.
    /// </summary>
    private void RefreshEnabledOptionSets()
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("RefreshEnabledOptionSets");
        var enabledOptionTypes = _operationSession.GetEnabledOptionSetTypes(_currentOperation, SelectedTarget?.Target as IOperationTarget).ToList();
        List<OperationOptions> existingOptionSets = _parameterSession.OptionSets.ToList();
        int addedOptionSetCount = 0;
        int removedOptionSetCount = 0;

        foreach (Type optionSetType in enabledOptionTypes)
        {
            bool alreadyPresent = _parameterSession.OptionSets.Any(options => options.GetType() == optionSetType);
            _parameterSession.EnsureOptionSet(optionSetType);
            if (!alreadyPresent)
            {
                addedOptionSetCount++;
            }
        }

        foreach (OperationOptions options in existingOptionSets)
        {
            if (!enabledOptionTypes.Contains(options.GetType()))
            {
                if (_parameterSession.RemoveOptionSet(options.GetType()))
                {
                    removedOptionSetCount++;
                }
            }
        }

        activity.SetTag("operation.id", _selectedOperationId?.Value ?? string.Empty)
            .SetTag("target.type", SelectedTarget?.Target?.GetType().Name ?? string.Empty)
            .SetTag("existing_option_set.count", existingOptionSets.Count)
            .SetTag("enabled_option_type.count", enabledOptionTypes.Count)
            .SetTag("added_option_set.count", addedOptionSetCount)
            .SetTag("removed_option_set.count", removedOptionSetCount)
            .SetTag("final_option_set.count", _parameterSession.OptionSets.Count);
        RebuildOptionCards();
    }

    /// <summary>
    /// Rebuilds the option-card view models from the current live option instances without recomputing which option
    /// sets are enabled.
    /// </summary>
    private void RebuildOptionCards()
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("RebuildOptionCards")
            .SetTag("count", _parameterSession.OptionSets.Count);
        EnabledOptionSets.Clear();

        foreach (OperationOptions options in _parameterSession.OptionSets)
        {
            EnabledOptionSets.Add(new OptionSetViewModel(options, _optionEditors.GetEditorTarget(options)));
        }

        activity.SetTag("option_card.count", EnabledOptionSets.Count);
    }

    /// <summary>
    /// Reapplies the selected target's layered settings onto the live target and option editors after an operation
    /// change or target restore re-creates option instances.
    /// </summary>
    private void ApplyPersistedSettingsForSelectedTarget()
    {
        if (SelectedTarget?.Target == null)
        {
            return;
        }

        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ApplyPersistedSettings");

        TargetTypeId? targetTypeId = _targets.GetTargetTypeId(SelectedTarget.Target);
        if (targetTypeId == null)
        {
            return;
        }

        activity.SetTag("target.type", targetTypeId.Value.Value)
            .SetTag("count", _parameterSession.OptionSets.Count);
        _operationSession.ApplyOptionValues(_parameterSession.OptionSets, SelectedTarget.Target);

        // Recreate property-grid card targets after applying restored values so adapter-backed editors reflect the
        // rehydrated state instead of the pre-apply values captured when the cards were first created.
        RebuildOptionCards();
    }

    /// <summary>
    /// Raises change notifications for all derived state displayed by the shell.
    /// </summary>
    private void RaiseDerivedStateChanged()
    {
        RaisePropertyChanged(nameof(CanCopyCommand));
        RaisePropertyChanged(nameof(CanExecute));
        RaisePropertyChanged(nameof(ExecuteButtonText));
        RaisePropertyChanged(nameof(ExecuteDisabledReason));
        RaisePropertyChanged(nameof(IsOperationPickerEnabled));
        RaisePropertyChanged(nameof(OperationPickerPlaceholderText));
        RaisePropertyChanged(nameof(PrimaryCommandText));
        RaisePropertyChanged(nameof(ShowExecuteDisabledReason));
        RaisePropertyChanged(nameof(VisibleCommand));
        RaisePropertyChanged(nameof(VisibleExecutionPlan));
    }

    /// <summary>
    /// Logs background session-save failures into the shared application log.
    /// </summary>
    private static void HandleSessionSaveException(Exception exception)
    {
        ApplicationLogService.LogError(exception, "Failed to save shell session state.");
    }

    /// <summary>
    /// Logs background target-settings save failures into the shared application log.
    /// </summary>
    private static void HandleTargetSettingsSaveException(Exception exception)
    {
        ApplicationLogService.LogError(exception, "Failed to save target-scoped settings.");
    }
}
