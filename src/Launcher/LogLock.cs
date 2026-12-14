using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using static Resurgence.Launcher.LogLock;

namespace Resurgence.Launcher;

/// <summary>
/// The game's log file writer has no lock of its own: a line written by one thread while another thread writes or flushes the log can crash the game.
/// At each start of the known exe the launcher starts the game suspended and wraps the writer's write and flush entries in the game's own memory lock:
/// two small functions in a page of the game's memory take the lock, call the original entry and release the lock, and the writer's table of entries
/// points at them. Every value is checked before anything is written; on any other exe or any other value nothing is written and the game starts as it is.
/// Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Table">Offset from the image base of the writer's table: three entries, the cleanup, the write and the flush.</param>
/// <param name="Cleanup">Offset of the cleanup entry the table holds (checked, never changed).</param>
/// <param name="Write">Offset of the write entry (two arguments on the stack, the writer in ecx).</param>
/// <param name="Flush">Offset of the flush entry (no argument, the writer in ecx).</param>
/// <param name="Lock">Offset of the game's memory lock, a Windows critical section the game creates before its first log line.</param>
/// <param name="Enter">Offset of the exe's import of <c>EnterCriticalSection</c>.</param>
/// <param name="Leave">Offset of the exe's import of <c>LeaveCriticalSection</c>.</param>
public sealed record LogLock(string ExeSha256, uint Table, uint Cleanup, uint Write, uint Flush, uint Lock, uint Enter, uint Leave)
{
    /// <summary>The exe Steam serves since November 2026 (its SHA-256 written as bytes).</summary>
    public static readonly LogLock Known = new(Convert.ToHexStringLower([38, 250, 59, 103, 124, 212, 15, 46, 213, 173, 25, 87, 221, 136, 153, 61, 48, 190, 35, 47, 217, 235, 142, 213, 114, 82, 247, 150, 121, 111, 45, 58]),
        Table: 10880620, Cleanup: 1698912, Write: 1700352, Flush: 1699728, Lock: 14214368, Enter: 9806144, Leave: 9806160);

    /// <summary>The flush function starts this many bytes into the page, after the write function.</summary>
    public const int FlushAt = 44;

    /// <summary>The exe's SHA-256 (lowercase hex); null when it cannot be read.</summary>
    public static string? Sha256(string exe)
    {
        try
        {
            using var f = File.OpenRead(exe);
            return Convert.ToHexStringLower(SHA256.HashData(f));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The two functions for an image loaded at <paramref name="image"/>: the write one, then the flush one at <see cref="FlushAt"/>. They use absolute addresses only, so they run at any address.</summary>
    public byte[] Code(uint image)
    {
        var (lk, enter, leave) = (D(image + Lock), D(image + Enter), D(image + Leave));
        return [
            // write: push ecx, push lock, call [Enter], pop ecx; push the two arguments again; mov eax, Write; call eax
            .. H("5168"), .. lk, .. H("FF15"), .. enter, .. H("59 FF742408 FF742408 B8"), .. D(image + Write), .. H("FFD0"),
            // keep the result: push eax, push lock, call [Leave], pop eax, ret 8
            .. H("5068"), .. lk, .. H("FF15"), .. leave, .. H("58 C20800"),
            // flush: push ecx, push lock, call [Enter], pop ecx, mov eax, Flush; call eax; push lock, call [Leave], ret
            .. H("5168"), .. lk, .. H("FF15"), .. enter, .. H("59 B8"), .. D(image + Flush), .. H("FFD0 68"), .. lk, .. H("FF15"), .. leave, .. H("C3"),
        ];
    }

    /// <summary>Checks the table, then writes the two functions and points the table at them; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0 || game.Read(image + Table, 12) is not { } table) return "the game's memory could not be read";
        byte[] expected = [.. D(image + Cleanup), .. D(image + Write), .. D(image + Flush)];
        if (!table.AsSpan().SequenceEqual(expected)) return "the log writer's table holds other values";
        var code = Code(image);
        var page = game.Allocate(code.Length);
        if (page == 0) return "no memory could be allocated in the game";
        if (!game.Write(page, code)) return "the lock's functions could not be written";
        return game.Write(image + Table + 4, [.. D(page), .. D(page + FlushAt)]) ? null : "the log writer's table could not be written";
    }

    /// <summary>Applies the lock to a game started suspended, logs the outcome, then resumes the game in every case; false when it could not be resumed.</summary>
    public bool ApplyAndResume(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's log lock is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's log lock is applied");
        return game.Resume();
    }

    internal static byte[] D(uint value) => BitConverter.GetBytes(value);
    internal static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    /// <summary>Every place of <paramref name="needle"/> in <paramref name="haystack"/> (overlaps included), as addresses: <paramref name="at"/> is the address of the first byte.</summary>
    internal static List<uint> Find(byte[] haystack, byte[] needle, uint at)
    {
        var found = new List<uint>();
        for (int from = 0, i; (i = haystack.AsSpan(from).IndexOf(needle)) >= 0; from += i + 1) found.Add(at + (uint)(from + i));
        return found;
    }
}

/// <summary>
/// In the current game the Snow Goose's call animation raises an event of its own instead of the one the other birds' call animations raise, so its call is heard but never registers as a clue.
/// At each start of the known exe (the one of <see cref="LogLock.Known"/>), while the game is suspended, the launcher points one call of the game at a small function in a page of the game's memory.
/// The game makes that call for each event of an animation it loads; the function looks at the event's name: when it is exactly the 28 characters <c>snd_snow_goose_call_sequence</c>,
/// it hands the game the name <c>play_call_sound</c> instead (kept after the function in the game's own text form: the 15 characters, their count and the capacity), then jumps to the game's own
/// registration function. Every other name passes through unchanged. Every value is checked before anything is written; on any other exe or any other value nothing is written and the game starts as it is.
/// Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the call that registers one event of an animation: a call of <paramref name="Register"/>, pointed at the function.</param>
/// <param name="Args">Offset of the 13 bytes before that call that push its arguments (checked, never changed).</param>
/// <param name="CategoryPush">Offset of the push of the events' category before them (checked, never changed).</param>
/// <param name="Category">Offset of the category's text, <c>animation_track_event</c> (checked, never changed).</param>
/// <param name="Register">Offset of the game's registration function (its first 12 bytes checked, never changed).</param>
public sealed record GooseCall(string ExeSha256, uint Site, uint Args, uint CategoryPush, uint Category, uint Register)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly GooseCall Known = new(LogLock.Known.ExeSha256, Site: 5041552, Args: 5041539, CategoryPush: 5041502, Category: 11006028, Register: 6946480);

    /// <summary>The new name starts this many bytes into the page, after the function; <see cref="Size"/> is the whole.</summary>
    public const int NameAt = 96, Size = 124;

    /// <summary>The function for an image loaded at <paramref name="image"/>, written at <paramref name="page"/> (where its new name is).</summary>
    public byte[] Code(uint image, uint page) => [
        // mov eax, [esp+4] (the name); cmp [eax+16], 28 (its count); jne to the jump; mov eax, [eax] (its characters)
        .. H("8B442404 8378101C 7548 8B00"),
        // the 28 characters four at a time ("snd_", "snow", "_goo", "se_c", "all_", "sequ", "ence"), each followed by jne to the jump
        .. H("8138736E645F 753E 817804736E6F77 7535 8178085F676F6F 752C 81780C73655F63 7523 817810616C6C5F 751A 81781473657175 7511 817818656E6365 7508"),
        // the same name: mov [esp+4], the new name
        .. H("C7442404"), .. D(page + NameAt),
        // the jump: mov eax, Register; jmp eax; then filler up to the name
        .. H("B8"), .. D(image + Register), .. H("FFE0 CCCCCCCCCCCCCC"),
        // the new name as the game keeps text: 16 bytes of characters, the count, the capacity, 4 unused bytes
        .. "play_call_sound\0"u8, .. D(15), .. D(15), .. D(0),
    ];

    /// <summary>The call instruction at <see cref="Site"/> of an image loaded at <paramref name="image"/> when it calls <paramref name="target"/>.</summary>
    byte[] Call(uint image, uint target) => [.. H("E8"), .. D(unchecked(target - (image + Site + 5)))];

    /// <summary>Checks the five places, then writes the function and points the call at it; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        (uint At, byte[] Expected, string What)[] checks = [
            (Site, Call(image, image + Register), "the registration call"),
            (Args, H("55 8D4C244C 51 56 8BCF 896C247C"), "the registration call's arguments"),
            (CategoryPush, [.. H("6A15 68"), .. D(image + Category)], "the category's push"),
            (Category, [.. "animation_track_event\0"u8], "the category's text"),
            (Register, H("55 8BEC 83E4F8 81EC1C040000"), "the registration function"),
        ];
        foreach (var (at, expected, what) in checks)
        {
            if (game.Read(image + at, expected.Length) is not { } found) return "the game's memory could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"other values in {what}";
        }
        var page = game.Allocate(Size);
        if (page == 0) return "no memory could be allocated in the game";
        if (!game.Write(page, Code(image, page))) return "the function could not be written";
        return game.Write(image + Site, Call(image, page)) ? null : "the registration call could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's goose call patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's goose call patch is applied");
    }
}

/// <summary>
/// In the current game one of a rabbit's nervous standing animations plays a loud honk where the game before played a quiet stomp, so a dozen rabbits around make constant noise; the honk belongs to the event's possessed rabbits only.
/// A snow goose in flight raises its call sound about three times a second and each raise starts a recording about half the time, so a flock that has turned real asks for dozens of honk sounds every two seconds (measured in the game, #1595).
/// At each start of the known exe (the one of <see cref="LogLock.Known"/>), while the game is suspended, the launcher points the start of the game's function that plays an animal's sounds at a small function in a page of the game's memory.
/// The small function looks at the sound about to play. For every sound but the rabbit's honk and the snow goose's flight honk it runs the game's own code unchanged. For the rabbit's honk it looks at the animal that makes it: an animal whose behaviour profile is one of the event's keeps the honk;
/// any other animal, and any case that cannot be identified (every step to the profile is guarded), gets the rabbit's quiet stomp instead, which the function finds in the game's own table of sounds and hands over in place of the honk
/// (a game whose table has no stomp plays the honk as before). For the goose's flight honk it keeps a count in its own page and lets one in <c>7</c> through to the game's code; the others return at once, as if the game had decided not to play it
/// (7 is prime, so that the goose heard rotates through a flock; it was 1 in 23 first, which left a flock silent for long stretches, and 1 in 7 keeps a flock of up to about 6 geese audible with its honks played whole, while with about 12 geese or a second flock in range some honks are still cut). Magpie geese and every other sound are not counted.
/// It uses absolute addresses for the image base's values and for the count's place, so it is built for the image base and for the page's address; the page is writable for the count, which is the only game memory the goose's path writes (the rabbit's path only replaces the sound argument on the stack with the stomp).
/// Every value is checked before anything is written; on any other exe or any other value nothing is written and the game starts as it is. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the start of the game's function that plays an animal's sounds: its first six bytes are replaced by a jump to the function and a filler.</param>
/// <param name="Profile">Offset of the value the function compares the animal's first field with, to know it is the kind of animal that has a behaviour profile.</param>
/// <param name="Checks">The places checked before anything is written, in order (the first is the site): the offset from the image base and the expected bytes as hex, where <c>@N</c> stands for the 4 bytes of the image base plus <c>N</c>.</param>
public sealed record RabbitSound(string ExeSha256, uint Site, uint Profile, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly RabbitSound Known = new(LogLock.Known.ExeSha256, Site: 6747264, Profile: 10909564, Checks: [
        // the start of the function (the site's six bytes, then the push of its handler's address and the next instruction, which overwrites eax) and the places in and around it the function relies on
        (6747264, "55 8B EC 83 E4 F8 6A FF 68 @8952384 64 A1 00 00 00 00"),
        (6747308, "8B F9 89 7C 24 18 8B 57 1C 89 54 24 14 3B 57 20"),
        (6747330, "8B 0A 85 C9"),
        (6747340, "8B 01 8B 49 04 3B C1"),
        (6747360, "8B 75 08 3B 30 74 0C 83 C0 04 3B C1 75 F2"),
        (6747379, "8B 45 0C 8B 48 04"),
        (6747820, "83 C2 14"),
        (6747854, "C2 08 00"),
        // the places the function reaches the animal and the table of sounds through (the first: the dispatcher's loop, the listener call and the code after it, which neither reads what a listener leaves in eax nor keeps anything there: a skipped honk returns early)
        (6945691, "8B 0F 83 3C A9 00 8D 04 A9 74 0F 8B 08 8B 44 24 3C 8B 11 8B 52 04 50 53 FF D2 45 3B EE 75 E1 80 7B 1B 00 C6 43 1A 00 0F 84 BB 00 00 00 8B 57 04 8B 07"),
        (6944776, "8D 70 10 38 5C 24 20 74 64 8B 50 0C 8B 44 24 18 89 16"),
        (2510786, "8B 80 6C 12 00 00 8B 50 0C 3B 51 04"),
        (2636364, "8B 83 6C 12 00 00 8B 40 0C 85 C0 75 08 33 FF 89 7C 24 20 EB 0B 05 4C FF FF FF 89 44 24 20 8B F8 57 89 9F 74 04 00 00"),
        (2392707, "C7 86 B4 00 00 00 @10909564"),
        (2631587, "8B 86 1C 12 00 00 53 8B 58 04 57 56 32 D2 8B CB E8"),
        (2635882, "8B 44 24 38 8D 50 0C 52 8B 50 08 52"),
        (2614156, "68 @10752268"),
        (2614235, "8D 4F 0C E8"),
        (10752268, "A0 A5 75 A3"),
        (231233, "83 7E 14 10 72 02 8B 36"),
        // the dispatcher's other exit after the listener call (the loop's end): restores its frame and returns, reading nothing a listener leaves in eax
        (6945923, "8B 4C 24 28 64 89 0D 00 00 00 00 59 5F 5E 5D 5B 83 C4 20 C2 08 00"),
    ]);

    /// <summary>The size of the function and its count, in bytes.</summary>
    public const int Size = 212;

    /// <summary>The function for an image loaded at <paramref name="image"/>, to be written at the start of a writable page of the game's memory at <paramref name="page"/>: <see cref="Size"/> bytes, the last four of them the goose honk's count.</summary>
    public byte[] Code(uint image, uint page) => [
        // mov eax, [esp+4] (the sound); mov eax, [eax] (its id); the rabbit's honk: je to its case; not the goose's flight honk: jne to the game's own code
        .. H("8B442404 8B00 3D8A6B39B2 742A 3DB6DE2550 7516"),
        // the goose's flight honk: lock dec the count; at zero or below play it and start the next round, else ret 8 without playing
        .. H("F0FF0D"), .. D(page + 208), .. H("7E03 C20800 C705"), .. D(page + 208), .. D(7),
        // the game's own first six bytes of the function, then mov eax, the rest of the function; jmp eax: every other sound, a played goose honk and a possessed rabbit's honk go this way
        .. H("558BEC83E4F8 B8"), .. D(image + Site + 6), .. H("FFE0"),
        // the honk's case: mov eax, [esp+8] (the animal); then its first field must be the value that marks a kind of animal with a behaviour profile, each link tested for null on the way (null: the stomp)
        .. H("8B442408 85C0 7456 8B4004 85C0 744F 8138"), .. D(image + Profile), .. H("7547"),
        // the links on to the profile's name (null: the stomp); a name shorter than 16 characters gets the stomp
        .. H("8B80C0030000 85C0 743D 8B801C120000 85C0 7433 8B4004 85C0 742C 83782010 7226 8B400C"),
        // the name's first 16 characters four at a time: a difference gets the stomp, the event's profile jumps back to the game's own code
        .. H("8138616E696D 751B 817804616C2E77 7512 81780865726577 7509 81780C6F6C665F 7495"),
        // the stomp: push ebx, esi; walk the game's table of sounds (entries of 20 bytes, each a list of sounds) for the sound with the stomp's id, none: the game's own code
        .. H("53 56 8B511C 3B5120 7329 8B32 85F6 741A 8B06 3B4604 7313 8B18 85DB 7408 813B3BB5DCC2 740A 83C004 EBE8 83C214 EBD6"),
        // found: mov [esp+12], it (the sound the game plays); pop esi, ebx; jmp back to the game's own first six bytes above
        .. H("895C240C 5E 5B E95BFFFFFF"),
        // a filler, then the count (1: the first honk after the start plays)
        .. H("CC"), .. D(1),
    ];

    internal static byte[] Expect(string expected, uint image) =>
        H(Regex.Replace(expected, @"@(\d+)", m => Convert.ToHexString(D(image + uint.Parse(m.Groups[1].Value)))));

    /// <summary>Checks every place, then writes the function and points the site at it; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = Expect(Checks[i].Expected, image);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        var page = game.Allocate(Size, writable: true);
        if (page == 0) return "no memory could be allocated in the game";
        if (!game.Write(page, Code(image, page))) return "the sound function could not be written";
        // jmp to the page, then a filler for the sixth byte
        return game.Write(image + Site, [.. H("E9"), .. D(unchecked(page - (image + Site + 5))), .. H("90")]) ? null : "the jump to the sound function could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's rabbit sound patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's rabbit sound patch is applied");
    }
}

