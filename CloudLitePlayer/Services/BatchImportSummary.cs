namespace CloudLitePlayer.Services;

public static class BatchImportSummary
{
    public sealed record Counts(int Imported, int Duplicates, int Errors);
    public static Counts Count(IEnumerable<(bool Imported, bool Duplicate, string? Error)> results)
        => new(results.Count(x => x.Imported), results.Count(x => x.Duplicate), results.Count(x => x.Error is not null));
}
