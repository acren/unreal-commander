using System;
using System.Collections;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using LocalAutomation.Runtime;
using PropertyModels.Collections;
using PropertyModels.ComponentModel.DataAnnotations;

namespace LocalAutomation.Avalonia.Controls;

/// <summary>
/// Registers Avalonia-specific descriptor translation once so every property grid can consume shared runtime metadata
/// without view-model wrappers or control-specific adaptation.
/// </summary>
public static class PropertyGridTypeDescriptorRegistrar
{
    private static bool _registered;

    /// <summary>
    /// Registers the global descriptor provider used by Avalonia property grids.
    /// </summary>
    public static void Register()
    {
        if (_registered)
        {
            return;
        }

        TypeDescriptor.AddProviderTransparent(new LocalAutomationMetadataTypeDescriptionProvider(TypeDescriptor.GetProvider(typeof(object))), typeof(object));
        _registered = true;
    }

    /// <summary>
    /// Adds Avalonia property-grid path browsing attributes to any property descriptors that expose shared path editor
    /// metadata from the runtime layer.
    /// </summary>
    private sealed class LocalAutomationMetadataTypeDescriptionProvider : TypeDescriptionProvider
    {
        /// <summary>
        /// Creates one provider layered on top of the previously registered descriptor provider.
        /// </summary>
        public LocalAutomationMetadataTypeDescriptionProvider(TypeDescriptionProvider parent)
            : base(parent)
        {
        }

        /// <summary>
        /// Returns a descriptor wrapper that injects Avalonia property-grid attributes when shared metadata requires it.
        /// </summary>
        public override ICustomTypeDescriptor GetTypeDescriptor(Type objectType, object? instance)
        {
            return new LocalAutomationMetadataTypeDescriptor(base.GetTypeDescriptor(objectType, instance) ?? EmptyTypeDescriptor.Instance);
        }
    }

    /// <summary>
    /// Wraps the parent descriptor so only properties carrying shared path metadata get augmented UI attributes.
    /// </summary>
    private sealed class LocalAutomationMetadataTypeDescriptor : CustomTypeDescriptor
    {
        /// <summary>
        /// Creates one path-aware descriptor wrapper around the upstream descriptor.
        /// </summary>
        public LocalAutomationMetadataTypeDescriptor(ICustomTypeDescriptor parent)
            : base(parent)
        {
        }

        /// <summary>
        /// Returns the translated property descriptor list for callers that do not supply explicit attribute filters.
        /// </summary>
        public override PropertyDescriptorCollection GetProperties()
        {
            return GetProperties(Array.Empty<Attribute>());
        }

        /// <summary>
        /// Returns the translated property descriptor list while preserving all existing descriptor behavior.
        /// </summary>
        public override PropertyDescriptorCollection GetProperties(Attribute[]? attributes)
        {
            PropertyDescriptorCollection baseProperties = base.GetProperties(attributes);
            PropertyDescriptor[] translatedProperties = baseProperties.Cast<PropertyDescriptor>()
                .Select(static descriptor => WrapIfNeeded(descriptor))
                .ToArray();
            return new PropertyDescriptorCollection(translatedProperties, true);
        }

        /// <summary>
        /// Returns the original descriptor when no path metadata is present, or a wrapped descriptor when Avalonia UI
        /// attributes need to be layered onto the shared runtime metadata.
        /// </summary>
        private static PropertyDescriptor WrapIfNeeded(PropertyDescriptor descriptor)
        {
            PropertyDescriptor translatedDescriptor = descriptor;

            ChoiceCollectionSourceAttribute? choiceCollectionSource = descriptor.Attributes.OfType<ChoiceCollectionSourceAttribute>().FirstOrDefault();
            if (choiceCollectionSource != null)
            {
                translatedDescriptor = ChoiceCollectionPropertyDescriptorFactory.Create(translatedDescriptor, choiceCollectionSource);
            }

            PathEditorAttribute? pathEditor = descriptor.Attributes.OfType<PathEditorAttribute>().FirstOrDefault();
            if (pathEditor == null)
            {
                return translatedDescriptor;
            }

            PathBrowsableType pickerType = pathEditor.Kind == PathEditorKind.Directory
                ? PathBrowsableType.Directory
                : PathBrowsableType.File;

            return new AttributeMergingPropertyDescriptor(
                translatedDescriptor,
                new PathBrowsableAttribute(pickerType, false)
                {
                    Title = pathEditor.Title
                });
        }
    }

    /// <summary>
    /// Creates strongly typed checklist property descriptors from neutral runtime choice metadata.
    /// </summary>
    private static class ChoiceCollectionPropertyDescriptorFactory
    {
        /// <summary>
        /// Creates a checklist-backed descriptor for one collection property.
        /// </summary>
        public static PropertyDescriptor Create(PropertyDescriptor descriptor, ChoiceCollectionSourceAttribute choiceCollectionSource)
        {
            Type itemType = TryGetChoiceItemType(descriptor.PropertyType)
                ?? throw new InvalidOperationException($"Property '{descriptor.ComponentType.FullName}.{descriptor.Name}' must expose a generic collection type to use {nameof(ChoiceCollectionSourceAttribute)}.");

            Type descriptorType = typeof(ChoiceCollectionPropertyDescriptor<>).MakeGenericType(itemType);
            return (PropertyDescriptor)Activator.CreateInstance(descriptorType, descriptor, choiceCollectionSource)!;
        }