/// <summary>
/// The game picks an animal's coat from its species' coat table: for each texture slot of the animal's model it finds the table's group by the slot's name, picks one of the group's layers by weight, and finds that layer among the model's by name,
/// each time with an exact comparison of the letters; when the group or the layer is not found, it picks one of the slot's layers at random with about the same chance each. Since the game update of late October the snowshoe hare's coat tables
/// are filed under a name whose letter case differs from the one the hare's model uses, so the game finds no group and picks one of the model's three skins at random, each with about the same chance: the normal one, the albino one and the seasonal event's.
/// At each start of the known exe (the one of <see cref="LogLock.Known"/>), while the game is suspended, the launcher points the two calls of the game's exact comparison of two names (the group lookup and the layer match after the weighted pick)
/// at one small function in a page of the game's memory. The function takes the same arguments the same way (two addresses in ecx and edx, the length on the stack, the caller removes it) and calls the compare the game already imports,
/// <c>_memicmp</c>, which ignores letter case, on the same bytes in the same order; it returns that function's result, which like the original is zero for equal names, negative or positive otherwise, and the callers only test it against zero.
/// The comparison that groups the tables when the file is loaded is not touched: it must stay exact (so are the game's other comparisons of names, such as the props lookup's, which the hare's coat does not go through). Every value is checked before anything is written; on any other exe or any other value nothing is written and the game starts as it is.
/// Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Lookup">Offset from the image base of the call in the table lookup: a call of the game's exact compare, pointed at the function.</param>
/// <param name="Layer">Offset of the call in the layer match, the same kind of call, pointed at the function.</param>
/// <param name="Import">Offset of the exe's import of <c>_memicmp</c> (the exe is checked before it runs, so the slot still holds the place of the import's name).</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex.</param>
public sealed record CoatTable(string ExeSha256, uint Lookup, uint Layer, uint Import, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly CoatTable Known = new(LogLock.Known.ExeSha256, Lookup: 4458892, Layer: 4470959, Import: 9806852, Checks: [
        // the two calls, with the instructions that show how they are used: the name's address in edx and the length pushed before, the length removed and the result tested against zero after
        (4458885, "8B 17 EB 02 8B D7 50 E8 BF 06 BC FF 83 C4 04 85 C0"),
        (4470950, "8B 57 F0 EB 03 8D 57 F0 50 E8 9C D7 BB FF 83 C4 04 85 C0"),
        // the group lookup's first instructions: it reads the table's groups of materials; the game has a second, identical-looking lookup for another kind of group, which is not this one
        (4458816, "53 55 8B 6C 24 0C 56 57 8B 78 20 8B 40 24"),
        // the game's compare: its first instructions (the length from the stack, the addresses from edx and ecx), and its two ends (the result in eax, the stack left to the caller)
        (4176, "56 8B 74 24 08 57 83 FE 04 72 19 EB 03"),
        (4275, "C1 F8 1F 5F 83 C8 01 5E C3 5F 33 C0 5E C3"),
        // the import's slot holds the place of its name, which is the hint then the name
        (9806852, "FC D1 B4 00"),
        (11850238, "5F 6D 65 6D 69 63 6D 70 00"),
    ]);

    /// <summary>The function's size.</summary>
    public const int Size = 16;

    /// <summary>The function for an image loaded at <paramref name="image"/>: 16 bytes, to be written at the start of a page of the game's memory.</summary>
    public byte[] Code(uint image) => [
        // push [esp+4] (the length), push ecx, push edx: the arguments of the case-blind compare, the first and second names in the order the game's compare reads them
        .. H("FF742404 51 52"),
        // call [the import]; add esp, 12; ret (the caller removes the length)
        .. H("FF15"), .. D(image + Import), .. H("83C40C C3"),
    ];

    /// <summary>The call instruction at <paramref name="at"/> of an image loaded at <paramref name="image"/> when it calls <paramref name="target"/>.</summary>
    static byte[] Call(uint image, uint at, uint target) => [.. H("E8"), .. D(unchecked(target - (image + at + 5)))];

    /// <summary>Checks every place, then writes the function and points the two calls at it; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = H(Checks[i].Expected);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        var page = game.Allocate(Size);
        if (page == 0) return "no memory could be allocated in the game";
        if (!game.Write(page, Code(image))) return "the compare function could not be written";
        // the layer match first: a group found followed by an exact layer match falls back to the random pick, as before, so a failure between the two writes leaves the game as it was
        return game.Write(image + Layer, Call(image, Layer, page)) && game.Write(image + Lookup, Call(image, Lookup, page)) ? null : "the calls could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's coat table patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's coat table patch is applied");
    }
}

/// <summary>
/// In a multiplayer game the game asks the host whether a retrieving dog may pick a bird up, and a guest's answer comes over the network, but the guest's game reads the dog's answer field on the next frame and nothing clears it between two retrieves:
/// a guest's dog acts on the answer to its previous retrieve (after one refusal its next retrieve fails at the bird, and a stale "yes" lets it take a bird the host's dog already holds). The host's own answer needs no network round trip, so the host never sees this.
/// At each start of the known exe (the one of <see cref="LogLock.Known"/>), while the game is suspended, the launcher points the one call where the game asks that question at a 15-byte routine in a page of the game's memory:
/// it clears the dog's answer field (the dog is in <c>esi</c>, as the game's own function expects), then jumps to the game's own function, which sees the registers and the stack a direct call would leave.
/// The dog then waits for the host's real answer. Every value is checked before anything is written; on any other exe or any other value nothing is written and the game starts as it is. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the call to the game's function that sends the question: only its 4-byte target is changed.</param>
/// <param name="Target">Offset of that function, which the routine jumps to.</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex. The first ends with the call after the instructions around it, the second is the start of the function, the third is the game's setup of the dog that proves the field's offset.</param>
public sealed record DogAnswer(string ExeSha256, uint Site, uint Target, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly DogAnswer Known = new(LogLock.Known.ExeSha256, Site: 3764403, Target: 2703488, Checks: [
        // the dog owner's push of the population id, the dog getter, the bird's index to edx, the dog from the getter to esi, the call (to the function), and the retrieve state 5 set after it
        (3764387, "50 51 8B CB E8 B4 64 EC FF 8B D6 83 C4 04 8B F0 E8 C8 CF EF FF C7 87 9C 00 00 00 05 00 00 00"),
        // the function: its first instructions take the dog from esi
        (2703488, "83 EC 18 85 F6 74 05 8D 4E 14"),
        // the dog's setup, which writes the query id at +168 and the answer at +172, the field the routine clears
        (2691708, "89 BE A8 00 00 00 89 9E AC 00 00 00"),
    ]);

    /// <summary>The routine's size.</summary>
    public const int Size = 15;

    /// <summary>The routine for an image loaded at <paramref name="image"/>, written at <paramref name="page"/>: mov dword ptr [esi+172], 0; jmp the function.</summary>
    public byte[] Code(uint image, uint page) => [.. H("C786AC000000 00000000 E9"), .. D(unchecked(image + Target - (page + Size)))];

    /// <summary>Checks every place, then writes the routine and points the call at it; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = H(Checks[i].Expected);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        var page = game.Allocate(Size);
        if (page == 0) return "no memory could be allocated in the game";
        if (!game.Write(page, Code(image, page))) return "the routine could not be written";
        // only the call's 4-byte target changes, after the opcode: until this write lands no code points at the routine
        return game.Write(image + Site + 1, D(unchecked(page - (image + Site + 5)))) ? null : "the call could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's dog answer patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's dog answer patch is applied");
    }
}

/// <summary>
/// In a multiplayer game a joining player who clicks a lodge on the lodge door's page sends the host a request, and the host answers with whether the lodge has room, the place in it and the shared base position (#1311). The game's handler
/// of that answer sets the base position and stops: the step that tells the page's side to load the lodge is missing, so the guest's click does nothing (the game before the update of late October had it), and each click leaves the host
/// counting one more player in that lodge who never enters or leaves. At each start of the known exe (the one of <see cref="LogLock.Known"/>), while the game is suspended, the launcher points the one jump that ends the handler's body at a 33-byte
/// routine in a page of the game's memory: it queues the lodge load with the answer's owner, lodge, place and permission, through the game's own queue routine as the host's own click does, then jumps to where the handler ended. A refusal
/// (permission 0) queues the load with "no", which the game answers with the page's "overcrowded" text. The host's game never runs the handler's body, so it is unchanged. Every value is checked before anything is written; on any other exe or any other value
/// nothing is written and the game starts as it is. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the jump that ends the handler's body: only its 4-byte displacement is changed.</param>
/// <param name="Back">Offset where that jump goes (the end of the handler), where the routine jumps back to.</param>
/// <param name="Instance">Offset of the game's function that returns its page command queue (no arguments, the queue in <c>eax</c>).</param>
/// <param name="Push">Offset of the game's function that queues a lodge load (the queue in <c>esi</c>, the owner, the lodge, the place and the permission on the stack, which it removes).</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex. The first ends with the jump after the instructions around it, the others are the starts of the two functions,
/// the place where the permission is read as one byte, and the end of the queue routine with the stack bytes it removes.</param>
public sealed record LodgeJoin(string ExeSha256, uint Site, uint Back, uint Instance, uint Push, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly LodgeJoin Known = new(LogLock.Known.ExeSha256, Site: 1345943, Back: 1347657, Instance: 375120, Push: 376848, Checks: [
        // the call of the lodge manager's getter, the base position's address into edx, the manager into ecx, the call that sets the base position, and the jump that ends the handler's body (the site)
        (1345928, "E8 93 52 F3 FF 8D 55 20 8B C8 E8 B9 C1 F0 FF E9 AD 06 00 00"),
        // the function that returns the queue
        (375120, "B8 01 00 00 00 84 05"),
        // the queue routine: its frame start, and (after one address that is relocated) the exception frame setup and 256 bytes of locals
        (376848, "6A FF 68"),
        (376855, "64 A1 00 00 00 00 50 81 EC 00 01 00 00"),
        // the routine reads its fourth argument, the permission, as one byte
        (376917, "80 BC 24 24 01 00 00 00"),
        // and returns removing its four arguments
        (377164, "C2 10 00"),
    ]);

    /// <summary>The routine's size.</summary>
    public const int Size = 33;

    /// <summary>The routine for an image loaded at <paramref name="image"/>, written at <paramref name="page"/>: push esi; push the answer's permission (a byte), place, lodge and owner; call the function that returns the queue;
    /// mov esi, eax; call the queue routine; pop esi; jmp the end of the handler.</summary>
    public byte[] Code(uint image, uint page) =>
    [
        .. H("56 0FB6451C 50 FF7518 FF7514 FF7510 E8"), .. D(unchecked(image + Instance - (page + 20))),
        .. H("8BF0 E8"), .. D(unchecked(image + Push - (page + 27))),
        .. H("5E E9"), .. D(unchecked(image + Back - (page + 33))),
    ];

    /// <summary>Checks every place, then writes the routine and points the jump at it; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = H(Checks[i].Expected);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        var page = game.Allocate(Size);
        if (page == 0) return "no memory could be allocated in the game";
        if (!game.Write(page, Code(image, page))) return "the routine could not be written";
        // only the jump's 4-byte displacement changes, after the opcode: until this write lands no code points at the routine
        return game.Write(image + Site + 1, D(unchecked(page - (image + Site + 5)))) ? null : "the jump could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public bool ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        var why = Apply(game);
        if (why is not null) log?.LogWarning("The game's lodge join patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's lodge join patch is applied");
        return why is null;
    }
}

/// <summary>
/// In a multiplayer game only the host decides that an animal dies, and each animal is simulated by one game, its owner: a guest owns an animal it shot, or one the host hands it because the host is far away.
/// When the host's game killed an animal a guest's game owned, the guest's game ignored the host's death message (it handles that message only for animals it does not own): the animal stayed alive on the guest's screen,
/// and the guest's updates of it turned the host's dead copy back to alive. At each start of the known exe (the one of <see cref="LogLock.Known"/>), while the game is suspended, the launcher points two calls of the game at two routines in a page of the game's memory.
/// The guest's routine, at the call of the game's handling of the death message: on a game that is not the host and owns the animal, it first hands the animal to the game that sent the death, through the game's own change of owner
/// (which tells every other game), then jumps to the game's handling unchanged; the guest's game then plays the death like any other guest's. The host's routine, at the call of the game's state change in its handling of another game's
/// state of an animal: on the host, an animal that is dead stays dead (only the change to "harvested" passes); every other case jumps to the game's state change unchanged. Single-player games reach neither routine.
/// Every value is checked, and each of the two calls with the instructions around it must be in the game's code exactly once, before anything is written; on any other exe or any other value nothing is written and the game starts as it is.
/// Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Code">Offset from the image base of the game's code section, where each of the first two checks must be found once.</param>
/// <param name="CodeSize">Its size in bytes.</param>
/// <param name="GuestSite">Offset of the call of <paramref name="Kill"/> in the game's handling of the death message: only its 4-byte target is changed, to the guest's routine.</param>
/// <param name="HostSite">Offset of the call of <paramref name="SetState"/> in the game's handling of another game's state of an animal: only its 4-byte target is changed, to the host's routine.</param>
/// <param name="HostFlag">Offset of the game's byte that is not zero on the host.</param>
/// <param name="IsRemote">Offset of the game's test whether another game owns the animal (the animal in <c>ecx</c>, the answer in <c>al</c>).</param>
/// <param name="SetOwner">Offset of the game's change of owner, which tells the other games (the animal in <c>ecx</c>, the owner and a flag on the stack, which it removes).</param>
/// <param name="Kill">Offset of the game's handling of a kill (the animal in <c>eax</c>, four arguments on the stack), which the guest's routine jumps to.</param>
/// <param name="SetState">Offset of the game's state change (the animal in <c>eax</c>, the state in <c>edx</c>), which the host's routine jumps to.</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex, where <c>@N</c> stands for the 4 bytes of the image base plus <c>N</c>. The first ends with the guest's call, the second with the host's.</param>
public sealed record RemoteKill(string ExeSha256, uint Code, uint CodeSize, uint GuestSite, uint HostSite, uint HostFlag, uint IsRemote, uint SetOwner, uint Kill, uint SetState, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly RemoteKill Known = new(LogLock.Known.ExeSha256, Code: 4096, CodeSize: 9798756, GuestSite: 1339868, HostSite: 2596239,
        HostFlag: 12833191, IsRemote: 2439360, SetOwner: 2440352, Kill: 2470800, SetState: 2466160, Checks: [
        // the guest's call: the death message's arguments pushed (the sender from the message's header second), the animal to eax, the call of the game's handling of the kill
        (1339852, "0F B6 55 18 8D 4D 1C 51 8B 4B 04 52 51 50 8B C6 E8 AF 41 11 00"),
        // the host's call: the incoming state to edx, the animal to eax, the call of the game's state change
        (2596210, "8B 0E 8B 91 88 12 00 00 83 7A 08 0B 74 14 C0 E0 04 0F B6 D0 0F B6 44 24 0C 0B D0 8B C1 E8 DC 03 FE FF"),
        // the game's handling of the kill: its first instructions take the animal from eax
        (2470800, "51 0F 57 C0 56 57 8B F8 F3 0F 11 87 00 12 00 00"),
        // the whole owner test: the animal in ecx, the answer in al
        (2439360, "A1 @16310268 85 C0 75 0D 68 @10762532 E8 CD C2 23 00 83 C4 04 8B 40 20 8B 91 D0 13 00 00 3B 90 A0 01 00 00 0F 95 C0 C3"),
        // the change of owner: its start (the animal in ecx) and its end (it removes its two arguments)
        (2440352, "83 EC 4C A1 @12825424 33 C4 89 44 24 44 53 55 56 57 8B F9"),
        (2440888, "54 5F 5E 5D 5B 33 CC E8 95 5F 5B 00 83 C4 4C C2 08 00"),
        // a test of the host's byte in the game's own code, which shows its place
        (2443475, "80 3D @12833191 00 74 24 F3 0F 10 8E A8 00 00 00"),
        // the state change's first instructions: the animal in eax, the state in edx
        (2466160, "8B 88 88 12 00 00 3B 51 08 74 64"),
    ]);

    /// <summary>The host's routine starts this many bytes into the page, after the guest's (41 bytes) and a filler; <see cref="Size"/> is the whole.</summary>
    public const int HostAt = 48, Size = 80;

    /// <summary>The two routines for an image loaded at <paramref name="image"/>, written at <paramref name="page"/>: the guest's, then the host's at <see cref="HostAt"/>.</summary>
    public byte[] Routines(uint image, uint page) => [
        // the guest's: cmp byte [the host's byte], 0; jne to the last jump (the host: as before); push eax (the animal); mov ecx, eax; call the owner test
        .. H("803D"), .. D(image + HostFlag), .. H("00 751B 50 8BC8 E8"), .. Rel(image + IsRemote, page + 17),
        // test al, al; jne to the pop (another game owns it: as before); mov ecx, [esp] (the animal); push 0; push [esp+16] (the death's sender); call the change of owner
        .. H("84C0 750E 8B0C24 6A00 FF742410 E8"), .. Rel(image + SetOwner, page + 35),
        // pop eax (the animal); jmp the game's handling of the kill: it sees eax and the stack exactly as the direct call leaves them; on the owner's path ecx and edx were changed by the two calls before, and it does not read them
        .. H("58 E9"), .. Rel(image + Kill, page + 41),
        .. H("CCCCCCCCCCCCCC"),
        // the host's: cmp byte [the host's byte], 0; je to the jump (a guest: as before); mov ecx, [eax+4744] (the animal's state); cmp dword [ecx+8], 7 (dead); jne to the jump
        .. H("803D"), .. D(image + HostFlag), .. H("00 7412 8B8888120000 83790807 7506"),
        // cmp edx, 11 (harvested); je to the jump; ret (the animal stays dead); jmp the game's state change
        .. H("83FA0B 7401 C3 E9"), .. Rel(image + SetState, page + Size),
    ];

    /// <summary>The 4-byte target of a call or jump ending at <paramref name="end"/> that reaches <paramref name="target"/>.</summary>
    static byte[] Rel(uint target, uint end) => D(unchecked(target - end));

    /// <summary>Checks every place and that the two calls are each in the game's code once, then writes the routines and points the two calls at them; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = RabbitSound.Expect(Checks[i].Expected, image);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        if (game.Read(image + Code, (int)CodeSize) is not { } code) return "the game's code could not be read";
        for (var i = 0; i < 2; i++)
            if (Find(code, RabbitSound.Expect(Checks[i].Expected, image), image + Code) is { Count: not 1 } places) return $"check {i + 1} is found {places.Count} times in the game's code, not once";
        var page = game.Allocate(Size);
        if (page == 0) return "no memory could be allocated in the game";
        if (!game.Write(page, Routines(image, page))) return "the routines could not be written";
        // only each call's 4-byte target changes, after the routines: the host's first, which alone only keeps an animal the host killed dead there, so a failure before the guest's leaves the guest's game as before
        if (!game.Write(image + HostSite + 1, Rel(page + HostAt, image + HostSite + 5))) return "the host's call could not be written";
        return game.Write(image + GuestSite + 1, Rel(page, image + GuestSite + 5)) ? null : "the guest's call could not be written (the host's is)";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's remote kill patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's remote kill patch is applied");
    }
}

