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
    // Tracks the current completion frontier of each task while nested child declarations are still being authored.
    private readonly Dictionary<ExecutionTaskId, List<ExecutionTaskId>> _completionFrontierByTaskId = new();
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
        ExecutionTask task = CreateItem(title, description, parentId);
        AddTaskDefinition(task);
        return new ExecutionTaskBuilder(this, task, parentId);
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
        ArgumentNullException.ThrowIfNull(operationParameters);
        _resolveOperationParameters = _ => operationParameters;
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
    /// Updates one task's own authored condition and then recomputes effective participation for that full authored
    /// subtree so disabled parent scopes cascade through existing descendants.
    /// </summary>
    internal void SetCondition(ExecutionTask task, bool enabled, string? disabledReason)
    {
        task.SetLocalCondition(enabled, disabledReason);
        RefreshEffectiveConditionSubtree(task.Id);
    }

    /// <summary>
    /// Declares one sequential child task beneath the provided parent and immediately advances that parent's completion
    /// frontier to the newly authored child.
    /// </summary>
    internal ExecutionTaskBuilder DeclareSequentialRelativeTask(ExecutionTaskId parentId, string title, string? description)
    {
        List<ExecutionTaskId> parentFrontier = _completionFrontierByTaskId[parentId];
        return DeclareScopedRelativeTask(parentId, title, description, ExecutionChildMode.Sequenced, parentFrontier, parentFrontier);
    }

    /// <summary>
    /// Declares one task inside an active child scope. A sequenced task depends on the current scope frontier and then
    /// replaces it. A parallel task depends on the incoming frontier, stays independent from its siblings, and joins the
    /// scope frontier.
    /// </summary>
    internal ExecutionTaskBuilder DeclareScopedRelativeTask(ExecutionTaskId parentId, string title, string? description, ExecutionChildMode mode, IReadOnlyList<ExecutionTaskId> incomingFrontier, List<ExecutionTaskId> scopeFrontier)
    {
        bool isParallel = mode == ExecutionChildMode.Parallel;
        ExecutionTaskBuilder childTask = CreateRelativeTask(parentId, title, description, isParallel ? incomingFrontier : scopeFrontier, isParallel ? null : scopeFrontier);
        AdvanceFrontier(scopeFrontier, new[] { childTask.Id }, replace: !isParallel);
        return childTask;
    }

    /// <summary>
    /// Declares the next fluent sibling after the provided task by depending on that visible authored task directly.
    /// Runtime completion rollup keeps authored-task dependencies waiting until the full subtree finishes.
    /// </summary>
    internal ExecutionTaskBuilder DeclareNextSiblingTask(ExecutionTaskId previousTaskId, ExecutionTaskId parentId, string title, string? description, IList<ExecutionTaskId>? lastTaskIds)
    {
        IList<ExecutionTaskId> activeLastTaskIds = lastTaskIds ?? _completionFrontierByTaskId[parentId];
        ExecutionTaskBuilder siblingTask = CreateRelativeTask(parentId, title, description, new[] { previousTaskId }, activeLastTaskIds);
        AdvanceFrontier(activeLastTaskIds, new[] { siblingTask.Id }, replace: true);
        return siblingTask;
    }

    /// <summary>
    /// Opens one child-task scope beneath the provided parent and lets the scope own the transient frontier state needed
    /// to model sequential or parallel sibling authoring.
    /// </summary>
    internal void BuildChildScope(ExecutionTask parentTask, ExecutionChildMode mode, Action<ExecutionTaskScopeBuilder> build)
    {
        ArgumentNullException.ThrowIfNull(parentTask);
        ArgumentNullException.ThrowIfNull(build);

        /* Static child scopes and direct Run(...) bodies are mutually exclusive on one authored task. Dynamic children
           inserted later from inside Run(...) remain valid because they do not pass through this build-time path. */
        ValidateTaskCanAcceptStaticChildren(parentTask);

        List<ExecutionTaskId> parentFrontier = _completionFrontierByTaskId[parentTask.Id];
        ExecutionTaskScopeBuilder scopeBuilder = new(this, parentTask.Id, mode, parentFrontier);
        build(scopeBuilder);
        AdvanceFrontier(parentFrontier, scopeBuilder.CompletionFrontier, replace: true);
    }

    /// <summary>
    /// Attaches one execution body directly to the authored task and advances that task's completion frontier to the
    /// authored task itself. Plain Run(...) steps therefore execute on the same visible task identity the user authored.
    /// </summary>
    internal ExecutionTaskId AttachBody(ExecutionTask task, Func<ExecutionTaskContext, Task<OperationResult>> executeAsync)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(executeAsync);

        /* A direct Run(...) body can own dynamic child insertion at runtime, but it cannot share the same authored task
           with a statically declared child subtree because that makes builder-time sequencing ambiguous. */
        ValidateTaskCanAttachBody(task);

        task.SetExecuteAsync(executeAsync);
        AdvanceFrontier(_completionFrontierByTaskId[task.Id], new[] { task.Id }, replace: true);
        return task.Id;
    }

    /// <summary>
    /// Expands one child operation inside an active child scope and wires the imported root to its dependency frontier. A
    /// sequenced operation depends on the current scope frontier and replaces it with the imported leaf tasks, so
    /// following siblings wait for the full imported subtree. A parallel operation depends only on the incoming frontier
    /// and adds its leaf tasks to the scope frontier.
    /// </summary>
    internal ExecutionTaskBuilder DeclareScopedChildOperation(
        ExecutionTaskId parentId,
        Operation childOperation,
        Func<OperationParameters> createParameters,
        string title,
        string? description,
        Func<IOperationParameterContext, OperationParameters>? createRuntimeParameters,
        ExecutionChildMode mode,
        IReadOnlyList<ExecutionTaskId> incomingFrontier,
        List<ExecutionTaskId> scopeFrontier)
    {
        ArgumentNullException.ThrowIfNull(childOperation);
        ArgumentNullException.ThrowIfNull(createParameters);
        ExecutionTask parentTask = GetDefinition(parentId);

        /* Child-operation expansion creates a static subtree, so operation roots follow the same body-vs-children rule as
           normal authored child tasks. */
        ValidateTaskCanAcceptStaticChildren(parentTask);

        ExecutionPlan childPlan = _buildChildPlan(childOperation, createParameters())
            ?? throw new InvalidOperationException($"Child operation '{childOperation.GetType().Name}' returned no execution plan during authoring.");
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("Child operation root title is required.", nameof(title));
        }

        InsertedExecutionTasks insertedTasks = ExecutionTaskInsertion.InsertUnderParent(childPlan, parentTask.Id, title, description ?? string.Empty);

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

        bool isParallel = mode == ExecutionChildMode.Parallel;
        WireDependencies(importedRootTask, isParallel ? incomingFrontier : scopeFrontier);
        AdvanceFrontier(scopeFrontier, GetLeafCompletionTaskIds(insertedTasks.Tasks), replace: !isParallel);
        return new ExecutionTaskBuilder(this, importedRootTask, parentId, isParallel ? null : scopeFrontier);
    }

    /// <summary>
    /// Creates one direct child task and wires it to the provided authored dependency frontier.
    /// </summary>
    private ExecutionTaskBuilder CreateRelativeTask(ExecutionTaskId parentId, string title, string? description, IReadOnlyList<ExecutionTaskId> dependencyFrontier, IList<ExecutionTaskId>? lastTaskIds)
    {
        /* Every statically authored child task funnels through this helper, so the body-vs-static-children invariant only
           needs one enforcement point for Child(...), Children(...), Then(...), and scoped child authoring. */
        ValidateTaskCanAcceptStaticChildren(GetDefinition(parentId));

        ExecutionTask task = CreateItem(title, description, parentId);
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
    private ExecutionTask CreateItem(string title, string? description, ExecutionTaskId? parentId)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("Execution item title is required.", nameof(title));
        }

        /* Task ids are globally unique so embedded child plans can keep their authored ids without any parent-side
           remapping during plan composition or live runtime insertion. */
        TaskSpec spec = new TaskSpec(
            Id: ExecutionTaskId.New(),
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
        ArgumentNullException.ThrowIfNull(task);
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
    /// Adds completion task ids to one mutable frontier list in order and without duplicates, after it clears the list
    /// when the new ids replace the frontier.
    /// </summary>
    private static void AdvanceFrontier(IList<ExecutionTaskId> frontier, IReadOnlyList<ExecutionTaskId> completionTaskIds, bool replace)
    {
        if (replace)
        {
            frontier.Clear();
        }

        foreach (ExecutionTaskId taskId in completionTaskIds)
        {
            if (!frontier.Contains(taskId))
            {
                frontier.Add(taskId);
            }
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
    /// Registers one builder-owned task together with its empty completion frontier.
    /// </summary>
    private void AddTaskDefinition(ExecutionTask task)
    {
        _items.Add(task);
        _completionFrontierByTaskId.Add(task.Id, new List<ExecutionTaskId>());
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
}

/// <summary>
/// Inserts one execution plan beneath an existing parent task by preserving the child plan's authored task ids and only
/// patching the imported root so both build-time expansion and live runtime insertion share the same direct-attach model.
/// </summary>
internal static class ExecutionTaskInsertion
{
    /// <summary>
    /// Inserts one child plan beneath an existing parent task by attaching the child root directly under that parent while
    /// preserving every authored task id and internal relationship inside the imported subtree. Only the imported root
    /// receives a new parent link and the optional parent-side presentation overrides.
    /// </summary>
    public static InsertedExecutionTasks InsertUnderParent(ExecutionPlan childPlan, ExecutionTaskId parentTaskId, string? title = null, string? description = null, bool isHiddenInGraph = false)
    {
        ArgumentNullException.ThrowIfNull(childPlan);
        ExecutionTask childRoot = childPlan.Tasks.Single(task => task.ParentId == null);
        TaskSpec insertedRootSpec = childRoot.Spec with
        {
            ParentId = parentTaskId,
            Title = title ?? childRoot.Title,
            Description = description ?? childRoot.Description,
            IsHiddenInGraph = childRoot.IsHiddenInGraph || isHiddenInGraph
        };
        List<ExecutionTask> insertedTasks = childPlan.Tasks
            .Select(task => task.CloneWith(task == childRoot ? insertedRootSpec : task.Spec))
            .ToList();
        return new InsertedExecutionTasks(insertedTasks, childRoot.Id);
    }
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
