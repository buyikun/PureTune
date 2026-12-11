namespace CloudLitePlayer.Services;

public static class BatchImportSummary
{
    public sealed record Counts(int Imported, int Duplicates, int Errors, int Skipped);
    public static Counts Count(IEnumerable<(bool Imported, bool Duplicate, string? Error)> results)
    {
        var rows = results.ToArray();
        return new(rows.Count(x => x.Imported), rows.Count(x => x.Duplicate), rows.Count(x => x.Error is not null), rows.Count(x => !x.Imported && !x.Duplicate && x.Error is null));
    }
}