/// <summary>
/// The game hands its pages four kinds of calls (a key picked in the options, the error page's message, the lost-connection page's message and the countdown of a player who lost the connection) as text it formats from four templates,
/// and each template calls a function of an object the pages do not define, so nothing happens (#768: a key cannot be rebound without the server's page workaround). At each direct start of the known exe (the one of <see cref="LogLock.Known"/>; <see cref="GameProcess.Patch"/>: a start without the host patch runs the game as before),
/// while the game is suspended, the launcher replaces the start of each template by one of the same length that calls the same function on the pages' callback object, and only when that object and the function exist; the rest of each
/// template (the values it formats) stays, a space after it keeps the length. Every template and the one place of the game's code that uses each are checked, and the start of the templates must be found exactly four times in the game's
/// read-only data, before anything is written: on any other value nothing is written and the game starts as it is. A write or a read-back that fails is logged and the game starts anyway: each template keeps its length,
/// so a template that was written calls the page's callback object and one that was not does nothing, as before. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Data">Offset from the image base of the game's read-only data, where the four templates are.</param>
/// <param name="DataSize">Its size in bytes.</param>
/// <param name="Templates">Each template: its offset, the offset of the one instruction that pushes its address (checked, never changed), and the hex of its part after <see cref="Old"/> (the values it formats).</param>
public sealed record KeyBindings(string ExeSha256, uint Data, uint DataSize, (uint At, uint Push, string Tail)[] Templates)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly KeyBindings Known = new(LogLock.Known.ExeSha256, Data: 9805824, DataSize: 2046265, Templates: [
        (10783732, 373748, "25642C2022257322293B"),
        (10783788, 374106, "222573222C2022257322293B"),
        (10783844, 374524, "222573222C2025642C2022257322293B"),
        (10783904, 374910, "25642C2025642C2025752C2022257322293B"),
    ]);

    /// <summary>The start of every template (43 bytes): the call of a function of the object the pages do not define, when it is a function.</summary>
    public const string Old = "69662028747970656F662067616D652E2573203D3D3D202766756E6374696F6E27292067616D652E257328";
    /// <summary>What replaces it (42 bytes): the same call on the pages' callback object, when that object and the function exist; with the space after the template the length is the same.</summary>
    public const string New = "2877696E646F772E657763616C6C6261636B7C7C7B7D292E25732626657763616C6C6261636B2E257328";

    /// <summary>Checks every template and its use, then writes the four and reads them back; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        var old = H(Old);
        for (var i = 0; i < Templates.Length; i++)
        {
            var (at, push, tail) = Templates[i];
            byte[] before = [.. old, .. H(tail), 0];
            if (game.Read(image + at, before.Length) is not { } found || !found.AsSpan().SequenceEqual(before)) return $"template {i + 1} holds other values";
            if (game.Read(image + push, 5) is not { } use || !use.AsSpan().SequenceEqual((byte[])[104, .. D(image + at)])) return $"the use of template {i + 1} holds other values";
        }
        if (game.Read(image + Data, (int)DataSize) is not { } data) return "the game's read-only data could not be read";
        var starts = Find(data, old, image + Data);
        if (!starts.SequenceEqual(Templates.Select(t => image + t.At).Order())) return $"the templates' start is found {starts.Count} times in the game's data, not at exactly the {Templates.Length} known places";
        var writes = Templates.Select(t => (At: image + t.At, Bytes: (byte[])[.. H(New), .. H(t.Tail), 32])).ToList();
        for (var i = 0; i < writes.Count; i++)
            if (!game.Write(writes[i].At, writes[i].Bytes)) return $"template {i + 1} could not be written ({i} written before it)";
        for (var i = 0; i < writes.Count; i++)
            if (game.Read(writes[i].At, writes[i].Bytes.Length) is not { } back || !back.AsSpan().SequenceEqual(writes[i].Bytes)) return $"template {i + 1} reads back otherwise";
        return null;
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/> in every case.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's key binding patch is not applied, the game starts anyway (each template keeps its length, a template written calls the pages' callback object, one not written does nothing as before): {Why}", why);
        else log?.LogInformation("The game's key binding patch is applied");
    }
}

/// <summary>
/// In a multiplayer game the game can add a joint of a character's ragdoll (for example when another player faints or dies on the screen) for a body that is not yet in the physics world, because another of the game's threads held the physics world at that moment;
/// the game then closes with an access violation (a host's game closed twice as his dog carried a bird into a ground blind, a guest's game three seconds after another player fainted).
/// At each start of the known exe (the one of <see cref="LogLock.Known"/>), while the game is suspended, the launcher points two places of the game at two routines that take 86 bytes of one page of the game's memory.
/// The first routine is at the start of the "add it now" branch of the game's function that adds a joint to the physics world: it reads the joint's two bodies, and when a body is present and is not in this world it leaves through the exit
/// the function uses after it has queued an add ("a queued add": it returns nothing and leaves the stack as it found it), without queueing one: the skipped call queues nothing. Otherwise it runs the two instructions the jump replaced and jumps back.
/// On the route seen in the crash dump (a character's ragdoll enabled while another thread holds the physics world) the joint was also queued behind its bodies, so it still comes in; a joint added at once with nothing queued behind it
/// (the dog's carry of a bird, if its attachment is put off at the same instant) is dropped: the bird does not hang from the dog for that one carry.
/// The second routine is the companion: a joint that was not added has no owner, and the "remove it now" branch of the game's function that removes a joint from the physics world crashes on a joint without an owner (for example when the dog drops the bird).
/// It reads the joint's owner and, when there is none, leaves through the exit that function uses after it has queued a remove ("a queued remove": it answers false and leaves the stack as it found it), without queueing one;
/// otherwise it runs the two instructions its jump replaced and jumps back. A joint that was not added is therefore not removed either.
/// Not tried in the game: it narrows the race between the game's threads, it does not close it.
/// Every value of both is checked before anything is written; on any other exe or any other value nothing is written and the game starts as it is. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the start of the "add it now" branch: its 7 bytes (two instructions) are replaced by a jump to the add routine and two filler bytes.</param>
/// <param name="Back">Offset of the instruction after the two replaced ones, where the add routine jumps back.</param>
/// <param name="Skip">Offset of the function's exit for a queued add, which the add routine jumps to for a body that is not in this world.</param>
/// <param name="RemoveSite">Offset of the start of the "remove it now" branch: its 5 bytes (two instructions) are replaced by a jump to the remove routine.</param>
/// <param name="RemoveBack">Offset of the instruction after the two replaced ones, where the remove routine jumps back.</param>
/// <param name="RemoveSkip">Offset of the function's exit for a queued remove, which the remove routine jumps to for a joint without an owner.</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex. The first is the add function from its start through the add site and the instructions after it, the second is the place that crashes on a body added too early (it shows the island and the joint's owner at +8),
/// the third is the remove function from its start through the remove site and the instructions after it, the fourth reads the joint's two bodies at +20 and +24, the fifth reads a body's world at +8: the two places the add routine copies.</param>
public sealed record JointGuard(string ExeSha256, uint Site, uint Back, uint Skip, uint RemoveSite, uint RemoveBack, uint RemoveSkip, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly JointGuard Known = new(LogLock.Known.ExeSha256, Site: 7499078, Back: 7499085, Skip: 7499067, RemoveSite: 7499414, RemoveBack: 7499419, RemoveSkip: 7499400, Checks: [
        // the function: the world's lock test, the queued add (its exit at 7499067: xor eax, eax and the pops), then the site (the joint to esi, its second body's world to ecx) and the call that follows
        (7499024, "83 EC 08 53 8B D9 8B 83 84 00 00 00 85 C0 56 57 74 24 8B 44 24 18 8D 4C 24 0C 51 8B CB C6 44 24 10 08 89 44 24 14 E8 A5 A2 FF FF 33 C0 5F 5E 5B 83 C4 08 C2 04 00 8B 74 24 18 8B 4E 0C 8B 11 8B 42 10 FF D0 83 F8"),
        // the place that crashes: the body's island, and the joint's owner written at +8
        (7644461, "8B 83 B8 00 00 00 89 46 08 83 40 1C 01"),
        // the remove function: the world's lock test, the queued remove (its exit at 7499400: the answer false and the pops), then the site (the joint to edi, whose owner the routine reads) and the instructions after it
        (7499360, "83 EC 08 56 8B F1 83 BE 84 00 00 00 00 74 27 8B 44 24 14 8D 4C 24 04 51 8B CE C6 44 24 08 09 89 44 24 0C E8 58 A1 FF FF 8B 44 24 10 C6 00 00 5E 83 C4 08 C2 08 00 57 8B 7C 24 18 C7 86 84 00 00 00 01 00 00 00"),
        // the place that reads the joint's two bodies, at +20 and +24
        (7644336, "8B 46 14 8B 56 18"),
        // the place that reads a body's world, at +8
        (7644423, "52 8B 50 08 50 52"),
    ]);

    /// <summary>The remove routine starts this many bytes into the page, after the add routine (41 bytes) and a filler; <see cref="Size"/> is the whole.</summary>
    public const int RemoveAt = 64, Size = 86;

    /// <summary>The two routines for an image loaded at <paramref name="image"/>, written at <paramref name="page"/>: the add routine, then the remove routine at <see cref="RemoveAt"/>.</summary>
    public byte[] Code(uint image, uint page) => [
        // mov esi, [esp+24] (the joint); mov eax, [esi+20] (body A); test eax, eax; jz to body B; cmp [eax+8], ebx (its world against this one, in ebx); jne to the skip jump
        .. H("8B742418 8B4614 85C0 7405 395808 7514"),
        // mov eax, [esi+24] (body B); test eax, eax; jz to the instruction replaced; cmp [eax+8], ebx; jne to the skip jump
        .. H("8B4618 85C0 7405 395808 7508"),
        // mov ecx, [esi+12] (the second replaced instruction); jmp back after the site
        .. H("8B4E0C E9"), .. D(unchecked(image + Back - (page + 36))),
        // the skip jump: jmp the function's exit for a queued add (nothing is queued)
        .. H("E9"), .. D(unchecked(image + Skip - (page + 41))),
        // the filler up to the remove routine
        .. H(string.Concat(Enumerable.Repeat("CC", RemoveAt - 41))),
        // push edi; mov edi, [esp+24] (the joint; the two replaced instructions); cmp dword [edi+8], 0 (its owner); je to the pop (no owner)
        .. H("57 8B7C2418 837F0800 7405"),
        // an owner: jmp back after the replaced instructions
        .. H("E9"), .. D(unchecked(image + RemoveBack - (page + RemoveAt + 16))),
        // no owner: pop edi (what the exit expects); jmp the function's exit for a queued remove (nothing is queued)
        .. H("5F E9"), .. D(unchecked(image + RemoveSkip - (page + Size))),
    ];

    /// <summary>Checks every place, then writes the routines and points the two sites at them; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = H(Checks[i].Expected);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        var page = game.Allocate(Size);
        if (page == 0) return "no memory could be allocated in the game";
        if (!game.Write(page, Code(image, page))) return "the routines could not be written";
        // each site in one write, after the routines: until a write lands no code points at them. The remove site first: it alone changes nothing that works today (a joint without an owner is only there once the add site skips one), and the add site is never there without it
        if (!game.Write(image + RemoveSite, [.. H("E9"), .. D(unchecked(page + RemoveAt - (image + RemoveSite + 5)))])) return "the remove jump could not be written";
        return game.Write(image + Site, [.. H("E9"), .. D(unchecked(page - (image + Site + 5))), .. H("9090")]) ? null : "the add jump could not be written, so the guard is not in force; the remove jump is written and changes nothing";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's joint guard is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's joint guard is applied");
    }
}

/// <summary>
/// In trophy shot mode, the trophy lodge and the profile photo mode the game shows the hint "Toggle H for help", but the help is toggled by the key bound to "Make sound" (F by default): the letter H is written into the hint's text in every language.
/// At each start of the known exe (the one of <see cref="LogLock.Known"/>), while the game is suspended, the launcher points the start of the game's text lookup (the function that finds a text by the hash of its key) at a routine in a page of the game's memory.
/// For every other text the routine runs the game's own code unchanged. For this one hint it runs the normal lookup first, so the language the game loaded decides, then looks at the first byte of the text found and hands the game the same sentence
/// with the letter replaced by the game's own key token for "Make sound" (English and the languages that use the English text, German, Polish, Portuguese of Brazil and Russian), so the game itself shows whatever key the player has bound;
/// any other text is left as it is. The texts are kept after the routine in a table of their address and length, each followed by a zero byte. Only the table's addresses are absolute; the call to the game's string assignment is relative, computed from the image base and the page, so the routine is built for both.
/// Every value is checked before anything is written; on any other exe or any other value nothing is written and the game starts as it is. Nothing on disk changes (#1218).
/// Not tried in the game.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the start of the game's text lookup: its first 7 bytes (four instructions) are replaced by a jump to the routine and two filler bytes.</param>
/// <param name="Back">Offset of the instruction after the seven replaced bytes, where the routine jumps back.</param>
/// <param name="Assign">Offset of the game's string assignment the routine calls to replace the text (its first 11 bytes checked, never changed).</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex. The first is the site's function start (11 bytes: the 7 the routine runs itself and the next instructions), the second the string assignment's start,
/// the third the only call of the lookup (it passes the game's text lookup object, which owns the tables, in eax and calls the site).</param>
public sealed record HelpHint(string ExeSha256, uint Site, uint Back, uint Assign, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly HelpHint Known = new(LogLock.Known.ExeSha256, Site: 6959504, Back: 6959511, Assign: 29904, Checks: [
        (6959504, "51 53 55 8B 6C 24 14 56 8B F0 57"),
        (29904, "53 8B 5C 24 08 56 57 8B F1 85 DB"),
        (6959377, "8B C5 E8 78 00 00 00"),
    ]);

    /// <summary>The replacement texts: the first for the languages that read as English, then German, Polish, Portuguese of Brazil and Russian (the first byte of the loaded text tells which); each carries the token of the "Make sound" key.</summary>
    public static readonly string[] Texts = [
        "Toggle {[SETTING_MAKE_SOUND]} for help",
        "Drücken Sie {[SETTING_MAKE_SOUND]}, um Hilfe zu erhalten",
        "Naciśnij {[SETTING_MAKE_SOUND]} w celu pomocy",
        "Aperte {[SETTING_MAKE_SOUND]} para ajuda.",
        "Для помощи нажмите {[SETTING_MAKE_SOUND]}",
    ];

    /// <summary>The routine takes the first 118 bytes of the page, then padding to the table of five (address, length) pairs at <see cref="Table"/>, then the texts at <see cref="Strings"/>; <see cref="Size"/> is the whole.</summary>
    public const int Table = 120, Strings = 160, Size = 404;

    /// <summary>The routine, the table and the texts for an image loaded at <paramref name="image"/>, written at <paramref name="page"/>.</summary>
    public byte[] Code(uint image, uint page)
    {
        List<byte> table = [], texts = [];
        foreach (var text in Texts)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            table.AddRange(D(page + Strings + (uint)texts.Count));
            table.AddRange(D((uint)bytes.Length));
            texts.AddRange(bytes);
            texts.Add(0);
        }
        return [
            // cmp [esp+4], the hash of the hint's key; jne to the original's first bytes (offset 106)
            .. H("817C2404 19453210 0F855C000000"),
            // the same two arguments again (the text, the key hash), then call the original lookup (offset 106); test al, al; jz to the plain return false (not found)
            .. H("FF742408 FF742408 E84F000000 84C0 7448"),
            // ecx = the found text; edx = its characters (in place below a capacity of 16, else through the pointer); edx = their first byte
            .. H("8B4C2408 8BD1 83791410 7202 8B11 0FB612"),
            // eax = the table's index of the first byte: T (English), D (German), N (Polish), A (Portuguese), the first byte of the Cyrillic text; any other: return true with the text as found
            .. H("33C0 80FA54 7418 40 80FA44 7412 40 80FA4E 740C 40 80FA41 7406 40 80FAD0 7513"),
            // push the entry's length, push its address; call the game's string assignment (it replaces the text in place)
            .. H("FF34C5"), .. D(page + Table + 4), .. H("FF34C5"), .. D(page + Table), .. H("E8"), .. D(unchecked(image + Assign - (page + 98))),
            // the return true (also after the assignment), then the return false: both remove the two arguments
            .. H("B001 C20800 C20800"),
            // the original's first 7 bytes, then jmp to the rest of the lookup; filler to the table
            .. H("51 53 55 8B 6C 24 14 E9"), .. D(unchecked(image + Back - (page + 118))), .. H("CCCC"),
            .. table, .. texts,
        ];
    }

    /// <summary>Checks every place, then writes the routine and points the site at it; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = H(Checks[i].Expected);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        var page = game.Allocate(Size);
        if (page == 0) return "no memory could be allocated in the game";
        if (!game.Write(page, Code(image, page))) return "the routine could not be written";
        // jmp to the page, then two filler bytes
        return game.Write(image + Site, [.. H("E9"), .. D(unchecked(page - (image + Site + 5))), .. H("9090")]) ? null : "the jump to the routine could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's help hint patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's help hint patch is applied");
    }
}