        /// <summary>
        /// Extracts the collection item type from a supported generic collection property.
        /// </summary>
        private static Type? TryGetChoiceItemType(Type propertyType)
        {
            if (propertyType.IsArray)
            {
                return propertyType.GetElementType();
            }

            if (propertyType.GetGenericArguments() is [Type itemType])
            {
                return itemType;
            }

            Type? genericEnumerable = propertyType.GetInterfaces()
                .FirstOrDefault(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>));
            return genericEnumerable?.GetGenericArguments()[0];
        }
    }

    /// <summary>
    /// Projects a choice-backed selection property into a PropertyModels checked-list while keeping the runtime option
    /// property as the source of truth for command preview, validation, and persistence.
    /// </summary>
    private sealed class ChoiceCollectionPropertyDescriptor<T> : AttributeMergingPropertyDescriptor
    {
        private readonly ConditionalWeakTable<object, ChoiceCollectionBinding<T>> _bindings = new();
        private readonly IChoiceCollectionSource _source;

        /// <summary>
        /// Creates one checklist-backed descriptor around the original runtime selection property.
        /// </summary>
        public ChoiceCollectionPropertyDescriptor(PropertyDescriptor inner, ChoiceCollectionSourceAttribute choiceCollectionSource)
            : base(inner)
        {
            _source = CreateSource(choiceCollectionSource);
        }

        /// <summary>
        /// Returns the current checklist projection for the provided runtime component.
        /// </summary>
        public override object? GetValue(object? component)
        {
            return component == null ? null : GetBinding(component).CheckedList;
        }

        /// <summary>
        /// Keeps the checklist editor writable even when the underlying collection property itself is getter-only.
        /// </summary>
        public override bool IsReadOnly => false;

        /// <summary>
        /// Exposes the PropertyModels checked-list type so the generic property grid picks its checklist editor.
        /// </summary>
        public override Type PropertyType => typeof(CheckedList<T>);

        /// <summary>
        /// Replaces the current checklist projection and synchronizes its selected items back into the runtime property
        /// so downstream runtime notifications stay intact.
        /// </summary>
        public override void SetValue(object? component, object? value)
        {
            if (component == null)
            {
                return;
            }

            if (value is not CheckedList<T> checkedList)
            {
                throw new ArgumentException($"Property '{ComponentType.FullName}.{Name}' expects a value of type {typeof(CheckedList<T>).FullName}.", nameof(value));
            }

            GetBinding(component).ReplaceCheckedList(checkedList);
            OnValueChanged(component, EventArgs.Empty);
        }

        /// <summary>
        /// Creates the choice source declared by the runtime attribute and validates its contract once.
        /// </summary>
        private static IChoiceCollectionSource CreateSource(ChoiceCollectionSourceAttribute choiceCollectionSource)
        {
            if (!typeof(IChoiceCollectionSource).IsAssignableFrom(choiceCollectionSource.SourceType))
            {
                throw new InvalidOperationException($"Choice source '{choiceCollectionSource.SourceType.FullName}' must implement {nameof(IChoiceCollectionSource)}.");
            }

            return (IChoiceCollectionSource)Activator.CreateInstance(choiceCollectionSource.SourceType)!;
        }

        /// <summary>
        /// Returns the cached binding for one live component instance so checklist event handlers stay attached to the
        /// same editor object across repeated property-grid reads.
        /// </summary>
        private ChoiceCollectionBinding<T> GetBinding(object component)
        {
            return _bindings.GetValue(
                component,
                owner => new ChoiceCollectionBinding<T>(owner, Inner, _source, () => OnValueChanged(owner, EventArgs.Empty)));
        }
    }

    /// <summary>
    /// Synchronizes one runtime selection property with one checked-list projection instance.
    /// </summary>
    private sealed class ChoiceCollectionBinding<T>
    {
        private readonly object _component;
        private readonly IChoiceCollectionSource _source;
        private readonly Action _raiseValueChanged;
        private readonly PropertyDescriptor _propertyDescriptor;
        private bool _synchronizingFromCheckedList;

        /// <summary>
        /// Creates a binding between one runtime selection property and one checklist editor value.
        /// </summary>
        public ChoiceCollectionBinding(object component, PropertyDescriptor propertyDescriptor, IChoiceCollectionSource source, Action raiseValueChanged)
        {
            _component = component;
            _propertyDescriptor = propertyDescriptor;
            _source = source;
            _raiseValueChanged = raiseValueChanged;
            CheckedList = CreateCheckedList();
            CheckedList.SelectionChanged += HandleSelectionChanged;

            // External writes to the runtime property refresh the cached checklist projection.
            if (_component is INotifyPropertyChanged notifyPropertyChanged)
            {
                notifyPropertyChanged.PropertyChanged += HandleOwnerPropertyChanged;
            }
        }

        /// <summary>
        /// Gets the current checked-list projection exposed to the property grid.
        /// </summary>
        public CheckedList<T> CheckedList { get; private set; }

        /// <summary>
        /// Replaces the current checked-list projection and applies its selected items back into the runtime property.
        /// </summary>
        public void ReplaceCheckedList(CheckedList<T> checkedList)
        {
            if (ReferenceEquals(CheckedList, checkedList))
            {
                return;
            }

            SwapCheckedList(checkedList);
            SyncSourceListFromCheckedList();
        }

        /// <summary>
        /// Rebuilds the checklist when the runtime property changes outside the checked-list editor so the property grid
        /// can pull a fresh projection on its next read.
        /// </summary>
        private void HandleOwnerPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_synchronizingFromCheckedList)
            {
                return;
            }

            if (!string.IsNullOrEmpty(e.PropertyName) && !string.Equals(e.PropertyName, _propertyDescriptor.Name, StringComparison.Ordinal))
            {
                return;
            }

            SwapCheckedList(CreateCheckedList());
            _raiseValueChanged();
        }

        /// <summary>
        /// Moves the selection subscription to a new checklist projection, so only edits to the current projection update
        /// the runtime property.
        /// </summary>
        private void SwapCheckedList(CheckedList<T> checkedList)
        {
            CheckedList.SelectionChanged -= HandleSelectionChanged;
            CheckedList = checkedList;
            CheckedList.SelectionChanged += HandleSelectionChanged;
        }

        /// <summary>
        /// Applies checklist selection edits back into the runtime property so the owning option set can raise its
        /// normal property-change notifications.
        /// </summary>
        private void HandleSelectionChanged(object? sender, EventArgs e)
        {
            SyncSourceListFromCheckedList();
        }

        /// <summary>
        /// Creates a checked-list projection from the current source choices and selected runtime values.
        /// </summary>
        private CheckedList<T> CreateCheckedList()
        {
            T[] availableChoices = _source.GetChoices(_component, _propertyDescriptor.Name).Cast<T>().ToArray();
            T[] selectedChoices = (_propertyDescriptor.GetValue(_component) as IEnumerable)?.Cast<T>().ToArray() ?? Array.Empty<T>();
            return new CheckedList<T>(availableChoices, selectedChoices);
        }

        /// <summary>
        /// Copies the currently checked items into the runtime selection property while suppressing the mirror refresh
        /// that would otherwise rebuild the checklist in the middle of a user edit.
        /// </summary>
        private void SyncSourceListFromCheckedList()
        {
            _synchronizingFromCheckedList = true;
            try
            {
                object replacementValue = CreateReplacementValue(CheckedList.Items.Cast<T>().ToArray());
                _propertyDescriptor.SetValue(_component, replacementValue);
            }
            finally
            {
                _synchronizingFromCheckedList = false;
            }
        }

        /// <summary>
        /// Creates the property value shape expected by the runtime option model from the checked-list selection.
        /// </summary>
        private object CreateReplacementValue(T[] selectedItems)
        {
            if (_propertyDescriptor.PropertyType.IsAssignableFrom(typeof(T[])))
            {
                return selectedItems;
            }

            throw new InvalidOperationException($"Property '{_propertyDescriptor.ComponentType.FullName}.{_propertyDescriptor.Name}' must be assignable from {typeof(T[]).FullName} to use {nameof(ChoiceCollectionSourceAttribute)}.");
        }
    }

    /// <summary>
    /// Provides a concrete empty descriptor for the rare case where the upstream provider returns null.
    /// </summary>
    private sealed class EmptyTypeDescriptor : CustomTypeDescriptor
    {
        /// <summary>
        /// Gets the shared empty descriptor instance.
        /// </summary>
        public static EmptyTypeDescriptor Instance { get; } = new();
    }

    /// <summary>
    /// Layers extra Avalonia-only attributes on top of an existing descriptor while delegating all value access and
    /// editing behavior to the original property implementation. Derived descriptors override only what they change.
    /// </summary>
    private class AttributeMergingPropertyDescriptor : PropertyDescriptor
    {
        /// <summary>
        /// Creates a wrapper that preserves the original descriptor behavior and appends extra UI attributes.
        /// </summary>
        public AttributeMergingPropertyDescriptor(PropertyDescriptor inner, params Attribute[] extraAttributes)
            : base(inner, extraAttributes)
        {
            Inner = inner;
        }

        /// <summary>
        /// Gets the original property descriptor.
        /// </summary>
        protected PropertyDescriptor Inner { get; }

        public override bool CanResetValue(object component) => Inner.CanResetValue(component);
        public override Type ComponentType => Inner.ComponentType;
        public override object? GetValue(object? component) => Inner.GetValue(component);
        public override bool IsReadOnly => Inner.IsReadOnly;
        public override Type PropertyType => Inner.PropertyType;
        public override void ResetValue(object component) => Inner.ResetValue(component);
        public override void SetValue(object? component, object? value) => Inner.SetValue(component, value);
        public override bool ShouldSerializeValue(object component) => Inner.ShouldSerializeValue(component);
    }
}
