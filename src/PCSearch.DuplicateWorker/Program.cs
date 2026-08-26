using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using System.Text.Json;
using PCSearch.Core.Models;
using PCSearch.Duplicates;

return await RunAsync(args).ConfigureAwait(false);

static async Task<int> RunAsync(string[] arguments)
{
    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem)
    {
        return await WriteAsync(
            new DuplicateHashWorkerResponse(false, null, 0, DuplicateHashCapabilities.Version, "system_account_forbidden", "Duplicate hashing is disabled under LocalSystem."),
            options).ConfigureAwait(false);
    }

    try
    {
        try
        {
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (InvalidOperationException)
        {
        }

        string path = ReadValue(arguments, "--path") ?? throw new ArgumentException("A source path is required.");
        string kindValue = ReadValue(arguments, "--kind") ?? "quick";
        DuplicateHashKind kind = string.Equals(kindValue, "full", StringComparison.OrdinalIgnoreCase)
            ? DuplicateHashKind.Full
            : DuplicateHashKind.Quick;
        long expectedSize = ParseLong(ReadValue(arguments, "--expected-size"));
        long expectedModifiedTicks = ParseLong(ReadValue(arguments, "--expected-modified-ticks"));
        DuplicateHashWorkerResponse response = await DuplicateFileHasher.ComputeAsync(
            new DuplicateHashWorkerRequest(path, kind, expectedSize, expectedModifiedTicks)).ConfigureAwait(false);
        return await WriteAsync(response, options).ConfigureAwait(false);
    }
    catch (Exception exception) when (exception is not OutOfMemoryException)
    {
        return await WriteAsync(
            new DuplicateHashWorkerResponse(false, null, 0, DuplicateHashCapabilities.Version, "invalid_request", Limit(exception.Message)),
            options).ConfigureAwait(false);
    }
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

static long ParseLong(string? value) =>
    long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) && parsed >= 0
        ? parsed
        : throw new ArgumentException("A non-negative integer was required.");

static async Task<int> WriteAsync(DuplicateHashWorkerResponse response, JsonSerializerOptions options)
{
    await Console.Out.WriteAsync(JsonSerializer.Serialize(response, options)).ConfigureAwait(false);
    return response.Success ? 0 : 2;
}

static string Limit(string value) => value[..Math.Min(value.Length, 512)];
