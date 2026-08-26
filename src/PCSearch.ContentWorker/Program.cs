using System.Globalization;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using PCSearch.Content;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
return await RunAsync(args).ConfigureAwait(false);

static async Task<int> RunAsync(string[] arguments)
{
    var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    if (arguments.Contains("--serve", StringComparer.OrdinalIgnoreCase))
    {
        return await RunServerAsync(arguments, jsonOptions).ConfigureAwait(false);
    }

    try
    {
        if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem)
        {
            return await WriteAsync(
                new ContentWorkerResponse(false, null, "system_account_forbidden", "Content extraction is disabled under LocalSystem.", LocalContentExtractor.Version),
                jsonOptions).ConfigureAwait(false);
        }

        string path = ReadValue(arguments, "--path") ?? throw new ArgumentException("A source path is required.");
        long maximumFileBytes = ParseLong(ReadValue(arguments, "--max-file-bytes"), 32L * 1024 * 1024);
        int maximumCharacters = checked((int)ParseLong(ReadValue(arguments, "--max-characters"), 2_000_000));
        var file = new FileInfo(Path.GetFullPath(path));
        if (!file.Exists)
        {
            return await WriteAsync(
                new ContentWorkerResponse(false, null, "file_missing", "The source file no longer exists.", LocalContentExtractor.Version),
                jsonOptions).ConfigureAwait(false);
        }

        if (file.Length > maximumFileBytes)
        {
            return await WriteAsync(
                new ContentWorkerResponse(false, null, "file_too_large", "The source exceeds the configured extraction limit.", LocalContentExtractor.Version),
                jsonOptions).ConfigureAwait(false);
        }

        var extractor = new LocalContentExtractor();
        string text = await extractor.ExtractAsync(file.FullName, maximumCharacters).ConfigureAwait(false);
        return await WriteAsync(
            new ContentWorkerResponse(true, text, null, null, LocalContentExtractor.Version),
            jsonOptions).ConfigureAwait(false);
    }
    catch (UnauthorizedAccessException exception)
    {
        return await WriteAsync(
            new ContentWorkerResponse(false, null, "access_denied", Limit(exception.Message), LocalContentExtractor.Version),
            jsonOptions).ConfigureAwait(false);
    }
    catch (IOException exception)
    {
        return await WriteAsync(
            new ContentWorkerResponse(false, null, "io_error", Limit(exception.Message), LocalContentExtractor.Version),
            jsonOptions).ConfigureAwait(false);
    }
    catch (Exception exception) when (exception is not OutOfMemoryException)
    {
        return await WriteAsync(
            new ContentWorkerResponse(false, null, "corrupt_or_unsupported", Limit(exception.Message), LocalContentExtractor.Version),
            jsonOptions).ConfigureAwait(false);
    }
}

static async Task<int> RunServerAsync(string[] arguments, JsonSerializerOptions jsonOptions)
{
    if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem)
    {
        return 3;
    }

    long maximumFileBytes = ParseLong(ReadValue(arguments, "--max-file-bytes"), 32L * 1024 * 1024);
    int maximumCharacters = checked((int)ParseLong(ReadValue(arguments, "--max-characters"), 2_000_000));
    string? line;
    while ((line = await Console.In.ReadLineAsync().ConfigureAwait(false)) is not null)
    {
        ContentWorkerResponse response;
        try
        {
            ContentWorkerRequest request = JsonSerializer.Deserialize<ContentWorkerRequest>(line, jsonOptions)
                ?? throw new JsonException("The request was empty.");
            response = await ExtractAsync(request.Path, maximumFileBytes, maximumCharacters).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            response = new ContentWorkerResponse(false, null, "invalid_request", Limit(exception.Message), LocalContentExtractor.Version);
        }

        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(response, jsonOptions)).ConfigureAwait(false);
        await Console.Out.FlushAsync().ConfigureAwait(false);
    }

    return 0;
}

static async Task<ContentWorkerResponse> ExtractAsync(string path, long maximumFileBytes, int maximumCharacters)
{
    try
    {
        var file = new FileInfo(Path.GetFullPath(path));
        if (!file.Exists)
        {
            return new ContentWorkerResponse(false, null, "file_missing", "The source file no longer exists.", LocalContentExtractor.Version);
        }

        if (file.Length > maximumFileBytes)
        {
            return new ContentWorkerResponse(false, null, "file_too_large", "The source exceeds the configured extraction limit.", LocalContentExtractor.Version);
        }

        var extractor = new LocalContentExtractor();
        string text = await extractor.ExtractAsync(file.FullName, maximumCharacters).ConfigureAwait(false);
        return new ContentWorkerResponse(true, text, null, null, LocalContentExtractor.Version);
    }
    catch (UnauthorizedAccessException exception)
    {
        return new ContentWorkerResponse(false, null, "access_denied", Limit(exception.Message), LocalContentExtractor.Version);
    }
    catch (IOException exception)
    {
        return new ContentWorkerResponse(false, null, "io_error", Limit(exception.Message), LocalContentExtractor.Version);
    }
    catch (Exception exception) when (exception is not OutOfMemoryException)
    {
        return new ContentWorkerResponse(false, null, "corrupt_or_unsupported", Limit(exception.Message), LocalContentExtractor.Version);
    }
}

static async Task<int> WriteAsync(ContentWorkerResponse response, JsonSerializerOptions options)
{
    await Console.Out.WriteAsync(JsonSerializer.Serialize(response, options)).ConfigureAwait(false);
    return response.Success ? 0 : 2;
}

static string? ReadValue(IReadOnlyList<string> arguments, string name)
{
    for (int index = 0; index + 1 < arguments.Count; index++)
    {
        if (string.Equals(arguments[index], name, StringComparison.OrdinalIgnoreCase))
        {
            return arguments[index + 1];
        }
    }

    return null;
}

static long ParseLong(string? value, long fallback) =>
    long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed) && parsed > 0 ? parsed : fallback;

static string Limit(string value) => value[..Math.Min(value.Length, 512)];
