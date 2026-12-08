using System.Text.Json;
using System.Text.Json.Serialization;

namespace LymdunetteBot.Services.ModelDetector;

internal sealed class ModelDetectorState {
    [JsonRequired]
    public int Version { get; init; } = 1;

    public HashSet<string> SeenCanonicalKeys { get; set; } = new(StringComparer.Ordinal);

    public Dictionary<string, SourceMonitorState> Sources { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class SourceMonitorState {
    public bool Initialized { get; set; }
    public string? ETag { get; set; }
    public DateTimeOffset? LastCheckedUtc { get; set; }
    public DateTimeOffset? LastSuccessUtc { get; set; }
    public HashSet<string> SeenRawIds { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class ModelDetectorStateStore(string statePath) {
    static readonly JsonSerializerOptions serializerOptions = new() {
        WriteIndented = true
    };

    readonly string _statePath = Path.GetFullPath(statePath);

    internal string StatePath => _statePath;

    internal async Task<ModelDetectorState> LoadAsync(CancellationToken cancellationToken) {
        if (!File.Exists(_statePath)) {
            return new ModelDetectorState();
        }

        string json = await File.ReadAllTextAsync(_statePath, cancellationToken);
        ModelDetectorState? state = JsonSerializer.Deserialize<ModelDetectorState>(json);
        if (state == null || state.Version != 1) {
            throw new InvalidDataException($"Invalid model detector state file: {_statePath}");
        }

        state.SeenCanonicalKeys = state.SeenCanonicalKeys != null
            ? new HashSet<string>(state.SeenCanonicalKeys, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        var normalizedSources = new Dictionary<string, SourceMonitorState>(StringComparer.Ordinal);
        if (state.Sources != null) {
            foreach ((string key, SourceMonitorState sourceState) in state.Sources) {
                sourceState.SeenRawIds = sourceState.SeenRawIds != null
                    ? new HashSet<string>(sourceState.SeenRawIds, StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal);
                normalizedSources[key] = sourceState;
            }
        }

        state.Sources = normalizedSources;
        return state;
    }

    internal async Task SaveAsync(ModelDetectorState state, CancellationToken cancellationToken) {
        string? directory = Path.GetDirectoryName(_statePath);
        if (!string.IsNullOrWhiteSpace(directory)) {
            Directory.CreateDirectory(directory);
        }

        string temporaryPath = _statePath + ".tmp";
        try {
            string json = JsonSerializer.Serialize(state, serializerOptions);
            await File.WriteAllTextAsync(temporaryPath, json, cancellationToken);
            File.Move(temporaryPath, _statePath, overwrite: true);
        } finally {
            if (File.Exists(temporaryPath)) {
                File.Delete(temporaryPath);
            }
        }
    }
}
