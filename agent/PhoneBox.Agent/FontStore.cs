using System.Buffers.Binary;

namespace PhoneBox.Agent;

/// <summary>
/// The panel's custom font: one font file the user uploads in the settings page (TTF, OTF or WOFF2), kept in
/// the config folder as custom-font.&lt;ext&gt; and used by the widgets whose appearance font is "custom". The panel
/// asks for it with its revision in the URL, like the wallpaper, so it is fetched again only when it changes.
/// </summary>
public sealed class FontStore(string? dir = null)
{
    /// <summary>4 MB, like the wallpaper: a font for Latin text is far smaller, and the phone keeps it in memory.</summary>
    public const int MaxBytes = WallpaperStore.MaxBytes;

    private const string Name = "custom-font";
    private static readonly (string Ext, string ContentType)[] Formats =
        [(".ttf", "font/ttf"), (".otf", "font/otf"), (".woff2", "font/woff2")];

    private readonly string _dir = dir ?? AppPaths.ConfigDir;
    private readonly Lock _gate = new();
    // what was read from the file it describes: a file replaced or deleted by hand is read again
    private (string Path, long Length, DateTime Written, long Revision, bool Variable)? _info;

    private string PathFor(string ext) => Path.Combine(_dir, Name + ext);
    private string? Current() => Formats.Select(f => PathFor(f.Ext)).FirstOrDefault(File.Exists);

