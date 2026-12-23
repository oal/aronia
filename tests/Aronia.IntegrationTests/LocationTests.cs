using System.Net;
using System.Security.Cryptography;
using System.Text;
using NetVips;
using Aronia.Media;
using Aronia.Media.NetVips;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// An uploaded image loses its coordinates in whatever metadata carries them, and keeps its orientation, colors, frames and
/// credits; one without coordinates is stored as it came. Without an image processor no raster image is taken.
/// </summary>
public sealed class LocationTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("aronia-location-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Places by name, and coordinates a template left empty.</summary>
    private const string Named = """
        <rdf:Description xmp:Rating="5" photoshop:City="Oslo" exif:GPSLongitude="" exif:GPSDestLatitude=' '><photoshop:Country>Norway</photoshop:Country>
        <Iptc4xmpCore:Location>Grünerløkka</Iptc4xmpCore:Location><exif:GPSLatitude></exif:GPSLatitude><exif:GPSLatitude/><exif:GPSLatitude> <rdf:Bag> </rdf:Bag> </exif:GPSLatitude>
        <exif:GPSDestLongitude rdf:parseType="Resource"/><exif:GPSLatitudeRef>N</exif:GPSLatitudeRef></rdf:Description>
        """;

    private const string Credits = """
        <rdf:Description photoshop:Credit="Fjord &amp; Co" photoshop:City="Oslo" exif:GPSLatitude="59,54.0N" xmp:Rating="5">
        <dc:creator><rdf:Seq><rdf:li>Kåre Ås</rdf:li><rdf:li>Nora</rdf:li></rdf:Seq></dc:creator>
        <dc:rights><rdf:Alt><rdf:li xml:lang="x-default">© Fjord</rdf:li></rdf:Alt></dc:rights>
        <dc:description><rdf:Alt><rdf:li xml:lang="x-default">A lake</rdf:li><rdf:li xml:lang="nb">Et vann</rdf:li></rdf:Alt></dc:description>
        <xmpMM:History><rdf:Seq><rdf:li><rdf:Description><dc:creator>Somebody else</dc:creator></rdf:Description></rdf:li></rdf:Seq></xmpMM:History>
        <dc:title>Secret title</dc:title></rdf:Description>
        """;

    private static byte[] Xmp(string body) =>
        Encoding.UTF8.GetBytes($"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:exif=\"http://ns.adobe.com/exif/1.0/\" xmlns:photoshop=\"http://ns.adobe.com/photoshop/1.0/\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmlns:xmpMM=\"http://ns.adobe.com/xap/1.0/mm/\" xmlns:Iptc4xmpCore=\"http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/\">{body}</rdf:RDF></x:xmpmeta>");

    /// <summary>IPTC records in a Photoshop resource, as an APP13 segment has them.</summary>
    private static byte[] Iptc(params (byte Dataset, string Value)[] records)
    {
        byte[] bytes = [0x1C, 1, 90, 0, 3, 0x1B, (byte)'%', (byte)'G', .. records.SelectMany(r => (byte[])[0x1C, 2, r.Dataset, 0, (byte)Encoding.UTF8.GetByteCount(r.Value), .. Encoding.UTF8.GetBytes(r.Value)])];
        return [.. "Photoshop 3.0\0"u8, .. "8BIM\u0004\u0004"u8, 0, 0, 0, 0, (byte)(bytes.Length >> 8), (byte)bytes.Length, .. bytes, .. new byte[bytes.Length % 2]];
    }

    private static byte[] Utf16(byte[] utf8, bool big) => (big ? Encoding.BigEndianUnicode : Encoding.Unicode).GetBytes('\uFEFF' + Encoding.UTF8.GetString(utf8));

    private static Image Picture(int width = 96, int height = 64)
    {
        using var x = Image.Xyz(width, height);
        using var band = x[0] * (255.0 / width);
        using var other = x[1] * (255.0 / height);
        return band.Bandjoin(other, band).Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Srgb);
    }

    private static byte[] Save(Image image, string format) => format switch
    {
        "jpeg" => image.JpegsaveBuffer(q: 95),
        "png" => image.PngsaveBuffer(),
        "webp" => image.WebpsaveBuffer(q: 95),
        "avif" => image.HeifsaveBuffer(q: 80, compression: Enums.ForeignHeifCompression.Av1),
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    private static byte[] Tagged(string format, Action<MutableImage> tag)
    {
        using var picture = Picture();
        using var tagged = picture.Mutate(tag);
        return Save(tagged, format);
    }

    private async Task<(bool Stripped, byte[] Bytes, StagedUpload Upload)> StageAsync(byte[] file)
    {
        var uploads = new BlobUploads(new MediaOptions { StagingDirectory = _folder }, new FileSystemBlobStore(Path.Combine(_folder, "blobs")), new NetVipsImageProcessor());
        using var upload = await uploads.StageAsync(new MemoryStream(file), "photo", Ct);
        return (upload.LocationStripped, await File.ReadAllBytesAsync(upload.Path, Ct), upload);
    }

    public static TheoryData<string, string> Carriers()
    {
        var data = new TheoryData<string, string>();
        foreach (var format in new[] { "jpeg", "png", "webp", "avif" })
        {
            data.Add(format, "exif");
            data.Add(format, "xmp-gps");
            data.Add(format, "xmp-element");
            if (format != "png")
            {
                // A PNG's text is UTF-8.
                data.Add(format, "xmp-utf16le");
                data.Add(format, "xmp-utf16be");
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Carriers))]
    public async Task A_location_is_gone_and_orientation_and_colors_stay(string format, string carrier)
    {
        var file = Tagged(format, m =>
        {
            m.Set(GValue.GIntType, "orientation", 6);
            m.Set(GValue.BlobType, "icc-profile-data", Image.ProfileLoad("p3"));
            switch (carrier)
            {
                case "exif":
                    m.Set(GValue.GStrType, "exif-ifd3-GPSLatitude", "59/1 54/1 0/1");
                    break;
                case "xmp-gps":
                    m.Set(GValue.BlobType, "xmp-data", Xmp("<rdf:Description exif:GPSLatitude=\"59,54.0N\" exif:GPSLongitude=\"10,45.0E\"/>"));
                    break;
                case "xmp-element":
                    m.Set(GValue.BlobType, "xmp-data", Xmp("<rdf:Description><exif:GPSLatitude>59,54.0N</exif:GPSLatitude></rdf:Description>"));
                    break;
                default:
                    m.Set(GValue.BlobType, "xmp-data", Utf16(Xmp("<rdf:Description exif:GPSLatitude = '59,54.0N'/>"), big: carrier == "xmp-utf16be"));
                    break;
            }
        });
        var (stripped, bytes, upload) = await StageAsync(file);
        Assert.True(stripped);
        Assert.False(LocationMetadata.IsIn(bytes));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(file)), upload.SourceSha256);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), upload.Sha256);
        using var stored = Image.NewFromBuffer(bytes);
        Assert.DoesNotContain(stored.GetFields(), f => f.StartsWith("exif-ifd3", StringComparison.Ordinal) || f is "xmp-data" or "iptc-data");
        // Turned upright, so it shows as before without the orientation field.
        Assert.Equal((64, 96), (stored.Width, stored.Height));
        Assert.Equal((64, 96), (upload.Width, upload.Height));
        Assert.True(stored.Contains("icc-profile-data"), "the color profile stays");
        using var source = Picture();
        using var turned = source.Rot90();
        using var difference = (turned - stored.ExtractBand(0, n: 3)).Abs();
        Assert.True(difference.Avg() < 6, $"the picture is the same: {difference.Avg()}");
    }

    [Theory]
    [InlineData("jpeg")]
    [InlineData("png")]
    [InlineData("webp")]
    [InlineData("avif")]
    public async Task An_image_without_coordinates_is_stored_as_it_came_with_the_places_it_names(string format)
    {
        var file = Tagged(format, m =>
        {
            m.Set(GValue.GIntType, "orientation", 6);
            // What a phone writes with its location off, and a template's empty places.
            m.Set(GValue.GStrType, "exif-ifd3-GPSDateStamp", "2026:05:01");
            m.Set(GValue.GStrType, "exif-ifd3-GPSLatitude", "0/0 0/0 0/0");
            m.Set(GValue.GStrType, "exif-ifd3-GPSAreaInformation", "Oslo");
            m.Set(GValue.BlobType, "xmp-data", Xmp(Named));
            m.Set(GValue.BlobType, "iptc-data", Iptc((90, "Oslo"), (92, "Harbour"), (101, "Norway"), (80, "Kari Writer")));
        });
        var (stripped, bytes, _) = await StageAsync(file);
        Assert.False(stripped);
        Assert.Equal(file, bytes);
    }

    [Theory]
    [InlineData("jpeg")]
    [InlineData("png")]
    [InlineData("webp")]
    [InlineData("avif")]
    public async Task Its_credits_stay_when_its_coordinates_go(string format)
    {
        var (stripped, bytes, _) = await StageAsync(Tagged(format, m =>
        {
            m.Set(GValue.GStrType, "exif-ifd3-GPSLatitude", "59/1 54/1 0/1");
            m.Set(GValue.GStrType, "exif-ifd0-Artist", "Kari Writer (Oslo) ()");
            m.Set(GValue.GStrType, "exif-ifd0-Copyright", "(c) Fjord ()");
            m.Set(GValue.GStrType, "exif-ifd0-ImageDescription", "A lake ()");
            m.Set(GValue.GStrType, "exif-ifd0-Model", "Secret camera ()");
            m.Set(GValue.BlobType, "xmp-data", Xmp(Credits));
            m.Set(GValue.BlobType, "iptc-data", Iptc((80, "Kåre Ås"), (110, "Fjord"), (116, "© Fjord"), (120, "A lake"), (90, "Oslo"), (5, "Secret title")));
        }));
        Assert.True(stripped);
        Assert.False(LocationMetadata.IsIn(bytes));
        Assert.Equal(-1, bytes.AsSpan().IndexOf("Secret"u8));
        using var stored = Image.NewFromBuffer(bytes);
        foreach (var (name, value) in new[] { ("Artist", "Kari Writer (Oslo)"), ("Copyright", "(c) Fjord"), ("ImageDescription", "A lake") })
        {
            Assert.StartsWith(value, (string)stored.Get("exif-ifd0-" + name), StringComparison.Ordinal);
            Assert.True(((byte[])stored.Get("exif-data")).AsSpan().IndexOf((byte[])[.. Encoding.UTF8.GetBytes(value), 0]) > 0, name);
        }
        Assert.DoesNotContain(stored.GetFields(), f => f is "exif-ifd0-Model" || f.StartsWith("exif-ifd3", StringComparison.Ordinal));
        var xmp = Encoding.UTF8.GetString((byte[])stored.Get("xmp-data"));
        Assert.All(["Fjord &amp; Co", "<rdf:li>Kåre Ås</rdf:li><rdf:li>Nora</rdf:li>", "<rdf:li xml:lang=\"x-default\">© Fjord</rdf:li>", "<rdf:li xml:lang=\"nb\">Et vann</rdf:li>"],
            text => Assert.Contains(text, xmp, StringComparison.Ordinal));
        Assert.All(["Oslo", "Rating", "Somebody else", "title"], text => Assert.DoesNotContain(text, xmp, StringComparison.Ordinal));
        // IPTC has a place in a JPEG only.
        Assert.Equal(format == "jpeg", stored.Contains("iptc-data"));
        if (format == "jpeg")
        {
            Assert.Equal(Iptc((80, "Kåre Ås"), (110, "Fjord"), (116, "© Fjord"), (120, "A lake")), (byte[])stored.Get("iptc-data"));
        }
    }

    [Fact]
    public async Task An_exif_credit_keeps_its_letters()
    {
        byte[] artist = [.. Encoding.UTF8.GetBytes("Kåre Ås"), 0];
        byte[] block = [.. "Exif\0\0II*\0"u8, 8, 0, 0, 0, 2, 0,
            0x3B, 1, 2, 0, (byte)artist.Length, 0, 0, 0, 38, 0, 0, 0,
            0x25, 0x88, 4, 0, 1, 0, 0, 0, 48, 0, 0, 0,
            0, 0, 0, 0, .. artist, .. new byte[10 - artist.Length],
            1, 0, 2, 0, 5, 0, 1, 0, 0, 0, 66, 0, 0, 0, 0, 0, 0, 0, 59, 0, 0, 0, 1, 0, 0, 0];
        var plain = Tagged("jpeg", _ => { });
        byte[] file = [0xFF, 0xD8, 0xFF, 0xE1, 0, (byte)(block.Length + 2), .. block, .. plain[2..]];
        var (stripped, bytes, _) = await StageAsync(file);
        Assert.True(stripped);
        Assert.True(bytes.AsSpan().IndexOf(artist) > 0);
    }

    [Theory]
    [InlineData("<rdf:Description exif:GPSLatitude='59,54.0N'><dc:creator>Kari</dc:rights></rdf:Description>")]
    [InlineData("<rdf:Description exif:GPSLatitude='59,54.0N'><dc:creator>GPSLatitude=&quot;59&quot; Kari</dc:creator></rdf:Description>")]
    public async Task Credits_that_cannot_be_read_or_hold_coordinates_go_too(string xmp)
    {
        var (stripped, bytes, _) = await StageAsync(Tagged("jpeg", m =>
        {
            m.Set(GValue.BlobType, "xmp-data", Xmp(xmp.Replace("&quot;", "'", StringComparison.Ordinal)));
            m.Set(GValue.BlobType, "iptc-data", (byte[])[.. "Photoshop 3.0\08BIM\u0004\u0004\0\0\0\0\u0001\0"u8, 0x1C, 2, 80, 0, 200, .. "Kari"u8]);
        }));
        Assert.True(stripped);
        Assert.Equal(-1, bytes.AsSpan().IndexOf("Kari"u8));
    }

    [Theory]
    [InlineData("{\"exif:GPSLatitude\": \"59,54.0N\"}", true)]
    [InlineData("{\"exif:GPSLatitude\":59.9}", true)]
    [InlineData("{\"exif:GPSLatitude\": \"\", \"exif:GPSLongitude\": null, \"exif:GPSDestLatitude\": [ ]}", false)]
    [InlineData("oexif:GPSLatitudeh59,54.0N", true)]
    [InlineData("<GPSLatitude>59</GPSLatitude>", true)]
    [InlineData("<x drone:GpsLatitude='59.9'/>", true)]
    [InlineData("<exif:GPSLatitude><rdf:Seq><rdf:li></rdf:li></rdf:Seq></exif:GPSLatitude><dc:title>A</dc:title>", false)]
    [InlineData("<exif:GPSLatitude><rdf:Seq><rdf:li>59</rdf:li></rdf:Seq></exif:GPSLatitude>", true)]
    [InlineData("A Latitude='59' in Longitude: 10", false)]
    public void Coordinates_are_found_by_their_property_when_it_has_a_value(string text, bool located) =>
        Assert.Equal(located, LocationMetadata.IsIn(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public async Task What_the_image_library_does_not_show_is_found_in_the_bytes()
    {
        var plain = Tagged("jpeg", _ => { });
        var exif = Tagged("jpeg", m => m.Set(GValue.GStrType, "exif-ifd3-GPSLatitude", "59/1 54/1 0/1"));
        byte[][] files =
        [
            // A second picture behind the first (a phone's depth or HDR image), a motion photo's video, and XMP continued in a segment of its own.
            [.. plain, .. exif],
            [.. plain, .. "ftypmp42"u8, 0, 0, 0, 0x1E, 0xA9, .. "xyz"u8, 0, 0x12, 0x15, 0xC7, .. "+59.9139+010.7522/"u8],
            [.. plain, .. new byte[(1024 * 1024) - plain.Length - 5], .. Xmp("<rdf:Description exif:GPSLatitude=\"59,54.0N\"/>")],
        ];
        foreach (var file in files)
        {
            var (stripped, bytes, _) = await StageAsync(file);
            Assert.True(stripped);
            Assert.False(LocationMetadata.IsIn(bytes));
        }
        // ImageMagick keeps a PNG's blocks as hexadecimal text, which the PNG compresses.
        var xmp = Xmp("<rdf:Description exif:GPSLatitude=\"59,54.0N\"/>");
        var png = Tagged("png", m => m.Set(GValue.GStrType, "png-comment-0-Raw profile type xmp", $"\nxmp\n    {xmp.Length}\n{Convert.ToHexStringLower(xmp)}\n"));
        Assert.True((await StageAsync(png)).Stripped);
    }

    [Theory]
    [InlineData("webp")]
    [InlineData("gif")]
    public async Task An_animation_keeps_its_frames_and_timing(string format)
    {
        using var first = Picture(48, 32);
        using var second = first.Invert();
        using var strip = first.Join(second, Enums.Direction.Vertical);
        using var animation = strip.Mutate(m =>
        {
            m.Set(GValue.GIntType, "page-height", 32);
            m.Set(GValue.ArrayIntType, "delay", new[] { 120, 340 });
            m.Set(GValue.GIntType, "loop", 3);
            m.Set(GValue.BlobType, "xmp-data", Xmp("<rdf:Description exif:GPSLatitude=\"59,54.0N\"/>"));
        });
        // libvips writes no XMP into a GIF: there it is put behind the picture, where a scan of the bytes finds it.
        byte[] file = format == "webp" ? animation.WebpsaveBuffer(q: 90) : [.. animation.GifsaveBuffer(), .. Xmp("<rdf:Description exif:GPSLatitude=\"59,54.0N\"/>")];
        var (stripped, bytes, upload) = await StageAsync(file);
        Assert.True(stripped);
        Assert.Equal((48, 32), (upload.Width, upload.Height));
        using var stored = Image.NewFromBuffer(bytes, kwargs: new VOption { { "n", -1 } });
        Assert.Equal(2, (int)stored.Get("n-pages"));
        Assert.Equal([120, 340], (int[])stored.Get("delay"));
        Assert.Equal(3, (int)stored.Get("loop"));
    }

    [Fact]
    public async Task A_host_without_an_image_processor_takes_documents_and_no_raster_images()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(Path.Combine(_folder, "blobs")));
        foreach (var format in new[] { "jpeg", "png", "webp", "avif" })
        {
            (await MediaTests.UploadAsync(host, Tagged(format, _ => { }), "photo")).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
        }
        foreach (var file in new[] { "%PDF-1.7 a report", "Just some notes.", "<svg xmlns=\"http://www.w3.org/2000/svg\"/>" })
        {
            (await MediaTests.UploadAsync(host, Encoding.UTF8.GetBytes(file), "file")).Expect(HttpStatusCode.Created);
        }
    }
}
