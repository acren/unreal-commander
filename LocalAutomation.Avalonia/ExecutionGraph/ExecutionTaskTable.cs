using System;
using System.Collections.Generic;
using System.Linq;
using LocalAutomation.Avalonia.ViewModels;
using RuntimeExecutionTaskId = LocalAutomation.Runtime.ExecutionTaskId;

namespace LocalAutomation.Avalonia.ExecutionGraph;

/// <summary>
/// Arranges the visible tasks of one plan as an indented tree of rows. Comparable branches that the plan author marked
/// become columns, so equal steps of different branches share a row.
/// </summary>
public sealed class ExecutionTaskTable
{
    /// <summary>
    /// Gets the empty table used before a task snapshot has been loaded.
    /// </summary>
    public static ExecutionTaskTable Empty { get; } = new(Array.Empty<ExecutionTaskTableCell>(), Array.Empty<ExecutionTaskTableRow>());

    /// <summary>
    /// Creates a table from prepared columns and rows.
    /// </summary>
    private ExecutionTaskTable(IReadOnlyList<ExecutionTaskTableCell> columns, IReadOnlyList<ExecutionTaskTableRow> rows)
    {
        Columns = columns;
        Rows = rows;
    }

    /// <summary>
    /// Gets the branch tasks shown as column headings, or an empty list when the table is a plain tree.
    /// </summary>
    public IReadOnlyList<ExecutionTaskTableCell> Columns { get; }

    /// <summary>
    /// Gets the rows in plan order, with every parent directly above its children.
    /// </summary>
    public IReadOnlyList<ExecutionTaskTableRow> Rows { get; }

    /// <summary>
    /// Builds the table for the current graph projection. Cells are the graph's own nodes, so the table and the graph
    /// share selection and live task state.
    /// </summary>
    internal static ExecutionTaskTable Create(ExecutionGraphProjection projection, IReadOnlyDictionary<RuntimeExecutionTaskId, ExecutionNodeViewModel> nodesById)
    {
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentNullException.ThrowIfNull(nodesById);

        /* Two different groups would need two different sets of headings, so only the first group becomes columns. One
           marked task has nothing to be compared with and stays a row. */
        List<RuntimeExecutionTaskId> columnIds = projection.VisibleTaskIds
            .Select(parentId => projection.GetDirectChildIds(parentId)
                .Where(childId => projection.GetRawTask(childId).IsShownAsColumn)
                .ToList())
            .FirstOrDefault(markedChildIds => markedChildIds.Count > 1) ?? new List<RuntimeExecutionTaskId>();

        List<ExecutionTaskTableRow> rows = new();
        foreach (RuntimeExecutionTaskId rootId in projection.RootTaskIds)
        {
            AddTaskRows(rootId, depth: 0);
        }

        return new ExecutionTaskTable(columnIds.Select(id => new ExecutionTaskTableCell(nodesById[id])).ToList(), rows);

        // Adds one task that belongs to no column, followed by its children.
        void AddTaskRows(RuntimeExecutionTaskId taskId, int depth)
        {
            ExecutionNodeViewModel node = nodesById[taskId];
            rows.Add(new ExecutionTaskTableRow(node.Task.Title, depth, new[] { new ExecutionTaskTableCell(node) }));
            foreach (RuntimeExecutionTaskId childId in projection.GetDirectChildIds(taskId))
            {
                if (!columnIds.Contains(childId))
                {
                    AddTaskRows(childId, depth + 1);
                }
                else if (childId == columnIds[0])
                {
                    // The branches are the headings, so their steps take the place of the first branch in the tree.
                    AddSharedRows(columnIds.Select(id => (RuntimeExecutionTaskId?)id).ToList(), depth + 1);
                }
            }
        }

        // Adds the merged children of the tasks that share one row. A column without that row contributes no children.
        void AddSharedRows(IReadOnlyList<RuntimeExecutionTaskId?> parentIds, int depth)
        {
            List<Dictionary<StepKey, RuntimeExecutionTaskId>> stepsByColumn = parentIds
                .Select(parentId => parentId is { } id ? GetSteps(id) : new Dictionary<StepKey, RuntimeExecutionTaskId>())
                .ToList();

            foreach (StepKey step in MergeInOrder(stepsByColumn.Select(steps => steps.Keys)))
            {
                List<RuntimeExecutionTaskId?> taskIds = stepsByColumn
                    .Select(steps => steps.TryGetValue(step, out RuntimeExecutionTaskId id) ? id : (RuntimeExecutionTaskId?)null)
                    .ToList();
                rows.Add(new ExecutionTaskTableRow(step.Title, depth, taskIds.Select(id => new ExecutionTaskTableCell(id is { } taskId ? nodesById[taskId] : null)).ToList()));
                AddSharedRows(taskIds, depth + 1);
            }
        }

        // Identifies the children of one task by title, and by order among siblings that have the same title.
        Dictionary<StepKey, RuntimeExecutionTaskId> GetSteps(RuntimeExecutionTaskId parentId)
        {
            Dictionary<string, int> titleCounts = new(StringComparer.Ordinal);
            Dictionary<StepKey, RuntimeExecutionTaskId> steps = new();
            foreach (RuntimeExecutionTaskId childId in projection.GetDirectChildIds(parentId))
            {
                string title = nodesById[childId].Task.Title;
                int occurrence = titleCounts.GetValueOrDefault(title);
                titleCounts[title] = occurrence + 1;
                steps.Add(new StepKey(title, occurrence), childId);
            }

            return steps;
        }
    }

