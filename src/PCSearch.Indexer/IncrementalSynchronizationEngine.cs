using System.Globalization;
using System.IO;
using Microsoft.Extensions.Logging;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Core.Utilities;

namespace PCSearch.Indexer;

public sealed class IncrementalSynchronizationEngine
{
    private const uint UsnReasonDataOverwrite = 0x00000001;
    private const uint UsnReasonDataExtend = 0x00000002;
    private const uint UsnReasonDataTruncation = 0x00000004;
    private const uint UsnReasonFileDelete = 0x00000200;
    private const uint UsnReasonRenameOldName = 0x00001000;
    private const uint UsnReasonRenameNewName = 0x00002000;
    private const uint UsnReasonHardLinkChange = 0x00010000;
    private const uint ContentChangeReasons = UsnReasonDataOverwrite | UsnReasonDataExtend | UsnReasonDataTruncation;
    private const int MaximumRecordsPerRead = 32_768;
    private readonly IIndexStore _store;
    private readonly IChangeJournalReader _journal;
    private readonly IFileScanner _scanner;
    private readonly ILogger<IncrementalSynchronizationEngine> _logger;

    public IncrementalSynchronizationEngine(
        IIndexStore store,
        IChangeJournalReader journal,
        IFileScanner scanner,
        ILogger<IncrementalSynchronizationEngine> logger)
    {
        _store = store;
        _journal = journal;
        _scanner = scanner;
        _logger = logger;
    }

    public Task<JournalSnapshot> QueryAsync(
        VolumeDescriptor volume,
        string rootPath,
        CancellationToken cancellationToken = default) =>
        _journal.QueryAsync(volume, rootPath, cancellationToken);

    public async Task<IncrementalSyncResult> CatchUpAsync(
        IndexRoot root,
        IndexedVolume volume,
        CancellationToken cancellationToken = default)
    {
        RootSynchronizationState? saved = await _store.GetSynchronizationStateAsync(root.Id, cancellationToken).ConfigureAwait(false);
        JournalSnapshot snapshot = await _journal.QueryAsync(volume.Descriptor, root.Path, cancellationToken).ConfigureAwait(false);
        if (!snapshot.IsAvailable)
        {
            return RequiresReconciliation(saved?.LastProcessedUsn ?? 0, $"Journal unavailable: {snapshot.Availability}");
        }

        if (saved?.JournalId is null || saved.LastProcessedUsn is null)
        {
            return RequiresReconciliation(snapshot.NextUsn, "No durable journal checkpoint exists.");
        }

        if (saved.JournalId.Value != snapshot.JournalId)
        {
            return RequiresReconciliation(snapshot.NextUsn, "The NTFS journal identifier changed.");
        }

        long checkpoint = saved.LastProcessedUsn.Value;
        if (checkpoint < snapshot.FirstUsn || checkpoint < snapshot.LowestValidUsn || checkpoint > snapshot.NextUsn)
        {
            return RequiresReconciliation(snapshot.NextUsn, "The stored USN is outside the valid journal range.");
        }

        await _store.MarkSynchronizationStateAsync(
            root.Id,
            volume.Id,
            VolumeIndexState.CatchingUp,
            false,
            cancellationToken).ConfigureAwait(false);

        long recordsRead = 0;
        long mutationsApplied = 0;
        while (checkpoint < snapshot.NextUsn)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JournalBatch batch = await _journal.ReadAsync(
                volume.Descriptor,
                root.Path,
                snapshot.JournalId,
                checkpoint,
                MaximumRecordsPerRead,
                cancellationToken).ConfigureAwait(false);
            if (batch.JournalId != snapshot.JournalId || batch.NextUsn < checkpoint)
            {
                return RequiresReconciliation(checkpoint, "The journal reader returned an inconsistent batch.");
            }

            if (batch.NextUsn == checkpoint)
            {
                JournalSnapshot refreshed = await _journal.QueryAsync(volume.Descriptor, root.Path, cancellationToken).ConfigureAwait(false);
                if (!refreshed.IsAvailable || refreshed.JournalId != snapshot.JournalId || checkpoint < refreshed.FirstUsn)
                {
                    return RequiresReconciliation(checkpoint, "The journal became invalid during catch-up.");
                }

                snapshot = refreshed;
                if (checkpoint < snapshot.NextUsn)
                {
                    return RequiresReconciliation(checkpoint, "The journal reader made no forward progress.");
                }

                break;
            }

            (List<IndexMutation> mutations, string? reconciliationReason) = await NormalizeAsync(
                batch.Changes,
                root,
                volume.Id,
                cancellationToken).ConfigureAwait(false);
            if (reconciliationReason is not null)
            {
                return RequiresReconciliation(checkpoint, reconciliationReason);
            }

            await _store.ApplyJournalBatchAsync(
                root.Id,
                volume.Id,
                snapshot.JournalId,
                batch.NextUsn,
                mutations,
                cancellationToken).ConfigureAwait(false);
            checkpoint = batch.NextUsn;
            recordsRead += batch.Changes.Count;
            mutationsApplied += mutations.Count;
        }

