using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

public sealed class FontStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("phonebox-font-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static byte[] Tag(string tag) => Encoding.ASCII.GetBytes(tag);

    /// <summary>A TrueType or OpenType file as far as its table directory, which is all the store reads.</summary>
    private static byte[] Sfnt(byte[] signature, params string[] tables)
    {
        var b = new List<byte>(signature) { 0, (byte)tables.Length, 0, 0, 0, 0, 0, 0 };
        foreach (var t in tables) { b.AddRange(Tag(t)); b.AddRange(new byte[12]); }
        return [.. b];
    }
    private static byte[] Ttf(params string[] tables) => Sfnt([0, 1, 0, 0], tables);
    private static byte[] Otf(params string[] tables) => Sfnt(Tag("OTTO"), tables);

    /// <summary>A WOFF2 header and directory: a transformed glyf (two lengths), an arbitrary tag, then the known
    /// tags given by index (47 is fvar).</summary>
    private static byte[] Woff2(params byte[] knownTagIndexes)
    {
        var b = new List<byte>(Tag("wOF2")) { 0, 1, 0, 0 };
        b.AddRange(new byte[4]);
        b.AddRange([0, (byte)(knownTagIndexes.Length + 2)]);
        b.AddRange(new byte[48 - b.Count]);
        b.AddRange([10, 0x81, 0x00, 0x05]);            // glyf, transformed: origLength (two bytes), transformLength
        b.Add(63); b.AddRange(Tag("zzzz")); b.Add(9);   // a tag outside the known list
        foreach (var index in knownTagIndexes) b.AddRange([index, 7]);
        return [.. b];
    }

    [Fact]
    public void AFontIsSavedReadAndGivenARevision()
    {
        var store = new FontStore(_dir);
        Assert.Null(store.Info());
        Assert.Null(store.Save(Ttf("cmap", "glyf")));
        var (bytes, type) = store.Read()!.Value;
        Assert.Equal("font/ttf", type);
        var first = store.Info()!.Value;
        Assert.Equal(WallpaperStore.ContentRevision(bytes), first.Revision); // /api/font caches only its own ?v=
        Assert.False(first.Variable);
        Assert.Equal(first, new FontStore(_dir).Info()); // the same after a restart

        Assert.Null(store.Save(Otf("CFF ", "fvar")));
        Assert.Equal("font/otf", store.Read()!.Value.ContentType);
        Assert.True(store.Info()!.Value.Variable);
        Assert.NotEqual(first.Revision, store.Info()!.Value.Revision);
        Assert.False(File.Exists(Path.Combine(_dir, "custom-font.ttf"))); // the other format went

        Assert.Null(store.Remove());
        Assert.Null(store.Read());
        Assert.Null(store.Info());
    }

    [Fact]
    public void AVariableFontIsRecognisedInEveryFormat()
    {
        Assert.True(FontStore.IsVariable(Ttf("cmap", "fvar", "glyf")));
        Assert.False(FontStore.IsVariable(Ttf("cmap", "glyf")));
        Assert.True(FontStore.IsVariable(Woff2(0, 47)));
        Assert.False(FontStore.IsVariable(Woff2(0, 48)));
        // a directory cut short is not variable, and never read past its end
        Assert.False(FontStore.IsVariable(Ttf("cmap", "fvar").AsSpan(0, 20)));
        Assert.False(FontStore.IsVariable(Woff2(0, 47).AsSpan(0, 50)));
    }

    [Fact]
    public void TheFormatComesFromTheBytes()
    {
        Assert.Equal(".ttf", FontStore.Format(Ttf("cmap")));
        Assert.Equal(".ttf", FontStore.Format(Sfnt(Tag("true"), "cmap")));
        Assert.Equal(".otf", FontStore.Format(Otf("CFF ")));
        Assert.Equal(".woff2", FontStore.Format(Woff2(0)));
    }

    [Theory]
    [InlineData("ttcf")]            // a collection: which of its fonts would be meant?
    [InlineData("<svg")]
    [InlineData("\u0089PNG")]
    public void OtherFilesAreRefused(string start)
    {
        var store = new FontStore(_dir);
        byte[] bytes = [.. Encoding.Latin1.GetBytes(start), .. new byte[16]];
        Assert.Contains("Only TTF, OTF or WOFF2", store.Save(bytes));
        Assert.Contains("larger than", store.Save(null));
        Assert.Contains("empty", store.Save([]));
        Assert.Null(store.Read());
        // so are a WOFF2 wrapping a collection and a WOFF (1.0) file
        var collection = Woff2(0);
        Tag("ttcf").CopyTo(collection, 4);
        Assert.NotNull(store.Save(collection));
        var woff = Woff2(0);
        Tag("wOFF").CopyTo(woff, 0);
        Assert.NotNull(store.Save(woff));
    }

    [Fact]
    public void OnlyTheRevisionAskedForIsServed()
    {
        var store = new FontStore(_dir);
        Assert.Null(store.Save(Ttf("cmap")));
        var first = store.Info()!.Value.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.NotNull(store.Read(first));
        Assert.NotNull(store.Read(null));
        // replaced: a panel still asking for the old one gets nothing, not the new font under the old description
        Assert.Null(store.Save(Otf("CFF ", "fvar")));
        Assert.Null(store.Read(first));
        Assert.Equal("font/otf", store.Read(store.Info()!.Value.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture))!.Value.ContentType);
        Assert.Null(store.Read("not a revision"));
    }

    [Fact]
    public void AFontChangedOrDeletedByHandIsNoticed()
    {
        var store = new FontStore(_dir);
        Assert.Null(store.Save(Ttf("cmap")));
        var first = store.Info();
        var file = Path.Combine(_dir, "custom-font.ttf");
        File.WriteAllBytes(file, Ttf("cmap", "fvar"));
        Assert.NotEqual(first, store.Info());
        Assert.True(store.Info()!.Value.Variable);
        File.Delete(file);
        Assert.Null(store.Info());
    }

    [Fact]
    public void ThePhoneGetsTheFontWithItsSettingsAndMayAskForItOverWifi()
    {
        var config = new AgentConfig();
        var without = JsonSerializer.SerializeToElement(config.ToPublic(), ConfigStore.WriteOpts);
        Assert.False(without.TryGetProperty("customFont", out var none) && none.ValueKind != JsonValueKind.Null);

        var with = JsonSerializer.SerializeToElement(config.ToPublic(customFont: (long.MinValue + 1, true)), ConfigStore.WriteOpts)
            .GetProperty("customFont");
        Assert.Equal((long.MinValue + 1).ToString(), with.GetProperty("rev").GetString()); // text: a 64-bit value
        Assert.True(with.GetProperty("variable").GetBoolean());

        Assert.True(Lan.AllowedOverLan(new PathString("/api/font")));
        Assert.False(Lan.AllowedOverLan(new PathString("/api/settings/font"))); // uploading stays on this computer
    }

    [Fact]
    public void CustomIsAFontChoice()
    {
        var appearance = new AppearanceConfig { Font = "custom" };
        appearance.Normalize();
        Assert.Equal("custom", appearance.Font);
    }
}
