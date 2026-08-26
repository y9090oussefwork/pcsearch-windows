using System.Text.Json;

namespace PCSearch.Media;

public sealed record MediaSettings(bool Enabled = false);

public interface IMediaSettingsStore
{
    Task<MediaSettings> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(MediaSettings settings, CancellationToken cancellationToken = default);
}

public sealed class JsonMediaSettingsStore : IMediaSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;

    public JsonMediaSettingsStore(string path) => _path = Path.GetFullPath(path);

    public async Task<MediaSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_path)) return new MediaSettings();
        try
        {
            await using FileStream stream = new(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return await JsonSerializer.DeserializeAsync<MediaSettings>(stream, JsonOptions, cancellationToken).ConfigureAwait(false)
                ?? new MediaSettings();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        { return new MediaSettings(); }
    }

    public async Task SaveAsync(MediaSettings settings, CancellationToken cancellationToken = default)
    {
        string? directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        string temporaryPath = _path + ".tmp";
        await using (FileStream stream = new(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096,
            FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.Flush(true);
        }
        File.Move(temporaryPath, _path, true);
    }
}
