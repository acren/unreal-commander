using System;
using System.Collections.ObjectModel;
using System.Linq;
using LocalAutomation.Application;
using LocalAutomation.Extensions.Abstractions;
using LocalAutomation.Runtime;
using Microsoft.Extensions.Logging;

namespace LocalAutomation.Avalonia.ViewModels;

/// <summary>
/// Owns the target list, the selected target, target-scoped actions, and target management interactions.
/// </summary>
public sealed class TargetPanelViewModel : ViewModelBase
{
    private readonly TargetDiscoveryService _targets;
    private readonly ContextActionService _contextActions;
    private readonly Action<TargetListItemViewModel?, TargetListItemViewModel?> _handleSelectedTargetChanged;
    private readonly Action _handleTargetsChanged;
    private readonly Action<string> _setStatus;
    private string _newTargetPath = string.Empty;
    private TargetListItemViewModel? _selectedTarget;

    /// <summary>
    /// Creates the target panel view model around target services and shell callbacks.
    /// </summary>
    public TargetPanelViewModel(
        TargetDiscoveryService targets,
        ContextActionService contextActions,
        Action<string> setStatus,
        Action<TargetListItemViewModel?, TargetListItemViewModel?> handleSelectedTargetChanged,
        Action handleTargetsChanged)
    {
        _targets = targets ?? throw new ArgumentNullException(nameof(targets));
        _contextActions = contextActions ?? throw new ArgumentNullException(nameof(contextActions));
        _setStatus = setStatus ?? throw new ArgumentNullException(nameof(setStatus));
        _handleSelectedTargetChanged = handleSelectedTargetChanged ?? throw new ArgumentNullException(nameof(handleSelectedTargetChanged));
        _handleTargetsChanged = handleTargetsChanged ?? throw new ArgumentNullException(nameof(handleTargetsChanged));
    }

    /// <summary>
    /// Gets the real targets shown by the shell.
    /// </summary>
    public ObservableCollection<TargetListItemViewModel> Targets { get; } = new();

    /// <summary>
    /// Gets the target actions currently available for the selected target.
    /// </summary>
    public ObservableCollection<TargetContextActionViewModel> TargetActions { get; } = new();

    /// <summary>
    /// Gets or sets the path text entered into the add-target flow.
    /// </summary>
    public string NewTargetPath
    {
        get => _newTargetPath;
        set
        {
            SetProperty(ref _newTargetPath, value);
        }
    }

    /// <summary>
    /// Gets or sets the currently selected target row.
    /// </summary>
    public TargetListItemViewModel? SelectedTarget
    {
        get => _selectedTarget;
        set
        {
            TargetListItemViewModel? previousTarget = _selectedTarget;
            if (!SetProperty(ref _selectedTarget, value))
            {
                return;
            }

            RefreshTargetActions();
            _handleSelectedTargetChanged(previousTarget, value);
        }
    }

    /// <summary>
    /// Creates a target from the current path input and adds it to the in-memory session.
    /// </summary>
    public bool TryAddTargetFromInput(out string? errorMessage)
    {
        errorMessage = null;
        string source = NewTargetPath.Trim();
        if (string.IsNullOrWhiteSpace(source))
        {
            errorMessage = "Enter a target path first.";
            return false;
        }

        try
        {
            IOperationTarget createdTarget = _targets.CreateTarget(source);
            if (!_targets.IsTarget(createdTarget))
            {
                errorMessage = $"Created target '{createdTarget.GetType().Name}' is not recognized by the registered target catalog.";
                return false;
            }

            TargetListItemViewModel? existingTarget = Targets.FirstOrDefault(item =>
                string.Equals(item.TargetPath, _targets.GetTargetPath(createdTarget), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.TypeName, _targets.GetTypeName(createdTarget), StringComparison.Ordinal));

            if (existingTarget != null)
            {
                SelectedTarget = existingTarget;
                _setStatus($"Selected existing {existingTarget.TypeName.ToLowerInvariant()} target '{existingTarget.DisplayName}'.");
                _handleTargetsChanged();
                return true;
            }

            TargetListItemViewModel targetItem = new(_targets, createdTarget);
            AddTargetItem(targetItem);
            SelectedTarget = targetItem;
            NewTargetPath = string.Empty;
            _setStatus($"Added {_targets.GetTypeName(createdTarget).ToLowerInvariant()} target '{_targets.GetDisplayName(createdTarget)}'.");
            _handleTargetsChanged();
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Removes a target row. The selection moves to a neighbor only when the removed target was selected.
    /// </summary>
    public void RemoveTarget(TargetListItemViewModel targetItem)
    {
        if (targetItem == null)
        {
            throw new ArgumentNullException(nameof(targetItem));
        }

        int removedIndex = Targets.IndexOf(targetItem);
        if (removedIndex < 0)
        {
            throw new InvalidOperationException($"Target '{targetItem.DisplayName}' is not in the target list.");
        }

        Targets.RemoveAt(removedIndex);
        if (ReferenceEquals(SelectedTarget, targetItem))
        {
            SelectedTarget = Targets.Count == 0 ? null : Targets[Math.Clamp(removedIndex, 0, Targets.Count - 1)];
        }

        _setStatus(Targets.Count == 0
            ? $"Removed target '{targetItem.DisplayName}'. Add another target path to continue."
            : $"Removed target '{targetItem.DisplayName}'.");
        _handleTargetsChanged();
    }

    /// <summary>
    /// Executes one of the currently available target actions.
    /// </summary>
    public void ExecuteTargetAction(TargetContextActionViewModel? action)
    {
        action?.Execute();
    }

    /// <summary>
    /// Reports a target-panel-specific status message through the shared shell logger.
    /// </summary>
    public void SetStatus(string message)
    {
        _setStatus(message);
    }

    /// <summary>
    /// Adds a restored or newly created target row to the target list.
    /// </summary>
    public void AddTargetItem(TargetListItemViewModel targetItem)
    {
        Targets.Add(targetItem);
    }

    /// <summary>
    /// Rebuilds the target actions available for the selected target from the shared extension catalog.
    /// </summary>
    private void RefreshTargetActions()
    {
        TargetActions.Clear();

        if (SelectedTarget?.Target == null)
        {
            return;
        }

        foreach (ContextActionDescriptor descriptor in _contextActions.GetActionsForTarget(SelectedTarget.Target))
        {
            object target = SelectedTarget.Target;
            TargetActions.Add(new TargetContextActionViewModel(descriptor, () => ExecuteTargetAction(descriptor, target)));
        }
    }

    /// <summary>
    /// Executes a selected target action and reports the result through the shared status text and application log.
    /// </summary>
    private void ExecuteTargetAction(ContextActionDescriptor descriptor, object target)
    {
        try
        {
            descriptor.Execute(target);
            _setStatus($"Executed '{descriptor.DisplayName}' for '{SelectedTarget?.DisplayName}'.");
        }
        catch (Exception ex)
        {
            ApplicationLogService.LogError(ex, "Target action '{ActionName}' failed.", descriptor.DisplayName);
            _setStatus($"Failed to run '{descriptor.DisplayName}': {ex.Message}");
        }
    }
}
