using System;
using System.Collections.Generic;
using System.Linq;
using LocalAutomation.Extensions.Abstractions;

namespace LocalAutomation.Application;

/// <summary>
/// Exposes catalog-backed queries for operations so hosts no longer need to inspect concrete extension modules or
/// maintain their own hardcoded operation lists.
/// </summary>
public sealed class OperationCatalogService
{
    private readonly ExtensionCatalog _catalog;

    /// <summary>
    /// Creates an operation catalog service around the shared extension catalog.
    /// </summary>
    public OperationCatalogService(ExtensionCatalog catalog)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    /// <summary>
    /// Returns all registered operation descriptors in their configured sort order.
    /// </summary>
    public IReadOnlyList<OperationDescriptor> GetAllOperations()
    {
        return _catalog.OperationDescriptors
            .OrderBy(descriptor => descriptor.SortOrder)
            .ThenBy(descriptor => descriptor.DisplayName, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Returns the operations compatible with the provided target instance.
    /// </summary>
    public IReadOnlyList<OperationDescriptor> GetAvailableOperations(object? target)
    {
        // A null target is an instance of no type, so it has no available operations.
        return GetAllOperations()
            .Where(descriptor => descriptor.SupportedTargetTypes.Any(targetType => targetType.IsInstanceOfType(target)))
            .ToList();
    }
}
