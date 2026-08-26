namespace PCSearch.Core.Models;

public sealed record IndexRoot(
    long Id,
    string Path,
    string NormalizedPath,
    long ScanVersion,
    bool Enabled,
    long? VolumeId = null);