/// <summary>
/// After a harvest the game shows its confirm kill page, and the page shows the kill's score once the game has pushed it to the page. The game pushes it once: when the score arrives before the page has loaded
/// (a slow page, or a score that came in the same second as the page's request), the push reaches no page and is gone, and the page shows "Calculating score" and, in the page script of the current build (3.0.81; the older script has no timer), after 45 seconds "You can continue to play".
/// Every page of the game tells the game when it has finished loading, and for the game that message is queued as a command no code handles. At each start of the known exe (the one of <see cref="LogLock.Known"/>),
/// while the game is suspended, the launcher changes the one byte that names this command to the number of the game's own command that arms the push of the confirm kill score (it sets one flag, and nothing else queues that command).
/// So every page's end of load arms the push: on the confirm kill page, once the score is there, the game pushes it to the loaded page; a page that already showed the score gets the same score a second time, which the page draws the same way;
/// on any other page the flag stays set until the game next opens the confirm kill page or one of two others, which clear it, and the only code that reads it is the push of the confirm kill score. The byte is not part of any relocated address.
/// A pre-placed carcass, which has no score, gets its own text in place of one; the server's page patch ignores that push, so that page keeps today's behaviour for it. The server's page patch also unbinds the Taxidermize button's click before it binds it, so the second push does not open a second dialog per click.
/// After a lost connection and a resume during a confirm kill the game opens the same kill's page again; the page now gets the score again, and the game's payload does not say that the mount was bought, so the server's answer to the page's question (<c>GET /v1/harvest/screen</c>) keeps the button disabled when the latest harvest is already taxidermized.
/// Every value is checked before anything is written; on any other exe or any other value nothing is written and the game starts as it is. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the byte to change: the number of the command the game queues at the end of a page's load.</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex, where <c>@N</c> stands for the 4 bytes of the image base plus <c>N</c>.
/// The first holds the site (the push of the command's number, the queue's address and the call that queues it); then the game's dispatch of queued commands (its range check and jump through the table), the table's entries of the command to
/// switch to and of the command that is replaced (to the game's default, which does nothing), the command's code (it sets the flag), and the push's code, which tests the flag.</param>
public sealed record ConfirmScore(string ExeSha256, uint Site, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly ConfirmScore Known = new(LogLock.Known.ExeSha256, Site: 388897, Checks: [
        // the last pushes of the end-of-load function: the command's number (the byte to change), the queue's address and the call that queues it, then its return
        (388893, "56 56 56 6A 21 BE @16399780 E8 74 CA FF FF B0 01 5E C3"),
        // the dispatch: range check of the command's number against 39, then the jump through the table of 40 entries
        (378406, "83 F8 27 0F 87 33 03 00 00 FF 24 85 @379392"),
        // the table's entry of command 26 (the command's code) and of command 33 (the game's default, which only goes on to the next command)
        (379496, "@378839"),
        (379524, "@379234"),
        // the command's code: it takes the game's browser object (a null test) and sets the flag
        (378839, "A1 @16310280 3B C3 75 0D"),
        (378861, "C6 80 D6 00 00 00 01"),
        // the push of the score: it tests the same flag
        (1475455, "33 DB 38 9E D6 00 00 00 0F 84"),
    ]);

    /// <summary>The number of the command the end of a page's load queued before, and the number of the one it queues now.</summary>
    public const string Was = "21", Now = "1A";

    /// <summary>Checks every place, then writes the byte; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = RabbitSound.Expect(Checks[i].Expected, image);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        return game.Write(image + Site, H(Now)) ? null : "the command's number could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's confirm kill score patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's confirm kill score patch is applied");
    }
}

/// <summary>
/// The Halloween polar bear never charged: when the game senses a threat it checks the animals spawned near the animal against the animal's predator list, and a match forces the highest threat level, which makes the animal flee.
/// The check does not leave out the animal itself, and the polar bear lists its own species, so it always counted itself as a predator. The event's moose is held and charges (#1282).
/// At each start of the known exe (the one of <see cref="LogLock.Known"/>), while the game is suspended, the launcher points the start of that check's loop body at a routine in a page of the game's memory.
/// The routine goes on to the next animal when the candidate is the animal's own record and the animal's behaviour has the "aggressive on land" flag set (the event's animals have it); for every other candidate it runs the replaced code and goes on as the game does.
/// So only an animal with that flag that lists its own species changes: of the animals of the game, the event's polar bear. A polar bear of another animal within the entry's radius still counts as a predator. The routine keeps every register but the one the replaced code loads, and the flags the game's next jump reads.
/// It holds no absolute address: its jumps are relative, computed from the image base and the page, so it is built for any base. Every place is checked before anything is written; on any other exe or any other value nothing is written and the game starts as it is. Nothing on disk changes.
/// On a local server the event's polar bear fled before the fix; with it, it chased and struck the player. The game reports a hit during the charge and the kill both as charging, and the harvest follows; whether the community server then ticks the mission objective was not tested.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the loop body's start: the bytes there are replaced by a jump to the routine and filler.</param>
/// <param name="Back">Offset of the game's code after the replaced bytes, where the routine jumps back.</param>
/// <param name="Skip">Offset of the loop's own step to the next animal, which the routine jumps to for the animal itself.</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex. They pin the places the routine reads (the animal's threat sense settings with the flag, and the animal's own record),
/// the replaced bytes with the game's jump after them, the stack slot the routine reads from inside the loop, and the next animal step the routine jumps to.</param>
public sealed record PredatorSelf(string ExeSha256, uint Site, uint Back, uint Skip, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly PredatorSelf Known = new(LogLock.Known.ExeSha256, Site: 2167008, Back: 2167017, Skip: 2167234, Checks: [
        (2166816, "8B 44 24 44 38 58 2E"),
        (2166829, "8B 4C 24 50 8B 81 74 04 00 00"),
        (2167008, "8B 04 AE 38 98 9C 1E 00 00 0F 85 D3 00 00 00"),
        (2167157, "8B 44 24 50"),
        (2167232, "33 DB 45 3B EF 0F 82 15 FF FF FF"),
    ]);

    /// <summary>The size of the routine, the whole page.</summary>
    public const int Size = 44;

    /// <summary>The routine for an image loaded at <paramref name="image"/>, written at <paramref name="page"/>.</summary>
    public byte[] Code(uint image, uint page) => [
        // load the candidate (replaced code); compare it with the animal's own record; if it is another animal, go to the replayed test
        .. H("8B04AE 51 8B4C2454 3B8174040000 7510"),
        // without the aggressive on land flag, go to the replayed test
        .. H("8B4C2448 80792E00 7406"),
        // the animal itself with the flag: restore the register and go to the next animal
        .. H("59 E9"), .. D(unchecked(image + Skip - (page + 32))),
        // restore the register, replay the rest of the replaced code (it sets the flags the game's next jump reads) and jump back to that jump
        .. H("59 38989C1E0000 E9"), .. D(unchecked(image + Back - (page + Size))),
    ];

    /// <summary>Checks every place, then writes the routine and points the site at it; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = H(Checks[i].Expected);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        var page = game.Allocate(Size);
        if (page == 0) return "no memory could be allocated in the game";
        if (!game.Write(page, Code(image, page))) return "the routine could not be written";
        // after the routine, in one write: jmp to the page, then four filler bytes
        return game.Write(image + Site, [.. H("E9"), .. D(unchecked(page - (image + Site + 5))), .. H("90909090")]) ? null : "the jump to the routine could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's own-predator patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's own-predator patch is applied");
    }
}

/// <summary>
/// While a dog carries a bird to its owner, its bird pointer can become empty while the retrieve action is still in its carry step (#1483). One known way is a confirm kill of that bird (the owner's own, or another game's over the peer network), which clears the pointer but leaves the action in its carry step.
/// When the dog has not got closer to its goal for 3 s, that step moves the dog 10 m toward the player and then moves the bird into the dog's mouth; the second move uses the bird pointer with no check, so with the bird gone the game closed with an access violation.
/// At each start of the known exe (the one of <see cref="LogLock.Known"/>), while the game is suspended, the launcher points the two instructions that load the bird and its character at a routine in a page of the game's memory.
/// The routine moves the bird as before when the dog has a bird and the bird has a character; otherwise it skips the move and goes on to the game's own next instruction, which resets the stuck timer. The dog then walks on to its owner and the retrieve ends as it does when the dog is not stuck.
/// So only a carry step whose bird is gone changes; every other case runs the replaced instructions as before. The routine keeps every register but the one the replaced instructions load, and the stack. Nothing it skips is read by the code after the skip before that code writes it.
/// It holds no absolute address: its jumps are relative, computed from the image base and the page, so it is built for any base. Every place is checked before anything is written; on any other exe or any other value nothing is written and the game starts as it is. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the nine bytes that are replaced by a jump to the routine and filler: the load of the bird and the call to the function that returns its character.</param>
/// <param name="Back">Offset of the game's code after the replaced bytes, where the routine jumps back: the bird's move, which needs the character.</param>
/// <param name="Skip">Offset of the game's reset of the stuck timer after the bird's move, which the routine jumps to when there is nothing to move.</param>
/// <param name="Character">Offset of the function that returns a bird's character (the bird in <c>eax</c>, the character in <c>eax</c>, none when it has no character), which the routine calls as the replaced code did.</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex. They pin the dog's bird pointer and where the step keeps it on the stack, the call before the site,
/// the replaced bytes with the bird's move, the timer reset after it and the function the routine calls, which touches only the register it returns in.</param>
public sealed record EmptyFetch(string ExeSha256, uint Site, uint Back, uint Skip, uint Character, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly EmptyFetch Known = new(LogLock.Known.ExeSha256, Site: 3765498, Back: 3765507, Skip: 3765519, Character: 2473728, Checks: [
        // the dog's animal record and the dog data getter
        (3765303, "8B 8B 74 04 00 00 E8 1E 61 EC FF"),
        // the bird pointer is the dog data's field
        (3765322, "8B 80 A0 00 00 00"),
        // the bird is stored on the stack
        (3765361, "89 44 24 1C"),
        // the call before the site
        (3765493, "E8 66 48 30 00"),
        // the replaced bytes, the bird's move through its table, and the stuck timer reset the routine skips to
        (3765498, "8B 44 24 1C E8 FD 49 EC FF 8B 10 8B 52 74 8B CE 51 8B C8 FF D2 8B 44 24 24 0F 57 C0 F3 0F 11 80 B0 00 00 00"),
        // the function that returns the character
        (2473728, "8B 80 6C 12 00 00 85 C0 74 0D 8B 40 0C 85 C0 74 06 05 4C FF FF FF C3 33 C0 C3"),
    ]);

    /// <summary>The size of the routine, the whole page.</summary>
    public const int Size = 27;

    /// <summary>The routine for an image loaded at <paramref name="image"/>, written at <paramref name="page"/>.</summary>
    public byte[] Code(uint image, uint page) => [
        // load the bird (replaced code); with no bird, go to the skip
        .. H("8B44241C 85C0 740E"),
        // the call to the character function (replaced code); with no character, go to the skip
        .. H("E8"), .. D(unchecked(image + Character - (page + 13))), .. H("85C0 7405"),
        // a bird with a character: back to the bird's move
        .. H("E9"), .. D(unchecked(image + Back - (page + 22))),
        // nothing to move: the timer reset
        .. H("E9"), .. D(unchecked(image + Skip - (page + Size))),
    ];

    /// <summary>Checks every place, then writes the routine and points the site at it; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = H(Checks[i].Expected);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        var page = game.Allocate(Size);
        if (page == 0) return "no memory could be allocated in the game";
        if (!game.Write(page, Code(image, page))) return "the routine could not be written";
        // after the routine, in one write: jmp to the page, then four filler bytes
        return game.Write(image + Site, [.. H("E9"), .. D(unchecked(page - (image + Site + 5))), .. H("90909090")]) ? null : "the jump to the routine could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's empty fetch patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's empty fetch patch is applied");
    }
}

