using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace LocalAutomation.Runtime;

/// <summary>
/// Shares presentation-oriented builder configuration for authored graph nodes so graph-facing settings stay consistent.
/// </summary>
public abstract class ExecutionNodeBuilderBase<TBuilder>
    where TBuilder : ExecutionNodeBuilderBase<TBuilder>
{
    /// <summary>
    /// Overrides the node description without forcing long text into the creation call.
    /// </summary>
    public TBuilder Describe(string? description)
    {
        SetDescription(description);
        return (TBuilder)this;
    }

    /// <summary>
    /// Marks whether this node should be collapsed out of the graph projection until hidden tasks are revealed.
    /// </summary>
    public TBuilder HideInGraph(bool hidden = true)
    {
        SetHiddenInGraph(hidden);
        return (TBuilder)this;
    }

    /// <summary>
    /// Marks this node as one of several comparable branches, so a task table can show marked siblings side by side as
    /// columns. Tables use the first group of two or more marked siblings and show every other task as a row.
    /// </summary>
    public TBuilder ShowAsColumn()
    {
        SetShownAsColumn();
        return (TBuilder)this;
    }

    protected abstract void SetDescription(string? description);

    protected abstract void SetHiddenInGraph(bool hidden);

    protected abstract void SetShownAsColumn();
}

/// <summary>
/// Provides the fluent authoring surface for one declared task inside an execution plan.
/// </summary>
public sealed class ExecutionTaskBuilder : ExecutionNodeBuilderBase<ExecutionTaskBuilder>
{
    private readonly ExecutionPlanBuilder _owner;
    private readonly ExecutionTask _task;
    private readonly ExecutionTaskId? _parentId;
    private readonly IList<ExecutionTaskId>? _lastTaskIds;

    internal ExecutionTaskBuilder(ExecutionPlanBuilder owner, ExecutionTask task, ExecutionTaskId? parentId, IList<ExecutionTaskId>? lastTaskIds = null)
    {
        _owner = owner;
        _task = task;
        _parentId = parentId;
        _lastTaskIds = lastTaskIds;
        Id = _task.Id;
    }

    /// <summary>
    /// Gets the task id for the declared task.
    /// </summary>
    public ExecutionTaskId Id { get; }

    protected override void SetDescription(string? description)
    {
        _owner.SetDescription(_task, description);
    }

    protected override void SetHiddenInGraph(bool hidden)
    {
        _owner.SetGraphVisibility(_task, hidden);
    }

    protected override void SetShownAsColumn()
    {
        _owner.SetShownAsColumn(_task);
    }

    /// <summary>
    /// Declares that this task depends on the provided earlier task.
    /// </summary>
    public ExecutionTaskBuilder After(ExecutionTaskId dependencyId)
    {
        _owner.AddTaskDependency(_task, dependencyId);
        return this;
    }

    /// <summary>
    /// Declares that this task depends on each provided earlier task.
    /// </summary>
    public ExecutionTaskBuilder After(params ExecutionTaskId[] dependencyIds)
    {
        foreach (ExecutionTaskId dependencyId in dependencyIds)
        {
            _owner.AddTaskDependency(_task, dependencyId);
        }

        return this;
    }

    /// <summary>
    /// Marks whether this task participates in the current plan build. When applied to a parent scope, the same
    /// condition also governs every authored descendant beneath that task.
    /// </summary>
    public ExecutionTaskBuilder When(bool enabled, string? disabledReason = null)
    {
        _owner.SetCondition(_task, enabled, disabledReason);
        return this;
    }

    /// <summary>
    /// Declares the execution locks for this task. The runtime execution lifecycle determines whether they act as active
    /// exclusive locks or as subtree reservation behavior while descendant work is open.
    /// </summary>
    public ExecutionTaskBuilder WithExecutionLocks(params ExecutionLock[] executionLocks)
    {
        _task.SetExecutionLocks(executionLocks ?? Array.Empty<ExecutionLock>());
        return this;
    }

    /// <summary>
    /// Declares execution locks that must be calculated from live runtime data before this task starts or opens descendant
    /// work under reservation behavior.
    /// </summary>
    public ExecutionTaskBuilder WithExecutionLocks(Func<IOperationParameterContext, IEnumerable<ExecutionLock>> resolveExecutionLocks)
    {
        _task.SetExecutionLocks(resolveExecutionLocks ?? throw new ArgumentNullException(nameof(resolveExecutionLocks)));
        return this;
    }

