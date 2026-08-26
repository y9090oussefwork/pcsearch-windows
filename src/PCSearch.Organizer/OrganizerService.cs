using System.Security.Principal;
using Microsoft.Extensions.Logging;
using PCSearch.Core.Models;
using PCSearch.Core.Services;

namespace PCSearch.Organizer;

public sealed class OrganizerService(
    IIndexStore store,
    OrganizerAnalyzer analyzer,
    OrganizerSafetyPolicy safety,
    IOrganizerIdentityService identityService,
    ILogger<OrganizerService> logger) : IOrganizerService
{
    public Task<OrganizerAnalysis> AnalyzeAsync(string rootPath, CancellationToken cancellationToken = default) =>
        analyzer.AnalyzeAsync(rootPath, cancellationToken);

    public async Task<OrganizerDryRun> DryRunAsync(
        string rootPath,
        IReadOnlyCollection<OrganizerSuggestion> selected,
        CancellationToken cancellationToken = default)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        OrganizerSafetyResult rootSafety = safety.EvaluateRoot(root);
        var results = new List<OrganizerDryRunItem>(selected.Count);
        if (!rootSafety.IsAllowed)
        {
            return new OrganizerDryRun(
                Guid.NewGuid(),
                root,
                DateTime.UtcNow,
                selected.Select(suggestion => Blocked(suggestion, rootSafety.Code ?? "unsafe_root", rootSafety.Message)).ToArray());
        }

        var sourcePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var destinationPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (OrganizerSuggestion suggestion in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string source = Path.GetFullPath(suggestion.Candidate.FullPath);
            string destination = Path.GetFullPath(suggestion.DestinationPath);
            if (!string.Equals(Path.GetDirectoryName(source), root, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(Blocked(suggestion, "source_outside_root", "Only loose files directly inside the selected folder can be moved."));
                continue;
            }

            if (!OrganizerSafetyPolicy.IsSafeDestination(root, destination))
            {
                results.Add(Blocked(suggestion, "unsafe_destination", "The proposed destination is outside the dedicated organizer folder."));
                continue;
            }

            if (!sourcePaths.Add(source) || !destinationPaths.Add(destination))
            {
                results.Add(Blocked(suggestion, "duplicate_plan_path", "The preview contains a repeated source or destination."));
                continue;
            }

            if (File.Exists(destination) || Directory.Exists(destination))
            {
                results.Add(Blocked(suggestion, "destination_collision", "Another item now occupies the proposed destination."));
                continue;
            }

            try
            {
                FileInfo sourceInfo = ReadCurrentFile(source);
                EnsureMetadataMatches(sourceInfo, suggestion.Candidate.Size, suggestion.Candidate.ModifiedUtc);
                EnsureMoveableAttributes(sourceInfo.Attributes);
                string hash = suggestion.Candidate.VerifiedFullHash
                    ?? await identityService.ComputeFullHashAsync(
                        source,
                        suggestion.Candidate.Size,
                        suggestion.Candidate.ModifiedUtc,
                        cancellationToken).ConfigureAwait(false);
                results.Add(new OrganizerDryRunItem(suggestion, true, hash, null, null));
            }
            catch (Exception exception) when (IsExpectedFileFailure(exception))
            {
                results.Add(Blocked(suggestion, GetErrorCode(exception), LimitMessage(exception.Message)));
            }
        }

        return new OrganizerDryRun(Guid.NewGuid(), root, DateTime.UtcNow, results);
    }

    public async Task<OrganizerExecutionResult> ApplyAsync(
        OrganizerDryRun dryRun,
        bool explicitUserApproval,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dryRun);
        if (!explicitUserApproval)
        {
            return Rejected("explicit_approval_required", OrganizerOperationStatus.Failed);
        }

        if (IsSystemAccount())
        {
            return Rejected("system_account_forbidden", OrganizerOperationStatus.Failed);
        }

        if (!dryRun.CanApply || DateTime.UtcNow - dryRun.CreatedUtc > TimeSpan.FromMinutes(30))
        {
            return Rejected("fresh_dry_run_required", OrganizerOperationStatus.Failed);
        }

        OrganizerSafetyResult rootSafety = safety.EvaluateRoot(dryRun.RootPath);
        if (!rootSafety.IsAllowed)
        {
            return Rejected(rootSafety.Code ?? "unsafe_root", OrganizerOperationStatus.Failed);
        }

        Guid operationId = Guid.NewGuid();
        DateTime timestamp = DateTime.UtcNow;
        OrganizerOperationItem[] logItems = dryRun.Items.Select((item, ordinal) => new OrganizerOperationItem(
            operationId,
            ordinal,
            item.Suggestion.Candidate.FullPath,
            item.Suggestion.DestinationPath,
            timestamp,
            item.IdentityHash!,
            item.Suggestion.Candidate.Size,
            item.Suggestion.Candidate.ModifiedUtc,
            OrganizerMoveStatus.Prepared)).ToArray();
        await store.CreateOrganizerOperationAsync(new OrganizerOperation(
            operationId,
            dryRun.RootPath,
            timestamp,
            OrganizerOperationStatus.Prepared,
            logItems), cancellationToken).ConfigureAwait(false);
        await store.UpdateOrganizerOperationStatusAsync(
            operationId,
            OrganizerOperationStatus.Applying,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        int applied = 0;
        var errors = new List<string>();
        foreach (OrganizerOperationItem item in logItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                EnsureOperationPaths(dryRun.RootPath, item.OriginalPath, item.NewPath);
                await ValidateIdentityAsync(item.OriginalPath, item, cancellationToken).ConfigureAwait(false);
                EnsureDestinationDirectorySafe(dryRun.RootPath, Path.GetDirectoryName(item.NewPath)!);
                if (File.Exists(item.NewPath) || Directory.Exists(item.NewPath))
                {
                    throw new OrganizerIdentityException("destination_collision", "The destination is no longer empty.");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(item.NewPath)!);
                File.Move(item.OriginalPath, item.NewPath, false);
                try
                {
                    await ValidateIdentityAsync(item.NewPath, item, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    TryRollbackMove(item.NewPath, item.OriginalPath);
                    throw;
                }

                await store.UpdateOrganizerMoveStatusAsync(
                    operationId,
                    item.Ordinal,
                    OrganizerMoveStatus.Applied,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                applied++;
            }
            catch (Exception exception) when (IsExpectedFileFailure(exception))
            {
                string code = GetErrorCode(exception);
                errors.Add($"{Path.GetFileName(item.OriginalPath)}: {code}");
                await store.UpdateOrganizerMoveStatusAsync(
                    operationId,
                    item.Ordinal,
                    OrganizerMoveStatus.Failed,
                    code,
                    cancellationToken).ConfigureAwait(false);
                logger.LogWarning(exception, "Organizer move {OperationId}/{Ordinal} was safely isolated", operationId, item.Ordinal);
            }
        }

        OrganizerOperationStatus finalStatus = applied == logItems.Length
            ? OrganizerOperationStatus.Applied
            : applied > 0 ? OrganizerOperationStatus.PartiallyApplied : OrganizerOperationStatus.Failed;
        await store.UpdateOrganizerOperationStatusAsync(
            operationId,
            finalStatus,
            errors.Count == 0 ? null : "one_or_more_moves_failed",
            cancellationToken).ConfigureAwait(false);
        return new OrganizerExecutionResult(operationId, finalStatus, applied, errors.Count, errors);
    }

    public async Task<OrganizerExecutionResult> UndoAsync(
        Guid operationId,
        bool explicitUserApproval,
        CancellationToken cancellationToken = default)
    {
        if (!explicitUserApproval)
        {
            return Rejected("explicit_approval_required", OrganizerOperationStatus.Failed);
        }

        if (IsSystemAccount())
        {
            return Rejected("system_account_forbidden", OrganizerOperationStatus.Failed);
        }

        OrganizerOperation? operation = await store.GetOrganizerOperationAsync(operationId, cancellationToken).ConfigureAwait(false);
        if (operation is null)
        {
            return Rejected("operation_not_found", OrganizerOperationStatus.Failed);
        }

        OrganizerSafetyResult rootSafety = safety.EvaluateRoot(operation.RootPath);
        if (!rootSafety.IsAllowed)
        {
            return Rejected(rootSafety.Code ?? "unsafe_root", OrganizerOperationStatus.Failed);
        }

        OrganizerOperationItem[] appliedItems = operation.Items
            .Where(static item => item.Status == OrganizerMoveStatus.Applied)
            .OrderByDescending(static item => item.Ordinal)
            .ToArray();
        if (appliedItems.Length == 0)
        {
            return Rejected("nothing_to_undo", operation.Status);
        }

        await store.UpdateOrganizerOperationStatusAsync(
            operationId,
            OrganizerOperationStatus.Undoing,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        int restored = 0;
        var errors = new List<string>();
        foreach (OrganizerOperationItem item in appliedItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                EnsureOperationPaths(operation.RootPath, item.OriginalPath, item.NewPath);
                if (File.Exists(item.OriginalPath) || Directory.Exists(item.OriginalPath))
                {
                    throw new OrganizerIdentityException("original_path_collision", "The original path is no longer empty.");
                }

                await ValidateIdentityAsync(item.NewPath, item, cancellationToken).ConfigureAwait(false);
                File.Move(item.NewPath, item.OriginalPath, false);
                try
                {
                    await ValidateIdentityAsync(item.OriginalPath, item, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    TryRollbackMove(item.OriginalPath, item.NewPath);
                    throw;
                }

                await store.UpdateOrganizerMoveStatusAsync(
                    operationId,
                    item.Ordinal,
                    OrganizerMoveStatus.Undone,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                restored++;
            }
            catch (Exception exception) when (IsExpectedFileFailure(exception))
            {
                string code = GetErrorCode(exception);
                errors.Add($"{Path.GetFileName(item.NewPath)}: {code}");
                await store.UpdateOrganizerMoveStatusAsync(
                    operationId,
                    item.Ordinal,
                    OrganizerMoveStatus.Applied,
                    code,
                    cancellationToken).ConfigureAwait(false);
                logger.LogWarning(exception, "Organizer undo {OperationId}/{Ordinal} was safely isolated", operationId, item.Ordinal);
            }
        }

        OrganizerOperationStatus finalStatus = restored == appliedItems.Length
            ? OrganizerOperationStatus.Undone
            : OrganizerOperationStatus.PartiallyUndone;
        await store.UpdateOrganizerOperationStatusAsync(
            operationId,
            finalStatus,
            errors.Count == 0 ? null : "one_or_more_restores_failed",
            cancellationToken).ConfigureAwait(false);
        return new OrganizerExecutionResult(operationId, finalStatus, restored, errors.Count, errors);
    }

    public Task<IReadOnlyList<OrganizerOperation>> GetHistoryAsync(
        int limit = 20,
        CancellationToken cancellationToken = default) =>
        store.GetOrganizerOperationsAsync(limit, cancellationToken);

    public async Task<int> RecoverInterruptedOperationsAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<OrganizerOperation> operations = await store.GetOrganizerOperationsAsync(50, cancellationToken).ConfigureAwait(false);
        int recovered = 0;
        foreach (OrganizerOperation operation in operations.Where(static operation =>
                     operation.Status is OrganizerOperationStatus.Prepared
                         or OrganizerOperationStatus.Applying
                         or OrganizerOperationStatus.Undoing))
        {
            int applied = 0;
            int failed = 0;
            foreach (OrganizerOperationItem item in operation.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (File.Exists(item.NewPath) && !File.Exists(item.OriginalPath))
                    {
                        await ValidateIdentityAsync(item.NewPath, item, cancellationToken).ConfigureAwait(false);
                        await store.UpdateOrganizerMoveStatusAsync(operation.OperationId, item.Ordinal, OrganizerMoveStatus.Applied, cancellationToken: cancellationToken).ConfigureAwait(false);
                        applied++;
                    }
                    else if (File.Exists(item.OriginalPath) && !File.Exists(item.NewPath))
                    {
                        await ValidateIdentityAsync(item.OriginalPath, item, cancellationToken).ConfigureAwait(false);
                        OrganizerMoveStatus recoveredStatus = operation.Status == OrganizerOperationStatus.Undoing
                            ? OrganizerMoveStatus.Undone
                            : OrganizerMoveStatus.Skipped;
                        await store.UpdateOrganizerMoveStatusAsync(operation.OperationId, item.Ordinal, recoveredStatus, cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await store.UpdateOrganizerMoveStatusAsync(operation.OperationId, item.Ordinal, OrganizerMoveStatus.Failed, "ambiguous_recovery_state", cancellationToken).ConfigureAwait(false);
                        failed++;
                    }
                }
                catch (Exception exception) when (IsExpectedFileFailure(exception))
                {
                    await store.UpdateOrganizerMoveStatusAsync(operation.OperationId, item.Ordinal, OrganizerMoveStatus.Failed, GetErrorCode(exception), cancellationToken).ConfigureAwait(false);
                    failed++;
                }
            }

            OrganizerOperationStatus status;
            if (operation.Status == OrganizerOperationStatus.Undoing)
            {
                status = applied == 0 && failed == 0
                    ? OrganizerOperationStatus.Undone
                    : OrganizerOperationStatus.PartiallyUndone;
            }
            else
            {
                status = applied == operation.Items.Count
                    ? OrganizerOperationStatus.Applied
                    : applied > 0 ? OrganizerOperationStatus.PartiallyApplied : OrganizerOperationStatus.Failed;
            }
            await store.UpdateOrganizerOperationStatusAsync(operation.OperationId, status, failed > 0 ? "recovery_incomplete" : null, cancellationToken).ConfigureAwait(false);
            recovered++;
        }

        return recovered;
    }

    private async Task ValidateIdentityAsync(
        string path,
        OrganizerOperationItem item,
        CancellationToken cancellationToken)
    {
        FileInfo current = ReadCurrentFile(path);
        EnsureMetadataMatches(current, item.SourceSize, item.SourceModifiedUtc);
        EnsureMoveableAttributes(current.Attributes);
        string hash = await identityService.ComputeFullHashAsync(
            path,
            item.SourceSize,
            item.SourceModifiedUtc,
            cancellationToken).ConfigureAwait(false);
        if (!string.Equals(hash, item.IdentityHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new OrganizerIdentityException("identity_changed", "The file contents changed after preview.");
        }
    }

    private static void EnsureOperationPaths(string rootPath, string sourcePath, string destinationPath)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        string source = Path.GetFullPath(sourcePath);
        if (!string.Equals(Path.GetDirectoryName(source), root, StringComparison.OrdinalIgnoreCase)
            || !OrganizerSafetyPolicy.IsSafeDestination(root, destinationPath))
        {
            throw new OrganizerIdentityException("unsafe_operation_path", "The operation no longer stays inside its approved folder.");
        }
    }

    private static void EnsureDestinationDirectorySafe(string rootPath, string destinationDirectory)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        string organizerRoot = Path.Combine(root, OrganizerCapabilities.DestinationFolderName);
        foreach (string path in new[] { organizerRoot, destinationDirectory })
        {
            if (Directory.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new OrganizerIdentityException("reparse_destination_forbidden", "Linked destination folders are not allowed.");
            }
        }
    }

    private static FileInfo ReadCurrentFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("The file no longer exists.", path);
        }

        var info = new FileInfo(path);
        info.Refresh();
        return info;
    }

    private static void EnsureMetadataMatches(FileInfo info, long size, DateTime modifiedUtc)
    {
        if (info.Length != size || info.LastWriteTimeUtc.Ticks != modifiedUtc.ToUniversalTime().Ticks)
        {
            throw new OrganizerIdentityException("source_changed", "The file changed after analysis; run Analyze again.");
        }
    }

    private static void EnsureMoveableAttributes(FileAttributes attributes)
    {
        FileAttributes blocked = FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint;
        if ((attributes & blocked) != 0)
        {
            throw new OrganizerIdentityException("unsafe_file_attributes", "Hidden, system, linked, and directory entries are not moved.");
        }
    }

    private static void TryRollbackMove(string currentPath, string originalPath)
    {
        try
        {
            if (File.Exists(currentPath) && !File.Exists(originalPath) && !Directory.Exists(originalPath))
            {
                File.Move(currentPath, originalPath, false);
            }
        }
        catch (Exception exception) when (IsExpectedFileFailure(exception))
        {
        }
    }

    private static OrganizerDryRunItem Blocked(OrganizerSuggestion suggestion, string code, string? message) =>
        new(suggestion, false, null, code, message);

    private static OrganizerExecutionResult Rejected(string code, OrganizerOperationStatus status) =>
        new(null, status, 0, 1, [code]);

    private static bool IsSystemAccount()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.IsSystem;
    }

    private static bool IsExpectedFileFailure(Exception exception) => exception is
        IOException or UnauthorizedAccessException or OrganizerIdentityException or ArgumentException or NotSupportedException;

    private static string GetErrorCode(Exception exception) => exception switch
    {
        OrganizerIdentityException identity => identity.Code,
        FileNotFoundException => "source_missing",
        UnauthorizedAccessException => "access_denied",
        PathTooLongException => "path_too_long",
        IOException => "io_error",
        _ => "invalid_path",
    };

    private static string LimitMessage(string value) => value[..Math.Min(value.Length, 240)];
}
