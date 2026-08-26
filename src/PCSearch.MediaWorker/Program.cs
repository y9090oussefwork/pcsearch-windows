using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using NAudio.Wave;
using PCSearch.Media;
using Whisper.net;
using Whisper.net.LibraryLoader;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
return await MediaWorkerProgram.RunAsync(args).ConfigureAwait(false);

internal static class MediaWorkerProgram
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync(string[] args)
    {
        if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem)
        { await WriteAsync(Failure("system_account_forbidden", "Media transcription never runs as LocalSystem.")).ConfigureAwait(false); return 10; }
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { }
        string? model = Read(args, "--model");
        if (string.IsNullOrWhiteSpace(model) || !File.Exists(model))
        { await WriteAsync(Failure("model_missing", "The bundled transcription model is unavailable.")).ConfigureAwait(false); return 3; }
        if (!args.Contains("--serve", StringComparer.OrdinalIgnoreCase))
        { await WriteAsync(Failure("request_missing", "Serve mode is required.")).ConfigureAwait(false); return 2; }
        using var engine = new MediaTranscriptionEngine(model!, ReadInt(args, "--threads", 2, 1, 4));
        return await ServeAsync(engine, TimeSpan.FromSeconds(ReadInt(args, "--idle-seconds", 120, 1, 3600))).ConfigureAwait(false);
    }

    private static async Task<int> ServeAsync(MediaTranscriptionEngine engine, TimeSpan idleTimeout)
    {
        while (true)
        {
            Task<string?> read = Task.Run(Console.In.ReadLine);
            if (await Task.WhenAny(read, Task.Delay(idleTimeout)).ConfigureAwait(false) != read) return 0;
            string? line = await read.ConfigureAwait(false);
            if (line is null) return 0;
            MediaWorkerResponse response;
            try
            {
                MediaWorkerRequest? request = JsonSerializer.Deserialize<MediaWorkerRequest>(line, JsonOptions);
                response = request is null ? Failure("invalid_request", "The request is empty.")
                    : await engine.TranscribeAsync(request).ConfigureAwait(false);
            }
            catch (JsonException) { response = Failure("invalid_request", "The request is not valid JSON."); }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            { response = Failure("transcription_failed", Limit(exception.Message)); }
            await WriteAsync(response).ConfigureAwait(false);
        }
    }

    private static Task WriteAsync(MediaWorkerResponse response) =>
        Console.Out.WriteLineAsync(JsonSerializer.Serialize(response, JsonOptions));

    private static MediaWorkerResponse Failure(string code, string? message) =>
        new(false, null, 0, LocalMediaCapabilities.Version, code, message);

    private static string? Read(string[] args, string name)
    { int index = Array.FindIndex(args, value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase)); return index >= 0 && index + 1 < args.Length ? args[index + 1] : null; }

    private static int ReadInt(string[] args, string name, int fallback, int min, int max) =>
        int.TryParse(Read(args, name), out int value) ? Math.Clamp(value, min, max) : fallback;

    private static string Limit(string value)
    { string text = value.Trim(); return text[..Math.Min(512, text.Length)]; }
}

internal sealed class MediaTranscriptionEngine : IDisposable
{
    private readonly WhisperFactory _factory;

    private readonly int _workerThreads;

    public MediaTranscriptionEngine(string modelPath, int workerThreads)
    {
        RuntimeOptions.RuntimeLibraryOrder =
            System.Runtime.Intrinsics.X86.Avx2.IsSupported && System.Runtime.Intrinsics.X86.Fma.IsSupported
                ? [RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx]
                : [RuntimeLibrary.CpuNoAvx];
        _factory = WhisperFactory.FromPath(modelPath);
        _workerThreads = Math.Clamp(workerThreads, 1, 4);
    }

    public async Task<MediaWorkerResponse> TranscribeAsync(MediaWorkerRequest request)
    {
        string sourcePath = Path.GetFullPath(request.SourcePath);
        FileInfo before = new(sourcePath);
        before.Refresh();
        if (!before.Exists) return Failure("source_missing", "The media source no longer exists.");
        if ((before.Attributes & FileAttributes.ReparsePoint) != 0)
            return Failure("reparse_source_forbidden", "Linked media sources are not processed.");
        if (before.Length != request.ExpectedSize || before.LastWriteTimeUtc.Ticks != request.ExpectedModifiedUtcTicks)
            return Failure("source_changed", "The media source changed before processing.");
        if (before.Length < 44 || before.Length > LocalMediaCapabilities.MaximumSourceBytes)
            return Failure("source_size_unsupported", "The media source size is outside the configured limit.");

        string temporaryDirectory = Path.Combine(Path.GetTempPath(), "PCSearch.MediaWorker");
        Directory.CreateDirectory(temporaryDirectory);
        string wavPath = Path.Combine(temporaryDirectory, $"{Guid.NewGuid():N}.wav");
        try
        {
            TimeSpan duration;
            using (var reader = new MediaFoundationReader(sourcePath))
            {
                duration = reader.TotalTime;
                if (duration <= TimeSpan.Zero || duration.TotalSeconds > LocalMediaCapabilities.MaximumDurationSeconds)
                    return Failure("duration_unsupported", "The media duration is outside the configured limit.");
                using var resampler = new MediaFoundationResampler(reader, new WaveFormat(16_000, 16, 1))
                { ResamplerQuality = 60 };
                WaveFileWriter.CreateWaveFile(wavPath, resampler);
            }

            if (!Matches(before, request)) return Failure("source_changed", "The media source changed during decoding.");

            await using var processor = _factory.CreateBuilder()
                .WithLanguage("auto")
                .WithThreads(_workerThreads)
                .Build();
            var segments = new List<MediaWorkerSegment>();
            int characterCount = 0;
            await using FileStream input = new(wavPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await foreach (SegmentData segment in processor.ProcessAsync(input).ConfigureAwait(false))
            {
                string text = segment.Text.Trim();
                if (text.Length == 0) continue;
                characterCount += text.Length;
                if (segments.Count >= LocalMediaCapabilities.MaximumSegments ||
                    characterCount > LocalMediaCapabilities.MaximumTranscriptCharacters)
                    return Failure("transcript_too_large", "The transcript exceeded its configured limit.");
                segments.Add(new MediaWorkerSegment(
                    checked((int)Math.Clamp(segment.Start.TotalMilliseconds, 0, int.MaxValue)),
                    checked((int)Math.Clamp(segment.End.TotalMilliseconds, 0, int.MaxValue)), text));
            }

            if (!Matches(before, request)) return Failure("source_changed", "The media source changed during transcription.");
            return new MediaWorkerResponse(true, segments,
                checked((int)Math.Clamp(duration.TotalMilliseconds, 0, int.MaxValue)),
                LocalMediaCapabilities.Version);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        { return Failure("decode_or_transcription_failed", Limit(exception.Message)); }
        finally
        {
            try { if (File.Exists(wavPath)) File.Delete(wavPath); } catch (IOException) { }
        }
    }

    public void Dispose() => _factory.Dispose();

    private static bool Matches(FileInfo original, MediaWorkerRequest request)
    {
        original.Refresh();
        return original.Exists && original.Length == request.ExpectedSize &&
            original.LastWriteTimeUtc.Ticks == request.ExpectedModifiedUtcTicks;
    }

    private static MediaWorkerResponse Failure(string code, string? message) =>
        new(false, null, 0, LocalMediaCapabilities.Version, code, message);

    private static string Limit(string value)
    { string text = value.Trim(); return text[..Math.Min(512, text.Length)]; }
}
