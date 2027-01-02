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

    /// <summary>The body of a reply that is written as it is made, for the tests that call the routes without a connection.</summary>
    public static async Task<MemoryStream> Written(this Reply reply)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var file = new MemoryStream();
        http.Response.Body = file;
        await reply.Streamed!(http);
        file.Position = 0;
        return file;
    }
}