/// <summary>
/// In a multiplayer hunt the line that tells the other players that a player fired at an animal names the weapon in the shooter's language, not the reader's (#1631).
/// The game's message carries only the weapon's position in the shooter's item list; the reader's game builds the line and takes the weapon's name from the shooter's item list, where it is the name the shooter's game sent when it joined, in the shooter's language.
/// At each start of the known exe (the one of <see cref="LogLock.Known"/>), while the game is suspended, the launcher points the game's request for that name at a routine in a page of the game's memory.
/// The routine asks the same item list for the item's number, looks that number up in the reader's own item texts (the ones the game reads from the server at the start of a level, in the reader's language) and hands back the name found there. The line then shows the weapon's name as the reader's game names it.
/// When the number is not in the reader's texts, its name there is empty, or the reader's game has no item texts, the routine makes the game's own request, so the line shows the shooter's name as before. Only the weapon's name is replaced, with no variation text, which the shooter's name did not have either.
/// The routine keeps the registers and the stack the game relies on and only reads the game's memory. The name it returns lives as long as the item texts, like the one it replaces.
/// Its one absolute address and its jump back are computed from the image base and the page, so it is built for any base. Every place is checked before anything is written; on any other exe or any other value nothing is written and the game starts as it is. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the ten bytes that are replaced by a jump to the routine and filler: the game's request for the weapon's name.</param>
/// <param name="Back">Offset of the game's code after the replaced bytes, where the routine jumps back.</param>
/// <param name="ItemTexts">Offset from the image base of the game's pointer to its item texts, which the routine reads.</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex, where <c>@N</c> stands for the 4 bytes of the image base plus <c>N</c>. They pin the replaced bytes and the code around them, the only caller and what it passes,
/// where both kinds of player get their item list and what the item list's number and name functions do, the pointer to the item texts and how the game itself finds an entry in them and where the entry keeps its name.</param>
public sealed record ShotWeaponName(string ExeSha256, uint Site, uint Back, uint ItemTexts, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly ShotWeaponName Known = new(LogLock.Known.ExeSha256, Site: 1357366, Back: 1357376, ItemTexts: 16311796, Checks: [
        // the code that builds the line, with the replaced bytes
        (1357336, "8B 4D 00 8B 01 8B 50 14 C7 44 24 40 0F 00 00 00 89 5C 24 3C 88 5C 24 2C FF D2 8B 4C 24 18 8B 10 8B 52 40 51 8B C8 FF D2 89 44 24 18"),
        // the only caller
        (1331329, "8B 4D 10 53 E8 F6 63 00 00"),
        // where a remote player gets its item list
        (10883468, "@1319072"),
        (1319072, "8D 81 FC 1B 00 00 85 C0 74 07 8D 81 44 1C 00 00 C3 33 C0 C3"),
        // where the local player gets its item list, and the pointer to the item texts
        (10882656, "@1861872"),
        (1861872, "A1 @16311796 85 C0 74 04 83 C0 54 C3 33 C0 C3"),
        // the number and name functions of both kinds of item list
        (10821148, "@854608"),
        (10821204, "@853808"),
        (10832804, "@863584"),
        (10832860, "@863696"),
        (854608, "8B 44 24 04 8B 49 18 69 C0 EC 00 00 00 8B 04 08 C2 04 00"),
        (853808, "8B 44 24 04 8B 49 18 69 C0 EC 00 00 00 8D 44 08 3C C2 04 00"),
        (863584, "8B 44 24 04 8B 49 54 69 C0 E0 00 00 00 8B 04 08 C2 04 00"),
        (863696, "8B 44 24 04 8B 49 54 69 C0 E0 00 00 00 8B 84 08 AC 00 00 00 83 C0 24 C2 04 00"),
        // how the game's own lookup of an item's name reaches the item texts, their table and an entry's name
        (863855, "8B 3D @16311796 85 FF 75 0D"),
        (863887, "8D 8F C8 00 00 00"),
        (863902, "8B 00 3B 87 CC 00 00 00"),
        (864063, "8D 46 04"),
        // the table's own search and how it gives an entry
        (1217376, "51 53 8B 5C 24 0C 56 8B F1 8B 56 04 8B 4A 04 80 79 4D 00 75 18 57 8B 3B 39 79 0C 7D 05 8B 49 08 EB 04 8B D1 8B 09 80 79 4D 00 74 EC"),
        (1217326, "8D 47 10"),
        // the replaced bytes once more, as the last place checked (the first check holds them too)
        (1357366, "8B 10 8B 52 40 51 8B C8 FF D2"),
    ]);

    /// <summary>The size of the routine, the whole page.</summary>
    public const int Size = 94;

    /// <summary>The routine for an image loaded at <paramref name="image"/>, written at <paramref name="page"/>.</summary>
    public byte[] Code(uint image, uint page) => [
        // ask the item list for the item's number
        .. H("53 56 57 8BF0 8BF9 57 8BCE 8B06 FF5008"),
        // look it up in the reader's item texts; with no texts, go to the game's own request
        .. H("8B0D"), .. D(unchecked(image + ItemTexts)), .. H("85C9 7435 8B99CC000000 8BD3 8B4B04 80794D00 7510 39410C 7D05 8B4908 EBF0 8BD1 8B09 EBEA"),
        // no entry, another number or an empty name: the game's own request; else the entry's name
        .. H("3BD3 7410 3B420C 750B 837A2400 7405 8D4214 EB08 57 8BCE 8B06 FF5040"),
        // go on in the game's code
        .. H("5F 5E 5B E9"), .. D(unchecked(image + Back - (page + Size))),
    ];

    /// <summary>Checks every place, then writes the routine and points the site at it; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = RabbitSound.Expect(Checks[i].Expected, image);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        var page = game.Allocate(Size);
        if (page == 0) return "no memory could be allocated in the game";
        if (!game.Write(page, Code(image, page))) return "the routine could not be written";
        // after the routine, in one write: jmp to the page, then five filler bytes
        return game.Write(image + Site, [.. H("E9"), .. D(unchecked(page - (image + Site + 5))), .. H("9090909090")]) ? null : "the jump to the routine could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's shot weapon name patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's shot weapon name patch is applied");
    }
}

/// <summary>
/// A trophy animal's rack (antlers, horns, tusks) is built from the trophy's seed and score percentage, for every species with such a rack but the moose, whenever an animal appears or re-appears and whenever a lodge mount or preview is made (#1424).
/// One value of that build sets the rotations of the tines and horns, and so the three spreads. The game draws it from a normal random generator that makes two values at a time and keeps the second for the next build of the same species;
/// the game reseeds before each build but never drops the kept value. So every second build of a species got the previous animal's value instead of its own, and the same trophy could show one rack on the wall mount, another on the full-body mount and another in the hunt.
/// At each start of the known exe (<see cref="GameProcess.Patch"/>), while the game is suspended, the launcher points the instructions that load that generator at a small routine in a page of the game's memory; the routine drops the kept value, then runs the two replaced instructions and goes on.
/// So every build draws the first value of its own seed. That is the value every build that did not get a kept one drew before, so those animals keep their look and all the others now match them. Points, lengths, circumferences, volume and weight do not depend on that value, and nothing the server stored changes. A new kill's spreads, and the score of a species that counts a spread, come from the animal's own value, drawn as before, so a new kill of such a species can score differently than in an unpatched game (the average is the same); the moose and every other random draw are unchanged.
/// The routine holds no absolute address: its jump is relative, computed from the image base and the page. It keeps every register but the one the replaced instructions load, and the stack. Every place is checked before anything is written; on any other exe or any other value nothing is written and the game starts as it is. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the nine bytes that are replaced by a jump to the routine and filler.</param>
/// <param name="Back">Offset of the game's code after the replaced bytes, where the routine jumps back.</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex. They pin the stack slot the routine reads and the species record's generator it offsets from (the build's reseed of it),
/// the replaced bytes with the draw call after them, the draw function that reaches the generator's distribution and the two places that keep and hand out the second value of a pair with the flag the routine clears.</param>
public sealed record RackDraw(string ExeSha256, uint Site, uint Back, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly RackDraw Known = new(LogLock.Known.ExeSha256, Site: 2309996, Back: 2310005, Checks: [
        // the build reseeds the generator of the species record in the same stack slot
        (2308421, "8B 44 24 34 05 F0 05 00 00 C7 44 24 24 FF FF FF 7F 89 54 24 28 8D 54 24 24 52 50 E8 1B 05 0A 00"),
        // the replaced bytes (the species record, then its generator), then the draw call
        (2309996, "8B 44 24 34 05 B8 05 00 00 DE C9 D9 5C 24 40 E8 40 8F 06 00"),
        // the draw function: the distribution lies in the generator, and it makes the pair
        (2739919, "56 57 8D 70 38 8D 78 08 F2 0F 11 44 24 08 E8 CE 6C 03 00"),
        // the pair maker uses the kept second value when the flag in the distribution is set
        (2964400, "51 80 7F 28 00 75 66"),
        // it sets the flag after making a pair and clears it when it hands out the kept value
        (2964503, "C6 47 28 01 EB 04 C6 47 28 00 80 7F 28 00"),
    ]);

    /// <summary>The size of the routine, the whole page.</summary>
    public const int Size = 21;

    /// <summary>The routine for an image loaded at <paramref name="image"/>, written at <paramref name="page"/>.</summary>
    public byte[] Code(uint image, uint page) => [
        // load the species record (replaced code); clear the flag that says a second value is kept (its distance from the record is the sum of three distances in the checked bytes)
        .. H("8B442434 C680E805000000"),
        // load the generator (the rest of the replaced code), and go back
        .. H("05B8050000 E9"), .. D(unchecked(image + Back - (page + Size))),
    ];

    /// <summary>Checks every place, then writes the routine and points the site at it; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = H(Checks[i].Expected);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        var page = game.Allocate(Size);
        if (page == 0) return "no memory could be allocated in the game";
        if (!game.Write(page, Code(image, page))) return "the routine could not be written";
        // after the routine, in one write: jmp to the page, then four filler bytes
        return game.Write(image + Site, [.. H("E9"), .. D(unchecked(page - (image + Site + 5))), .. H("90909090")]) ? null : "the jump to the routine could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's antler build patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's antler build patch is applied");
    }
}

/// <summary>
/// A shotgun round's pellets are handled one by one. The first pellet that hits an animal creates the animal's hit record for the shot (organ ids, the Hits: text, the damage) and sends the shot's one hit event; a later pellet of the same shot that finds the record
/// before its damage is applied merges its organ names into the record's text and adds its damage, but never its organ ids. The Confirm kill screen draws one red overlay per organ id of the record, so it showed only the first pellet's organs while the Hits: line named them all (#1481).
/// At each start of the known exe (<see cref="GameProcess.Patch"/>), while the game is suspended, the launcher points the instruction pair that stores the merged damage at a small routine in a page of the game's memory. The routine runs the two replaced instructions, then appends to the record's
/// organ ids every organ id of the later pellet that the record does not hold yet, in the pellet's order, with the game's own vector append, and goes back. Each organ is listed once.
/// What changes is only what the Confirm kill screen draws (and the organ list of a wounded animal that other players receive): the Hits: text, the damage and the shot's hit event are the same, so missions, challenges and the score do not change. A shot with one projectile, and a pellet that finds no record or one whose damage is already applied, never reach the site.
/// The routine holds no absolute address: its jump and call are relative, computed from the image base and the page. It keeps the general registers, the stack and the stored damage. Every place is checked before anything is written; on any other exe or any other value nothing is written and the game starts as it is. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the eight bytes that are replaced by a jump to the routine and filler.</param>
/// <param name="Back">Offset of the game's code after the replaced bytes, where the routine jumps back.</param>
/// <param name="Push">Offset of the game's vector append, which the routine calls (value pointer in eax, vector in edi).</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex. They pin where the pellet's hit copy lies in the shot function's frame, the replaced bytes with the code around them (the record's address, the frame, the game's code after the site and that nothing there reads the flags),
/// the pellet's organ id list in that frame, the record's organ id list as the Confirm kill screen reads it, a call of the vector append with the registers the routine uses, and the whole vector append.</param>
public sealed record PelletOrgans(string ExeSha256, uint Site, uint Back, uint Push, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly PelletOrgans Known = new(LogLock.Known.ExeSha256, Site: 2436699, Back: 2436707, Push: 2906864, Checks: [
        // the pellet's hit copy lies at the same place of the frame as the one the routine reads its organ ids from
        (2434777, "8D 84 24 C4 00 00 00 8B F9 50"),
        // the record's address and offset in registers, the frame's damage slot, the replaced bytes, the game's code after them and the compare that sets the flags
        (2436670, "8B 44 24 1C 8B 88 54 13 00 00 8B 54 24 18 F3 0F 10 84 24 D8 00 00 00 F3 0F 58 44 11 14 8D 44 11 14 F3 0F 11 00 C6 84 24 58 02 00 00 00 C7 44 24 68 0F 00 00 00 C7 44 24 64 00 00 00 00 C6 44 24 54 00 39 BC 24 84 00 00 00"),
        // the pellet's organ id list: last and first
        (2436811, "8B 84 24 68 01 00 00 2B 84 24 64 01 00 00"),
        // a record's organ id list: first, last (the Confirm kill screen's own read)
        (725768, "8B 94 31 A4 00 00 00 2B 94 31 A0 00 00 00 8D 84 31 A0 00 00 00"),
        // the game appends to a vector with the value pointer in eax and the vector in edi; its call target pins the append's offset
        (2224525, "8D 84 24 90 00 00 00 8D BC 24 0C 02 00 00 E8 50 69 0A 00"),
        // the vector append itself: the registers it uses and the vector's layout
        (2906864, "56 8B F0 8B 47 04 3B F0 73 30 8B 0F 3B CE 77 2A 2B F1 C1 FE 02 3B 47 08 75 0C B9 01 00 00 00 8B C7 E8 CA 47 00 00 8B 47 04 85 C0 74 29 8B 0F 8B 14 B1 89 10 83 47 04 04 5E C3 3B 47 08 75 0C B9 01 00 00 00 8B C7 E8 A5 47 00 00 8B 47 04 85 C0 74 04 8B 0E 89 08 83 47 04 04 5E C3"),
    ]);

    /// <summary>The size of the routine, the whole page.</summary>
    public const int Size = 69;

    /// <summary>The routine for an image loaded at <paramref name="image"/>, written at <paramref name="page"/>.</summary>
    public byte[] Code(uint image, uint page) => [
        // the replaced code: eax = the damage slot of the record, store the merged damage
        .. H("8D441114 F30F1100"),
        // keep every register; edi = the record's organ id list (its distance from the damage slot is the difference of two distances in the checked bytes); esi = the pellet's first organ id (its frame slot plus the 32 bytes just pushed)
        .. H("60 8DB88C000000 8BB424 84010000"),
        // until the pellet's last organ id (the frame slot plus 32): load the id, look for it among the record's ids (first and last are read again after every append)
        .. H("3BB424 88010000 7320 8B06 8B0F 8B5704 3BCA 7309 3901 740C 83C104 EBF3"),
        // not found: append it with the game's own append (the value is the pellet's own slot, so the append never reads from the vector it grows), then the next id
        .. H("8BC6 E8"), .. D(unchecked(image + Push - (page + 58))), .. H("83C604 EBD7"),
        // restore the registers (eax is the damage slot again) and go back
        .. H("61 E9"), .. D(unchecked(image + Back - (page + Size))),
    ];

    /// <summary>Checks every place, then writes the routine and points the site at it; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = H(Checks[i].Expected);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        var page = game.Allocate(Size);
        if (page == 0) return "no memory could be allocated in the game";
        if (!game.Write(page, Code(image, page))) return "the routine could not be written";
        // after the routine, in one write: jmp to the page, then three filler bytes
        return game.Write(image + Site, [.. H("E9"), .. D(unchecked(page - (image + Site + 5))), .. H("909090")]) ? null : "the jump to the routine could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's pellet organ patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's pellet organ patch is applied");
    }
}

/// <summary>
/// The door of a trophy lodge runs an action when a player enters or leaves, and the host's answer to it sets the player's "in a lodge" mark: the game computes the new value as the opposite of the player's current mark (a toggle)
/// instead of taking the direction the action already knows (enter or leave) (#1311). With one door action per entry the toggle is right. A second player who is let into the same lodge lands at its door with the mark already set, and the
/// action he then runs at the door toggles it off while he stands inside: his mark is then the opposite of the other player's, and the game hides each of the two bodies from the other (a leave sets it again, and it stays inverted until the
/// game restarts). At each start of the known exe (<see cref="GameProcess.Patch"/>), while the game is suspended, the launcher overwrites 13 bytes of that code in place so that the new value is the action's direction: set for enter, clear for leave.
/// Where the old code gave the same value (every entry and leave in order) nothing changes. Every value is checked before anything is written; on any other exe or any other value nothing is written. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the first of the 13 bytes.</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex. The last one is the code that is replaced (and the instructions after it); the others are the start of the
/// function, where it keeps its callback's object, and where it reads the player's current mark.</param>
public sealed record LodgeFlag(string ExeSha256, uint Site, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly LodgeFlag Known = new(LogLock.Known.ExeSha256, Site: 3429097, Checks: [
        // the start of the function that handles the host's answer to the door action
        (3428784, "55 8B EC 83 E4 F8 6A FF 68"),
        // the callback's object is kept in esi (the action's own object is 196 bytes before it)
        (3428850, "8B F1 89 74 24 14 38 5D"),
        // the player's current mark is read (shifted down 8, one bit) and kept
        (3429032, "C1 EA 08 80 E2 01 88 54 24 13"),
        // the code that is replaced, then the mark's bit and the call that sets or clears it
        (3429097, "38 5C 24 13 8B 00 0F 94 C2 0F B6 CA 51 B9 00 01 00 00 E8 80 3B E8 FF"),
    ]);

    /// <summary>The 13 bytes of the game (set = the current mark is clear) and what they become (set = the action's direction byte, at 44 bytes after the callback's object, is not zero; the player is loaded first, and one nop fills the end).</summary>
    public const string Was = "38 5C 24 13 8B 00 0F 94 C2 0F B6 CA 51", Now = "8B 00 38 5E 2C 0F 95 C2 0F B6 CA 51 90";

    /// <summary>Checks every place, then writes the bytes; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = H(Checks[i].Expected);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        return game.Write(image + Site, H(Now)) ? null : "the bytes could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public bool ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        var why = Apply(game);
        if (why is not null) log?.LogWarning("The game's lodge mark patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's lodge mark patch is applied");
        return why is null;
    }
}

