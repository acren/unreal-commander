using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LocalAutomation.Core;

namespace LocalAutomation.Runtime;

/// <summary>
/// Builds a previewable execution plan by authoring directly against execution tasks and wiring sequencing dependencies
/// immediately as each child, body, or child operation is declared.
/// </summary>
public sealed class ExecutionPlanBuilder
{
    private readonly ExecutionPlanId _planId;
    private readonly string _title;
    private readonly List<ExecutionTask> _items = new();
    private readonly Dictionary<ExecutionTaskId, ParentBuildState> _parentStateByTaskId = new();
    private readonly Func<Operation, OperationParameters, ExecutionPlan?> _buildChildPlan;
    private IReadOnlyList<Type> _declaredOptionTypes = Array.Empty<Type>();
    private Operation _operation = null!;
    private Func<IOperationParameterContext, OperationParameters> _resolveOperationParameters = null!;

    /// <summary>
    /// Creates a builder for one composite execution plan.
    /// </summary>
    public ExecutionPlanBuilder(string title, ExecutionPlanId? planId = null, Func<Operation, OperationParameters, ExecutionPlan?>? buildChildPlan = null)
    {
        _title = string.IsNullOrWhiteSpace(title)
            ? throw new ArgumentException("Execution plan title is required.", nameof(title))
            : title;
        _planId = planId ?? ExecutionIdentifierFactory.CreatePlanId(title);
        _buildChildPlan = buildChildPlan ?? ExecutionPlanFactory.BuildPlan;
    }

    /// <summary>
    /// Declares one authored task container in the plan and returns its fluent builder. Exactly one root task is allowed;
    /// additional tasks must be declared beneath that root.
    /// </summary>
    public ExecutionTaskBuilder Task(string title, string? description = null, ExecutionTaskId? parentId = null)
    {
        ValidateParent(parentId);
        ExecutionTask task = CreateItem(GenerateTaskId(), title, description, parentId);
        AddTaskDefinition(task);
        return new ExecutionTaskBuilder(this, task, parentId);
    }

    /// <summary>
    /// Declares one authored task container in the plan, returns its fluent builder, and copies out the authored task id
    /// so callers can capture stable task identity without separately reading the builder property.
    /// </summary>
    public ExecutionTaskBuilder Task(string title, out ExecutionTaskId taskId, string? description = null, ExecutionTaskId? parentId = null)
    {
        ExecutionTaskBuilder builder = Task(title, description, parentId);
        taskId = builder.Id;
        return builder;
    }

    /// <summary>
    /// Root-level sibling scopes are not supported because plans still require one real root container task.
    /// </summary>
    public void Children(Action<ExecutionTaskScopeBuilder> build)
    {
        _ = build ?? throw new ArgumentNullException(nameof(build));
        throw new InvalidOperationException("Execution plans require exactly one root task. Declare the root with Task(...), then add children from that root task.");
    }

    /// <summary>
    /// Builds the authored execution plan used by both preview and runtime scheduling.
    /// </summary>
    public ExecutionPlan BuildPlan()
    {
        /* Tasks carry their own authored dependency-id lists, so the plan only needs the flat task list — no separate
           dependency edge collection. */
        List<ExecutionTask> tasks = _items.ToList();
        return new ExecutionPlan(_planId, _title, tasks);
    }

    internal void SetBuilderOperationParameters(OperationParameters operationParameters)
    {
        OperationParameters resolvedOperationParameters = operationParameters ?? throw new ArgumentNullException(nameof(operationParameters));
        _resolveOperationParameters = _ => resolvedOperationParameters;
    }

    internal void SetOperation(Operation operation)
    {
        _operation = operation ?? throw new ArgumentNullException(nameof(operation));
    }

    internal void SetDeclaredOptionTypes(IEnumerable<Type> declaredOptionTypes)
    {
        _declaredOptionTypes = (declaredOptionTypes ?? throw new ArgumentNullException(nameof(declaredOptionTypes))).ToList().AsReadOnly();
    }

