namespace Resurgence.Ui;

/// <summary>Where each reserve's map picture (<c>map-&lt;NN&gt;</c>) sits in the world picture (<c>map-world</c>), for the launch map's world view and for places given in world metres. The world picture is the square of world
/// <c>x</c> and <c>z</c> from <see cref="Edge"/> negated to <see cref="Edge"/>; a reserve's picture is the box of the facts file's <c>reserves[].map</c> (world <c>x</c> and <c>z</c> of its left, top, right and
/// bottom edges, docs/server.md#the-launch-map). The table repeats those boxes, and WorldMapTests keeps it equal to the facts file.</summary>
public static class WorldMap
{
    const double Edge = 16384;

    internal static readonly IReadOnlyDictionary<int, (int Left, int Top, int Right, int Bottom)> Boxes = new Dictionary<int, (int, int, int, int)>
    {
        [1] = (-16384, 2048, -8848, 9584), [2] = (-11952, 4292, -6876, 9368), [3] = (-9120, 2960, -4940, 7140), [4] = (-14936, -7272, -8000, -336),
        [5] = (7408, -1652, 11492, 2432), [6] = (5192, -6672, 9416, -2444), [7] = (-4856, 6084, 276, 11220), [8] = (1284, -3652, 5532, 592),
        [9] = (584, 8364, 5016, 12800), [10] = (-8176, -13968, -1520, -7312), [11] = (-8544, -3508, -1812, 3228), [12] = (3540, 5292, 9064, 10816),
    };

    static double Pc(double world) => (world + Edge) / (2 * Edge) * 100;

    /// <summary>A place given in percent of a reserve's picture, in percent of the world picture; null for a reserve that has no box here.</summary>
    public static (double X, double Y)? At(int reserve, double x, double y) =>
        Boxes.TryGetValue(reserve, out var b) ? (Pc(b.Left + x / 100 * (b.Right - b.Left)), Pc(b.Top + y / 100 * (b.Bottom - b.Top))) : null;

    /// <summary>A place given in world metres (<c>x</c> and <c>z</c>, a feeder's of <c>GET /account/feeders</c>) in percent of the reserve's picture, where the launch map marks the same item; null for a reserve that has no box here.</summary>
    public static (double X, double Y)? OnReserve(int reserve, double x, double z) =>
        Boxes.TryGetValue(reserve, out var b) ? ((x - b.Left) / (b.Right - b.Left) * 100, (z - b.Top) / (b.Bottom - b.Top) * 100) : null;

    /// <summary>A reserve's picture on the world picture, in percent: left, top, width and height; null for a reserve that has no box here.</summary>
    public static (double X, double Y, double Width, double Height)? Box(int reserve) =>
        Boxes.TryGetValue(reserve, out var b) ? (Pc(b.Left), Pc(b.Top), (b.Right - b.Left) / (2 * Edge) * 100, (b.Bottom - b.Top) / (2 * Edge) * 100) : null;
}
