using System.Text.Json;

namespace PCSearch.Visual;

public sealed record VisualSettings(bool Enabled = true);

public interface IVisualSettingsStore
{
    Task<VisualSettings> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(VisualSettings settings, CancellationToken cancellationToken = default);
}

public sealed class JsonVisualSettingsStore : IVisualSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;

    public JsonVisualSettingsStore(string path) => _path = Path.GetFullPath(path);

    public async Task<VisualSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_path))
        {
            return new VisualSettings();
        }

        try
        {
            await using FileStream stream = new(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return await JsonSerializer.DeserializeAsync<VisualSettings>(stream, JsonOptions, cancellationToken).ConfigureAwait(false)
                ?? new VisualSettings();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new VisualSettings();
        }
    }

    public async Task SaveAsync(VisualSettings settings, CancellationToken cancellationToken = default)
    {
        string? directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string temporaryPath = _path + ".tmp";
        await using (FileStream stream = new(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.Flush(true);
        }

        File.Move(temporaryPath, _path, true);
    }
}