    /// <summary>
    /// Expands one dependency on a previously declared task into dependencies on the current completion frontier of that
    /// task subtree so explicit After(...) calls still follow authored child and body sequencing.
    /// </summary>
    internal void AddTaskDependency(ExecutionTask task, ExecutionTaskId dependencyId)
    {
        task.AddDependency(dependencyId);
    }

    /// <summary>
    /// Updates one task's own authored condition and then recomputes effective participation for that full authored
    /// subtree so disabled parent scopes cascade through existing descendants.
    /// </summary>
    internal void SetCondition(ExecutionTask task, bool enabled, string? disabledReason)
    {
        task.SetLocalCondition(enabled, disabledReason);
        RefreshEffectiveConditionSubtree(task.Id);
    }

    /// <summary>
    /// Updates the authored description of one task.
    /// </summary>
    internal void SetDescription(ExecutionTask task, string? description)
    {
        task.SetDescription(description ?? string.Empty);
    }

    /// <summary>
    /// Updates whether one authored task is hidden in the graph projection.
    /// </summary>
    internal void SetGraphVisibility(ExecutionTask task, bool isHiddenInGraph)
    {
        task.SetHiddenInGraph(isHiddenInGraph);
    }

    /// <summary>
    /// Marks one authored task as a comparable branch for task tables.
    /// </summary>
    internal void SetShownAsColumn(ExecutionTask task)
    {
        task.SetShownAsColumn();
    }

    /// <summary>
    /// Declares one sequential child task beneath the provided parent and immediately advances that parent's completion
    /// frontier to the newly authored child.
    /// </summary>
    internal ExecutionTaskBuilder DeclareSequentialRelativeTask(ExecutionTaskId parentId, string title, string? description)
    {
        ParentBuildState parentState = GetParentState(parentId);
        ExecutionTaskBuilder childTask = CreateRelativeTask(parentId, title, description, parentState.CompletionFrontier, parentState.CompletionFrontier);
        ReplaceFrontier(parentState.CompletionFrontier, childTask.Id);
        return childTask;
    }

    /// <summary>
    /// Declares one sequential task inside an active child scope by depending on that scope's current completion frontier
    /// and then replacing the scope frontier with the newly authored child.
    /// </summary>
    internal ExecutionTaskBuilder DeclareScopedSequentialRelativeTask(ExecutionTaskId parentId, string title, string? description, IList<ExecutionTaskId> scopeFrontier)
    {
        ExecutionTaskBuilder childTask = CreateRelativeTask(parentId, title, description, scopeFrontier.ToList(), scopeFrontier);
        ReplaceFrontier(scopeFrontier, childTask.Id);
        return childTask;
    }

    /// <summary>
    /// Declares one parallel child task inside an active child scope by depending on the incoming scope frontier while
    /// leaving sibling tasks independent from each other.
    /// </summary>
    internal ExecutionTaskBuilder DeclareScopedParallelRelativeTask(ExecutionTaskId parentId, string title, string? description, IReadOnlyList<ExecutionTaskId> incomingFrontier, IList<ExecutionTaskId> scopeFrontier)
    {
        ExecutionTaskBuilder childTask = CreateRelativeTask(parentId, title, description, incomingFrontier);
        AddUnique(scopeFrontier, childTask.Id);
        return childTask;
    }

    /// <summary>
    /// Declares the next fluent sibling after the provided task by depending on that visible authored task directly.
    /// Runtime completion rollup keeps authored-task dependencies waiting until the full subtree finishes.
    /// </summary>
    internal ExecutionTaskBuilder DeclareNextSiblingTask(ExecutionTaskId previousTaskId, ExecutionTaskId parentId, string title, string? description, IList<ExecutionTaskId>? lastTaskIds)
    {
        IList<ExecutionTaskId> activeLastTaskIds = lastTaskIds ?? GetParentState(parentId).CompletionFrontier;
        ExecutionTaskBuilder siblingTask = CreateRelativeTask(parentId, title, description, new[] { previousTaskId }, activeLastTaskIds);
        ReplaceFrontier(activeLastTaskIds, siblingTask.Id);
        return siblingTask;
    }

