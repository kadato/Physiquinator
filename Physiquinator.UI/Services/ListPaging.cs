namespace Physiquinator.UI.Services;

/// <summary>Client-side reveal-in-chunks paging for lazy lists.</summary>
public static class ListPaging
{
    public const int PageSize = 50;

    public static (int Loaded, bool HasMore) First(int total) => Next(0, total);

    public static (int Loaded, bool HasMore) Next(int loaded, int total)
    {
        var next = Math.Min(loaded + PageSize, total);
        return (next, next < total);
    }
}
