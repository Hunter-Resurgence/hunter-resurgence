namespace Resurgence.Server;

/// <summary>The store while the pictures move from the local folder to the bucket: a read asks the primary (the bucket), then the legacy store (the folder), so no picture answers 404 while the copy runs.
/// A write goes to the primary only; a delete goes to both, so a picture removed from the bucket does not come back from the folder.
/// Empty the bucket before switching to it again after a time on the disk alone: it is read first, so old objects would bring deleted pictures back.</summary>
public sealed class FallbackPhotoStore(IPhotoStore primary, IPhotoStore legacy) : IPhotoStore
{
    public PhotoInfo? Stat(long account, string name) => primary.Stat(account, name) ?? legacy.Stat(account, name);

    public byte[]? Read(long account, string name) => primary.Read(account, name) ?? legacy.Read(account, name);

    /// <summary>A write-once name that exists only in the folder still "exists".</summary>
    public bool Write(long account, string name, byte[] bytes, bool overwrite = true) =>
        !(!overwrite && legacy.Stat(account, name) is not null) && primary.Write(account, name, bytes, overwrite);

    // the folder first, then the bucket: `admin photos-move` looks for the file after its upload, so an upload that lands after the bucket's delete finds the file gone (#1863)
    public bool Delete(long account, string name)
    {
        var inLegacy = legacy.Delete(account, name);
        return primary.Delete(account, name) | inLegacy;  // both run: a name in the bucket and in the folder goes from both
    }

    /// <summary>The union by name; the primary's entry wins.</summary>
    public IReadOnlyList<PhotoInfo> List(long account, string prefix = "")
    {
        var names = primary.List(account, prefix).ToDictionary(p => p.Name, StringComparer.Ordinal);
        foreach (var p in legacy.List(account, prefix))
            names.TryAdd(p.Name, p);
        return [.. names.Values.OrderBy(p => p.Name, StringComparer.Ordinal)];
    }

    /// <summary>The pictures removed from both; a picture copied but not yet removed from the folder counts twice.</summary>
    public int DeleteAccount(long account)
    {
        var inLegacy = legacy.DeleteAccount(account);  // the folder first, as in Delete
        return primary.DeleteAccount(account) + inLegacy;
    }

    public IEnumerable<long> Accounts() => primary.Accounts().Union(legacy.Accounts());

    public IEnumerable<long> CardFolders() => primary.CardFolders().Union(legacy.CardFolders());
}
