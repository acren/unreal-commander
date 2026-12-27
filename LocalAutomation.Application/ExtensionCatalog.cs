using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using LocalAutomation.Extensions.Abstractions;

namespace LocalAutomation.Application;

/// <summary>
/// Stores registered extension modules and their contributed descriptors for use by application services and UI
/// hosts.
/// </summary>
public sealed class ExtensionCatalog : IExtensionRegistry
{
    private readonly Dictionary<Assembly, string> _assemblyOwners = new();
    private readonly List<ContextActionDescriptor> _contextActions = new();
    private IExtensionModule? _currentRegisteringModule;
    private readonly List<IExtensionModule> _modules = new();
    private readonly List<IOptionEditorAdapter> _optionEditorAdapters = new();
    private readonly List<ISettingValueConverter> _settingValueConverters = new();
    private readonly List<OperationDescriptor> _operations = new();
    private readonly List<TargetDescriptor> _targets = new();
    private readonly List<ITargetFactory> _targetFactories = new();

    /// <summary>
    /// Gets the registered extension modules in registration order.
    /// </summary>
    public IReadOnlyList<IExtensionModule> Modules => _modules;

    /// <summary>
    /// Gets the registered target descriptors.
    /// </summary>
    public IReadOnlyList<TargetDescriptor> TargetDescriptors => _targets;

    /// <summary>
    /// Gets the registered operation descriptors.
    /// </summary>
    public IReadOnlyList<OperationDescriptor> OperationDescriptors => _operations;

    /// <summary>
    /// Gets the registered target factories.
    /// </summary>
    public IReadOnlyList<ITargetFactory> TargetFactories => _targetFactories;

    /// <summary>
    /// Gets the registered target context actions.
    /// </summary>
    public IReadOnlyList<ContextActionDescriptor> ContextActions => _contextActions;

    /// <summary>
    /// Gets the registered option editor adapters.
    /// </summary>
    public IReadOnlyList<IOptionEditorAdapter> OptionEditorAdapters => _optionEditorAdapters;

    /// <summary>
    /// Gets the registered setting value converters.
    /// </summary>
    public IReadOnlyList<ISettingValueConverter> SettingValueConverters => _settingValueConverters;

    /// <summary>
    /// Registers a module once and lets it contribute its descriptors through the shared registry interface.
    /// </summary>
    public void RegisterModule(IExtensionModule module)
    {
        ArgumentNullException.ThrowIfNull(module);

        // Duplicate module registration would duplicate the module's contributed descriptors.
        if (_modules.Any(existingModule => string.Equals(existingModule.Id, module.Id, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Extension module '{module.Id}' is already registered.");
        }

        _currentRegisteringModule = module;
        try
        {
            /* Attributed targets and operations share the same declared descriptor assemblies by default, which keeps the
               extension contract small while still allowing modules to relocate descriptor-bearing types away from the
               module assembly itself. */
            foreach (Assembly descriptorAssembly in module.GetDescriptorAssemblies())
            {
                TargetDescriptorRegistration.RegisterTargetsFromAssembly(this, module, descriptorAssembly);
                OperationDescriptorRegistration.RegisterOperationsFromAssembly(this, module, descriptorAssembly);
            }

            module.Register(this);
        }
        finally
        {
            _currentRegisteringModule = null;
        }

        _modules.Add(module);
    }

    /// <summary>
    /// Returns the module id that contributed the provided assembly when one is known.
    /// </summary>
    public string? GetOwningModuleId(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        return _assemblyOwners.GetValueOrDefault(assembly);
    }

    /// <summary>
    /// Registers a target descriptor after checking that its identifier is unique.
    /// </summary>
    public void RegisterTarget(TargetDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        Register(descriptor, _targets, static item => item.Id, descriptor.TargetType.Assembly);
    }

    /// <summary>
    /// Registers an operation descriptor after checking that its identifier is unique.
    /// </summary>
    public void RegisterOperation(OperationDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        Register(descriptor, _operations, static item => item.Id, descriptor.OperationType.Assembly);
    }

    /// <summary>
    /// Registers a target factory after checking that its identifier is unique.
    /// </summary>
    public void RegisterTargetFactory(ITargetFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        Register(factory, _targetFactories, static item => item.Id, factory.GetType().Assembly);
    }

    /// <summary>
    /// Registers a context action after checking that its identifier is unique.
    /// </summary>
    public void RegisterContextAction(ContextActionDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        Register(descriptor, _contextActions, static item => item.Id, descriptor.TargetType.Assembly);
    }

    /// <summary>
    /// Registers an option editor adapter after checking that its identifier is unique.
    /// </summary>
    public void RegisterOptionEditorAdapter(IOptionEditorAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        Register(adapter, _optionEditorAdapters, static item => item.Id, adapter.GetType().Assembly);
    }

    /// <summary>
    /// Registers a setting value converter after checking that its identifier is unique.
    /// </summary>
    public void RegisterSettingValueConverter(ISettingValueConverter converter)
    {
        ArgumentNullException.ThrowIfNull(converter);
        Register(converter, _settingValueConverters, static item => item.Id, converter.GetType().Assembly);
    }

    /// <summary>
    /// Adds one contribution to its descriptor category and records the owner of its assembly. Rejects a duplicate
    /// identifier inside the category so lookup remains deterministic.
    /// </summary>
    private void Register<T, TId>(T item, List<T> items, Func<T, TId> getId, Assembly assembly)
        where TId : notnull
    {
        TId id = getId(item);
        if (items.Any(existingItem => EqualityComparer<TId>.Default.Equals(getId(existingItem), id)))
        {
            throw new InvalidOperationException($"A descriptor with id '{id}' is already registered.");
        }

        items.Add(item);
        RecordAssemblyOwner(assembly);
    }

    /// <summary>
    /// Associates the currently registering module with a contributed assembly so later services can derive stable
    /// ownership metadata for generated keys.
    /// </summary>
    private void RecordAssemblyOwner(Assembly assembly)
    {
        if (_currentRegisteringModule == null)
        {
            return;
        }

        if (_assemblyOwners.TryGetValue(assembly, out string? existingModuleId)
            && !string.Equals(existingModuleId, _currentRegisteringModule.Id, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Assembly '{assembly.GetName().Name}' is already owned by module '{existingModuleId}' and cannot also be owned by '{_currentRegisteringModule.Id}'.");
        }

        _assemblyOwners[assembly] = _currentRegisteringModule.Id;
    }
}
