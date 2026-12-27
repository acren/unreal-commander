using System;
using System.Linq;
using System.Reflection;
using LocalAutomation.Runtime;

namespace LocalAutomation.Extensions.Abstractions;

/// <summary>
/// Builds target descriptors from attributed runtime target types so extensions do not need to maintain manual target
/// lists by hand.
/// </summary>
public static class TargetDescriptorRegistration
{
    /// <summary>
    /// Registers all discoverable targets from the provided assembly into the supplied extension registry.
    /// </summary>
    public static void RegisterTargetsFromAssembly(IExtensionRegistry registry, IExtensionModule module, Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(assembly);

        /* Explicit attributes are the opt-in boundary for user-visible targets, so supporting runtime helper types can
           live beside real targets in the same assembly without being registered accidentally. */
        foreach (Type targetType in assembly.GetTypes().Where(IsDiscoverableTargetType).OrderBy(type => type.Name, StringComparer.Ordinal))
        {
            string? displayName = targetType.GetCustomAttribute<TargetAttribute>(inherit: false)!.DisplayName;
            registry.RegisterTarget(new TargetDescriptor(
                id: BuildTargetId(module, targetType),
                displayName: string.IsNullOrWhiteSpace(displayName) ? targetType.Name : displayName,
                targetType: targetType));
        }
    }

    /// <summary>
    /// Returns whether one reflected runtime target type is eligible for descriptor auto-registration.
    /// </summary>
    private static bool IsDiscoverableTargetType(Type targetType)
    {
        /* Hosts and path factories create targets through the default Activator path today, so discoverable target types
           must keep a public constructor that accepts the serialized target path. */
        return !targetType.IsAbstract
            && targetType.IsPublic
            && typeof(IOperationTarget).IsAssignableFrom(targetType)
            && targetType.GetConstructor(new[] { typeof(string) }) != null
            && targetType.IsDefined(typeof(TargetAttribute), inherit: false);
    }

    /// <summary>
    /// Builds the stable target identifier from the owning module id and runtime type name to avoid repeating descriptor
    /// strings on every annotated target class.
    /// </summary>
    private static TargetTypeId BuildTargetId(IExtensionModule module, Type targetType)
    {
        return new TargetTypeId($"{module.Id}.{targetType.Name.ToLowerInvariant()}");
    }
}
