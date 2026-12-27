using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LocalAutomation.Core;
using Microsoft.Extensions.Logging;

#nullable enable

namespace LocalAutomation.Runtime;

/// <summary>
/// Provides the generic runtime behavior for discovering, validating, previewing, and executing operations.
/// </summary>
public abstract class Operation
{
    // A single behavior may supply the operation's default execution mechanism without exposing it to runtime.
    private IOperationExecutionBehavior? _executionBehavior;

    /// <summary>
    /// Gets the user-facing operation name.
    /// </summary>
    public string OperationName => GetOperationName();

    /// <summary>
    /// Registers the operation's single default execution behavior during construction.
    /// </summary>
    protected void UseExecutionBehavior(IOperationExecutionBehavior executionBehavior)
    {
        if (_executionBehavior != null)
        {
            throw new InvalidOperationException($"Operation '{OperationName}' already has an execution behavior.");
        }

        _executionBehavior = executionBehavior ?? throw new ArgumentNullException(nameof(executionBehavior));
    }

    /// <summary>
    /// Creates a runtime operation instance for the provided type.
    /// </summary>
    public static Operation CreateOperation(Type operationType)
    {
        ArgumentNullException.ThrowIfNull(operationType);
        return (Operation)Activator.CreateInstance(operationType)!;
    }

    /// <summary>
    /// Creates parameter state for this operation, optionally cloning shared state from an existing parameter set.
    /// </summary>
    public virtual OperationParameters CreateParameters(OperationParameters? existing = null)
    {
        OperationParameters parameters = CreateOperationParameters();
        if (existing != null)
        {
            parameters.Target = existing.Target;
            parameters.OutputPathOverride = existing.OutputPathOverride;

            /* Clone from a stable snapshot because some option setters update sibling option state or target-derived
               values as they are copied, which can mutate the live binding list during enumeration. Parameters act as a
               bag of values, so child operations inherit the full option state and enforce declarations through the
               operation-owned accessor instead of parameter-owned whitelists. */
            foreach (OperationOptions options in existing.OptionsInstances.ToList())
            {
                if (parameters.GetOptionsInstance(options.GetType()) == null)
                {
                    parameters.SetOptions(options.Clone());
                }
            }
        }

        return parameters;
    }

    /// <summary>
    /// Returns generic execution previews for the provided parameter state.
    /// </summary>
    public IReadOnlyList<string> GetPreviewTexts(OperationParameters operationParameters)
    {
        if (!RequirementsSatisfied(operationParameters) || _executionBehavior == null)
        {
            return Array.Empty<string>();
        }

        return _executionBehavior.GetPreviewTexts(ValidateParameters(operationParameters));
    }

    /// <summary>
    /// Returns the temporary directory used by the provided execution task, isolating live session-backed runs from one
    /// another.
    /// </summary>
    public string GetOperationTempPath(ExecutionTaskContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Path.Combine(context.SessionTempRootPath, ExecutionPathConventions.MakeCompactSegment(OperationName));
    }

    /// <summary>
    /// Returns the default output path for the provided operation parameters.
    /// </summary>
    public string GetOutputPath(OperationParameters operationParameters)
    {
        if (operationParameters.OutputPathOverride != null)
        {
            return operationParameters.OutputPathOverride;
        }

        return Path.Combine(operationParameters.Target!.OutputDirectory, OperationName.Replace(" ", string.Empty));
    }

    /// <summary>
    /// Returns the default output path for the provided validated operation parameters.
    /// </summary>
    public string GetOutputPath(ValidatedOperationParameters operationParameters)
    {
        if (operationParameters.OutputPathOverride != null)
        {
            return operationParameters.OutputPathOverride;
        }

        return Path.Combine(operationParameters.Target.OutputDirectory, OperationName.Replace(" ", string.Empty));
    }

    /// <summary>
    /// Returns the option-set types required for the provided target using explicit metadata rather than command or
    /// validation side effects.
    /// </summary>
    public virtual IReadOnlyCollection<Type> GetRequiredOptionSetTypes(IOperationTarget target)
    {
        if (target == null || !SupportsTarget(target))
        {
            return Array.Empty<Type>();
        }

        IEnumerable<Type> behaviorOptionSetTypes = _executionBehavior?.GetRequiredOptionSetTypes(target)
            ?? Enumerable.Empty<Type>();
        return GetDeclaredOptionSetTypes(target)
            .Concat(behaviorOptionSetTypes)
            .Where(type => type != null)
            .Distinct()
            .ToArray();
    }

