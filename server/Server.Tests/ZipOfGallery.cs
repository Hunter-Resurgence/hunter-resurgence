namespace Resurgence.Server.Tests;

/// <summary>The gallery's zip as a whole file, for the tests that look inside it.</summary>
static class ZipOfGallery
{
    public static byte[] GalleryZip(this State state, long account, CancellationToken cancel = default)
    {
        using var file = new MemoryStream();
        state.WriteGalleryZip(account, file, cancel).GetAwaiter().GetResult();
        return file.ToArray();
    }
}