    /// <summary>
    /// Opens one child-task scope beneath the provided parent and lets the scope own the transient frontier state needed
    /// to model sequential or parallel sibling authoring.
    /// </summary>
    internal void BuildChildScope(ExecutionTask parentTask, ExecutionChildMode mode, Action<ExecutionTaskScopeBuilder> build)
    {
        _ = parentTask ?? throw new ArgumentNullException(nameof(parentTask));
        _ = build ?? throw new ArgumentNullException(nameof(build));

        /* Static child scopes and direct Run(...) bodies are mutually exclusive on one authored task. Dynamic children
           inserted later from inside Run(...) remain valid because they do not pass through this build-time path. */
        ValidateTaskCanAcceptStaticChildren(parentTask);

        ParentBuildState parentState = GetParentState(parentTask.Id);
        ExecutionTaskScopeBuilder scopeBuilder = new(this, parentTask.Id, mode, parentState.CompletionFrontier);
        build(scopeBuilder);
        ReplaceFrontier(parentState.CompletionFrontier, scopeBuilder.CompletionFrontier);
    }

    /// <summary>
    /// Attaches one execution body directly to the authored task and advances that task's completion frontier to the
    /// authored task itself. Plain Run(...) steps therefore execute on the same visible task identity the user authored.
    /// </summary>
    internal ExecutionTaskId AttachBody(ExecutionTask task, Func<ExecutionTaskContext, Task<OperationResult>> executeAsync)
    {
        _ = task ?? throw new ArgumentNullException(nameof(task));
        Func<ExecutionTaskContext, Task<OperationResult>> resolvedExecuteAsync = executeAsync ?? throw new ArgumentNullException(nameof(executeAsync));

        /* A direct Run(...) body can own dynamic child insertion at runtime, but it cannot share the same authored task
           with a statically declared child subtree because that makes builder-time sequencing ambiguous. */
        ValidateTaskCanAttachBody(task);

        task.SetExecuteAsync(resolvedExecuteAsync);
        ParentBuildState parentState = GetParentState(task.Id);
        ReplaceFrontier(parentState.CompletionFrontier, task.Id);
        return task.Id;
    }

    /// <summary>
    /// Declares one sequential child operation inside an active child scope and advances that scope to the operation's
    /// leaf tasks so following siblings wait for the full imported subtree.
    /// </summary>
    internal ExecutionTaskBuilder DeclareScopedSequentialChildOperation(
        ExecutionTaskId parentId,
        Operation childOperation,
        Func<OperationParameters> createParameters,
        string title,
        string? description,
        Func<IOperationParameterContext, OperationParameters>? createRuntimeParameters,
        IList<ExecutionTaskId> scopeFrontier)
    {
        return CreateChildOperation(
            parentId,
            childOperation,
            createParameters,
            title,
            description,
            createRuntimeParameters,
            scopeFrontier.ToList(),
            leafTaskIds => ReplaceFrontier(scopeFrontier, leafTaskIds),
            scopeFrontier);
    }

    /// <summary>
    /// Declares one parallel child operation inside an active child scope, depending only on the incoming frontier while
    /// contributing all imported leaf tasks to the scope's shared completion frontier.
    /// </summary>
    internal ExecutionTaskBuilder DeclareScopedParallelChildOperation(
        ExecutionTaskId parentId,
        Operation childOperation,
        Func<OperationParameters> createParameters,
        string title,
        string? description,
        Func<IOperationParameterContext, OperationParameters>? createRuntimeParameters,
        IReadOnlyList<ExecutionTaskId> incomingFrontier,
        IList<ExecutionTaskId> scopeFrontier)
    {
        return CreateChildOperation(
            parentId,
            childOperation,
            createParameters,
            title,
            description,
            createRuntimeParameters,
            incomingFrontier,
            leafTaskIds =>
            {
                foreach (ExecutionTaskId leafTaskId in leafTaskIds)
                {
                    AddUnique(scopeFrontier, leafTaskId);
                }
            });
    }