/// <summary>
/// A player who enters a lodge in a multiplayer game more than 1 km from the lodge's shared position (the door of the player who entered first) is handled apart by the game, on the way in and on the way out (#1311). On the way in, the host's answer to the
/// door's action first moves him to that door; the move into the room comes when the screen is black, from the teleport points of the door he stands at, which right after the first move are the first player's, not loaded yet (the ones he used stay
/// behind): the move reaches nothing and he stays outside at that door. On the way out, when the door he came from is more than 1 km from the shared position, the leave unloads the whole loaded world at once, from the action's own thread while the game draws it,
/// and the game crashed doing so. At each start of the known exe (<see cref="GameProcess.Patch"/>), while the game is suspended, the launcher turns the two jumps over those steps into jumps that always skip them (2 and 6 bytes in place): such a player then goes
/// into the room from his own door and back to it like a near one, the world loading around him as after any long move. The game tests only the distance, so the skipped unloading is also skipped for any leave that tests far (the world's own update unloads locations one at a time).
/// Every value is checked before anything is written, the way out first (alone it skips only that unloading); on any other exe or any other value nothing is written. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Writes">The bytes written, in order: the offset from the image base and the new bytes as hex (each one is the start of a check).</param>
/// <param name="Checks">The places checked before anything is written: the offset from the image base and the expected bytes as hex.</param>
public sealed record LodgeFar(string ExeSha256, (uint Site, string Now)[] Writes, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly LodgeFar Known = new(LogLock.Known.ExeSha256,
        Writes: [
            // the way out: the short jump over the unloading (when not farther) is always taken
            (3428422, "EB 0D"),
            // the way in: the jump over the first move (when not farther) is always taken, and one nop
            (3429635, "E9 BE 00 00 00 90"),
        ],
        Checks: [
            // the way out, in the door action's update: the squared distance from the door he came from to the shared position is compared with 1 km squared (the address of that constant, after these bytes, moves with the image)
            (3428395, "F3 0F 5C 80 9C 00 00 00 F3 0F 59 C9 F3 0F 59 C0 F3 0F 58 C8 0F 2F 0D"),
            // the short jump over the unloading, then the start of the world's address (the rest of it moves with the image)
            (3428422, "76 0D 8B 0D"),
            // the unloading call (the world's 19th function) and where the jump lands, 13 bytes after its end
            (3428430, "8B 01 8B 50 48 FF D2 8D 44 24 2C"),
            // the way in: the start of the function that handles the host's answer to the door action (the lodge mark patch's first check)
            (3428784, "55 8B EC 83 E4 F8 6A FF 68"),
            // the squared distance from the player to the shared position is loaded and compared with 1 km squared
            (3429622, "F3 0F 10 44 24 18 0F 2F 05"),
            // the jump over the first move, then the first move's start
            (3429635, "0F 86 BD 00 00 00 0F 57 C0 F3 0F 10 0D"),
            // where both ways meet, 189 bytes after the old jump's end (190 after the new, one byte shorter)
            (3429830, "C7 84 24 B0 00 00 00 FF FF FF FF"),
        ]);

    /// <summary>Checks every place, then writes the bytes in order; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = H(Checks[i].Expected);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        for (var i = 0; i < Writes.Length; i++)
            if (!game.Write(image + Writes[i].Site, H(Writes[i].Now)))
                return i == 0 ? "the bytes could not be written, nothing was changed" : $"the bytes of write {i + 1} could not be written; the {i} before it (the way out) {(i == 1 ? "is" : "are")} in place";
        return null;
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public bool ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        var why = Apply(game);
        if (why is not null) log?.LogWarning("The game's far lodge patch is not applied: {Why}", why);
        else log?.LogInformation("The game's far lodge patch is applied");
        return why is null;
    }
}

/// <summary>
/// Each time a player enters or leaves a trophy lodge, every game recomputes which other players it shows, walking the list of players (#1634). A player farther away than the animal spawn distance is hidden, and the walk then stops: every player after him in the list
/// keeps the visibility he had before, which is "hidden" for anyone who was hidden while the local player was outside. A player still out in the reserve who joined the game first therefore keeps two players who enter the lodge from seeing each other.
/// A second fault of the same walk: its count leaves out the players who are leaving, but it walks the list from the start, so while someone leaves, the last player of the list is skipped. At each start of the known exe (<see cref="GameProcess.Patch"/>), while the
/// game is suspended, the launcher replaces the far case's end (32 bytes in place) so that it hides that player and goes on with the next one, and then, in two small steps, makes the walk count every player and skip a leaving one inside the loop instead
/// (a leaving player is no longer touched at all). Every value is checked before anything is written; on any other exe or any other value nothing is written. The first write alone fixes the early stop, and every later one adds to it, so a refused later write leaves a working game. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Writes">The bytes written, in order: the offset from the image base and the new bytes as hex (each one lies inside a check). Only relative jumps within the exe, so they do not depend on the image base.</param>
/// <param name="Checks">The places checked before anything is written: the offset from the image base and the expected bytes as hex, covering the replaced code and what the new code relies on (the start of the function, the count, the walk's start, the far case, the end
/// of the near case and the shared end where the loop goes on).</param>
public sealed record LodgeVisibility(string ExeSha256, (uint Site, string Now)[] Writes, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly LodgeVisibility Known = new(LogLock.Known.ExeSha256,
        Writes: [
            // the far case: the player's object, "hidden" as the argument of the call at the shared end, a jump to that end (where the loop goes on); then, entered from the walk's jump only: skip a leaving player, the read that jump replaced, a jump back
            (1887936, "8B 3F C7 44 24 18 00 00 00 00 EB C3 80 B9 68 1A 00 00 00 75 DA 8B 91 00 1A 00 00 E9 F1 FE FF FF"),
            // the walk: the read of the player's id (six bytes) becomes a jump into the routine above, which skips a leaving player, does that read and jumps back (and a nop)
            (1887691, "E9 FC 00 00 00 90"),
            // the count: the jump over the step that counts a player becomes two nops, so every player is counted
            (1887641, "90 90"),
        ],
        Checks: [
            // the start of the function
            (1887568, "51 A1"),
            (1887574, "53 55 8B 6C 24 10 56 57 85 C0"),
            // the count of players that are not leaving, then the end of the count and the start of the walk
            (1887632, "8B 3A 80 BF 68 1A 00 00 00 75 01 46 8B 78 5C 2B 78 58 41 C1 FF 03 83 C2 08 3B CF 72 E3 89 74 24 10 33 DB 85 F6 0F 84 FD 00 00 00 EB 03"),
            // the walk: the player at the index, his id (replaced by the jump), the comparison with the local player's
            (1887680, "E8 3B 0E EB FF 8B 40 58 8B 0C D8 8B 91 00 1A 00 00 8D 3C D8 3B 95 00 1A 00 00 0F 84 CF 00 00 00"),
            // the jump to the far case, then the near case's start
            (1887770, "0F 87 A0 00 00 00 8B 3F F6 87 D8 19 00 00 02"),
            // where the near case stores the argument of the call at the shared end
            (1887819, "88 44 24 18"),
            // the shared end: the call that sets the visibility, then the loop's count, increment and jump back
            (1887887, "8B 8F F4 15 00 00 8B 91 B4 00 00 00 8B 44 24 18 8B 52 14 81 C1 B4 00 00 00 50 FF D2 8B 74 24 10 43 3B DE 0F 82 08 FF FF FF"),
            // the far case that is replaced (40 bytes, the last 8 stay behind the new jump)
            (1887936, "8B 07 8B 88 F4 15 00 00 8B 91 B4 00 00 00 5F 5E 81 C1 B4 00 00 00 5D 5B 83 C4 04 C7 44 24 04 00 00 00 00 8B 42 14 FF E0"),
        ]);

    /// <summary>Checks every place, then writes the bytes in order; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = H(Checks[i].Expected);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        for (var i = 0; i < Writes.Length; i++)
            if (!game.Write(image + Writes[i].Site, H(Writes[i].Now)))
                return i == 0 ? "the bytes could not be written, nothing was changed" : $"the bytes of write {i + 1} could not be written; the {i} before it {(i == 1 ? "is" : "are")} in place";
        return null;
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public bool ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        var why = Apply(game);
        if (why is not null) log?.LogWarning("The game's lodge visibility patch is not applied: {Why}", why);
        else log?.LogInformation("The game's lodge visibility patch is applied");
        return why is null;
    }
}

/// <summary>
/// In a multiplayer game the host's game keeps the count of players in each copy of the trophy lodge. When a player asks to enter a copy that holds 3 players, the host's game counts again: it asks every game of the session which lodge it is in and refuses every
/// entry, the host's own included, until all of them have answered. The wait had no time limit, a player who left during it was still waited for, and a game still loading never answered: one such game kept the door closed for everyone for the rest of the session,
/// and the host had to quit the game to use the lodge again (#1632). At each start of the known exe (the one of <see cref="LogLock.Known"/>), while the game is suspended, the launcher points the place where the host's game tests whether it is counting at a routine in a page of the game's memory.
/// The routine times the wait: the first request the host's game refuses while counting is stamped with the time (<c>GetTickCount</c>), and a request that comes 5 s or more after that stamp ends the count there and then (the game is no longer counting) and is judged
/// as the game always does after a count: with the answers received so far, the host's own among them. So a count of games that all answer ends as before, and one that does not never keeps the door closed for more than 5 s and the next request. When a game that is in a lodge answers after the wait, the next entry is judged on a count that can forget
/// the other lodges' counts for that one judgement (rare: the answer of a game that is still loading carries no lodge). Every value is checked before anything is written, the routine's page (the stamp is the page's last word, so it is writable) is read back, the place is written last, and nothing is changed on any other exe or any other value.
/// The routine holds no absolute address of the game but the import of <c>GetTickCount</c> and its own stamp: both are computed from the image base and the page. It keeps every register and the flags the game's next jump reads. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the 7 bytes that are replaced by a jump to the routine and filler: the test of the "counting" byte of the lodge manager.</param>
/// <param name="Back">Offset of the game's code after the replaced bytes, where the routine jumps back: a few instructions that do not touch the flags, then the jump that refuses the request when the byte is set.</param>
/// <param name="Tick">Offset of the exe's import of <c>GetTickCount</c>; <paramref name="TickName"/> the offset of its hint and name, which the import holds until the game runs.</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex. They pin the start of the request handler, the replaced bytes with the instructions up to the refusing jump, the place that sets the byte
/// when a count starts (and returns refusal), the place that stores the number of answers expected, and the answer handler that counts one in and clears the byte on the last.</param>
public sealed record LodgeRecount(string ExeSha256, uint Site, uint Back, uint Tick, uint TickName, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly LodgeRecount Known = new(LogLock.Known.ExeSha256, Site: 347291, Back: 347298, Tick: 9806168, TickName: 11835770, Checks: [
        // the start of the function that answers a request to enter: its frame, and the stack guard
        (347264, "55 8B EC 83 E4 F8 83 EC 7C A1"),
        // the manager is kept in esi; the byte is tested (the site); the instructions up to the jump that refuses (they leave the flags as the test set them)
        (347289, "8B F2 80 BE AA 00 00 00 00 57 89 74 24 14 89 5C 24 1C 89 4C 24 10 0F 85 08 03 00 00"),
        // a count's start: the number of answers expected is stored
        (347833, "89 9F B0 00 00 00"),
        // the byte is set and the answer is a refusal, which the jump above lands on 7 bytes later
        (348086, "C6 87 AA 00 00 00 01 32 C0 5F 5E 5B"),
        // the answer handler: one fewer expected, and on the last one the byte is cleared
        (347056, "83 EC 10 FF 88 B0 00 00 00 53 56 57 8B F9 75 07 C6 80 AA 00 00 00 00"),
    ]);

    /// <summary>The routine's code, the stamp's place (the page's last word, aligned) and the size of the whole page; the wait in milliseconds.</summary>
    public const int Cell = 96, Size = 100, Limit = 5000;

    /// <summary>The routine and its stamp for an image loaded at <paramref name="image"/>, written at <paramref name="page"/>. The stamp starts at 0 (no refused request yet).</summary>
    public byte[] Code(uint image, uint page)
    {
        var cell = D(page + Cell);
        return [
            // the replaced test; the game is not counting: go to the reset
            .. H("80BEAA00000000 7446"),
            // counting: keep eax, ecx, edx; eax = GetTickCount()
            .. H("505152 FF15"), .. D(image + Tick),
            // no stamp yet (the first refused request): stamp it and go to the end
            .. H("833D"), .. cell, .. H("00 7507 A3"), .. cell, .. H("EB1E"),
            // a stamp: the time since it is under the limit, go to the end
            .. H("2B05"), .. cell, .. H("3D"), .. D(Limit), .. H("7211"),
            // the time is up: the stamp back to 0 and the game is no longer counting
            .. H("C705"), .. cell, .. H("00000000 C686AA00000000"),
            // the end: the registers back, the test again on the byte as it is now (what the game's next jump reads), and back into the game
            .. H("5A5958 80BEAA00000000 E9"), .. D(unchecked(image + Back - (page + 79))),
            // not counting: the stamp back to 0; the flags are those of the first test; back into the game
            .. H("C705"), .. cell, .. H("00000000 E9"), .. D(unchecked(image + Back - (page + 94))),
            // filler up to the stamp, then the stamp
            .. H("CCCC"), .. D(0),
        ];
    }

    /// <summary>Checks every place, then writes the page and points the site at it; nothing is written unless every check passed, and until the site is written no code points at the page. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = H(Checks[i].Expected);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        (uint At, byte[] Expected, string What)[] imports = [(Tick, D(TickName), "the import of GetTickCount"), (TickName + 2, [.. "GetTickCount\0"u8], "the name of GetTickCount")];
        foreach (var (at, expected, what) in imports)
        {
            if (game.Read(image + at, expected.Length) is not { } found) return "the game's memory could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"other values in {what}";
        }
        var page = game.Allocate(Size, writable: true);
        if (page == 0) return "no memory could be allocated in the game";
        var code = Code(image, page);
        if (!game.Write(page, code)) return "the routine could not be written";
        if (game.Read(page, code.Length) is not { } back || !back.AsSpan().SequenceEqual(code)) return "the routine reads back otherwise";
        // after the routine, in one write: jmp to the page, then two filler bytes
        return game.Write(image + Site, [.. H("E9"), .. D(unchecked(page - (image + Site + 5))), .. H("9090")]) ? null : "the jump to the routine could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's lodge recount patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's lodge recount patch is applied");
    }
}

