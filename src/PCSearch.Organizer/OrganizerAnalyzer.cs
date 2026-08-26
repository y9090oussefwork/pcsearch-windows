using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PCSearch.Core.Models;
using PCSearch.Core.Services;

namespace PCSearch.Organizer;

public sealed partial class OrganizerAnalyzer(IIndexStore store, OrganizerSafetyPolicy safety)
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "copy", "document", "draft", "file", "final", "image", "img",
        "new", "photo", "report", "scan", "screenshot", "the", "untitled", "version",
        "backup", "invoice", "notes", "meeting", "export", "download",
        "صورة", "ملف", "نسخة", "جديد", "نهائي", "مستند", "تقرير", "لقطة",
    };

    private static readonly HashSet<string> ExcludedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".BAT", ".CMD", ".COM", ".DLL", ".EXE", ".LNK", ".MSI", ".MSIX", ".SYS",
        ".APPX", ".PS1", ".REG",
    };

    public async Task<OrganizerAnalysis> AnalyzeAsync(string rootPath, CancellationToken cancellationToken = default)
    {
        OrganizerSafetyResult safetyResult = safety.EvaluateRoot(rootPath);
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        if (!safetyResult.IsAllowed)
        {
            return new OrganizerAnalysis(fullRoot, [], 0, false, safetyResult);
        }

        IReadOnlyList<OrganizerCandidate> indexed = await store
            .GetOrganizerCandidatesAsync(fullRoot, OrganizerCapabilities.MaximumCandidates, cancellationToken)
            .ConfigureAwait(false);
        OrganizerCandidate[] eligible = indexed.Where(IsEligible).ToArray();
        var tokensByFile = eligible.ToDictionary(
            static candidate => candidate.FileId,
            static candidate => GetContextTokens(candidate.Name));
        Dictionary<string, int> frequencies = tokensByFile.Values
            .SelectMany(static tokens => tokens.Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(static token => token, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.OrdinalIgnoreCase);

        var proposed = new List<(OrganizerCandidate Candidate, string Context)>();
        foreach (OrganizerCandidate candidate in eligible)
        {
            string[] tokens = tokensByFile[candidate.FileId];
            string? context = tokens.FirstOrDefault(token => frequencies.GetValueOrDefault(token) >= 2);
            if (context is not null)
            {
                proposed.Add((candidate, ToDisplayContext(context)));
            }
        }

        HashSet<string> reserved = new(StringComparer.OrdinalIgnoreCase);
        var suggestions = new List<OrganizerSuggestion>();
        foreach ((OrganizerCandidate candidate, string context) in proposed
                     .OrderBy(static item => item.Context, StringComparer.CurrentCultureIgnoreCase)
                     .ThenBy(static item => item.Candidate.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            string contextFolder = SanitizeSegment(context);
            string destinationFolder = Path.Combine(fullRoot, OrganizerCapabilities.DestinationFolderName, contextFolder);
            string destination = ReserveCollisionSafePath(destinationFolder, candidate.Name, reserved);
            suggestions.Add(new OrganizerSuggestion(
                candidate,
                contextFolder,
                destination,
                $"Shared filename context · {contextFolder}"));
        }

        return new OrganizerAnalysis(
            fullRoot,
            suggestions,
            indexed.Count,
            indexed.Count >= OrganizerCapabilities.MaximumCandidates,
            safetyResult);
    }

    private static bool IsEligible(OrganizerCandidate candidate)
    {
        FileAttributes blocked = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint;
        return (candidate.Attributes & blocked) == 0
            && !ExcludedExtensions.Contains(candidate.Extension)
            && !candidate.Name.StartsWith('.')
            && !string.Equals(Path.GetExtension(candidate.Name), ".tmp", StringComparison.OrdinalIgnoreCase);
    }

    private static string[] GetContextTokens(string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName).Normalize(NormalizationForm.FormKC);
        Match date = YearMonthRegex().Match(stem);
        var tokens = new List<string>();
        if (date.Success)
        {
            tokens.Add(date.Groups[1].Value + "-" + date.Groups[2].Value);
        }

        foreach (string token in TokenSeparatorRegex().Split(stem))
        {
            string value = token.Trim();
            if (value.Length < 2 || StopWords.Contains(value) || value.All(char.IsDigit))
            {
                continue;
            }

            tokens.Add(value);
        }

        return tokens.Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
    }

    private static string ToDisplayContext(string value)
    {
        if (value.Any(static character => character >= '\u0600' && character <= '\u06FF'))
        {
            return value;
        }

        return CultureInfo.CurrentCulture.TextInfo.ToTitleCase(value.ToLower(CultureInfo.CurrentCulture));
    }

    private static string SanitizeSegment(string value)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string sanitized = new(value.Where(character => !invalid.Contains(character)).ToArray());
        sanitized = sanitized.Trim(' ', '.');
        if (sanitized.Length == 0)
        {
            sanitized = "Context";
        }

        return sanitized[..Math.Min(sanitized.Length, 48)];
    }

    private static string ReserveCollisionSafePath(string directory, string fileName, HashSet<string> reserved)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string extension = Path.GetExtension(fileName);
        string candidate = Path.Combine(directory, fileName);
        int suffix = 2;
        while (File.Exists(candidate) || Directory.Exists(candidate) || !reserved.Add(candidate))
        {
            candidate = Path.Combine(directory, $"{stem} ({suffix++}){extension}");
        }

        return candidate;
    }

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+", RegexOptions.CultureInvariant)]
    private static partial Regex TokenSeparatorRegex();

    [GeneratedRegex(@"\b(20\d{2})[-_. ](0[1-9]|1[0-2])\b", RegexOptions.CultureInvariant)]
    private static partial Regex YearMonthRegex();
}