    /// <summary>
    /// Expands one child operation beneath the provided parent and wires the imported root to the supplied dependency
    /// frontier. The caller owns how the imported leaf tasks advance its active scope frontier.
    /// </summary>
    private ExecutionTaskBuilder CreateChildOperation(
        ExecutionTaskId parentId,
        Operation childOperation,
        Func<OperationParameters> createParameters,
        string title,
        string? description,
        Func<IOperationParameterContext, OperationParameters>? createRuntimeParameters,
        IReadOnlyList<ExecutionTaskId> dependencyFrontier,
        Action<IReadOnlyList<ExecutionTaskId>> updateCompletionFrontier,
        IList<ExecutionTaskId>? lastTaskIds = null)
    {
        Operation resolvedChildOperation = childOperation ?? throw new ArgumentNullException(nameof(childOperation));
        Func<OperationParameters> createChildParameters = createParameters ?? throw new ArgumentNullException(nameof(createParameters));
        Action<IReadOnlyList<ExecutionTaskId>> updateFrontier = updateCompletionFrontier ?? throw new ArgumentNullException(nameof(updateCompletionFrontier));
        ExecutionTask parentTask = GetDefinition(parentId);

        /* Child-operation expansion creates a static subtree, so operation roots follow the same body-vs-children rule as
           normal authored child tasks. */
        ValidateTaskCanAcceptStaticChildren(parentTask);

        OperationParameters childParameters = createChildParameters();
        ExecutionPlan childPlan = _buildChildPlan(resolvedChildOperation, childParameters)
            ?? throw new InvalidOperationException($"Child operation '{resolvedChildOperation.GetType().Name}' returned no execution plan during authoring.");
        InsertedExecutionTasks insertedTasks = ExecutionTaskInsertion.InsertUnderParent(
            childPlan,
            parentTask.Id,
            new ChildOperationRootOverrides(title, description ?? string.Empty, isHiddenInGraph: false));

        foreach (ExecutionTask childTask in insertedTasks.Tasks)
        {
            AddImportedDefinition(childTask);
        }

        // Imported child-operation tasks inherit the effective condition of the parent they were attached beneath.
        RefreshEffectiveConditionSubtree(insertedTasks.RootTaskId);

        ExecutionTask importedRootTask = GetDefinition(insertedTasks.RootTaskId);
        if (createRuntimeParameters != null)
        {
            importedRootTask.SetOperationParameterResolver(createRuntimeParameters);
        }

        WireDependencies(importedRootTask, dependencyFrontier);
        updateFrontier(GetLeafCompletionTaskIds(insertedTasks.Tasks));
        return new ExecutionTaskBuilder(this, importedRootTask, parentId, lastTaskIds);
    }

    /// <summary>
    /// Creates one direct child task and wires it to the provided authored dependency frontier.
    /// </summary>
    private ExecutionTaskBuilder CreateRelativeTask(ExecutionTaskId parentId, string title, string? description, IReadOnlyList<ExecutionTaskId> dependencyFrontier, IList<ExecutionTaskId>? lastTaskIds = null)
    {
        /* Every statically authored child task funnels through this helper, so the body-vs-static-children invariant only
           needs one enforcement point for Child(...), Children(...), Then(...), and scoped child authoring. */
        ValidateTaskCanAcceptStaticChildren(GetDefinition(parentId));

        ExecutionTask task = CreateItem(GenerateTaskId(), title, description, parentId);
        AddTaskDefinition(task);
        // Later-authored child tasks inherit any disabled ancestor condition before the builder returns them.
        RefreshEffectiveConditionSubtree(task.Id);
        WireDependencies(task, dependencyFrontier);
        return new ExecutionTaskBuilder(this, task, parentId, lastTaskIds);
    }