/// <summary>
/// A vehicle placed away from a lodge or tent started with an empty tank (#1657). The game gives a placed car the fuel byte its vehicle item holds, and sorts a hunt's items by kind while loading them: the vehicle item is created before any fuel row is counted,
/// so that byte is 0 whatever order the server sends the items in, and the car only filled up when the player walked into a lodge or tent zone, where the game counts the fuel rows itself. At each start of the known exe (<see cref="GameProcess.Patch"/>),
/// while the game is suspended, the launcher points the 12 bytes of the car's start that copy the item's byte at a routine in a page of the game's memory. For a car of the local player (the test the game's own car update makes: the network manager's local player id
/// is the car's owner id) the routine takes the game's own total of fuel units for the car's item (the function the lodge refill uses, at most 100) instead of the item's byte, so such a car starts with what the lodge would give it.
/// For every other car, and when the game has no network object or manager, the routine runs the replaced copy as before: another player's car keeps today's behaviour, because the fuel list of a remote owner is not numbered like this game's items.
/// Nothing else about fuel changes: driving uses the same gauge as before and the lodge refill is untouched. The routine holds one absolute address (the game's network object); its jumps and its call are relative, computed from the image base and the page.
/// Every value is checked before anything is written, then the routine is written and the site is pointed at it in one write; on any other exe or any other value nothing is written. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the 12 bytes that copy the item's fuel byte into the car; they are replaced by a jump to the routine and filler.</param>
/// <param name="Back">Offset of the game's code after the 12 bytes, where the routine jumps back.</param>
/// <param name="Calculate">Offset of the game's function that totals the fuel units of an item's owner (the item in <c>eax</c>, the total in <c>al</c>), which the routine calls as the lodge refill does.</param>
/// <param name="Network">Offset of the game's network object pointer, which the routine reads as the game's own car update does.</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex, where <c>@N</c> stands for the 4 bytes of the image base plus <c>N</c>.
/// The car's start up to its owner's item search and the search itself, the replaced bytes with the code after them, the rest of the start, the total-fuel function with the constant it clamps to and the sum it calls (with its own callee),
/// the lodge refill, which calls the same function on the same item, tests and stores the same field, with the search it uses and the pick-up that writes the field back to the item, and the game's own test of a car's owner in its update.</param>
public sealed record SpawnFuel(string ExeSha256, uint Site, uint Back, uint Calculate, uint Network, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly SpawnFuel Known = new(LogLock.Known.ExeSha256, Site: 455983, Back: 455995, Calculate: 1047792, Network: 16310268, Checks: [
        // the start of the car's start function (the car is kept in one register for the whole function)
        (455808, "55 8B EC 83 E4 F8 53 55 56 57 8B F1"),
        // the owner's guid (offset 5180 of the car) goes to the player lookup; the shared count read after the site comes from there
        (455878, "8B BE 3C 14 00 00 E8 2F 4A 2C 00 8B 68 04 8B 08 85 ED"),
        // the search of the owner's character's inventory (offset 5620, then 1092) for the item whose index (offset 272) is the car's (offset 5188); a miss jumps past the site; a hit leaves the item in ecx
        (455910, "85 C9 74 51 8B 89 F4 15 00 00 8B 89 44 04 00 00 8B 81 24 01 00 00 2B 81 20 01 00 00 33 D2 C1 F8 03 85 C0 74 30 8B B9 20 01 00 00 8B 0F 85 C9 74 0E 8B 99 10 01 00 00 3B 9E 44 14 00 00 74 0A 42 83 C7 08 3B D0 72 E4 EB 0C"),
        // the replaced bytes (the item's fuel byte, at offset 364, into the car's, at offset 4688), then the release of the shared count that follows (the routine returns to its first instruction)
        (455983, "8A 89 6C 01 00 00 88 8E 50 12 00 00 85 ED 74 2C 8D 45 04 83 C9 FF F0 0F C1 08 75 20 8B 55 00 8B 42 04 8B CD FF D0 8D 4D 08 83 CA FF F0 0F C1 11 75 0A 8B 45 00 8B 50 08 8B CD FF D2"),
        // the rest of the start function: what the routine and the call may change is loaded fresh before it is read
        (456043, "A1 @16311816 85 C0 75 0D 68 @10762532 E8 22 06 42 00 83 C4 04 8B 40 58 8B 08 8B 81 F4 15 00 00 F3 0F 10 86 88 12 00 00 F3 0F 5C 80 14 01 00 00 F3 0F 10 8E 84 12 00 00 F3 0F 5C 88 10 01 00 00 F3 0F 10 96 8C 12 00 00"),
        // the total-fuel function, whole: the item's owner inventory (offset 152; none gives 0), the fuel units counted, at most 255, then at most 100
        (1047792, "8B 90 98 00 00 00 83 EC 0C 85 D2 74 3E B9 03 00 00 00 C7 44 24 04 FF 00 00 00 E8 E1 A8 2F 00 89 44 24 08 3D FF 00 00 00 8D 44 24 04 77 04 8D 44 24 08 8A 00 88 44 24 03 3C 64 B8 @10671185 77 04 8D 44 24 03 8A 00 83 C4 0C C3 32 C0 83 C4 0C C3"),
        // the largest fuel the gauge holds (100)
        (10671185, "64"),
        // the sum of fuel units it calls, whole: it keeps the registers the car's start relies on
        (4171248, "83 EC 08 53 57 8D 79 13 C1 E7 04 8B 4C 17 04 2B 0C 17 03 FA 33 C0 C1 F9 02 33 DB 89 44 24 0C 85 C9 74 65 55 56 E8 26 2E C8 FF 8B 17 8B 0C 9A 8B 90 A8 00 00 00 69 C9 E0 00 00 00 8B 6C 0A 08 8D 74 0A 04 55 FF 15 @9806144 8B 46 09 89 44 24 10 8A 46 08 34 04 30 44 24 10 30 44 24 11 30 44 24 12 30 44 24 13 55 FF 15 @9806160 8B 57 04 2B 17 8B 4C 24 10 01 4C 24 14 43 C1 FA 02 3B DA 72 A3 8B 44 24 14 5E 5D 5F 5B 83 C4 08 C3"),
        // the item manager lookup the sum calls
        (513088, "A1 @16311796 85 C0 75 0D 68 @10762532 E8 4D 27 41 00 83 C4 04 C3"),
        // the lodge refill: the item by the car's index, the same total-fuel function, the result into the same field of the car
        (468049, "8B BB 44 14 00 00 E8 64 6A 38 00 85 C0 74 0B E8 8B D8 08 00 88 83 50 12 00 00"),
        // the refill's test of that field (against 100)
        (468024, "80 BB 50 12 00 00 64 74 2A"),
        // the item lookup the refill uses, whole: the same search as the car's start
        (4165312, "8B 88 24 01 00 00 2B 88 20 01 00 00 33 D2 C1 F9 03 56 85 C9 74 20 8B B0 20 01 00 00 8D 64 24 00 8B 06 85 C0 74 08 39 B8 10 01 00 00 74 0A 42 83 C6 08 3B D1 72 EA 33 C0 5E C3"),
        // the pick-up writes the car's field back to the item's byte (left as it is)
        (453823, "8A 85 50 12 00 00 88 81 6C 01 00 00"),
        // the game's own test of a car's owner in the car's update: the network object (its pointer is read first), the network manager (offset 32), its local player id (offset 416) against the car's owner id (offset 5180)
        (461300, "A1 @16310268 3B C7 75 0D 68 @10762532 E8 99 F1 41 00 83 C4 04 8B 50 20 8B 82 A0 01 00 00 39 83 3C 14 00 00 75 21"),
    ]);

    /// <summary>The 12 bytes of the game (the item's fuel byte into the car's field); the routine repeats them for every car that is not the local player's.</summary>
    public const string Was = "8A 89 6C 01 00 00 88 8E 50 12 00 00";

    /// <summary>The size of the routine, the whole page.</summary>
    public const int Size = 65;

    /// <summary>The routine for an image loaded at <paramref name="image"/>, written at <paramref name="page"/>.</summary>
    public byte[] Code(uint image, uint page) => [
        // eax = the network object; none: the old copy
        .. H("A1"), .. D(image + Network), .. H("85C0 7427"),
        // eax = the network manager; none: the old copy
        .. H("8B40 20 85C0 7420"),
        // eax = the local player's id; not the car's owner id (esi is the car): the old copy
        .. H("8B80 A0010000 3B86 3C140000 7512"),
        // the car is the local player's: eax = the item (ecx), the total of its owner's fuel units into the gauge, back to the game's code after the copy
        .. H("8BC1 E8"), .. D(unchecked(image + Calculate - (page + 37))), .. H("8886 50120000 E9"), .. D(unchecked(image + Back - (page + 48))),
        // the old copy, then back
        .. H(Was), .. H("E9"), .. D(unchecked(image + Back - (page + Size))),
    ];

    /// <summary>Checks every place, then writes the routine and points the site at it; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = RabbitSound.Expect(Checks[i].Expected, image);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        var page = game.Allocate(Size);
        if (page == 0) return "no memory could be allocated in the game";
        if (!game.Write(page, Code(image, page))) return "the routine could not be written";
        // after the routine, in one write: jmp to the page, then seven filler bytes
        return game.Write(image + Site, [.. H("E9"), .. D(unchecked(page - (image + Site + 5))), .. H("90909090909090")]) ? null : "the jump to the routine could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's spawn fuel patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's spawn fuel patch is applied");
    }
}

/// <summary>
/// Some pictures the game takes of its screen during a hunt could come out black when the game's window was smaller than its resolution (a window the screen cannot fit, 1920x1071 for a 1920x1080 file, or a maximised window).
/// The game copies the frame into a texture the size of the window's current inside, and then copies that texture into a surface of the size the graphics file sets, which it creates once at start. Direct3D refuses the second copy when the two sizes differ (DXVK too),
/// the game does not look at the answer, and the picture is the surface as it was: black, or the one before. Borderless and Fullscreen (Exclusive) starts at the file's size are not affected.
/// At each start of the known exe (<see cref="GameProcess.Patch"/>), while the game is suspended, the launcher changes the one address the game loads the texture's size from, in the function that makes the texture: from the window's current size to the graphics file's width and height
/// (two neighbouring values, read as a pair as before). The texture then has the size the surface was made at (unless the resolution is changed in the game after the start, as before) and the game's own scaling copy of the frame into it fits the frame to that size. Where the sizes already match nothing changes. Every value is checked before anything is written;
/// on any other exe or any other value nothing is written and the game starts as it is. The new address is the image base plus a fixed offset, so it is computed for each start. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the 4 bytes to change: the address of the window size, in the instruction that loads the texture's size.</param>
/// <param name="Source">Offset from the image base of the graphics file's width, followed by its height; the address that replaces the window size's.</param>
/// <param name="Checks">The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex, where <c>@N</c> stands for the 4 bytes of the image base plus <c>N</c>.
/// The first holds the site, with the start of the texture function; the second the rest of that function up to its call that creates the texture, which pins how the loaded size is used; the third the code that copies the file's width and height
/// into the object that creates the surface, the fourth the creation of the surface from them, and the fifth the arguments of the scaling copy of the frame into the texture, through its call: the whole frame, no source rectangle.</param>
public sealed record ShotScale(string ExeSha256, uint Site, uint Source, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly ShotScale Known = new(LogLock.Known.ExeSha256, Site: 5851117, Source: 15825760, Checks: [
        // the start of the function that makes the screenshot texture: the load of the window's width and height as a pair (the address to change), then the next load
        (5851104, "55 8B EC 83 E4 F8 83 EC 2C F3 0F 7E 05 @14143608 A1 @14143640"),
        // the pair is kept on the stack and used as the texture's width and height in the call that creates it
        (5851126, "53 8B 5D 08 8B 8B 88 02 00 00 56 57 89 4C 24 10 33 FF 57 8D 4C 24 10 51 57 6A 15 66 0F D6 44 24 24 8B 4C 24 28 F3 0F 7E 05 @14143616 6A 01 6A 01 51 8B 4C 24 30 89 44 24 50 A1 @14213432 66 0F D6 44 24 38 F3 0F 7E 05 @14143624 89 7C 24 28 8B 10 8B 52 5C 51 66 0F D6 44 24 44 F3 0F 7E 05 @14143632 50 66 0F D6 44 24 50 FF D2"),
        // the object that makes the surface keeps the file's height, then its width, and the height is the next four bytes after the width
        (3475877, "8B 15 @15825764 89 56 48 A1 @15825760 89 46 44"),
        // the creation of that surface, at the width and height the object kept
        (3476672, "A1 @14213432 56 8B F1 8B 08 6A 00 8D 56 3C 52 8B 56 44 6A 02 6A 15 52 8B 56 40 52 50 8B 81 90 00 00 00 FF D0"),
        // the arguments of the scaling copy of the frame into the texture, through its call: the whole frame, no source rectangle
        (5851306, "8B 54 24 10 6A 00 33 C9 89 73 54 E8 16 C3 FF FF"),
    ]);

    /// <summary>Checks every place, then writes the address; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = RabbitSound.Expect(Checks[i].Expected, image);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        return game.Write(image + Site, D(image + Source)) ? null : "the address could not be written";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's screenshot size patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's screenshot size patch is applied");
    }
}

/// <summary>
/// In the Borderless display mode the game's window used to start with the game's framed style, which Windows limits to about the desktop plus its frame, so the game made its graphics device 9 rows shorter than the monitor (1080p: 1071); the launcher then made
/// the window monitor-sized and the game reset the device (#1650), after which one of its quarter-size effects kept the old size and a shaded band showed in the last rows of the picture (#1689). At a Borderless start of the known exe
/// (<see cref="GameProcess.Patch"/>, only then), while the game is suspended, the launcher changes the window style the game passes at the two places of its start-up code that size and create its window, from the framed style to a popup style
/// (no title bar, no border; the other style flags stay): the window is made monitor-sized at once, so the device starts at the monitor's size and no reset follows. The full-screen branch of the start-up code is not touched, so exclusive
/// full screen and Windowed starts never see it. Every value is checked before anything is written; on any other exe or any other value nothing is written, and <see cref="Borderless"/> makes the window borderless afterwards as before.
/// A refused second write leaves a window that is created framed as today (the first alone only changes the size it is created at). Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Writes">The bytes written, in order: the offset from the image base and the new bytes as hex (the window style, a constant of the code that sizes the window, then the one of the code that creates it; each lies inside a check). Nothing is relocated.</param>
/// <param name="Checks">The places checked before anything is written: the offset from the image base and the expected bytes as hex (the full-screen branch that the patch must leave alone, the window sizing and the window creation).</param>
public sealed record FramelessStart(string ExeSha256, (uint Site, string Now)[] Writes, (uint At, string Expected)[] Checks)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly FramelessStart Known = new(LogLock.Known.ExeSha256,
        Writes: [
            // the style of the call that sizes the window: popup instead of overlapped
            (9206, "00 00 0A 86"),
            // the style of the call that creates it
            (9345, "00 00 0A 86"),
        ],
        Checks: [
            // the full-screen branch: its own style, and its jump to after the creation call's style (so it never sees the writes below)
            (9184, "68 00 00 00 86 E9 9B 00 00 00"),
            // the window sizing's arguments, ending in the framed style that is replaced
            (9202, "33 DB 53 68 00 00 CA 06 8D 54 24 74 52"),
            // the window creation's arguments, with the framed style that is replaced
            (9339, "56 03 C3 50 51 68 00 00 CA 06 68"),
        ]);

    /// <summary>Checks every place, then writes the bytes in order; nothing is written unless every check passed. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        for (var i = 0; i < Checks.Length; i++)
        {
            var expected = H(Checks[i].Expected);
            if (game.Read(image + Checks[i].At, expected.Length) is not { } found) return $"check {i + 1} could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"check {i + 1} holds other values";
        }
        for (var i = 0; i < Writes.Length; i++)
            if (!game.Write(image + Writes[i].Site, H(Writes[i].Now)))
                return i == 0 ? "the bytes could not be written, nothing was changed" : $"the bytes of write {i + 1} could not be written; the {i} before it is in place";
        return null;
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, ILogger? log)
    {
        if (Apply(game) is { } why) log?.LogWarning("The game's frameless start patch is not applied, the window is made borderless after it opens: {Why}", why);
        else log?.LogInformation("The game's frameless start patch is applied");
    }
}

/// <summary>
/// The game's crash reporter is a DLL next to the exe that the game starts at one place of its own code. Every start turns the reporter off (<c>-nosentry</c>: the reporter looks for it in the command line),
/// because its reports, with the player's id, would go to the original third-party service. At such a start of the known exe (<see cref="GameProcess.Patch"/>), while the game is suspended, the launcher points that one call at a small routine
/// in a page of the game's memory (nothing else of the exe changes). The game's own thread runs the routine right before the reporter's start: it finds the reporter's DLL, checks four values of its code, and then writes two addresses into one page of it:
/// the address the reports go to becomes <c>https://&lt;key&gt;@&lt;direct host&gt;/34</c> (a key of zeros: the community server ignores it) and the text the reporter looks for in the command line becomes one that never occurs there, so <c>-nosentry</c> (which stays in the arguments)
/// no longer stops it. Then it runs the reporter's start unchanged. A check of the routine that fails returns 0 without starting the reporter, the same as <c>-nosentry</c>. Every launcher-side value is checked before anything is written (the name, the two DLLs of the game's folder,
/// the bytes of the call), the page is read back, and the call is written last: on any other value nothing is written and the game starts as it is, with the reporter off. Nothing on disk changes (#1122).
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the call that starts the reporter (<c>call [slot]</c>, six bytes), pointed at the routine.</param>
/// <param name="Init">Offset of the exe's import slot of the reporter's start function (checked, never changed); it holds the function's address, which gives the DLL's base.</param>
/// <param name="GetModule">Offset of the exe's import of <c>GetModuleHandleA</c>.</param>
/// <param name="GetProc">Offset of the exe's import of <c>GetProcAddress</c>.</param>
public sealed record CrashRedirect(string ExeSha256, uint Site, uint Init, uint GetModule, uint GetProc)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly CrashRedirect Known = new(LogLock.Known.ExeSha256, Site: 1176200, Init: 9807272, GetModule: 9806136, GetProc: 9806148);

    /// <summary>The DLLs of the game's folder the reporter is made of: both must be the clean files (<see cref="CleanDlls.Clean"/>).</summary>
    public static readonly string[] Dlls = ["sentry.dll", "SentryProxy.dll"];

    /// <summary>The two texts the game pushes just before the call (checked, never changed): offsets of the game's own text and of the product's.</summary>
    const uint First = 10816936, Second = 10762032;

    /// <summary>Where the page's four texts start: <c>kernel32.dll</c>, <c>VirtualProtect</c>, the text the reporter looks for instead of <c>-nosentry</c> and the address the reports go to; the routine takes the first 201 bytes.</summary>
    const int Kernel = 201, Protect = 214, Neutral = 229, Address = 255;

    /// <summary>The bytes of the six-byte call and the two pushes before it that must be there (16 bytes, from ten bytes before <see cref="Site"/>).</summary>
    internal byte[] Before(uint image) => [.. H("68"), .. D(image + First), .. H("68"), .. D(image + Second), .. H("FF15"), .. D(image + Init)];

    /// <summary>The page for an image loaded at <paramref name="image"/>, written at <paramref name="page"/>: the 201 bytes of the routine, then its four texts. It uses absolute addresses only.</summary>
    public byte[] Code(uint image, uint page, string host)
    {
        var (init, getModule, getProc) = (D(image + Init), D(image + GetModule), D(image + GetProc));
        return [
            // push ebx, esi; mov esi, [the slot] (the address of the reporter's start function in the DLL); sub esi, that function's offset in the DLL: esi is the DLL's base
            .. H("53 56 8B35"), .. init, .. H("81EE 60210000"),
            // the four values of the DLL's code, each a jne to the failure: the push of the text the reporter looks for (its opcode, then the text's address), the push of the address the reports go to (the same two)
            .. H("80BE 85210000 68 0F85 A9000000  8D86 00420000 3986 86210000 0F85 97000000"),
            .. H("80BE C5210000 68 0F85 8A000000  8D86 10420000 3986 C6210000 0F85 78000000"),
            // GetModuleHandleA("kernel32.dll"), then GetProcAddress(it, "VirtualProtect"): each result tested, the failure on 0
            .. H("68"), .. D(page + Kernel), .. H("FF15"), .. getModule, .. H("85C0 0F84 65000000 68"), .. D(page + Protect), .. H("50 FF15"), .. getProc, .. H("85C0 0F84 51000000"),
            // ebx = VirtualProtect; room for the old protection and a scratch; VirtualProtect(the two pushes' operands, 69 bytes, read-write-execute (another thread may run the page meanwhile), &old); 0: the failure that drops the room
            .. H("89C3 83EC08 54 6A40 6A45 8D86 86210000 50 FFD3 85C0 0F84 33000000"),
            // the address the reports go to first (while the text still matches the reporter stays off), then the text it looks for
            .. H("C786 C6210000"), .. D(page + Address), .. H("C786 86210000"), .. D(page + Neutral),
            // the protection back (its result is ignored: the writes are done), the room dropped, the registers back, then jmp [the slot]: the reporter's own start, with the stack as the game left it
            .. H("8D442404 50 FF742404 6A45 8D86 86210000 50 FFD3 83C408 5E 5B FF25"), .. init,
            // the failure that drops the room; the failure: return 0 as the reporter does when switched off, the registers back
            .. H("83C408 31C0 5E 5B C3"),
            // the texts
            .. "kernel32.dll\0"u8, .. "VirtualProtect\0"u8, .. "-redirected-crash-reports\0"u8, .. Encoding.ASCII.GetBytes($"https://{new string('0', 32)}@{host}/34\0"),
        ];
    }

    /// <summary>
    /// Checks the name, the DLLs (<paramref name="dllsClean"/>: <see cref="Dlls"/> are the clean files) and the bytes of the call, then writes the page, reads it back, writes the call last and reads it back; nothing is written unless every check passed,
    /// and until the call is written no code points at the page. Null when applied, else why not (a failure after the call's write is logged only: the game starts either way).
    /// </summary>
    public string? Apply(ISuspendedGame game, string host, bool dllsClean)
    {
        if (!HostPatch.Valid(host)) return "the announced name is not a name the game can be pointed at";
        if (!dllsClean) return "the DLLs of the crash reporter are not the known ones";
        var image = game.Image;
        if (image == 0 || game.Read(image + Site - 10, 16) is not { } found) return "the game's memory could not be read";
        if (!found.AsSpan().SequenceEqual(Before(image))) return "the game's code holds other values at the crash reporter's start";
        var code = Code(image, 0, host);
        var page = game.Allocate(code.Length);
        if (page == 0) return "no memory could be allocated in the game";
        code = Code(image, page, host);
        if (!game.Write(page, code)) return "the routine could not be written";
        if (game.Read(page, code.Length) is not { } back || !back.AsSpan().SequenceEqual(code)) return "the routine reads back otherwise";
        byte[] call = [.. H("E8"), .. D(unchecked(page - (image + Site + 5))), .. H("90")];
        if (!game.Write(image + Site, call)) return "the call could not be retargeted";
        return game.Read(image + Site, call.Length) is { } at && at.AsSpan().SequenceEqual(call) ? null : "the call reads back otherwise";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; the game is resumed by <see cref="LogLock.ApplyAndResume"/>. True when the call was retargeted (written and read back): what the routine's own checks then do in the game is not known to the launcher.</summary>
    public bool ApplyAndLog(ISuspendedGame game, string host, bool dllsClean, ILogger? log)
    {
        if (Apply(game, host, dllsClean) is { } why)
        {
            log?.LogWarning("The game's crash reporter stays off, the game starts as it is: {Why}", why);
            return false;
        }
        log?.LogInformation("The game's crash reporter is redirected to {Host}", host);
        return true;
    }
}

