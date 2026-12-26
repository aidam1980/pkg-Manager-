namespace PkgManager.Android;

internal sealed record SelfFileAnalysis(
    string Summary,
    IReadOnlyList<string> SegmentDetails,
    bool HeaderValid,
    bool SegmentTableValid,
    bool CanUnwrapPlainElf,
    string BlockReason);

/// <summary>Read-only facade over the validated FSELF parser.</summary>
internal static class SelfFileAnalyzer
{
    public static SelfFileAnalysis Analyze(Stream stream) => SelfFileProcessor.Analyze(stream);
}