    /// <summary>
    /// Declares the option-set types this operation exposes for the provided target.
    /// </summary>
    protected virtual IEnumerable<Type> GetDeclaredOptionSetTypes(IOperationTarget target)
    {
        return Array.Empty<Type>();
    }

    /// <summary>
    /// Declares operation-level execution locks. The runtime execution lifecycle determines whether they act as active
    /// exclusive locks or as reservation behavior while inserted child-operation work runs.
    /// </summary>
    protected virtual IEnumerable<ExecutionLock> GetExecutionLocks(ValidatedOperationParameters operationParameters)
    {
        return Array.Empty<ExecutionLock>();
    }

    internal IReadOnlyList<ExecutionLock> GetDeclaredExecutionLocks(ValidatedOperationParameters operationParameters)
    {
        return GetExecutionLocks(operationParameters)
            .Where(executionLock => executionLock != null)
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// Executes one nested child operation by attaching the same descendant subtree shape that static expansion would
    /// produce beneath the current task, then waiting for that attached subtree to finish.
    /// </summary>
    protected async Task<OperationResult> RunChildOperationAsync(Operation childOperation, OperationParameters operationParameters, ExecutionTaskContext context, bool required = false, string? failureMessage = null, bool hideChildOperationRootInGraph = false)
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("Operation.RunChildOperationAsync")
            .SetTag("parent.operation", OperationName)
            .SetTag("child.operation", childOperation.OperationName)
            .SetTag("required", required)
            .SetTag("target.type", operationParameters.Target?.GetType().Name ?? string.Empty)
            .SetTag("child.root.hidden", hideChildOperationRootInGraph);

        OperationResult result = await context.RunChildOperationAsync(childOperation, operationParameters, hideChildOperationRootInGraph).ConfigureAwait(false);
        activity.SetTag("result.outcome", result.Outcome.ToString())
            .SetTag("result.success", result.Success);
        context.Logger.LogDebug(
            "Task '{TaskTitle}' received child operation '{ChildOperation}' result '{Outcome}' (required={Required}).",
            context.Title,
            childOperation.OperationName,
            result.Outcome,
            required);
        if (!required || result.Success)
        {
            return result;
        }

        if (result.Outcome == ExecutionTaskOutcome.Cancelled)
        {
            activity.SetTag("result.transition", "ThrowCancelled");
            throw new OperationCanceledException(context.CancellationToken);
        }

        if (result.Outcome == ExecutionTaskOutcome.Interrupted)
        {
            /* Interrupted child operations currently propagate as a normal result instead of an exception. Log that branch
               explicitly so task-body methods that only await the child run still leave a trace in the launch log. */
            context.Logger.LogWarning(
                "Task '{TaskTitle}' is returning interrupted child result from '{ChildOperation}' without throwing.",
                context.Title,
                childOperation.OperationName);
            activity.SetTag("result.transition", "ReturnInterrupted");
            return result;
        }

        string childOutcomeMessage = $"Child operation '{childOperation.OperationName}' returned '{result.Outcome}'.";
        string effectiveFailureMessage = string.IsNullOrWhiteSpace(failureMessage)
            ? childOutcomeMessage
            : $"{failureMessage}{Environment.NewLine}Cause: {childOutcomeMessage}";

        /* Required child operations should keep the caller's framing while still preserving the concrete child outcome
           that explains why the nested operation returned a non-success result. */
        activity.SetTag("result.transition", "ThrowFailure")
            .SetTag("failure.message", effectiveFailureMessage)
            .SetTag("child.outcome.message", childOutcomeMessage);
        throw new Exception(effectiveFailureMessage);
    }

    /// <summary>
    /// Executes one nested child operation by type when the caller does not need to reuse a specific instance.
    /// </summary>
    protected Task<OperationResult> RunChildOperationAsync<TOperation>(OperationParameters operationParameters, ExecutionTaskContext context, bool required = false, string? failureMessage = null, bool hideChildOperationRootInGraph = false)
        where TOperation : Operation, new()
    {
        return RunChildOperationAsync(new TOperation(), operationParameters, context, required, failureMessage, hideChildOperationRootInGraph);
    }