        _logger.LogInformation(
            "USN recovery completed for volume {StableVolumeId}; {RecordCount} records and {MutationCount} mutations applied through USN {Checkpoint}",
            volume.Descriptor.StableVolumeId,
            recordsRead,
            mutationsApplied,
            checkpoint);
        return new IncrementalSyncResult(true, false, recordsRead, mutationsApplied, checkpoint);
    }

    private async Task<(List<IndexMutation> Mutations, string? ReconciliationReason)> NormalizeAsync(
        IReadOnlyList<JournalChange> changes,
        IndexRoot root,
        long volumeId,
        CancellationToken cancellationToken)
    {
        var coalesced = new Dictionary<ulong, CoalescedChange>();
        foreach (JournalChange change in changes)
        {
            if (!coalesced.TryGetValue(change.FileReferenceNumber, out CoalescedChange? current))
            {
                current = new CoalescedChange(change.FileReferenceNumber);
                coalesced.Add(change.FileReferenceNumber, current);
            }

            current.ParentReference = change.ParentFileReferenceNumber;
            current.Reason |= change.Reason;
            current.SawRemoval |= (change.Reason & (UsnReasonFileDelete | UsnReasonRenameOldName)) != 0;
            if (!string.IsNullOrEmpty(change.ResolvedPath)
                && PathNormalizer.IsSameOrDescendant(change.ResolvedPath, root.Path))
            {
                current.ResolvedPath = change.ResolvedPath;
            }
        }

        var mutations = new List<IndexMutation>(coalesced.Count);
        foreach (CoalescedChange change in coalesced.Values)
        {
            string fileReference = change.FileReference.ToString("X16", CultureInfo.InvariantCulture);
            if ((change.Reason & UsnReasonHardLinkChange) != 0)
            {
                return ([], "An NTFS hard-link set changed and requires path reconciliation.");
            }

            if ((change.Reason & (UsnReasonRenameOldName | UsnReasonRenameNewName)) != 0
                && await _store.HasMultiplePathsForIdentityAsync(
                    root.Id,
                    volumeId,
                    fileReference,
                    cancellationToken).ConfigureAwait(false))
            {
                return ([], "A path in a multi-link NTFS identity was renamed and requires path reconciliation.");
            }

            if (change.ResolvedPath is not null && _scanner.TryCreateMetadata(change.ResolvedPath, out FileMetadata? metadata) && metadata is not null)
            {
                bool contentsChanged = (change.Reason & ContentChangeReasons) != 0;
                metadata = metadata with
                {
                    FileReference = fileReference,
                    ParentFileReference = change.ParentReference.ToString("X16", CultureInfo.InvariantCulture),
                    ContentNeedsReindex = contentsChanged,
                    OcrNeedsReindex = contentsChanged,
                    EmbeddingNeedsReindex = contentsChanged,
                };
                mutations.Add(new IndexMutation(IndexMutationKind.Upsert, fileReference, metadata));
            }
            else if (change.SawRemoval)
            {
                mutations.Add(new IndexMutation(IndexMutationKind.DeleteIdentity, fileReference));
            }
        }

        return (mutations, null);
    }

    private static IncrementalSyncResult RequiresReconciliation(long usn, string reason) =>
        new(false, true, 0, 0, usn, reason);

    private sealed class CoalescedChange(ulong fileReference)
    {
        public ulong FileReference { get; } = fileReference;
        public ulong ParentReference { get; set; }
        public uint Reason { get; set; }
        public bool SawRemoval { get; set; }
        public string? ResolvedPath { get; set; }
    }
}
