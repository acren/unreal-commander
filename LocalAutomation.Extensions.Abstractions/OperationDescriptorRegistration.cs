using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using LocalAutomation.Runtime;

namespace LocalAutomation.Extensions.Abstractions;

/// <summary>
/// Builds operation descriptors from attributed runtime operation types so extensions do not need to maintain manual
/// operation lists by hand.
/// </summary>
public static class OperationDescriptorRegistration
{
    /// <summary>
    /// Registers all discoverable operations from the provided assembly into the supplied extension registry.
    /// </summary>
    public static void RegisterOperationsFromAssembly(IExtensionRegistry registry, IExtensionModule module, Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(assembly);

        /* Explicit attributes are the opt-in boundary for user-visible operations, so internal helper operations stay
           invisible even when they are public and reflectable. */
        IEnumerable<OperationDescriptor> descriptors = assembly
            .GetTypes()
            .Where(IsDiscoverableOperationType)
            .Select(type => CreateDescriptor(module, type))
            .OrderBy(descriptor => descriptor.SortOrder)
            .ThenBy(descriptor => descriptor.DisplayName, StringComparer.Ordinal);
        foreach (OperationDescriptor descriptor in descriptors)
        {
            registry.RegisterOperation(descriptor);
        }
    }

    /// <summary>
    /// Builds the descriptor for one discoverable operation type. A temporary operation instance supplies the display name.
    /// </summary>
    private static OperationDescriptor CreateDescriptor(IExtensionModule module, Type operationType)
    {
        return new OperationDescriptor(
            id: BuildOperationId(module, operationType),
            displayName: Operation.CreateOperation(operationType).OperationName,
            operationType: operationType,
            supportedTargetTypes: new[] { GetSupportedTargetType(operationType) },
            sortOrder: operationType.GetCustomAttribute<OperationAttribute>(inherit: false)!.SortOrder);
    }

    /// <summary>
    /// Extracts the runtime target type from generic operation base classes such as UnrealOperation&lt;T&gt; so extensions do
    /// not need to duplicate target-compatibility inference in each module.
    /// </summary>
    private static Type GetSupportedTargetType(Type operationType)
    {
        for (Type? currentType = operationType; currentType != null; currentType = currentType.BaseType)
        {
            // Non-generic types have no generic arguments, so they never match.
            if (currentType.GetGenericArguments() is [Type targetType] && typeof(IOperationTarget).IsAssignableFrom(targetType))
            {
                return targetType;
            }
        }

        // An operation without a typed base class supports every target.
        return typeof(IOperationTarget);
    }

    /// <summary>
    /// Returns whether one reflected runtime operation type is eligible for descriptor auto-registration.
    /// </summary>
    private static bool IsDiscoverableOperationType(Type operationType)
    {
        /* The host still instantiates runtime operations through the default Activator path when building descriptors and
           when later executing by registered type, so discoverable operations must keep a public parameterless
           constructor. */
        return !operationType.IsAbstract
            && operationType.IsPublic
            && typeof(Operation).IsAssignableFrom(operationType)
            && operationType.GetConstructor(Type.EmptyTypes) != null
            && operationType.IsDefined(typeof(OperationAttribute), inherit: false);
    }

    /// <summary>
    /// Builds the stable operation identifier from the owning module id and runtime type name so attributed operations do
    /// not need to repeat their serialized identifier strings in every class declaration.
    /// </summary>
    private static OperationId BuildOperationId(IExtensionModule module, Type operationType)
    {
        return new OperationId($"{module.Id}.operation.{operationType.Name}");
    }
}
