using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LocalAutomation.Persistence;

/// <summary>
/// Provides reusable JSON file persistence so apps can centralize file I/O while keeping state-specific serialization
/// rules outside the store.
/// </summary>
public sealed class JsonFileStateStore<TState> where TState : class, new()
{
    private readonly Func<JsonSerializer> _createSerializer;
    private readonly string _filePath;

    /// <summary>
    /// Creates a JSON-backed state store for a single file path.
    /// </summary>
    public JsonFileStateStore(string filePath, Func<JsonSerializer> createSerializer)
    {
        _filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        _createSerializer = createSerializer ?? throw new ArgumentNullException(nameof(createSerializer));
    }

    /// <summary>
    /// Loads state from disk, falling back to a default instance when the file is missing or load fails.
    /// </summary>
    public TState Load()
    {
        if (!File.Exists(_filePath))
        {
            return new TState();
        }

        try
        {
            JToken jsonToken = JToken.Parse(File.ReadAllText(_filePath));
            return jsonToken.ToObject<TState>(_createSerializer()) ?? new TState();
        }
        catch (Exception)
        {
            // An unreadable or malformed file loads as the default state.
            return new TState();
        }
    }

    /// <summary>
    /// Saves state atomically at the string level so serialization failures do not leave a partially written file.
    /// </summary>
    public void Save(TState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        StringBuilder stringBuilder = new();
        using StringWriter stringWriter = new(stringBuilder);
        using JsonTextWriter writer = new(stringWriter)
        {
            Formatting = Formatting.Indented
        };

        JsonSerializer serializer = _createSerializer();
        serializer.Serialize(writer, state);

        string directoryPath = Path.GetDirectoryName(_filePath) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(directoryPath))
        {
            Directory.CreateDirectory(directoryPath);
        }

        File.WriteAllText(_filePath, stringBuilder.ToString());
    }
}
