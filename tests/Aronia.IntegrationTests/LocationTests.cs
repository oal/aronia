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
/// An uploaded image loses a location in any metadata that can carry one, and keeps its orientation, colors and frames; one
/// without a location is stored as it came. Without an image processor no raster image is taken.
/// </summary>
public sealed class LocationTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("aronia-location-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Rating = "<rdf:Description xmp:Rating=\"5\" photoshop:City=\"\"><photoshop:Country></photoshop:Country><dc:title>City of lakes</dc:title></rdf:Description>";

    private static byte[] Xmp(string body) =>
        Encoding.UTF8.GetBytes($"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">{body}</rdf:RDF></x:xmpmeta>");

    /// <summary>One IPTC record in a Photoshop resource, as an APP13 segment has it.</summary>
    private static byte[] Iptc(byte dataset, string value) =>
    [
        .. "Photoshop 3.0\0"u8, .. "8BIM\x04\x04"u8, 0, 0, 0, 0, 0, (byte)(value.Length + 5), 0x1C, 2, dataset, 0, (byte)value.Length, .. Encoding.ASCII.GetBytes(value), .. (value.Length % 2 == 0 ? new byte[] { 0 } : []),
    ];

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
            data.Add(format, "xmp-place");
        }
        data.Add("jpeg", "iptc");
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
                case "xmp-place":
                    m.Set(GValue.BlobType, "xmp-data", Xmp("<rdf:Description photoshop:City = 'Oslo'/>"));
                    break;
                default:
                    m.Set(GValue.BlobType, "iptc-data", Iptc(90, "Oslo"));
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
    public async Task An_image_without_a_location_is_stored_as_it_came(string format)
    {
        var file = Tagged(format, m =>
        {
            m.Set(GValue.GIntType, "orientation", 6);
            // What a phone writes with its location off, and a template's empty places.
            m.Set(GValue.GStrType, "exif-ifd3-GPSDateStamp", "2026:05:01");
            m.Set(GValue.BlobType, "xmp-data", Xmp(Rating));
            m.Set(GValue.BlobType, "iptc-data", Iptc(116, "Kari Writer"));
        });
        var (stripped, bytes, _) = await StageAsync(file);
        Assert.False(stripped);
        Assert.Equal(file, bytes);
    }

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