    /// <summary>
    /// Rejects builder-time static child authoring beneath a task that already owns a direct Run(...) body.
    /// Runtime-inserted children remain valid because they are attached later by the live session, not the plan builder.
    /// </summary>
    private static void ValidateTaskCanAcceptStaticChildren(ExecutionTask parentTask)
    {
        if (parentTask.HasAuthoredBody)
        {
            throw new InvalidOperationException($"Task '{parentTask.Title}' ({parentTask.Id}) cannot declare static child tasks after attaching Run(...). Add children dynamically from inside Run(...) instead, or remove the direct body from the parent task.");
        }
    }

    /// <summary>
    /// Rejects attaching Run(...) to a task that already owns statically authored children in the current builder state.
    /// </summary>
    private void ValidateTaskCanAttachBody(ExecutionTask task)
    {
        if (HasAuthoredStaticChildren(task.Id))
        {
            throw new InvalidOperationException($"Task '{task.Title}' ({task.Id}) cannot attach Run(...) after declaring static child tasks. Keep the parent as a static container, or add children dynamically from inside Run(...). ");
        }
    }

    /// <summary>
    /// Returns whether the current authored plan already contains any statically declared direct child beneath the
    /// supplied parent task id.
    /// </summary>
    private bool HasAuthoredStaticChildren(ExecutionTaskId parentTaskId)
    {
        return _items.Any(item => item.ParentId == parentTaskId);
    }

    /// <summary>
    /// Fails loudly when more than one root task is authored in one execution plan.
    /// </summary>
    private void ValidateParent(ExecutionTaskId? parentId)
    {
        if (parentId != null)
        {
            return;
        }

        if (_items.Any(item => item.ParentId == null))
        {
            throw new InvalidOperationException("Execution plans require exactly one root task. Add new tasks beneath the existing root task instead of creating another root.");
        }
    }

