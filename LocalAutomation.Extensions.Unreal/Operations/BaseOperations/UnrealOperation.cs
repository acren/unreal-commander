using System;
using System.Collections.Generic;
using System.Linq;
using LocalAutomation.Core;
using LocalAutomation.Extensions.Unreal.Operations.OperationOptionTypes;
using LocalAutomation.Runtime;
using SB.UnrealUtilities;

#nullable enable

namespace LocalAutomation.Extensions.Unreal.Operations.BaseOperations;

/// <summary>
/// Owns engine selection and validation behavior shared by every Unreal operation.
/// </summary>
public abstract class UnrealOperation : global::LocalAutomation.Runtime.Operation
{
    /// <summary>
    /// Exposes engine selection for every Unreal operation.
    /// </summary>
    protected override System.Collections.Generic.IEnumerable<System.Type> GetDeclaredOptionSetTypes(global::LocalAutomation.Runtime.IOperationTarget target)
    {
        return base.GetDeclaredOptionSetTypes(target)
            .Concat(new[]
            {
                typeof(EngineVersionOptions)
            });
    }

    /// <summary>
    /// Returns the effective Unreal engine install for the current parameter state, or null when it is not available.
    /// </summary>
    public Engine? GetTargetEngineInstall(ValidatedOperationParameters operationParameters)
    {
        EngineVersionOptions engineOptions = operationParameters.GetOptions<EngineVersionOptions>();
        if (engineOptions.EnabledEngines.Count > 0)
        {
            // A saved selection can refer to an engine that was uninstalled later.
            Engine engine = engineOptions.EnabledEngines[0];
            return engine.IsValid ? engine : null;
        }

        if (operationParameters.Target is not IEngineInstanceProvider engineInstanceProvider)
        {
            return null;
        }

        return engineInstanceProvider.EngineInstance;
    }

    /// <summary>
    /// Returns the resolved Unreal engine install or throws when command generation is attempted before validation has
    /// guaranteed one exists.
    /// </summary>
    protected Engine GetRequiredTargetEngineInstall(ValidatedOperationParameters operationParameters)
    {
        return GetTargetEngineInstall(operationParameters)
            ?? throw new InvalidOperationException("Operation requires a resolved Unreal engine install before execution.");
    }

    /// <summary>
    /// Returns the engines that need one plan branch each, oldest version first. An empty selection means the engine of
    /// the target.
    /// </summary>
    protected IReadOnlyList<Engine> GetBranchEngines(ValidatedOperationParameters operationParameters)
    {
        // The selection keeps the order in which the user picked the engines, which has no meaning in a plan.
        IReadOnlyList<Engine> enabledEngines = operationParameters.GetOptions<EngineVersionOptions>().EnabledEngines;
        return enabledEngines.Count > 0
            ? enabledEngines.OrderBy(engine => engine.Version).ToList()
            : new[] { GetRequiredTargetEngineInstall(operationParameters) };
    }

    /// <summary>
    /// Returns the validation message for the first selected engine whose installation no longer exists.
    /// </summary>
    protected string? GetMissingEngineValidationMessage(ValidatedOperationParameters operationParameters)
    {
        // Plan authoring reads engine versions from disk, so missing installations must be rejected before it runs.
        Engine? missingEngine = operationParameters.GetOptions<EngineVersionOptions>().EnabledEngines
            .FirstOrDefault(engine => !engine.IsValid);
        return missingEngine == null ? null : $"Engine {missingEngine} not found";
    }

    /// <summary>
    /// Returns whether the current engine selection fits the expected single-engine shape used by operations
    /// that can also fall back to the target-derived engine.
    /// </summary>
    protected bool HasValidSingleEngineSelection(ValidatedOperationParameters operationParameters)
    {
        return operationParameters.GetOptions<EngineVersionOptions>().EnabledEngines.Count <= 1;
    }

    /// <summary>
    /// Returns the validation message for single-engine operations when too many explicit engines are selected.
    /// </summary>
    protected string? GetSingleEngineSelectionValidationMessage(ValidatedOperationParameters operationParameters)
    {
        if (HasValidSingleEngineSelection(operationParameters))
        {
            return null;
        }

        return "Select at most one engine, or clear the selection to use the target engine";
    }

}

/// <summary>
/// Adds target-typed access to shared Unreal operation behavior.
/// </summary>
public abstract class UnrealOperation<T> : UnrealOperation where T : global::LocalAutomation.Runtime.IOperationTarget
{
    /// <summary>
    /// Returns whether the provided target matches the required target type.
    /// </summary>
    public override bool SupportsTarget(global::LocalAutomation.Runtime.IOperationTarget target)
    {
        return target is T;
    }

    /// <summary>
    /// Returns the current target cast to the required Unreal target type.
    /// </summary>
    public new T? GetTarget(OperationParameters operationParameters)
    {
        return (T?)operationParameters.Target;
    }

    /// <summary>
    /// Returns the current target cast to the required Unreal target type from the validated parameter view.
    /// </summary>
    public new T GetTarget(ValidatedOperationParameters operationParameters)
    {
        return operationParameters.GetTarget<T>();
    }

    /// <summary>
    /// Returns the current target or throws when execution reaches a path that depends on prior validation.
    /// </summary>
    protected T GetRequiredTarget(OperationParameters operationParameters)
    {
        return GetTarget(operationParameters)
            ?? throw new InvalidOperationException($"Operation {GetType().Name} requires a target of type {typeof(T).Name}.");
    }

    /// <summary>
    /// Returns the current target or throws when execution reaches a path that depends on prior validation.
    /// </summary>
    protected T GetRequiredTarget(ValidatedOperationParameters operationParameters)
    {
        return GetTarget(operationParameters);
    }

}
