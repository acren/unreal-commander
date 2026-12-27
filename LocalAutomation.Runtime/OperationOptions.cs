using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

#nullable enable

namespace LocalAutomation.Runtime;

/// <summary>
/// Provides the shared runtime model for a configurable option set.
/// </summary>
[TypeConverter(typeof(ExpandableObjectConverter))]
public abstract class OperationOptions : ObservableObject, IComparable<OperationOptions>
{
    // Keeps the reflected copyable properties of each option type so repeated clones do not reflect again.
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> ClonePropertiesCache = new();
    private static readonly JsonSerializer CloneSerializer = JsonSerializer.CreateDefault();

    private IOperationTarget? _operationTarget;

    /// <summary>
    /// Gets the sort index used to order option groups in the UI.
    /// </summary>
    [Browsable(false)]
    [JsonIgnore]
    public virtual int SortIndex => 0;

    /// <summary>
    /// Gets the default user-facing name for the option group.
    /// </summary>
    [Browsable(false)]
    [JsonIgnore]
    public virtual string Name
    {
        get
        {
            string name = GetType().Name.Replace("Options", string.Empty);
            return TypeNameFormatter.SplitWordsByUppercase(name);
        }
    }

    /// <summary>
    /// Gets or sets the target currently associated with this option set.
    /// </summary>
    [Browsable(false)]
    [JsonIgnore]
    public IOperationTarget? OperationTarget
    {
        get => _operationTarget;
        set
        {
            SetProperty(ref _operationTarget, value);
        }
    }

    /// <summary>
    /// Creates a detached clone of the option set so preview/runtime child parameter copies do not inherit live UI
    /// event subscriptions.
    /// </summary>
    public OperationOptions Clone()
    {
        OperationOptions clone = (OperationOptions)Activator.CreateInstance(GetType())!;
        foreach (PropertyInfo property in GetCloneProperties(GetType()))
        {
            // A JSON round trip detaches nested reference values, such as collections, from this instance.
            object? value = property.GetValue(this);
            property.SetValue(clone, value == null
                ? null
                : JToken.FromObject(value, CloneSerializer).ToObject(property.PropertyType, CloneSerializer));
        }

        return clone;
    }

    /// <summary>
    /// Re-exposes toolkit property-changing notifications from within this assembly so generated option setters in
    /// downstream assemblies do not call directly into ObservableObject across assembly boundaries.
    /// </summary>
    protected new void OnPropertyChanging(PropertyChangingEventArgs e)
    {
        base.OnPropertyChanging(e);
    }

    /// <summary>
    /// Re-exposes toolkit property-changing notifications from within this assembly so generated option setters in
    /// downstream assemblies can use the string-based overload safely.
    /// </summary>
    protected new void OnPropertyChanging([CallerMemberName] string? propertyName = null)
    {
        base.OnPropertyChanging(propertyName);
    }

    /// <summary>
    /// Re-exposes toolkit property-changed notifications from within this assembly so generated option setters in
    /// downstream assemblies do not call directly into ObservableObject across assembly boundaries.
    /// </summary>
    protected new void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
    }

    /// <summary>
    /// Re-exposes toolkit property-changed notifications from within this assembly so generated option setters in
    /// downstream assemblies can use the string-based overload safely.
    /// </summary>
    protected new void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        base.OnPropertyChanged(propertyName);
    }

    /// <summary>
    /// Orders option sets first by sort index and then by display name.
    /// </summary>
    public int CompareTo(OperationOptions? other)
    {
        if (other == null)
        {
            return 1;
        }

        if (SortIndex != other.SortIndex)
        {
            return SortIndex.CompareTo(other.SortIndex);
        }

        return string.Compare(Name, other.Name, StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns the public instance properties that hold copyable option state.
    /// </summary>
    private static PropertyInfo[] GetCloneProperties(Type optionsType)
    {
        return ClonePropertiesCache.GetOrAdd(optionsType, static type => type
            .GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(static property => property.CanRead
                && property.CanWrite
                && property.GetIndexParameters().Length == 0
                && property.GetCustomAttribute<JsonIgnoreAttribute>() == null)
            .ToArray());
    }
}