    /// <summary>
    /// Creates one authored task with the current builder-wide operation context already attached.
    /// </summary>
    private ExecutionTask CreateItem(ExecutionTaskId id, string title, string? description, ExecutionTaskId? parentId)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("Execution item title is required.", nameof(title));
        }

        TaskSpec spec = new TaskSpec(
            Id: id,
            Title: title,
            Operation: _operation,
            Description: description ?? string.Empty,
            ParentId: parentId,
            Dependencies: Array.Empty<ExecutionTaskId>(),
            LocallyEnabled: true,
            LocalDisabledReason: string.Empty,
            Enabled: true,
            DisabledReason: string.Empty,
            DeclaredOptionTypes: _declaredOptionTypes,
            ResolveExecutionLocks: null,
            ResolveOperationParameters: parentId == null ? _resolveOperationParameters : null,
            ExecuteAsync: null,
            RetryPolicy: null,
            IsOperationRoot: parentId == null,
            IsHiddenInGraph: false,
            IsShownAsColumn: false);
        return new ExecutionTask(spec);
    }

    /// <summary>
    /// Registers one imported task definition and creates the matching builder-side tracking state.
    /// </summary>
    private void AddImportedDefinition(ExecutionTask task)
    {
        _ = task ?? throw new ArgumentNullException(nameof(task));
        if (_items.Any(item => item.Id == task.Id))
        {
            throw new InvalidOperationException($"Execution plan already contains task '{task.Id}'. Imported child-operation task ids must be globally unique.");
        }

        AddTaskDefinition(task);
    }

    /// <summary>
    /// Returns one task definition from the builder-owned task list.
    /// </summary>
    private ExecutionTask GetDefinition(ExecutionTaskId taskId)
    {
        return _items.Single(item => item.Id == taskId);
    }

    /// <summary>
    /// Adds dependency edges from every task in the provided frontier to the newly declared task.
    /// </summary>
    private static void WireDependencies(ExecutionTask task, IReadOnlyList<ExecutionTaskId> dependencyFrontier)
    {
        foreach (ExecutionTaskId dependencyTaskId in dependencyFrontier)
        {
            task.AddDependency(dependencyTaskId);
        }
    }

    /// <summary>
    /// Replaces one mutable frontier list with a new ordered set of completion task ids.
    /// </summary>
    private static void ReplaceFrontier(IList<ExecutionTaskId> target, IReadOnlyList<ExecutionTaskId> source)
    {
        target.Clear();
        foreach (ExecutionTaskId taskId in source)
        {
            AddUnique(target, taskId);
        }
    }

    /// <summary>
    /// Replaces one mutable frontier list with one single completion task id.
    /// </summary>
    private static void ReplaceFrontier(IList<ExecutionTaskId> target, ExecutionTaskId taskId)
    {
        target.Clear();
        target.Add(taskId);
    }

    /// <summary>
    /// Adds one completion task id only when it is not already present.
    /// </summary>
    private static void AddUnique(ICollection<ExecutionTaskId> target, ExecutionTaskId taskId)
    {
        if (!target.Contains(taskId))
        {
            target.Add(taskId);
        }
    }

    /// <summary>
    /// Returns the leaf tasks of one imported subtree so the parent's frontier advances to the tasks that actually finish
    /// the child operation step.
    /// </summary>
    private static IReadOnlyList<ExecutionTaskId> GetLeafCompletionTaskIds(IReadOnlyList<ExecutionTask> tasks)
    {
        HashSet<ExecutionTaskId> parentIds = tasks
            .Where(task => task.ParentId != null)
            .Select(task => task.ParentId!.Value)
            .ToHashSet();
        return tasks
            .Where(task => !parentIds.Contains(task.Id))
            .Select(task => task.Id)
            .ToList();
    }

    /// <summary>
    /// Registers one builder-owned task together with the per-parent authoring state used to track completion frontiers.
    /// </summary>
    private void AddTaskDefinition(ExecutionTask task)
    {
        _items.Add(task);
        _parentStateByTaskId.Add(task.Id, new ParentBuildState());
    }

    /// <summary>
    /// Recomputes one authored subtree's effective enabled state by combining each task's own local condition with the
    /// nearest ancestor condition above it.
    /// </summary>
    private void RefreshEffectiveConditionSubtree(ExecutionTaskId rootTaskId)
    {
        ExecutionTask task = GetDefinition(rootTaskId);
        ExecutionTask? parentTask = task.ParentId is ExecutionTaskId parentId ? GetDefinition(parentId) : null;
        RefreshEffectiveConditionSubtree(task, parentTask);
    }

    /// <summary>
    /// Applies the effective condition for one authored task, then walks direct children so parent-scoped conditions also
    /// govern later-authored descendants and imported child-operation subtrees.
    /// </summary>
    private void RefreshEffectiveConditionSubtree(ExecutionTask task, ExecutionTask? parentTask)
    {
        if (parentTask != null && !parentTask.Enabled)
        {
            task.ApplyEffectiveCondition(false, parentTask.DisabledReason);
        }
        else
        {
            task.ApplyEffectiveCondition(task.LocallyEnabled, task.LocalDisabledReason);
        }

        foreach (ExecutionTask child in GetDirectChildren(task.Id))
        {
            RefreshEffectiveConditionSubtree(child, task);
        }
    }

    /// <summary>
    /// Returns the direct authored children beneath one builder-owned task definition.
    /// </summary>
    private IReadOnlyList<ExecutionTask> GetDirectChildren(ExecutionTaskId parentTaskId)
    {
        return _items.Where(item => item.ParentId == parentTaskId).ToList();
    }

    /// <summary>
    /// Returns the builder-owned state for one authored task.
    /// </summary>
    private ParentBuildState GetParentState(ExecutionTaskId taskId)
    {
        return _parentStateByTaskId[taskId];
    }

    /// <summary>
    /// Generates a globally unique task identifier so embedded child plans can keep their authored ids without any
    /// parent-side remapping during plan composition or live runtime insertion.
    /// </summary>
    private ExecutionTaskId GenerateTaskId()
    {
        return ExecutionTaskId.New();
    }

    /// <summary>
    /// Tracks the current completion frontier for one parent task while nested child declarations are still being
    /// authored.
    /// </summary>
    private sealed class ParentBuildState
    {
        public List<ExecutionTaskId> CompletionFrontier { get; } = new();
    }
}