    /// <summary>
    /// Validates the current parameter state and returns an error message when the operation cannot run.
    /// </summary>
    public virtual string? CheckRequirementsSatisfied(OperationParameters operationParameters)
    {
        if (operationParameters.Target == null)
        {
            return "Target not specified";
        }

        if (!SupportsTarget(operationParameters.Target))
        {
            return $"Target {operationParameters.Target.Name} of type {operationParameters.Target.GetType()} is not supported";
        }

        if (!operationParameters.Target.IsValid)
        {
            return $"Target {operationParameters.Target.Name} of type {operationParameters.Target.GetType()} is not valid";
        }

        return CheckRequirementsSatisfied(ValidateParameters(operationParameters));
    }

    /// <summary>
    /// Validates operation-specific option usage after the shared target checks have passed.
    /// </summary>
    protected virtual string? CheckRequirementsSatisfied(ValidatedOperationParameters operationParameters)
    {
        return null;
    }

    /// <summary>
    /// Returns whether the current parameter state is valid.
    /// </summary>
    public bool RequirementsSatisfied(OperationParameters operationParameters)
    {
        return CheckRequirementsSatisfied(operationParameters) == null;
    }

    /// <summary>
    /// Returns whether the operation supports the provided target instance.
    /// </summary>
    public abstract bool SupportsTarget(IOperationTarget target);

    /// <summary>
    /// Creates a parameter object suitable for option discovery for this operation runtime.
    /// </summary>
    protected virtual OperationParameters CreateOperationParameters()
    {
        return new OperationParameters();
    }

    /// <summary>
    /// Gives the framework one internal entrypoint for plan authoring while keeping the override surface purely
    /// protected for derived operations. This avoids leaking framework invocation visibility into external subclasses.
    /// </summary>
    internal void AuthorExecutionPlan(ValidatedOperationParameters operationParameters, ExecutionTaskBuilder root)
    {
        DescribeExecutionPlan(operationParameters, root);
    }

    /// <summary>
    /// Lets derived operations describe child tasks beneath the framework-owned root task.
    /// </summary>
    protected virtual void DescribeExecutionPlan(ValidatedOperationParameters operationParameters, ExecutionTaskBuilder root)
    {
        if (_executionBehavior == null)
        {
            throw new NotSupportedException($"Operation '{OperationName}' must override {nameof(DescribeExecutionPlan)} or register an execution behavior.");
        }

        _executionBehavior.DescribeExecutionPlan(operationParameters, root);
    }

    /// <summary>
    /// Creates the operation-scoped validated view over one raw parameter bag.
    /// </summary>
    protected internal ValidatedOperationParameters ValidateParameters(OperationParameters operationParameters)
    {
        return new ValidatedOperationParameters(this, operationParameters);
    }

    /// <summary>
    /// Returns the user-facing operation name.
    /// </summary>
    protected virtual string GetOperationName()
    {
        return TypeNameFormatter.SplitWordsByUppercase(GetType().Name);
    }
}

/// <summary>
/// Restricts an operation to a specific target type while reusing the shared runtime behavior.
/// </summary>
public abstract class Operation<T> : Operation where T : IOperationTarget
{
    /// <summary>
    /// Creates a typed runtime operation instance for the provided type.
    /// </summary>
    public new static Operation<T> CreateOperation(Type operationType)
    {
        return (Operation<T>)Activator.CreateInstance(operationType)!;
    }

    /// <summary>
    /// Returns whether the provided target matches the required target type.
    /// </summary>
    public override bool SupportsTarget(IOperationTarget target)
    {
        return target is T;
    }

    /// <summary>
    /// Returns the current target cast to the required target type.
    /// </summary>
    public T? GetTarget(OperationParameters operationParameters)
    {
        return (T?)operationParameters.Target;
    }

    /// <summary>
    /// Returns the current target cast to the required target type from the validated parameter view.
    /// </summary>
    public T GetTarget(ValidatedOperationParameters operationParameters)
    {
        return operationParameters.GetTarget<T>();
    }

    /// <summary>
    /// Returns the current target or throws when execution reaches a path that depends on prior validation.
    /// </summary>
    protected T GetRequiredTarget(ValidatedOperationParameters operationParameters)
    {
        return GetTarget(operationParameters);
    }
}