    /// <summary>
    /// Declares the retry policy that wraps this task body when transient failures are safe to rerun.
    /// </summary>
    public ExecutionTaskBuilder WithRetry(ExecutionRetryPolicy policy)
    {
        _task.SetRetryPolicy(policy ?? throw new ArgumentNullException(nameof(policy)));
        return this;
    }

    /// <summary>
    /// Attaches the async execution body for this task.
    /// </summary>
    public ExecutionTaskBuilder Run(Func<ExecutionTaskContext, Task> executeAsync)
    {
        return Run(executeAsync, out _);
    }

    /// <summary>
    /// Attaches the async execution body for this task and exposes the generated executable body task id.
    /// </summary>
    public ExecutionTaskBuilder Run(Func<ExecutionTaskContext, Task> executeAsync, out ExecutionTaskId executionTaskId)
    {
        if (executeAsync == null)
        {
            throw new ArgumentNullException(nameof(executeAsync));
        }

        executionTaskId = _owner.AttachBody(_task, async context =>
        {
            await executeAsync(context);
            return OperationResult.Succeeded();
        });
        return this;
    }

    /// <summary>
    /// Attaches the async execution body for this task when the body needs to return an explicit operation result.
    /// </summary>
    public ExecutionTaskBuilder Run(Func<ExecutionTaskContext, Task<OperationResult>> executeAsync)
    {
        return Run(executeAsync, out _);
    }

    /// <summary>
    /// Attaches the async execution body for this task when the body needs to return an explicit operation result and
    /// exposes the generated executable body task id.
    /// </summary>
    public ExecutionTaskBuilder Run(Func<ExecutionTaskContext, Task<OperationResult>> executeAsync, out ExecutionTaskId executionTaskId)
    {
        executionTaskId = _owner.AttachBody(_task, executeAsync);
        return this;
    }

    /// <summary>
    /// Attaches the async execution body for this task when no execution context is needed.
    /// </summary>
    public ExecutionTaskBuilder Run(Func<Task> executeAsync)
    {
        return Run(executeAsync, out _);
    }

    /// <summary>
    /// Attaches the async execution body for this task when no execution context is needed and exposes the generated
    /// executable body task id.
    /// </summary>
    public ExecutionTaskBuilder Run(Func<Task> executeAsync, out ExecutionTaskId executionTaskId)
    {
        if (executeAsync == null)
        {
            throw new ArgumentNullException(nameof(executeAsync));
        }

        executionTaskId = _owner.AttachBody(_task, async _ =>
        {
            await executeAsync();
            return OperationResult.Succeeded();
        });
        return this;
    }

    /// <summary>
    /// Declares one direct child task beneath the current task and immediately advances the parent's authored child
    /// frontier to the new child task.
    /// </summary>
    public ExecutionTaskBuilder Child(string title, string? description = null)
    {
        return _owner.DeclareSequentialRelativeTask(Id, title, description);
    }

    /// <summary>
    /// Declares one sequential sibling task under the same parent by depending on this visible authored task directly.
    /// </summary>
    public ExecutionTaskBuilder Then(string title, string? description = null)
    {
        ExecutionTaskId parentId = _parentId ?? throw new InvalidOperationException("Root tasks cannot declare sequential siblings.");
        return _owner.DeclareNextSiblingTask(_task.Id, parentId, title, description, _lastTaskIds);
    }

    /// <summary>
    /// Opens a child-task scope beneath this task so nested task hierarchies remain explicit in the builder.
    /// </summary>
    public ExecutionTaskBuilder Children(Action<ExecutionTaskScopeBuilder> build)
    {
        return Children(ExecutionChildMode.Sequenced, build);
    }

    /// <summary>
    /// Opens a child-task scope beneath this task and lets the scope own the transient sibling frontier needed to model
    /// sequential or parallel child declarations.
    /// </summary>
    public ExecutionTaskBuilder Children(ExecutionChildMode mode, Action<ExecutionTaskScopeBuilder> build)
    {
        if (build == null)
        {
            throw new ArgumentNullException(nameof(build));
        }

        _owner.BuildChildScope(_task, mode, build);
        return this;
    }
}