/// <summary>
/// Inserts one execution plan beneath an existing parent task by preserving the child plan's authored task ids and only
/// patching the imported root so both build-time expansion and live runtime insertion share the same direct-attach model.
/// </summary>
internal static class ExecutionTaskInsertion
{
    /// <summary>
    /// Inserts one child plan beneath an existing parent task by attaching the child root directly under that parent while
    /// preserving every authored task id and internal relationship inside the imported subtree.
    /// </summary>
    public static InsertedExecutionTasks InsertUnderParent(ExecutionPlan childPlan, ExecutionTaskId parentTaskId, ChildOperationRootOverrides? rootOverrides = null)
    {
        if (childPlan == null)
        {
            throw new ArgumentNullException(nameof(childPlan));
        }

        IReadOnlyList<ExecutionTask> orderedTasks = childPlan.Tasks.ToList();
        ExecutionTask childRoot = orderedTasks.Single(task => task.ParentId == null);
        List<ExecutionTask> insertedTasks = new(orderedTasks.Count);
        foreach (ExecutionTask childTask in orderedTasks)
        {
            bool isImportedRoot = childTask.Id == childRoot.Id;
            insertedTasks.Add(CreateImportedTask(childTask, isImportedRoot ? parentTaskId : childTask.ParentId, isImportedRoot ? rootOverrides : null));
        }

        return new InsertedExecutionTasks(insertedTasks, childRoot.Id);
    }

    /// <summary>
    /// Creates one imported task instance while preserving the authored task id and internal dependency structure from the
    /// child plan. Only the imported root receives a new parent link and optional parent-side presentation overrides.
    /// </summary>
    private static ExecutionTask CreateImportedTask(ExecutionTask childTask, ExecutionTaskId? parentId, ChildOperationRootOverrides? rootOverrides)
    {
        return childTask.CloneWith(childTask.Spec with
        {
            ParentId = parentId,
            Title = rootOverrides?.Title ?? childTask.Title,
            Description = rootOverrides?.Description ?? childTask.Description,
            IsHiddenInGraph = childTask.IsHiddenInGraph || (rootOverrides?.IsHiddenInGraph ?? false)
        });
    }
}

internal sealed class ChildOperationRootOverrides
{
    public ChildOperationRootOverrides(string title, string description, bool isHiddenInGraph)
    {
        Title = string.IsNullOrWhiteSpace(title) ? throw new ArgumentException("Child operation root title is required.", nameof(title)) : title;
        Description = description ?? string.Empty;
        IsHiddenInGraph = isHiddenInGraph;
    }

    public string Title { get; }

    public string Description { get; set; }

    public bool IsHiddenInGraph { get; set; }
}

/// <summary>
/// Carries the task definitions produced by inserting a child plan beneath an existing parent task.
/// </summary>
internal sealed class InsertedExecutionTasks
{
    public InsertedExecutionTasks(IReadOnlyList<ExecutionTask> tasks, ExecutionTaskId rootTaskId)
    {
        Tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));
        RootTaskId = rootTaskId;
    }

    public IReadOnlyList<ExecutionTask> Tasks { get; }

    public ExecutionTaskId RootTaskId { get; }
}