/// <summary>
/// The game's own HTTP requests (connect, heartbeat, ping, token refresh, photo upload) never ask for a compressed reply, and the game could not read one: its one WinHTTP session never has decompression set, and it hands the reply's raw bytes to its JSON parser.
/// The connect reply is 400 to 940 KB of JSON that compresses to about 15%, which matters on a slow path to the CDN (#1252). At each direct start of the known exe (the one of <see cref="LogLock.Known"/>; <see cref="GameProcess.Patch"/>: a start with the player kit
/// runs the game as before), while the game is suspended, the launcher points the game's call of its session setup, right after <c>WinHttpOpen</c>, at a routine in a page of the game's memory. The routine finds <c>WinHttpSetOption</c> (the game does not import it)
/// through the game's imports of <c>GetModuleHandleA</c> and <c>GetProcAddress</c>, sets <c>WINHTTP_OPTION_DECOMPRESSION</c> (118) to gzip and deflate on the new session and jumps to the session setup, which returns to the game. WinHTTP then sends
/// <c>Accept-Encoding: gzip, deflate</c> with each request of the session and hands the game the reply decompressed. The routine ignores a failure: before Windows 8.1 the option does not exist, and the game keeps uncompressed replies.
/// Every value is checked before anything is written (the opening of the session and the call, the session setup, both imports, which the suspended game still holds unresolved: the address of the function's name), the page is read back, and the call is written last:
/// on any other exe or any other value nothing is written and the game starts as it is. Nothing on disk changes.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Site">Offset from the image base of the call of the session setup (<c>call</c>, five bytes) after <c>WinHttpOpen</c>, pointed at the routine.</param>
/// <param name="Setup">Offset of the game's session setup (timeouts and status callback), where the routine jumps (its first instruction checked, never changed).</param>
/// <param name="Session">Offset of the game's session handle, which the setup reads.</param>
/// <param name="Open">Offset of the exe's import of <c>WinHttpOpen</c>.</param>
/// <param name="GetModule">Offset of the exe's import of <c>GetModuleHandleA</c>; <paramref name="GetModuleName"/> the offset of its hint and name, which the import holds until the game runs.</param>
/// <param name="GetProc">Offset of the exe's import of <c>GetProcAddress</c>; <paramref name="GetProcName"/> the offset of its hint and name.</param>
public sealed record Decompression(string ExeSha256, uint Site, uint Setup, uint Session, uint Open, uint GetModule, uint GetModuleName, uint GetProc, uint GetProcName)
{
    /// <summary>The same exe as the log lock.</summary>
    public static readonly Decompression Known = new(LogLock.Known.ExeSha256, Site: 6139257, Setup: 7030832, Session: 14214128, Open: 9807472, GetModule: 9806136, GetModuleName: 11835946, GetProc: 9806148, GetProcName: 11835882);

    /// <summary>Where the page's data start, after the routine (53 bytes) and a filler: the flags (gzip and deflate), <c>winhttp.dll</c> and <c>WinHttpSetOption</c>; <see cref="Size"/> is the whole.</summary>
    public const int Flags = 56, Dll = 60, Name = 72, Size = 89;

    /// <summary>The routine and its data for an image loaded at <paramref name="image"/>, written at <paramref name="page"/>. It uses absolute addresses but for the jump.</summary>
    public byte[] Code(uint image, uint page) => [
        // GetModuleHandleA("winhttp.dll") (the game imports it, so it is loaded); 0: jz to the jump
        .. H("68"), .. D(page + Dll), .. H("FF15"), .. D(image + GetModule), .. H("85C0 7421"),
        // GetProcAddress(it, "WinHttpSetOption"); 0: jz to the jump
        .. H("68"), .. D(page + Name), .. H("50 FF15"), .. D(image + GetProc), .. H("85C0 7411"),
        // WinHttpSetOption(the session, WINHTTP_OPTION_DECOMPRESSION, &flags, 4); its result is ignored
        .. H("6A04 68"), .. D(page + Flags), .. H("6A76 FF35"), .. D(image + Session), .. H("FFD0"),
        // the jump: the game's session setup, which returns to the game's call; filler up to the data
        .. H("E9"), .. D(unchecked(image + Setup - (page + 53))), .. H("CCCCCC"),
        // WINHTTP_DECOMPRESSION_FLAG_ALL (gzip and deflate), the module's name, the function's name
        .. D(3), .. "winhttp.dll\0"u8, .. "WinHttpSetOption\0"u8,
    ];

    /// <summary>The call at <see cref="Site"/> of an image loaded at <paramref name="image"/> when it calls <paramref name="target"/>.</summary>
    byte[] Call(uint image, uint target) => [.. H("E8"), .. D(unchecked(target - (image + Site + 5)))];

    /// <summary>Checks every place, then writes the page, reads it back, points the call at it and reads that back; nothing is written unless every check passed, and until the call is written no code points at the page. Null when applied, else why not.</summary>
    public string? Apply(ISuspendedGame game)
    {
        var image = game.Image;
        if (image == 0) return "the game's memory could not be read";
        (uint At, byte[] Expected, string What)[] checks = [
            // call [WinHttpOpen]; mov [session], eax; cmp eax, ebx; jz past the call; call the setup
            (Site - 15, [.. H("FF15"), .. D(image + Open), .. H("A3"), .. D(image + Session), .. H("3BC3 7405"), .. Call(image, image + Setup)], "the session's opening"),
            // mov eax, [session]
            (Setup, [.. H("A1"), .. D(image + Session)], "the session setup"),
            (GetModule, D(GetModuleName), "the import of GetModuleHandleA"),
            (GetModuleName + 2, [.. "GetModuleHandleA\0"u8], "the name of GetModuleHandleA"),
            (GetProc, D(GetProcName), "the import of GetProcAddress"),
            (GetProcName + 2, [.. "GetProcAddress\0"u8], "the name of GetProcAddress"),
        ];
        foreach (var (at, expected, what) in checks)
        {
            if (game.Read(image + at, expected.Length) is not { } found) return "the game's memory could not be read";
            if (!found.AsSpan().SequenceEqual(expected)) return $"other values in {what}";
        }
        var page = game.Allocate(Size);
        if (page == 0) return "no memory could be allocated in the game";
        var code = Code(image, page);
        if (!game.Write(page, code)) return "the routine could not be written";
        if (game.Read(page, code.Length) is not { } back || !back.AsSpan().SequenceEqual(code)) return "the routine reads back otherwise";
        var call = Call(image, page);
        if (!game.Write(image + Site, call)) return "the call could not be written";
        return game.Read(image + Site, call.Length) is { } written && written.AsSpan().SequenceEqual(call) ? null : "the call reads back otherwise";
    }

    /// <summary>Applies the patch to a game started suspended and logs the outcome; with the server's switch off (<paramref name="on"/> false) it says so and reads nothing. The game is resumed by <see cref="LogLock.ApplyAndResume"/>.</summary>
    public void ApplyAndLog(ISuspendedGame game, bool on, ILogger? log)
    {
        if (!on) log?.LogInformation("The game's decompression patch is off (server)");
        else if (Apply(game) is { } why) log?.LogWarning("The game's decompression patch is not applied, the game starts without it: {Why}", why);
        else log?.LogInformation("The game's decompression patch is applied");
    }
}

/// <summary>The game started suspended, as the host patch, the log lock and the other patches read and write it: the seam a test replaces with a byte array.</summary>
public interface ISuspendedGame
{
    /// <summary>Where the exe is loaded; 0 when not known.</summary>
    uint Image { get; }
    /// <summary>The bytes, or null when they cannot all be read.</summary>
    byte[]? Read(uint address, int count);
    /// <summary>Writes over any protection, code included (put back afterwards, the instruction cache flushed); false when it fails.</summary>
    bool Write(uint address, byte[] bytes);
    /// <summary>A new executable page of at least <paramref name="size"/> bytes (also writable when <paramref name="writable"/>: a page with data the routine changes); 0 when none.</summary>
    uint Allocate(int size, bool writable = false);
    /// <summary>Lets the game run; false when it fails.</summary>
    bool Resume();
    /// <summary>Ends the game without letting it run (a game that is not resumed is never left suspended: a refused host patch, a failed resume or an exception).</summary>
    void Kill();
}

/// <summary>A game process created suspended (<c>CreateProcess</c>), with the same exe, arguments, folder and environment as <see cref="Process.Start(ProcessStartInfo)"/> would use.</summary>
sealed class SuspendedProcess : ISuspendedGame
{
    readonly nint process, thread;
    readonly uint pid;

    SuspendedProcess(ProcessInformation p)
    {
        (process, thread, pid) = (p.Process, p.Thread, p.ProcessId);
        // the 32-bit PEB's ImageBaseAddress: set by Windows when it maps the exe, before the first instruction runs
        if (NtQueryInformationProcess(process, Wow64Information, out var peb, nint.Size, 0) == 0 && peb != 0 && ReadAt(peb + 8, 4) is { } b) Image = BitConverter.ToUInt32(b);
    }

    public uint Image { get; }

    /// <summary>Null when Windows does not start it: its error is logged and kept in <see cref="GameProcess.StartError"/>.</summary>
    public static SuspendedProcess? Create(ProcessStartInfo info, ILogger? log = null)
    {
        var env = new StringBuilder();
        foreach (var (k, v) in info.Environment.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase)) env.Append(k).Append('=').Append(v).Append('\0');
        var si = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        if (CreateProcessW(info.FileName, new StringBuilder($"\"{info.FileName}\" {info.Arguments}"), 0, 0, false, Suspended | UnicodeEnvironment, env.Append('\0').ToString(),
            string.IsNullOrEmpty(info.WorkingDirectory) ? null : info.WorkingDirectory, ref si, out var p)) return new(p);
        GameProcess.NoteStartError(Marshal.GetLastWin32Error(), "CreateProcess", log);
        return null;
    }

    public byte[]? Read(uint address, int count) => ReadAt((nint)address, count);

    byte[]? ReadAt(nint address, int count)
    {
        var b = new byte[count];
        return ReadProcessMemory(process, address, b, count, out var n) && n == count ? b : null;
    }

    public bool Write(uint address, byte[] bytes)
    {
        if (!VirtualProtectEx(process, (nint)address, bytes.Length, ReadWrite, out var old)) return false;
        var ok = WriteProcessMemory(process, (nint)address, bytes, bytes.Length, out var n) && n == bytes.Length;
        VirtualProtectEx(process, (nint)address, bytes.Length, old, out _);
        if (ok) FlushInstructionCache(process, (nint)address, bytes.Length);
        return ok;
    }

    public uint Allocate(int size, bool writable = false)
    {
        var a = VirtualAllocEx(process, 0, size, Commit | Reserve, writable ? ExecuteReadWrite : ExecuteRead);
        // the game is 32-bit: a page it cannot address is no use (the lowest free one is taken, so this does not happen in practice)
        if ((ulong)a + (ulong)size <= uint.MaxValue) return (uint)a;
        if (a != 0) VirtualFreeEx(process, a, 0, Release);
        return 0;
    }

    public bool Resume() => ResumeThread(thread) != uint.MaxValue;

    /// <summary>The running game, which owns the process handle from now on; its memory stays readable (<see cref="GameProcess.Read"/>, read-only) until it is disposed.</summary>
    public GameProcess Started()
    {
        CloseHandle(thread);
        var (h, id) = (process, pid);
        int? code() => GetExitCodeProcess(h, out var c) && c != StillActive ? unchecked((int)c) : null;
        return new(() => code() is null && GameProcess.HasVisibleWindow(id), code, () => CloseHandle(h)) { Id = (int)id, Memory = () => GameMemory.Read(h), Image = Image, Read = Read, Times = () => GameProcess.TimesOf(h) };
    }

    /// <summary>Ends a game that could not be resumed.</summary>
    public void Kill()
    {
        TerminateProcess(process, 1);
        CloseHandle(thread);
        CloseHandle(process);
    }

    const uint Suspended = 4, UnicodeEnvironment = 1024, Commit = 4096, Reserve = 8192, Release = 32768, ExecuteRead = 32, ExecuteReadWrite = 64, ReadWrite = 4, StillActive = 259;
    const int Wow64Information = 26;

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short Show, Reserved2Size;
        public nint Reserved2, StdIn, StdOut, StdErr;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string app, StringBuilder commandLine, nint processAttributes, nint threadAttributes, bool inherit, uint flags, string environment, string? directory, ref StartupInfo startup, out ProcessInformation info);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(nint process, int kind, out nint value, int size, nint returned);
    [DllImport("kernel32.dll")] static extern bool ReadProcessMemory(nint process, nint address, byte[] buffer, int size, out nint read);
    [DllImport("kernel32.dll")] static extern bool WriteProcessMemory(nint process, nint address, byte[] buffer, int size, out nint written);
    [DllImport("kernel32.dll")] static extern bool VirtualProtectEx(nint process, nint address, nint size, uint protect, out uint old);
    [DllImport("kernel32.dll")] static extern nint VirtualAllocEx(nint process, nint address, nint size, uint type, uint protect);
    [DllImport("kernel32.dll")] static extern bool VirtualFreeEx(nint process, nint address, nint size, uint type);
    [DllImport("kernel32.dll")] static extern bool FlushInstructionCache(nint process, nint address, nint size);
    [DllImport("kernel32.dll")] static extern uint ResumeThread(nint thread);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(nint process, uint code);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(nint process, out uint code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
}