    /// <summary>The font's revision (the hash of its bytes) and whether it is a variable font, or null without one.
    /// A variable font covers every weight itself; for any other the panel lets the browser draw bold.</summary>
    public (long Revision, bool Variable)? Info()
    {
        lock (_gate)
        {
            if (Current() is not { } file) { _info = null; return null; }
            try
            {
                var info = new FileInfo(file);
                if (_info is { } i && i.Path == file && i.Length == info.Length && i.Written == info.LastWriteTimeUtc)
                    return (i.Revision, i.Variable);
                var bytes = File.ReadAllBytes(file);
                var found = (WallpaperStore.ContentRevision(bytes), IsVariable(bytes));
                _info = (file, info.Length, info.LastWriteTimeUtc, found.Item1, found.Item2);
                return found;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>The font and its content type, or null when none was uploaded.</summary>
    public (byte[] Bytes, string ContentType)? Read()
    {
        lock (_gate)
        {
            foreach (var (ext, contentType) in Formats)
            {
                var path = PathFor(ext);
                if (!File.Exists(path)) continue;
                try { return (File.ReadAllBytes(path), contentType); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            }
            return null;
        }
    }

    /// <summary>The font, when it is still the revision asked for (or any, without one). A panel that asks for another
    /// revision has settings older than the file: given the new file, it would register it under the old one's
    /// description (variable or not), so it gets nothing and asks again once its settings have caught up.</summary>
    public (byte[] Bytes, string ContentType)? Read(string? revision)
    {
        if (Read() is not { } found) return null;
        if (revision is null) return found;
        var current = WallpaperStore.ContentRevision(found.Bytes).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return revision == current ? found : null;
    }

    /// <returns>An error message, or null on success.</returns>
    /// <remarks>The format comes from the file's own bytes: browsers report no type for most font files.</remarks>
    public string? Save(byte[]? bytes)
    {
        if (bytes is null) return $"The font is larger than {MaxBytes / (1024 * 1024)} MB";
        if (bytes.Length == 0) return "The file is empty";
        if (Format(bytes) is not { } ext) return "Only TTF, OTF or WOFF2 font files are supported";

        Directory.CreateDirectory(_dir);
        var target = PathFor(ext);
        var tmp = target + ".tmp";
        lock (_gate)
        {
            // the new font is in place before the other formats go, so a failed write keeps the old one
            try
            {
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, target, overwrite: true);
            }
            finally
            {
                try { File.Delete(tmp); } catch { }
            }
            RemoveLocked(exceptExtension: ext);
            _info = null;
            if (Formats.Any(f => f.Ext != ext && File.Exists(PathFor(f.Ext))))
            {
                // Read looks in a fixed order: an old file that could not be deleted would still be served
                try { File.Delete(target); } catch { }
                return "The previous font is in use and could not be replaced. Try again in a moment.";
            }
        }
        return null;
    }

    /// <summary>Deletes the font, whichever format it was saved in.</summary>
    /// <returns>An error message when a file could not be deleted (it would still be served), or null.</returns>
    public string? Remove()
    {
        lock (_gate)
        {
            RemoveLocked();
            return Current() is null ? null : "The font is in use and could not be removed. Try again in a moment.";
        }
    }

    private void RemoveLocked(string? exceptExtension = null)
    {
        foreach (var (ext, _) in Formats)
        {
            if (ext == exceptExtension) continue;
            try { File.Delete(PathFor(ext)); } catch { }
        }
    }

    private static uint Tag(string s) => BinaryPrimitives.ReadUInt32BigEndian(System.Text.Encoding.ASCII.GetBytes(s));
    private static readonly uint TrueType = 0x00010000, True = Tag("true"), Otto = Tag("OTTO"), Woff2 = Tag("wOF2"),
        Fvar = Tag("fvar");

    /// <summary>The file extension for a single font's bytes, or null for anything else (a font collection too: the
    /// panel could not tell which of its fonts is meant).</summary>
    internal static string? Format(ReadOnlySpan<byte> b)
    {
        if (b.Length < 12) return null;
        var signature = BinaryPrimitives.ReadUInt32BigEndian(b);
        if (signature == TrueType || signature == True) return ".ttf";
        if (signature == Otto) return ".otf";
        if (signature != Woff2) return null;
        var flavor = BinaryPrimitives.ReadUInt32BigEndian(b[4..]);
        if (flavor != TrueType && flavor != True && flavor != Otto) return null;
        return ".woff2";
    }

    /// <summary>Whether the font has an fvar table (a variable font). The table directory is read as far as it is
    /// whole; a damaged one is simply not variable.</summary>
    internal static bool IsVariable(ReadOnlySpan<byte> b)
    {
        switch (Format(b))
        {
            case ".ttf" or ".otf": return HasTag(b, countAt: 4, first: 12, size: 16);
            case ".woff2": return Woff2HasFvar(b);
            default: return false;
        }
    }

    private static bool HasTag(ReadOnlySpan<byte> b, int countAt, int first, int size)
    {
        if (b.Length < countAt + 2) return false;
        int count = BinaryPrimitives.ReadUInt16BigEndian(b[countAt..]);
        for (var i = 0; i < count; i++)
        {
            var at = first + i * size;
            if (at + 4 > b.Length) return false;
            if (BinaryPrimitives.ReadUInt32BigEndian(b[at..]) == Fvar) return true;
        }
        return false;
    }

    // WOFF2 table directory (W3C WOFF2, 4.1): a flags byte (the low six bits index the known tags, 63 means a tag
    // follows), the original length, and a transformed length for a transformed table.
    private static bool Woff2HasFvar(ReadOnlySpan<byte> b)
    {
        const int header = 48, fvarIndex = 47, glyf = 10, loca = 11;
        if (b.Length < header) return false;
        int count = BinaryPrimitives.ReadUInt16BigEndian(b[12..]);
        var at = header;
        for (var i = 0; i < count; i++)
        {
            if (at >= b.Length) return false;
            var flags = b[at++];
            var index = flags & 0x3F;
            if (index == fvarIndex) return true;
            if (index == 63)
            {
                if (at + 4 > b.Length) return false;
                if (BinaryPrimitives.ReadUInt32BigEndian(b[at..]) == Fvar) return true;
                at += 4;
            }
            if (!SkipBase128(b, ref at)) return false;
            var version = flags >> 6;
            var transformed = index is glyf or loca ? version == 0 : version != 0;
            if (transformed && !SkipBase128(b, ref at)) return false;
        }
        return false;
    }

    private static bool SkipBase128(ReadOnlySpan<byte> b, ref int at)
    {
        for (var i = 0; i < 5; i++)
        {
            if (at >= b.Length) return false;
            if ((b[at++] & 0x80) == 0) return true;
        }
        return false;
    }
}
