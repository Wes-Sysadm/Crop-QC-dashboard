namespace CropQc.Web.Models;

/// <summary>Read-only statistical attribution, never an inventory allocation or movement authority.</summary>
public sealed class RoomQualityProfileViewModel
{
    public int CurrentBins { get; init; }
    public int SizeRepresentedBins { get; init; }
    public int SizeMissingBins => CurrentBins - SizeRepresentedBins;
    public int StarchRepresentedBins { get; init; }
    public int StarchMissingBins => CurrentBins - StarchRepresentedBins;
    public decimal? ReceivingStarch { get; init; }
    public int ValidSizeFruitCount { get; init; }
    public int EnteredFruitCount { get; init; }
    public int SizeSampleCount { get; init; }
    public int StarchReadingCount { get; init; }
    public IReadOnlyList<RoomQualitySizePoint> Sizes { get; init; } = [];
}

public sealed record RoomQualitySizePoint(int Size, decimal Percentage, int MeasuredFruitCount);
