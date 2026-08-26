using PCSearch.Core.Models;
using PCSearch.Duplicates;

namespace PCSearch.Organizer;

public sealed class DuplicateWorkerOrganizerIdentityService(DuplicateHashWorkerClient worker) : IOrganizerIdentityService
{
    public async Task<string> ComputeFullHashAsync(
        string path,
        long expectedSize,
        DateTime expectedModifiedUtc,
        CancellationToken cancellationToken = default)
    {
        var candidate = new DuplicateHashCandidate(
            "organizer:" + Guid.NewGuid().ToString("N"),
            path,
            expectedSize,
            expectedModifiedUtc,
            DuplicateHashKind.Full);
        DuplicateHashWorkerResponse response = await worker.ComputeAsync(candidate, cancellationToken).ConfigureAwait(false);
        if (!response.Success || string.IsNullOrWhiteSpace(response.Hash))
        {
            throw new OrganizerIdentityException(
                response.ErrorCode ?? "hash_failed",
                response.ErrorMessage ?? "The file identity could not be verified.");
        }

        return response.Hash;
    }
}

public sealed class OrganizerIdentityException(string code, string message, Exception? innerException = null)
    : IOException(message, innerException)
{
    public string Code { get; } = code;
}