    /// <summary>
    /// Takes over the nodes of a newer table when both tables have the same rows and columns, and returns whether they do.
    /// A plan preview creates new tasks for every option change, although most changes keep its shape.
    /// </summary>
    internal bool TryUpdateNodes(ExecutionTaskTable newer)
    {
        ArgumentNullException.ThrowIfNull(newer);

        bool hasSameShape = Columns.Count == newer.Columns.Count &&
            Rows.Count == newer.Rows.Count &&
            Rows.Zip(newer.Rows).All(pair => pair.First.HasSameShape(pair.Second));
        if (!hasSameShape)
        {
            return false;
        }

        foreach ((ExecutionTaskTableCell current, ExecutionTaskTableCell replacement) in EnumerateCells().Zip(newer.EnumerateCells()))
        {
            current.Node = replacement.Node;
        }

        return true;
    }

    /// <summary>
    /// Returns the heading cells and then the cells of every row in order.
    /// </summary>
    private IEnumerable<ExecutionTaskTableCell> EnumerateCells()
    {
        return Columns.Concat(Rows.SelectMany(row => row.Cells));
    }

    /// <summary>
    /// Merges the step order of all columns. A step that only some columns have is placed after the step that precedes it
    /// in its own column.
    /// </summary>
    private static List<StepKey> MergeInOrder(IEnumerable<IEnumerable<StepKey>> stepsByColumn)
    {
        List<StepKey> merged = new();
        foreach (IEnumerable<StepKey> steps in stepsByColumn)
        {
            int nextIndex = 0;
            foreach (StepKey step in steps)
            {
                int existingIndex = merged.IndexOf(step);
                if (existingIndex < 0)
                {
                    merged.Insert(nextIndex, step);
                    existingIndex = nextIndex;
                }

                nextIndex = existingIndex + 1;
            }
        }

        return merged;
    }

    /// <summary>
    /// Identifies one step across columns. Task ids are unique to each branch, so the authored title is the only identity
    /// that equal steps have in common.
    /// </summary>
    private readonly record struct StepKey(string Title, int Occurrence);
}

/// <summary>
/// Describes one table row: either one task, or the same step of every column.
/// </summary>
public sealed class ExecutionTaskTableRow
{
    /// <summary>
    /// Creates a row from its title, tree depth, and cells. At least one cell must have a task.
    /// </summary>
    public ExecutionTaskTableRow(string title, int depth, IReadOnlyList<ExecutionTaskTableCell> cells)
    {
        Title = title;
        // The same step of each column does the same work, so the first description stands for all of them.
        Description = cells.Select(cell => cell.Node).OfType<ExecutionNodeViewModel>().First().Task.Description;
        Depth = depth;
        Cells = cells;
    }

    /// <summary>
    /// Gets the task title shared by all cells.
    /// </summary>
    public string Title { get; }

    /// <summary>
    /// Gets the explanation of the task, which is empty when its author gave none.
    /// </summary>
    public string Description { get; }

    /// <summary>
    /// Gets the number of rows above this one in its ancestor chain.
    /// </summary>
    public int Depth { get; }

    /// <summary>
    /// Gets one cell that spans the full width for a task outside the columns, or one cell per column.
    /// </summary>
    public IReadOnlyList<ExecutionTaskTableCell> Cells { get; }

    /// <summary>
    /// Returns whether another row can replace this one by changing only the nodes in its cells.
    /// </summary>
    internal bool HasSameShape(ExecutionTaskTableRow other)
    {
        return Depth == other.Depth &&
            Cells.Count == other.Cells.Count &&
            string.Equals(Title, other.Title, StringComparison.Ordinal) &&
            string.Equals(Description, other.Description, StringComparison.Ordinal);
    }
}

/// <summary>
/// Holds the task shown at one table position. The task can change while the position stays the same.
/// </summary>
public sealed class ExecutionTaskTableCell : ViewModelBase
{
    private ExecutionNodeViewModel? _node;

    /// <summary>
    /// Creates a cell for the provided node.
    /// </summary>
    public ExecutionTaskTableCell(ExecutionNodeViewModel? node)
    {
        _node = node;
    }

    /// <summary>
    /// Gets the node of the task, or null when the column does not have this step.
    /// </summary>
    public ExecutionNodeViewModel? Node
    {
        get => _node;
        internal set => SetProperty(ref _node, value);
    }
}
