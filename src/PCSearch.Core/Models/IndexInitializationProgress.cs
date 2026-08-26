namespace PCSearch.Core.Models;

public enum IndexInitializationStage
{
    OpeningDatabase,
    UpgradingDatabase,
    DiscoveringVolumes,
    LoadingIndex,
    Ready,
}

public sealed record IndexInitializationProgress(
    IndexInitializationStage Stage,
    int CompletedSteps,
    int TotalSteps,
    int? SchemaVersion = null)
{
    public bool IsIndeterminate => TotalSteps <= 0;
    public double Percentage => IsIndeterminate
        ? 0
        : Math.Clamp(CompletedSteps * 100d / TotalSteps, 0d, 100d);
}
