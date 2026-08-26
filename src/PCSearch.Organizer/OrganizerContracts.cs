using PCSearch.Core.Models;

namespace PCSearch.Organizer;

public static class OrganizerCapabilities
{
    public const string Version = "organizer-v1";
    public const string DestinationFolderName = "Organized files";
    public const int MaximumCandidates = 5_000;
}

public sealed record OrganizerSafetyResult(bool IsAllowed, string? Code = null, string? Message = null)
{
    public static OrganizerSafetyResult Allowed { get; } = new(true);
}

public sealed record OrganizerSuggestion(
    OrganizerCandidate Candidate,
    string Context,
    string DestinationPath,
    string Reason);

public sealed record OrganizerAnalysis(
    string RootPath,
    IReadOnlyList<OrganizerSuggestion> Suggestions,
    int IndexedCandidateCount,
    bool WasLimited,
    OrganizerSafetyResult Safety);

public sealed record OrganizerDryRunItem(
    OrganizerSuggestion Suggestion,
    bool IsReady,
    string? IdentityHash,
    string? ErrorCode,
    string? Message);

public sealed record OrganizerDryRun(
    Guid DryRunId,
    string RootPath,
    DateTime CreatedUtc,
    IReadOnlyList<OrganizerDryRunItem> Items)
{
    public bool CanApply => Items.Count > 0 && Items.All(static item => item.IsReady && item.IdentityHash is not null);
}

public sealed record OrganizerExecutionResult(
    Guid? OperationId,
    OrganizerOperationStatus Status,
    int AppliedCount,
    int FailedCount,
    IReadOnlyList<string> Errors);

public interface IOrganizerIdentityService
{
    Task<string> ComputeFullHashAsync(
        string path,
        long expectedSize,
        DateTime expectedModifiedUtc,
        CancellationToken cancellationToken = default);
}

public interface IOrganizerService
{
    Task<OrganizerAnalysis> AnalyzeAsync(string rootPath, CancellationToken cancellationToken = default);
    Task<OrganizerDryRun> DryRunAsync(string rootPath, IReadOnlyCollection<OrganizerSuggestion> selected, CancellationToken cancellationToken = default);
    Task<OrganizerExecutionResult> ApplyAsync(OrganizerDryRun dryRun, bool explicitUserApproval, CancellationToken cancellationToken = default);
    Task<OrganizerExecutionResult> UndoAsync(Guid operationId, bool explicitUserApproval, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OrganizerOperation>> GetHistoryAsync(int limit = 20, CancellationToken cancellationToken = default);
    Task<int> RecoverInterruptedOperationsAsync(CancellationToken cancellationToken = default);
}
