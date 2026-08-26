using System.Text.Json;

namespace PCSearch.Face;

public sealed record FaceSettings(
    FaceIndexScope Scope = FaceIndexScope.SelectedFolders,
    IReadOnlyList<string>? IncludedFolders = null,
    IReadOnlyList<string>? ExcludedFolders = null,
    float SearchThreshold = LocalFaceCapabilities.DefaultSearchThreshold)
{
    public IReadOnlyList<string> EffectiveIncludedFolders => IncludedFolders ?? [];
    public IReadOnlyList<string> EffectiveExcludedFolders => ExcludedFolders ?? [];
    public float EffectiveSearchThreshold => Math.Clamp(SearchThreshold, 0.35f, 0.95f);
}

public interface IFaceSettingsStore
{
    Task<FaceSettings> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(FaceSettings settings, CancellationToken cancellationToken = default);
}

public sealed class JsonFaceSettingsStore(string path) : IFaceSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path = Path.GetFullPath(path);

    public async Task<FaceSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_path)) return new FaceSettings();
        try
        {
            await using FileStream stream = new(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return await JsonSerializer.DeserializeAsync<FaceSettings>(stream, JsonOptions, cancellationToken).ConfigureAwait(false)
                ?? new FaceSettings();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        { return new FaceSettings(); }
    }

    public async Task SaveAsync(FaceSettings settings, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temporary = _path + ".tmp";
        await using (FileStream stream = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096,
            FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false); stream.Flush(true);
        }
        File.Move(temporary, _path, true);
    }
}
