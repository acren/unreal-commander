using System;
using System.Collections.Generic;
using System.Linq;

namespace LocalAutomation.Runtime;

/// <summary>
/// Evaluates how much unfinished downstream work one concrete next-startable task can unlock for scheduler ordering and
/// execution-lock admission.
/// </summary>
internal sealed class DownstreamWorkScorer
{
    // The scorer reads the live task graph from the active session so priority reflects the current runtime state.
    private readonly ExecutionSession _session;

    /// <summary>
    /// Creates one scorer over the provided live execution session.
    /// </summary>
    internal DownstreamWorkScorer(ExecutionSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    /// <summary>
    /// Computes the scheduler priority evidence for one concrete next-startable task.
    /// </summary>
    internal DownstreamWorkScore Evaluate(ExecutionTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        HashSet<ExecutionTaskId> countedTaskIds = new Evaluation(_session, task).CollectDownstreamWorkTaskIds();
        return new DownstreamWorkScore(countedTaskIds.Count, countedTaskIds);
    }

    /// <summary>
    /// Holds the walk state while one contender task is scored.
    /// </summary>
    private sealed class Evaluation(ExecutionSession session, ExecutionTask contenderTask)
    {
        // Counted tasks are the finished scoring result exposed to the scheduler and diagnostics.
        private readonly HashSet<ExecutionTaskId> _countedTaskIds = new();
        // Controlled branch tasks are the contender path and promoted scopes whose remaining subtree belongs to that path.
        private readonly HashSet<ExecutionTaskId> _controlledBranchTaskIds = new() { contenderTask.Id };
        // Expanded subtree roots prevent rescanning the same proven downstream subtree under multiple promoted scopes.
        private readonly HashSet<ExecutionTaskId> _expandedSubtreeRootTaskIds = new();
        // Pending task ids drive the reverse dependency walk from one proven downstream prerequisite to the next.
        private readonly Queue<ExecutionTaskId> _pendingTaskIds = new(new[] { contenderTask.Id });

        /// <summary>
        /// Walks unfinished dependency edges outward from the contender task and collects the exact unfinished tasks that
        /// are transitively downstream of it.
        /// </summary>
        internal HashSet<ExecutionTaskId> CollectDownstreamWorkTaskIds()
        {
            PromoteControlledAncestorScopes(contenderTask);
            while (_pendingTaskIds.TryDequeue(out ExecutionTaskId currentTaskId))
            {
                foreach (ExecutionTask dependentTask in session.Tasks.Where(candidate => candidate.Outcome == null && candidate.Dependencies.Contains(currentTaskId)))
                {
                    PromoteControlledTask(dependentTask);
                    PromoteControlledAncestorScopes(dependentTask);
                }
            }

            return _countedTaskIds;
        }

        /// <summary>
        /// Promotes ancestor scopes only while the contender branch already owns every remaining non-terminal task beneath
        /// that ancestor.
        /// </summary>
        private void PromoteControlledAncestorScopes(ExecutionTask task)
        {
            for (ExecutionTask? ancestorTask = task.Parent; ancestorTask != null && IsSubtreeControlledByBranch(ancestorTask); ancestorTask = ancestorTask.Parent)
            {
                PromoteControlledTask(ancestorTask);
            }
        }

        /// <summary>
        /// Returns whether every remaining non-terminal task beneath the supplied task is already on the contender path or
        /// already proven downstream of it. The check reads the current live subtree, not authored structure from an
        /// earlier phase.
        /// </summary>
        private bool IsSubtreeControlledByBranch(ExecutionTask task)
        {
            return task.Children
                .Where(child => child.State != ExecutionTaskState.Completed)
                .All(child => (_controlledBranchTaskIds.Contains(child.Id) || _countedTaskIds.Contains(child.Id)) && IsSubtreeControlledByBranch(child));
        }

        /// <summary>
        /// Counts one task or scope that is proven downstream, together with its unfinished descendants.
        /// </summary>
        private void PromoteControlledTask(ExecutionTask task)
        {
            _controlledBranchTaskIds.Add(task.Id);
            CountDownstreamTask(task.Id);
            if (!_expandedSubtreeRootTaskIds.Add(task.Id))
            {
                return;
            }

            // The descendant expansion counts whole proven downstream scopes without inflating unrelated sibling scopes.
            Queue<ExecutionTask> pendingDescendants = new(task.Children.Where(child => child.Outcome == null));
            while (pendingDescendants.TryDequeue(out ExecutionTask? descendantTask))
            {
                _expandedSubtreeRootTaskIds.Add(descendantTask.Id);
                CountDownstreamTask(descendantTask.Id);
                foreach (ExecutionTask childTask in descendantTask.Children.Where(child => child.Outcome == null))
                {
                    pendingDescendants.Enqueue(childTask);
                }
            }
        }

        /// <summary>
        /// Counts one proven downstream task and queues it for dependent traversal. Each id is queued only once, even when
        /// multiple paths converge, and the contender id is already queued from the start.
        /// </summary>
        private void CountDownstreamTask(ExecutionTaskId taskId)
        {
            if (_countedTaskIds.Add(taskId) && taskId != contenderTask.Id)
            {
                _pendingTaskIds.Enqueue(taskId);
            }
        }
    }
}

/// <summary>
/// Carries the downstream-work count together with the exact counted task ids used to derive that count.
/// </summary>
internal readonly record struct DownstreamWorkScore(int Count, IReadOnlyCollection<ExecutionTaskId> CountedTaskIds);
