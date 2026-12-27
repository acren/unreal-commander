using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using LocalAutomation.Core;
using Microsoft.Extensions.Logging;

namespace LocalAutomation.Avalonia.Diagnostics;

/// <summary>
/// Listens to instrumented performance activities and writes a compact, human-readable timing summary into the
/// existing shell logs when performance telemetry is explicitly enabled for the current host.
/// </summary>
public static class PerformanceTelemetryListener
{
    private static readonly object Sync = new();
    /* Holds the stopped activities of each trace until its root stops. Instrumentation never changes a scope after it stops,
       so the runtime activities themselves are the final timing data. */
    private static readonly ConcurrentDictionary<ActivityTraceId, List<Activity>> ActivitiesByTrace = new();
    private static ActivityListener? _listener;
    private static bool _enabled;
    private static bool _isStarted;
    private static TimeSpan _minimumDuration = TimeSpan.Zero;
    private static TimeSpan _minimumVisibleScopeDuration = TimeSpan.Zero;

    /// <summary>
    /// Starts the shared listener once when performance telemetry is enabled.
    /// </summary>
    public static void Start(bool enabled, TimeSpan? minimumDuration = null, TimeSpan? minimumVisibleScopeDuration = null)
    {
        lock (Sync)
        {
            _enabled = enabled;
            _minimumDuration = minimumDuration ?? TimeSpan.Zero;
            _minimumVisibleScopeDuration = minimumVisibleScopeDuration ?? TimeSpan.Zero;

            if (_isStarted || !enabled)
            {
                return;
            }

            _listener = new ActivityListener
            {
                ShouldListenTo = source => string.Equals(source.Name, PerformanceTelemetry.SourceName, StringComparison.Ordinal),
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = HandleActivityStopped
            };

            ActivitySource.AddActivityListener(_listener);
            _isStarted = true;
        }
    }

    /// <summary>
    /// Captures completed activities and writes the final formatted tree whenever a root telemetry activity ends.
    /// </summary>
    private static void HandleActivityStopped(Activity activity)
    {
        if (!_enabled)
        {
            return;
        }

        ActivitiesByTrace.GetOrAdd(activity.TraceId, _ => new List<Activity>()).Add(activity);

        // Any top-level activity is a complete telemetry tree, so avoid baking in knowledge of a specific workflow name.
        if (activity.Parent == null &&
            ActivitiesByTrace.TryRemove(activity.TraceId, out List<Activity>? completedActivities) &&
            activity.Duration >= _minimumDuration)
        {
            LogSummary(activity, completedActivities);
        }
    }

