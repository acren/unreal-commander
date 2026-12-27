using System;
using Microsoft.Extensions.Logging;

namespace TestUtilities;

/// <summary>
/// Builds one shared MEL logger factory for test assemblies without taking ownership of the product's global logging
/// bootstrap.
/// </summary>
public static class TestLoggingBootstrap
{
    /// <summary>
    /// Gets the shared test logger factory. The type initializer creates it once so tests can request ordinary MEL
    /// loggers without mutating or depending on application-layer bootstrap ownership.
    /// </summary>
    public static ILoggerFactory LoggerFactory { get; } = Microsoft.Extensions.Logging.LoggerFactory.Create(builder =>
    {
        builder.SetMinimumLevel(LogLevel.Debug);
        builder.AddConsole();
    });
}