    /// <summary>
    /// Writes one readable timing tree to the shared application logger.
    /// </summary>
    private static void LogSummary(Activity rootActivity, List<Activity> activities)
    {
        try
        {
            ILookup<ActivitySpanId, Activity> childrenByParent = activities
                .OrderBy(activity => activity.StartTimeUtc)
                .ThenBy(activity => activity.OperationName, StringComparer.Ordinal)
                .ToLookup(activity => activity.ParentSpanId);

            List<string> lines = new();
            lines.Add($"PerformanceTelemetry {rootActivity.OperationName}{FormatTags(rootActivity)} {FormatMilliseconds(rootActivity.Duration)} ms");

            foreach (Activity child in childrenByParent[rootActivity.SpanId])
            {
                AppendActivity(lines, childrenByParent, child, rootActivity.StartTimeUtc, depth: 1);
            }

            ApplicationLogger.Logger.LogInformation(string.Join(Environment.NewLine, lines));
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>
    /// Appends one activity and its nested children using an indented, readable tree format.
    /// </summary>
    private static void AppendActivity(List<string> lines, ILookup<ActivitySpanId, Activity> childrenByParent, Activity activity, DateTime rootStartTimeUtc, int depth)
    {
        /* Collapse short nested scopes before formatting so the logged tree only expands branches that clear the
           configured per-scope visibility threshold. */
        if (activity.Duration < _minimumVisibleScopeDuration)
        {
            return;
        }

        string indent = new(' ', depth * 2);
        IEnumerable<Activity> children = childrenByParent[activity.SpanId];
        TimeSpan startOffset = activity.StartTimeUtc - rootStartTimeUtc;
        if (startOffset < TimeSpan.Zero)
        {
            startOffset = TimeSpan.Zero;
        }

        TimeSpan exclusiveDuration = CalculateExclusiveDuration(activity, children);
        lines.Add($"{indent}+{FormatMilliseconds(startOffset)} ms total={FormatMilliseconds(activity.Duration)} ms self={FormatMilliseconds(exclusiveDuration)} ms {activity.OperationName}{FormatTags(activity)}");

        foreach (Activity child in children)
        {
            AppendActivity(lines, childrenByParent, child, rootStartTimeUtc, depth + 1);
        }
    }

    /// <summary>
    /// Computes true exclusive time for one activity by subtracting the merged coverage of its direct child spans. The
    /// children must be sorted by start time.
    /// </summary>
    private static TimeSpan CalculateExclusiveDuration(Activity activity, IEnumerable<Activity> children)
    {
        // Children can overlap or outlive the activity, so count only the part between the covered time and its end.
        DateTime endTimeUtc = activity.StartTimeUtc + activity.Duration;
        DateTime coveredUntilUtc = activity.StartTimeUtc;
        TimeSpan exclusiveDuration = activity.Duration;
        foreach (Activity child in children)
        {
            DateTime childStartTimeUtc = child.StartTimeUtc > coveredUntilUtc ? child.StartTimeUtc : coveredUntilUtc;
            DateTime childEndTimeUtc = child.StartTimeUtc + child.Duration;
            if (childEndTimeUtc > endTimeUtc)
            {
                childEndTimeUtc = endTimeUtc;
            }

            if (childEndTimeUtc > childStartTimeUtc)
            {
                exclusiveDuration -= childEndTimeUtc - childStartTimeUtc;
                coveredUntilUtc = childEndTimeUtc;
            }
        }

        return exclusiveDuration;
    }

    /// <summary>
    /// Formats the activity tags into a stable, readable key-value sequence. A space precedes each tag, and tags without a
    /// value are omitted.
    /// </summary>
    private static string FormatTags(Activity activity)
    {
        return string.Concat(activity.TagObjects
            .Select(tag => (tag.Key, Value: FormatTagValue(tag.Key, tag.Value)))
            .Where(tag => !string.IsNullOrWhiteSpace(tag.Value))
            .Select(tag => $" {tag.Key}={tag.Value}"));
    }

    /// <summary>
    /// Formats one tag value for display as trimmed invariant text, shortening path-like values and quoting values that
    /// contain whitespace.
    /// </summary>
    private static string FormatTagValue(string key, object? value)
    {
        string formattedValue = Convert.ToString(value, CultureInfo.InvariantCulture)?.Replace(Environment.NewLine, " ").Trim() ?? string.Empty;
        if (key.EndsWith(".path", StringComparison.Ordinal))
        {
            formattedValue = ShortenPath(formattedValue);
        }

        return RequiresQuotes(formattedValue)
            ? $"\"{formattedValue.Replace("\"", "'")}\""
            : formattedValue;
    }

    /// <summary>
    /// Shortens a filesystem path to the last two segments so logs stay readable while preserving useful identity.
    /// </summary>
    private static string ShortenPath(string path)
    {
        string[] segments = path
            .Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Where(segment => !string.IsNullOrWhiteSpace(segment))
            .ToArray();
        if (segments.Length <= 2)
        {
            return path;
        }

        return $"...\\{string.Join('\\', segments[^2..])}";
    }

    /// <summary>
    /// Returns whether a formatted value should be quoted to keep multi-word content readable in the summary line.
    /// </summary>
    private static bool RequiresQuotes(string value)
    {
        return value.Any(ch => char.IsWhiteSpace(ch) || ch == '=' || ch == '"');
    }

    /// <summary>
    /// Formats one duration as rounded milliseconds for compact tree output.
    /// </summary>
    private static string FormatMilliseconds(TimeSpan duration)
    {
        return duration.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture);
    }
}
